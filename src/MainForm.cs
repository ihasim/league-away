using System.ComponentModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace LoLOnToilet;

/// <summary>Bağlantı kodunu ve bağlantı durumunu gösteren küçük pencere; kapatınca saatin yanına iner.</summary>
sealed class MainForm : Form
{
    static readonly Color Ink = Color.FromArgb(16, 22, 26), Panel = Color.FromArgb(27, 36, 42),
        Porcelain = Color.FromArgb(238, 242, 240), Muted = Color.FromArgb(150, 165, 170),
        Gold = Color.FromArgb(226, 190, 116), Good = Color.FromArgb(111, 220, 184), Bad = Color.FromArgb(240, 150, 110);
    const string Rule = "LoL On Toilet";

    readonly Store _store; readonly Hub _hub; readonly int _port;
    readonly Label _code = new() { Size = new(264, 96), TextAlign = ContentAlignment.MiddleCenter, BackColor = Panel, ForeColor = Gold, Font = new Font("Segoe UI Semibold", 34) };
    readonly Label _lol = Caption(10), _phone = Caption(10), _wall = Caption(9), _hint = Caption(9.5f);
    readonly Button _wallButton;
    readonly NotifyIcon _tray;
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    bool _quit, _told;
    

    public MainForm(Store store, Hub hub, int port)
    {
        (_store, _hub, _port) = (store, hub, port);
        Text = "LoL On Toilet";
        BackColor = Ink; ForeColor = Porcelain; Font = new Font("Segoe UI", 10);
        FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false; StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi; AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
        using (var ms = new MemoryStream(Program.Resource("icon.png")))
        using (var bmp = new Bitmap(ms)) Icon = Icon.FromHandle(new Bitmap(bmp, 32, 32).GetHicon());

        var flow = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new(28, 20, 28, 20) };
        var title = Caption(16); title.Text = "Bağlantı kodu"; title.Font = new Font("Segoe UI Semibold", 16);
        _hint.ForeColor = Muted;
        _wallButton = Button("Güvenlik duvarı izni ver", (_, _) => AllowFirewall());
        var renew = Button("Kodu yenile, telefonları çıkar", (_, _) => { _store.NewToken(); _hub.DropPhones(); RefreshStatus(); });
        flow.Controls.AddRange([title, _code, _hint, _lol, _phone, _wall, _wallButton, renew]);
        foreach (Control c in flow.Controls) c.Margin = new Padding(0, 5, 0, 5);
        Controls.Add(flow);

        var menu = new ContextMenuStrip();
        menu.Items.Add("Göster", null, (_, _) => Reveal());
        menu.Items.Add("Çıkış", null, (_, _) => { _quit = true; Close(); });
        _tray = new NotifyIcon { Icon = Icon, Text = "LoL On Toilet", Visible = true, ContextMenuStrip = menu };
        _tray.DoubleClick += (_, _) => Reveal();

        NetworkChange.NetworkAddressChanged += OnNetwork;
        _timer.Tick += (_, _) => RefreshStatus();
        LoadIps(); RefreshStatus(); _ = CheckFirewall();
        _timer.Start();
    }

    static Label Caption(float size) => new() { AutoSize = true, Font = new Font("Segoe UI", size), ForeColor = Porcelain, MaximumSize = new(264, 0) };

    static Button Button(string text, EventHandler click)
    {
        var b = new Button { Text = text, Width = 264, Height = 36, FlatStyle = FlatStyle.Flat, BackColor = Panel, ForeColor = Porcelain, Cursor = Cursors.Hand };
        b.FlatAppearance.BorderSize = 0;
        b.Click += click;
        return b;
    }

    void OnNetwork(object? s, EventArgs e) { if (IsHandleCreated && !IsDisposed) BeginInvoke(LoadIps); }

    void LoadIps()
    {
        // Ağ geçidi olan bağlantılar (gerçek Wi-Fi/Ethernet) sanal adaptörlerin önüne geçsin.
        var ips = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Select(n => (n.Name, Props: n.GetIPProperties()))
            .SelectMany(n => n.Props.UnicastAddresses
                .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork && !u.Address.ToString().StartsWith("169.254."))
                .Select(u => (Ip: u.Address.ToString(), n.Name, Gate: n.Props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))))
            .OrderByDescending(x => x.Gate).Select(x => _port == 8777 ? x.Ip : $"{x.Ip}:{_port}").ToArray();
        _hint.Text = ips.Length > 0
            ? $"Telefondaki uygulamaya bu kodu gir. İkisi de aynı Wi-Fi'da olmalı.\nBulamazsa adres: {ips[0]}"
            : "Ağ bağlantısı yok. Bilgisayarı Wi-Fi'a bağla.";
    }
    void RefreshStatus()
    {
        _code.Text = _store.Code.Insert(3, " ");
        _lol.Text = _hub.LolConnected ? "●  LoL istemcisi bağlı" : "○  LoL istemcisi bekleniyor";
        _lol.ForeColor = _hub.LolConnected ? Good : Muted;
        _phone.Text = _hub.PhoneCount > 0 ? $"●  {_hub.PhoneCount} telefon bağlı" : "○  Telefon bağlı değil";
        _phone.ForeColor = _hub.PhoneCount > 0 ? Good : Muted;
    }

    // ---------- güvenlik duvarı ----------

    async Task CheckFirewall()
    {
        var output = await Task.Run(() =>
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo("netsh", $"advfirewall firewall show rule name=\"{Rule}\" verbose")
                { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
                var text = p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                return text;
            }
            catch (Win32Exception) { return ""; }
        });
        if (IsDisposed) return;
        bool ok = output.Contains(Application.ExecutablePath, StringComparison.OrdinalIgnoreCase);
        _wall.Text = ok ? "●  Güvenlik duvarı izni var" : "Telefon sayfayı açamıyorsa Windows engelliyordur. Alttaki düğme sadece yerel ağa izin verir.";
        _wall.ForeColor = ok ? Good : Bad;
        _wallButton.Visible = !ok;
    }

    async void AllowFirewall()
    {
        var exe = Application.ExecutablePath;
        // Windows'un kendi sorusuna "iptal" denmişse bu exe için bir engelleme kuralı oluşur; önce onu kaldırıyoruz.
        var cmd = $"/c \"netsh advfirewall firewall delete rule name=all dir=in program=\"{exe}\" & " +
                  $"netsh advfirewall firewall add rule name=\"{Rule}\" dir=in action=allow program=\"{exe}\" protocol=TCP remoteip=localsubnet profile=any\"";
        try
        {
            using var p = Process.Start(new ProcessStartInfo("cmd.exe", cmd) { Verb = "runas", UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden });
            if (p is not null) await p.WaitForExitAsync();
        }
        catch (Win32Exception) { return; } // yönetici izni verilmedi
        await CheckFirewall();
    }

    // ---------- pencere ----------

    void Reveal() { Show(); WindowState = FormWindowState.Normal; Activate(); }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_quit && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            if (!_told) { _told = true; _tray.ShowBalloonTip(4000, "LoL On Toilet çalışmaya devam ediyor", "Kapatmak için saatin yanındaki simgeye sağ tıkla.", ToolTipIcon.Info); }
            return;
        }
        NetworkChange.NetworkAddressChanged -= OnNetwork;
        _timer.Stop();
        _tray.Visible = false;
        _tray.Dispose();
        base.OnFormClosing(e);
    }
}
