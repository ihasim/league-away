using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LeagueAway;

/// <summary>Profil, maç geçmişi, gelen davetler, otomatik kabul ve seçimden çıkma.</summary>
public sealed partial class Hub
{
    // ---------- profil ----------
    JsonNode? _me;
    Dictionary<int, string> _queueNames = new();

    async Task<JsonObject?> Profile(Lcu lcu)
    {
        if (S(_me, "puuid").Length == 0) _me = await lcu.TryGet("/lol-summoner/v1/current-summoner");
        return S(_me, "puuid").Length == 0 ? null : (JsonObject)(await Person(lcu, _me!)).DeepClone();
    }

    string QueueName(int id, string mode) => id == 0 ? "Özel oyun" : id == 3140 ? "Antrenman modu" : id is >= 3100 and < 3200 ? "Özel oyun"
        : _queueNames.GetValueOrDefault(id) ?? mode switch { "CLASSIC" => "Sihirdar Vadisi", "ARAM" => "ARAM", "CHERRY" => "Arena", "PRACTICETOOL" => "Antrenman modu", _ => "Oyun" };

    // ---------- gelen davetler ----------
    readonly Dictionary<string, (string name, int icon)> _inviters = new();

    static bool Pending(JsonNode? i) => S(i, "state") == "Pending" && B(i, "canAcceptInvitation") && S(i, "invitationId").Length > 0;

    async Task<JsonArray?> Invites(Lcu lcu)
    {
        if (await lcu.TryGet("/lol-lobby/v2/received-invitations") is not JsonArray all) return null;
        var list = new JsonArray();
        foreach (var i in all.Where(Pending))
        {
            var from = S(i, "fromSummonerId");
            if (!_inviters.TryGetValue(from, out var who))
            {
                var p = from.Length > 0 && from.All(char.IsAsciiDigit) ? await lcu.TryGet("/lol-summoner/v1/summoners/" + from) : null;
                who = (S(p, "gameName") is { Length: > 0 } n ? n : S(i, "fromSummonerName"), I(p, "profileIconId"));
                if (p is not null) _inviters[from] = who;
            }
            list.Add(new JsonObject
            {
                ["id"] = S(i, "invitationId"), ["name"] = who.name, ["icon"] = who.icon,
                ["queue"] = QueueName(I(i!["gameConfig"], "queueId"), S(i["gameConfig"], "gameMode"))
            });
        }
        return list.Count == 0 ? null : list;
    }

    static async Task Answer(Lcu lcu, string id, bool yes)
    {
        // Kimliği yalnızca LoL'ün listesindekilerle eşleştir; telefondan gelen metin adrese girmesin.
        var i = (await lcu.Get("/lol-lobby/v2/received-invitations") as JsonArray ?? []).FirstOrDefault(x => Pending(x) && S(x, "invitationId") == id)
            ?? throw new LcuException(409, "Davet artık geçerli değil.");
        await lcu.Send(HttpMethod.Post, $"/lol-lobby/v2/received-invitations/{Uri.EscapeDataString(S(i, "invitationId"))}/{(yes ? "accept" : "decline")}");
    }

    // ---------- otomatik kabul ----------

    /// <summary>Telefon kilitliyken de çalışsın diye burada. Elle reddedilen maça karışmaz.</summary>
    async Task AutoAccept(Lcu lcu, JsonObject ready)
    {
        if (!store.AutoAccept || S(ready, "state") != "InProgress" || S(ready, "playerResponse") != "None") return;
        try { await lcu.Send(HttpMethod.Post, "/lol-matchmaking/v1/ready-check/accept"); ready["playerResponse"] = "Accepted"; }
        catch (LcuException) { } // bir sonraki turda yine denenir
    }

