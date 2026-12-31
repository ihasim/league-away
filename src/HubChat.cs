using System.Globalization;
using System.Text.Json.Nodes;

namespace LeagueAway;

/// <summary>Arkadaşlarla sohbet: LoL'ün kendi sohbeti üzerinden okur ve yazar.</summary>
public sealed partial class Hub
{
    const int MaxMessage = 500;
    readonly object _readGate = new();
    JsonObject? _readAt; // arkadaş -> telefonda okunan son mesajın zamanı

    static string Box(string pid) => "/lol-chat/v1/conversations/" + Uri.EscapeDataString(pid);
    static double At(JsonNode? m) => DateTimeOffset.TryParse(S(m, "timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t.ToUnixTimeMilliseconds() : 0;

    static async Task<JsonNode> Friend(Lcu lcu, string id) =>
        (await lcu.Get("/lol-chat/v1/friends") as JsonArray ?? []).OfType<JsonNode>().FirstOrDefault(f => id.Length > 0 && S(f, "puuid") == id)
        ?? throw new LcuException(409, "Bu kişi artık arkadaş listende değil.");

    /// <summary>LoL'de okunmamış, telefonda da henüz açılmamış mesaj var mı?</summary>
    bool Unread(JsonNode? c, string my)
    {
        var last = c?["lastMessage"];
        if (I(c, "unreadMessageCount") == 0 || B(c, "isMuted") || last is null || S(last, "fromPuuid") == my) return false;
        lock (_readGate) return At(last) > Num(_readAt ??= store.Read("chatread.json") as JsonObject ?? new JsonObject(), S(c, "pid"));
    }

    void MarkRead(string pid, double at)
    {
        lock (_readGate)
        {
            _readAt ??= store.Read("chatread.json") as JsonObject ?? new JsonObject();
            if (at <= Num(_readAt, pid)) return;
            _readAt[pid] = at;
            store.Write("chatread.json", _readAt);
        }
        Wake();
    }

    static IEnumerable<JsonNode> Private(JsonNode? all) => (all as JsonArray ?? []).OfType<JsonNode>().Where(c => S(c, "type") == "chat");

    /// <summary>Ana döngü için özet: kaç kişiden yeni mesaj var, son mesaj ne zaman geldi.</summary>
    async Task<JsonObject?> ChatState(Lcu lcu)
    {
        var my = S(_me, "puuid");
        if (my.Length == 0 || await lcu.TryGet("/lol-chat/v1/conversations") is not { } all) return null;
        var mine = Private(all).ToList();
        return new JsonObject { ["unread"] = mine.Count(c => Unread(c, my)), ["last"] = mine.Select(c => At(c["lastMessage"])).DefaultIfEmpty().Max() };
    }

    async Task<JsonArray> Chats(Lcu lcu)
    {
        var my = await MyId(lcu);
        var talks = Private(await lcu.TryGet("/lol-chat/v1/conversations")).DistinctBy(c => S(c, "pid")).ToDictionary(c => S(c, "pid"));
        return new JsonArray((await lcu.Get("/lol-chat/v1/friends") as JsonArray ?? []).OfType<JsonNode>().Where(f => S(f, "puuid").Length > 0).Select(f =>
        {
            var talk = talks.GetValueOrDefault(S(f, "pid"));
            var row = Contact(f);
            row["unread"] = Unread(talk, my);
            row["at"] = At(talk?["lastMessage"]);
            return row;
        }).OrderByDescending(r => B(r, "unread")).ThenBy(r => S(r, "state") == "offline").ThenByDescending(r => Num(r, "at")).ThenBy(r => S(r, "name"), StringComparer.CurrentCultureIgnoreCase).ToArray<JsonNode>());
    }

    static JsonObject Contact(JsonNode f)
    {
        var on = S(f, "availability"); var product = S(f, "product");
        return new JsonObject
        {
            ["id"] = S(f, "puuid"), ["name"] = S(f, "gameName"), ["icon"] = I(f, "icon"),
            ["state"] = on is "chat" or "away" or "dnd" or "mobile" ? on : "offline",
            ["game"] = S(f["lol"], "gameStatus"), ["other"] = product is "" or "league_of_legends" ? "" : S(f, "productName")
        };
    }

    async Task<JsonObject> Chat(Lcu lcu, string id, JsonNode? sent = null)
    {
        var my = await MyId(lcu);
        var f = await Friend(lcu, id);
        JsonArray all = [];
        try { all = await lcu.Get(Box(S(f, "pid")) + "/messages") as JsonArray ?? []; }
        catch (LcuException e) when (e.Status == 404) { } // hiç yazışılmamış
        var list = all.OfType<JsonNode>().Append(sent).OfType<JsonNode>().Where(m => S(m, "type") == "chat" && S(m, "body").Length > 0)
            .DistinctBy(m => S(m, "id")).Select(m => new JsonObject { ["id"] = S(m, "id"), ["text"] = S(m, "body"), ["at"] = At(m), ["mine"] = S(m, "fromPuuid") == my })
            .OrderBy(m => Num(m, "at")).TakeLast(100).ToArray<JsonNode>();
        if (list.Length > 0) MarkRead(S(f, "pid"), Num(list[^1], "at"));
        return new JsonObject { ["who"] = Contact(f), ["list"] = new JsonArray(list) };
    }

    async Task<JsonObject> Say(Lcu lcu, string id, string text)
    {
        text = text.Trim();
        if (text.Length is 0 or > MaxMessage) throw new FormatException();
        var pid = S(await Friend(lcu, id), "pid");
        if (pid.Length == 0) throw new LcuException(409, "Mesaj gönderilemedi.");
        Task<JsonNode?> Post() => lcu.Send(HttpMethod.Post, Box(pid) + "/messages", new JsonObject { ["type"] = "chat", ["body"] = text });
        JsonNode? sent;
        try
        {
            try { sent = await Post(); }
            catch (LcuException e) when (e.Status == 404) // sohbet hiç açılmamış; mesaj gitmedi, önce sohbeti aç
            {
                await lcu.Send(HttpMethod.Post, "/lol-chat/v1/conversations", new JsonObject { ["id"] = pid, ["pid"] = pid, ["type"] = "chat" });
                sent = await Post();
            }
        }
        catch (LcuException) { throw new LcuException(409, "Mesaj gönderilemedi."); }
        return await Chat(lcu, id, sent);
    }

    // ---------- lobi sohbeti ----------

    /// <summary>Lobinin odası: numarası lobide yazar, bulunamazsa türünden tanınır.</summary>
    static async Task<string> LobbyRoom(Lcu lcu, JsonNode? lobby)
    {
        var all = (await lcu.TryGet("/lol-chat/v1/conversations") as JsonArray ?? []).OfType<JsonNode>().Where(c => S(c, "type") != "chat").ToList();
        var room = S(lobby, "multiUserChatId").Split('@')[0];
        var hit = (room.Length > 0 ? all.FirstOrDefault(c => S(c, "id").StartsWith(room, StringComparison.OrdinalIgnoreCase)) : null)
            ?? all.FirstOrDefault(c => S(c, "type") is "customGame" or "lobby");
        return S(hit, "id");
    }

    static bool Talk(JsonNode? m) => S(m, "type") != "system" && S(m, "body").Length > 0;

    /// <summary>Ana döngüde çalışır; adlar oyuncu önbelleğinden gelir.</summary>
    async Task<JsonArray?> LobbyChat(Lcu lcu, JsonNode lobby)
    {
        var members = (lobby["members"] as JsonArray ?? []).OfType<JsonNode>().ToList();
        if (members.Count(m => !B(m, "isBot")) < 2) return null; // tek başınayken konuşacak kimse yok
        var room = await LobbyRoom(lcu, lobby);
        if (room.Length == 0) return null;
        var my = S(_me, "puuid"); var list = new JsonArray();
        foreach (var m in (await lcu.TryGet(Box(room) + "/messages") as JsonArray ?? []).Where(Talk).DistinctBy(m => S(m, "id")).OrderBy(At).TakeLast(60))
        {
            var from = S(m, "fromPuuid"); var num = S(m, "fromSummonerId");
            var who = members.FirstOrDefault(x => from.Length > 0 ? S(x, "puuid") == from : num.Length > 1 && S(x, "summonerId") == num);
            if (from.Length == 0) from = S(who, "puuid");
            var name = from.Length == 0 || from == my ? "" : S(await Person(lcu, who ?? new JsonObject { ["puuid"] = from, ["summonerId"] = num }), "name");
            list.Add(new JsonObject { ["id"] = S(m, "id"), ["text"] = S(m, "body"), ["at"] = At(m), ["mine"] = from == my, ["name"] = name });
        }
        return list;
    }

    async Task<JsonObject> SayLobby(Lcu lcu, string text)
    {
        text = text.Trim();
        if (text.Length is 0 or > MaxMessage) throw new FormatException();
        var room = await LobbyRoom(lcu, await lcu.TryGet("/lol-lobby/v2/lobby") ?? throw new LcuException(409, "Lobi kapanmış."));
        if (room.Length == 0) throw new LcuException(409, "Lobi sohbeti açılmadı.");
        JsonNode? sent;
        try { sent = await lcu.Send(HttpMethod.Post, Box(room) + "/messages", new JsonObject { ["type"] = "chat", ["body"] = text }); }
        catch (LcuException) { throw new LcuException(409, "Mesaj gönderilemedi."); }
        Wake();
        return new JsonObject { ["id"] = S(sent, "id"), ["text"] = text, ["at"] = At(sent), ["mine"] = true, ["name"] = "" };
    }
}