    // ---------- arka plan bildirimi ----------
    // Uygulama arka plandayken telefon bu ucu açık bekletir; durum değiştiği anda yanıt gider.
    string _alert = "off";
    TaskCompletionSource _alertChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    static string AlertOf(string state)
    {
        var s = JsonNode.Parse(state); var phase = S(s, "phase");
        if (!B(s, "connected")) return "off";
        return phase == "ReadyCheck" && S(s!["ready"], "state") == "InProgress" && S(s["ready"], "playerResponse") == "None" ? "ask" : phase;
    }

    void SetAlert(string state)
    {
        var now = AlertOf(state);
        if (now == _alert) return;
        Volatile.Write(ref _alert, now);
        Interlocked.Exchange(ref _alertChanged, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }

    /// <summary>"ask": maç bulundu ve yanıt bekliyor. Telefonun bildiği durumdan farklıysa hemen, değilse değişince ya da 25 sn sonra döner.</summary>
    public async Task<string> Alert(string? known, CancellationToken ct)
    {
        var changed = Volatile.Read(ref _alertChanged); // önce bunu al ki aradaki değişim kaçmasın
        if (Volatile.Read(ref _alert) == known) try { await changed.Task.WaitAsync(TimeSpan.FromSeconds(25), ct); } catch (TimeoutException) { }
        return Volatile.Read(ref _alert);
    }

    // ---------- maç geçmişi ----------
    JsonArray? _items;

    static JsonNode? Mine(JsonNode? game, string puuid)
    {
        var who = (game?["participantIdentities"] as JsonArray ?? []).FirstOrDefault(p => S(p?["player"], "puuid") == puuid);
        var all = game?["participants"] as JsonArray ?? [];
        return who is not null ? all.FirstOrDefault(p => I(p, "participantId") == I(who, "participantId")) : all.Count == 1 ? all[0] : null;
    }

    /// <summary>win, loss, remake ya da Arena'daki sıra ("3").</summary>
    static string Result(JsonNode? stats) => I(stats, "subteamPlacement") is > 0 and var n ? n.ToString()
        : B(stats, "gameEndedInEarlySurrender") ? "remake" : B(stats, "win") ? "win" : "loss";

    async Task<string> MyId(Lcu lcu)
    {
        if (S(_me, "puuid").Length == 0) _me = await lcu.TryGet("/lol-summoner/v1/current-summoner"); // Person önbelleği yalnızca izleme döngüsünün
        return S(_me, "puuid") is { Length: > 0 } id ? id : throw new LcuException(409, "LoL hâlâ açılıyor.");
    }

    readonly HashSet<long> _checked = []; // bakılmış maçlar; antrenmanlar her seferinde yeniden sorulmasın
    long[]? _logGames;

    /// <summary>Antrenman değilse ve gerçekten oynandıysa. Yarım kalan özel oyun da en az beş dakika sürdüyse sayılır.</summary>
    static bool Real(JsonNode g, string id) => Mine(g, id) is not null && I(g, "queueId") != 3140 && S(g, "gameMode") != "PRACTICETOOL"
        && (!S(g, "endOfGameResult").StartsWith("Abort") || I(g, "gameDuration") >= 300);

    JsonObject Row(JsonNode g, string id)
    {
        var p = Mine(g, id); var s = p!["stats"];
        return new JsonObject
        {
            ["id"] = Num(g, "gameId"), ["champion"] = I(p, "championId"), ["result"] = Result(s),
            ["k"] = I(s, "kills"), ["d"] = I(s, "deaths"), ["a"] = I(s, "assists"),
            ["queue"] = QueueName(I(g, "queueId"), S(g, "gameMode")), ["length"] = I(g, "gameDuration"), ["at"] = Num(g, "gameCreation")
        };
    }

    /// <summary>LoL'ün bu bilgisayarda bıraktığı izlerden eski maç numaraları: tekrar dosyalarının adları ve istemci günlükleri.</summary>
    async Task<List<long>> OldGames(Lcu lcu)
    {
        var ids = new HashSet<long>();
        void Take(System.Text.RegularExpressions.Match m) { if (m.Success && long.TryParse(m.Groups[1].Value, out var n)) ids.Add(n); }
        try
        {
            var dir = (await lcu.TryGet("/lol-replays/v1/rofls/path"))?.ToString();
            if (Directory.Exists(dir)) foreach (var f in Directory.EnumerateFiles(dir, "*.rofl")) Take(ReplayName().Match(Path.GetFileName(f)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (_logGames is null) // günlükler büyük; program açıkken bir kez okumak yeter, yenileri LoL zaten veriyor
        {
            var replays = ids.ToHashSet(); ids.Clear();
            var logs = Path.Combine(lcu.Folder, "Logs", "LeagueClient Logs");
            if (Directory.Exists(logs)) foreach (var f in Directory.EnumerateFiles(logs, "*LeagueClient.log"))
                try
                {
                    using var r = new StreamReader(new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                    while (await r.ReadLineAsync() is { } line) if (line.Contains("gameId")) Take(LogGame().Match(line));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            _logGames = [.. ids];
            ids = replays;
        }
        ids.UnionWith(_logGames);
        return ids.OrderDescending().Take(200).ToList();
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Z0-9]+-(\d{8,12})\.rofl$")] private static partial System.Text.RegularExpressions.Regex ReplayName();
    [System.Text.RegularExpressions.GeneratedRegex("gameId\"?[:=] ?(\\d{8,12})\\b")] private static partial System.Text.RegularExpressions.Regex LogGame();

    [System.Text.RegularExpressions.GeneratedRegex(@"GameID\((\d{8,12})\)")] private static partial System.Text.RegularExpressions.Regex PlayedGame();
    [System.Text.RegularExpressions.GeneratedRegex(@"\*\*LOCAL\*\* - Champion\([^)]*\) SkinID\((\d{1,4})\)")] private static partial System.Text.RegularExpressions.Regex PlayedSkin();
    readonly HashSet<string> _skinLogs = [];
    readonly object _skinGate = new();

    /// <summary>Maçta takılan kostüm. Maç kaydında yok; oyunun kendi günlüğünden okunur ve günlük silinmeden saklanır.</summary>
    JsonObject PlayedSkins(Lcu lcu)
    {
        lock (_skinGate)
        {
            var all = store.Read("skins.json") as JsonObject ?? new JsonObject(); bool added = false;
            try
            {
                var logs = Path.Combine(lcu.Folder, "Logs", "GameLogs");
                if (Directory.Exists(logs)) foreach (var f in Directory.EnumerateFiles(logs, "*_r3dlog.txt", SearchOption.AllDirectories))
                {
                    if (_skinLogs.Contains(f)) continue;
                    using var r = new StreamReader(new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                    string game = "";
                    for (int i = 0; i < 5000 && r.ReadLine() is { } line; i++)
                    {
                        if (game.Length == 0) { if (PlayedGame().Match(line) is { Success: true } g) game = g.Groups[1].Value; }
                        else if (PlayedSkin().Match(line) is { Success: true } s) { all[game] = int.Parse(s.Groups[1].Value); added = true; _skinLogs.Add(f); break; }
                    }
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > TimeSpan.FromHours(2)) _skinLogs.Add(f); // tekrar izlemelerinde bu satır yok
                }
                if (added)
                {
                    foreach (var k in all.Select(x => x.Key).OrderByDescending(long.Parse).Skip(300).ToList()) all.Remove(k);
                    store.Write("skins.json", all);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return all;
        }
    }

    readonly SemaphoreSlim _histGate = new(1, 1);
    string _histPhase = "";

    /// <summary>
    /// LoL yalnızca son 20 kaydı veriyor ve antrenmanlar da bunlara giriyor. Eksik kalanlar bilgisayardaki tekrar
    /// dosyalarından bulunur; gerçek maçlar ayrıca burada biriktirilir ki listeden düşmesinler.
    /// </summary>
    async Task<JsonArray> History(Lcu lcu)
    {
        var id = await MyId(lcu);
        var games = (await lcu.Get("/lol-match-history/v1/products/lol/current-summoner/matches?begIndex=0&endIndex=19"))?["games"]?["games"] as JsonArray ?? [];
        await _histGate.WaitAsync();
        try
        {
            var all = store.Read("matches.json") as JsonObject ?? new JsonObject(); // hesap başına ayrı
            var old = (all[id] as JsonArray ?? []).OfType<JsonObject>().ToList();
            var rows = games.OfType<JsonNode>().Where(g => Real(g, id)).Select(g => Row(g, id)).Concat(old).DistinctBy(m => Num(m, "id")).ToDictionary(m => (long)Num(m, "id"));
            foreach (var g in games) _checked.Add((long)Num(g, "gameId"));
            foreach (var n in await OldGames(lcu)) // yeniden eskiye
            {
                if (rows.Count >= 20 && n < rows.Keys.OrderDescending().ElementAt(19)) break;
                if (rows.ContainsKey(n) || !_checked.Add(n)) continue;
                if (await lcu.TryGet("/lol-match-history/v1/games/" + n) is { } g && Real(g, id)) rows[n] = Row(g, id);
            }
            var list = new JsonArray(rows.Values.OrderByDescending(m => Num(m, "at")).Take(20).Select(m => m.DeepClone()).ToArray());
            if (!JsonNode.DeepEquals(all[id], list)) { all[id] = list.DeepClone(); store.Write("matches.json", all); }
            return list;
        }
        finally { _histGate.Release(); }
    }

    /// <summary>Oyundan çıkınca yeni maçı kaydet; ana döngüyü bekletmez.</summary>
    void KeepHistory(Lcu lcu, string phase)
    {
        if (phase == _histPhase) return;
        _histPhase = phase;
        if (phase is not ("None" or "Lobby" or "EndOfGame")) return;
        _ = Task.Run(async () =>
        {
            try { PlayedSkins(lcu); await History(lcu); }
            catch (Exception e) when (e is LcuException or HttpRequestException or OperationCanceledException or ObjectDisposedException or IOException or JsonException or UnauthorizedAccessException) { }
        });
    }

    async Task<JsonObject> Game(Lcu lcu, long id)
    {
        if (id <= 0) throw new FormatException();
        var my = await MyId(lcu);
        var g = await lcu.Get("/lol-match-history/v1/games/" + id);
        _items ??= await lcu.TryGet("/lol-game-data/assets/v1/items.json") as JsonArray;
        var icons = new Dictionary<int, JsonObject>();
        foreach (var x in _items ?? []) icons[I(x, "id")] = new JsonObject { ["name"] = S(x, "name"), ["icon"] = S(x, "iconPath") };
        var names = (g?["participantIdentities"] as JsonArray ?? []).ToDictionary(p => I(p, "participantId"), p => p?["player"]);
        var players = (g?["participants"] as JsonArray ?? []).Select(p =>
        {
            var s = p!["stats"]; var who = names.GetValueOrDefault(I(p, "participantId"));
            return (JsonNode)new JsonObject
            {
                ["me"] = S(who, "puuid") == my, ["name"] = S(who, "gameName") is { Length: > 0 } n ? n : S(who, "summonerName"),
                ["champion"] = I(p, "championId"), ["level"] = I(s, "champLevel"), ["result"] = Result(s),
                ["team"] = I(s, "playerSubteamId") is > 0 and var t ? t : I(p, "teamId"),
                ["k"] = I(s, "kills"), ["d"] = I(s, "deaths"), ["a"] = I(s, "assists"),
                ["cs"] = I(s, "totalMinionsKilled") + I(s, "neutralMinionsKilled"), ["gold"] = I(s, "goldEarned"), ["damage"] = I(s, "totalDamageDealtToChampions"),
                ["spells"] = new JsonArray(I(p, "spell1Id"), I(p, "spell2Id")), ["rune"] = I(s, "perk0"), ["sub"] = I(s, "perkSubStyle"),
                ["items"] = new JsonArray(Enumerable.Range(0, 7).Select(i => icons.GetValueOrDefault(I(s, "item" + i))?.DeepClone()).ToArray())
            };
        }).ToArray();
        return new JsonObject
        {
            ["id"] = id, ["queue"] = QueueName(I(g, "queueId"), S(g, "gameMode")), ["length"] = I(g, "gameDuration"), ["at"] = Num(g, "gameCreation"),
            ["skin"] = PlayedSkins(lcu)[id.ToString()]?.DeepClone(), ["players"] = new JsonArray(players)
        };
    }

    // ---------- tanıdık oyuncular ----------
    HashSet<string> _partyIds = [];    // son lobideki arkadaşlar; onları zaten tanıyorsun
    readonly object _knownGate = new();
    int _knownGame; bool _knownBusy, _knownDone; long _knownAsked;
    JsonArray? _known, _knownRows;
    readonly Dictionary<long, List<(string id, string name, bool mate)>> _oldPlayers = new();

    static bool IsPlayer(string puuid) => puuid.Any(c => c is not ('0' or '-')); // botların kimliği boş ya da sıfır

    void ForgetKnown() { lock (_knownGate) { _knownGame++; _known = _knownRows = null; _knownDone = _knownBusy = false; _knownAsked = 0; } }

    /// <summary>Bu maçta olup son 10 maçında da karşılaştığın yabancılar. Arkada aranır, ana döngüyü bekletmez.</summary>
    JsonArray? Known(Lcu lcu)
    {
        lock (_knownGate)
        {
            if (!_knownDone && !_knownBusy && (_knownAsked == 0 || Environment.TickCount64 - _knownAsked > 8000))
            {
                _knownBusy = true; _knownAsked = Environment.TickCount64;
                int game = _knownGame;
                _ = Task.Run(async () =>
                {
                    var (list, done) = ((JsonArray?)null, false);
                    try { (list, done) = await FindKnown(lcu, game); }
                    catch (Exception e) when (e is LcuException or HttpRequestException or OperationCanceledException or ObjectDisposedException or IOException or JsonException or InvalidOperationException or UnauthorizedAccessException) { } // birazdan yeniden denenir
                    lock (_knownGate)
                    {
                        if (game != _knownGame) return;
                        _known = list ?? _known; _knownDone = done; _knownBusy = false;
                    }
                    Wake();
                });
            }
            return _known is { Count: > 0 } ? (JsonArray)_known.DeepClone() : null;
        }
    }

    async Task<(JsonArray? list, bool done)> FindKnown(Lcu lcu, int game)
    {
        var my = await MyId(lcu);
        if (await lcu.TryGet("/lol-chat/v1/friends") is not JsonArray pals) return (null, false); // arkadaş mı bilinmeden kimse gösterilmez
        var skip = pals.Select(f => S(f, "puuid")).Concat(_partyIds).Append(my).ToHashSet();
        var data = (await lcu.TryGet("/lol-gameflow/v1/session"))?["gameData"];
        var teams = new[] { "teamOne", "teamTwo" }.Select(k => (data?[k] as JsonArray ?? []).ToList()).ToList();
        var now = new Dictionary<string, (int champion, string side)>();
        if (teams.FirstOrDefault(t => t.Any(p => S(p, "puuid") == my)) is { } ours)
            foreach (var t in teams) foreach (var p in t.Where(p => IsPlayer(S(p, "puuid")))) now[S(p, "puuid")] = (I(p, "championId"), t == ours ? "us" : "them");

        // Oyun yüklenince oyuncular oyunun kendisinden de gelir; istemcinin vermedikleri adıyla bulunur.
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); bool done = false;
        try
        {
            var self = JsonNode.Parse(await Live.GetStringAsync("/liveclientdata/activeplayername"))?.ToString();
            var all = JsonNode.Parse(await Live.GetStringAsync("/liveclientdata/playerlist")) as JsonArray ?? [];
            if (all.FirstOrDefault(p => S(p, "riotId") == self || S(p, "summonerName") == self) is { } me)
            {
                foreach (var p in all.Where(p => p != me && !B(p, "isBot") && S(p, "riotId").Contains('#'))) names[S(p, "riotId")] = S(p, "team") == S(me, "team") ? "us" : "them";
                done = true;
            }
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException) { } // daha yükleniyor
        if (now.Count == 0 && names.Count == 0) return (null, done);
        bool arena = now.Values.Count(p => p.side == "us") > 5 || names.Values.Count(s => s == "us") > 4; // ikişerli gruplar ayrı verilmiyor

        JsonArray? rows; lock (_knownGate) rows = _knownRows;
        if (rows is null)
        {
            rows = await History(lcu);
            lock (_knownGate) if (game == _knownGame) _knownRows = rows;
        }
        var list = new List<JsonObject>();
        for (int i = 0; i < Math.Min(10, rows.Count); i++)
        {
            long id = (long)Num(rows[i], "id");
            foreach (var (who, name, mate) in await OldPlayers(lcu, id, my))
            {
                var there = now.TryGetValue(who, out var p);
                if (!there && !names.ContainsKey(name) || !skip.Add(who)) continue;
                list.Add(new JsonObject { ["name"] = name.Split('#')[0], ["champion"] = p.champion, ["side"] = arena ? "" : there ? p.side : names[name], ["ago"] = i + 1, ["mate"] = mate, ["game"] = id });
            }
        }
        return (new JsonArray(list.OrderBy(p => S(p, "side") == "them").ToArray<JsonNode>()), done); // önce takımındakiler
    }

    /// <summary>Eski bir maçtaki öbür oyuncular ve benimle aynı takımda olup olmadıkları.</summary>
    async Task<List<(string id, string name, bool mate)>> OldPlayers(Lcu lcu, long id, string my)
    {
        lock (_oldPlayers) if (_oldPlayers.TryGetValue(id, out var had)) return had;
        var g = await lcu.TryGet("/lol-match-history/v1/games/" + id);
        if (Mine(g, my) is not { } me) return [];
        int Team(JsonNode? p) => I(p?["stats"], "playerSubteamId") is > 0 and var t ? t : I(p, "teamId");
        var mates = (g!["participants"] as JsonArray ?? []).Where(p => Team(p) == Team(me)).Select(p => I(p, "participantId")).ToHashSet();
        var list = (g["participantIdentities"] as JsonArray ?? []).Select(p => (who: p!["player"], mate: mates.Contains(I(p, "participantId"))))
            .Where(p => S(p.who, "puuid") != my && IsPlayer(S(p.who, "puuid"))).Select(p => (S(p.who, "puuid"), S(p.who, "gameName") + "#" + S(p.who, "tagLine"), p.mate)).ToList();
        lock (_oldPlayers) { if (_oldPlayers.Count > 60) _oldPlayers.Clear(); _oldPlayers[id] = list; }
        return list;
    }

    // ---------- seçimden çıkma ----------
    // LoL'ün kendi "çık" komutu yalnızca özel oyunda geçiyor; normal ve derecelide sunucu reddediyor.
    // Oradan çıkmanın tek yolu istemciyi kapatmak. Kapatıp Riot Client üzerinden yeniden açıyoruz.
    int _leaving; long _reopenUntil;
    bool Reopening => Environment.TickCount64 < Volatile.Read(ref _reopenUntil);

    async Task Dodge(Lcu lcu)
    {
        if (Interlocked.Exchange(ref _leaving, 1) == 1) return;
        try
        {
            async Task<bool> Inside() => (await lcu.Get("/lol-gameflow/v1/gameflow-phase"))?.ToString() == "ChampSelect";
            if (!await Inside()) throw new LcuException(409, "Şampiyon seçiminde değilsin.");
            bool custom = B(await lcu.TryGet("/lol-champ-select/v1/session"), "isCustomGame");
            foreach (var path in custom ? new[] { "/lol-lobby-team-builder/champ-select/v1/session/quit", "/lol-lobby/v1/lobby/custom/cancel-champ-select" } : ["/lol-lobby-team-builder/champ-select/v1/session/quit"])
            {
                try { await lcu.Send(HttpMethod.Post, path); } catch (LcuException) { continue; }
                for (int i = 0; i < 12; i++) { if (!await Inside()) return; await Task.Delay(150); }
            }

            // Oyun kurulduktan sonra kapatmak "bozma" değil "oyundan kaçma" sayılır; süreyi tam şimdi ölç.
            var t = (await lcu.Get("/lol-champ-select/v1/session"))?["timer"];
            var stage = S(t, "phase");
            double left = Num(t, "adjustedTimeLeftInPhase") - (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Num(t, "internalNowInEpochMs"));
            if (stage is "" or "GAME_STARTING" || stage == "FINALIZATION" && left < 3000) throw new LcuException(409, "Oyun başlamak üzere, artık çıkılamaz.");
            var riot = RiotClient() ?? throw new LcuException(409, "Riot Client bulunamadı, LoL kapatılmadı.");

            Volatile.Write(ref _reopenUntil, Environment.TickCount64 + 150_000);
            try { await lcu.Send(HttpMethod.Post, "/process-control/v1/process/quit"); }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or ObjectDisposedException) { } // kapanırken bağlantı kopabilir
            for (int i = 0; i < 80 && LolRunning(); i++) await Task.Delay(250);
            if (LolRunning()) { Volatile.Write(ref _reopenUntil, 0); throw new LcuException(409, "LoL kapanmadı."); }
            _ = Task.Run(() => Reopen(riot));
        }
        catch (LcuException) { Volatile.Write(ref _reopenUntil, 0); throw; }
        finally { Volatile.Write(ref _leaving, 0); }
    }

    /// LoL kapanınca Riot Client da birkaç saniye içinde kapanabiliyor ve o sırada gelen açma isteğini yutuyor.
    /// Bu yüzden LoL gerçekten görünene kadar izle: Riot Client kapandıysa hemen, açık olup LoL'ü açmadıysa 50 saniyede bir yeniden iste.
    async Task Reopen(string riot)
    {
        long next = 0; int absent = 0;
        while (Reopening && !LolRunning())
        {
            absent = RiotRunning() ? 0 : absent + 1;
            if (absent >= 3 || Environment.TickCount64 >= next)
            {
                try { using var _ = Process.Start(new ProcessStartInfo(riot, "--launch-product=league_of_legends --launch-patchline=live") { UseShellExecute = false }); }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { }
                next = Environment.TickCount64 + 50_000; absent = 0;
                await Task.Delay(1500);
            }
            await Task.Delay(300);
        }
    }

    static bool RiotRunning()
    {
        if (Fake) return false;
        var all = Process.GetProcessesByName("RiotClientServices"); foreach (var p in all) p.Dispose();
        return all.Length > 0;
    }

    static readonly bool Fake = Environment.GetEnvironmentVariable("LOT_LOCKFILE") is { Length: > 0 }; // deneme: gerçek LoL'e dokunma

    static bool LolRunning()
    {
        if (Lcu.ReadLockfile() is not null) return true;
        if (Fake) return false;
        var all = new[] { "LeagueClient", "LeagueClientUx" }.SelectMany(Process.GetProcessesByName).ToList();
        all.ForEach(p => p.Dispose());
        return all.Count > 0;
    }

    static string? RiotClient()
    {
        if (Fake) return Environment.GetEnvironmentVariable("LOT_RIOT");
        try
        {
            var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Riot Games", "RiotClientInstalls.json");
            var o = JsonNode.Parse(File.ReadAllText(file));
            return new[] { "rc_live", "rc_default" }.Select(k => S(o, k)).FirstOrDefault(p => Path.GetFileName(p) == "RiotClientServices.exe" && File.Exists(p));
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }
}
