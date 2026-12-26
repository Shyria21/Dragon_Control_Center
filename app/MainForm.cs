using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Sentinel;

/// <summary>
/// Fenêtre principale (interface HTML dans WebView2) + icône de la barre des tâches.
/// Fermer la fenêtre la masque : la surveillance et les alertes continuent en arrière-plan.
/// </summary>
public sealed class MainForm : Form
{
    WebView2 _web = NewWebView();
    readonly NotifyIcon _tray = new();
    readonly ToolStripMenuItem _miStartup = new("Démarrer avec Windows");
    readonly ToolStripMenuItem _miNotify = new("Notifications");
    readonly ToolStripMenuItem _miAdmin = new("Redémarrer en administrateur");
    readonly ToolStripMenuItem _miOverlay = new("Mini-fenêtre de jeu");
    readonly OverlayForm _overlay = new();
    readonly OverlayForm _lowOverlay = new() { Text = "Sentinel — batterie faible" };
    readonly LowBattery _low = new();
    const int HotkeyId = 1;
    readonly AlertEngine _alerts = new();
    readonly CancellationTokenSource _cts = new();
    readonly Dictionary<string, Icon> _icons;

    HardwareService? _hw;
    readonly FpsMonitor _fps = new();
    readonly GameSessions _games = new();
    readonly GHub _ghub = new();
    readonly BluetoothBatteries _bluetooth = new();
    readonly Updater _updater = new();
    readonly PhoneServer _phone = new();
    string _phoneSent = "";
    string? _updateAnnounced;
    int _gamesTick;
    double? _cpuMax, _gpuMax; // maximum de la session
    Settings _cfg = Settings.Load();
    Snapshot? _last;
    const int HistoryLength = 120;
    readonly Dictionary<string, List<double?>> _tempHistory = new()
    {
        ["cpu"] = new(), ["gpu"] = new(), ["ssd"] = new(), ["vrm"] = new(), ["fps"] = new(), ["ts"] = new(),
    };
    bool _allowShow, _webInit, _webReady, _quitting, _hintShown;
    string? _pendingView;
    string _trayLevel = "";

    public MainForm(bool startHidden)
    {
        Text = "Sentinel" + (HardwareService.IsAdmin ? "" : " (mode standard)");
        Size = new Size(1440, 920);
        MinimumSize = new Size(960, 620);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = ThemeBack(_cfg.Theme);
        try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch { }
        Controls.Add(_web);

        _icons = new()
        {
            ["ok"] = IconFactory.Make(IconFactory.Ok),
            ["info"] = IconFactory.Make(IconFactory.Ok),
            ["warning"] = IconFactory.Make(IconFactory.Warn),
            ["critical"] = IconFactory.Make(IconFactory.Crit),
        };

        _allowShow = !(startHidden && _cfg.StartHidden);
        SetupTray();

        _alerts.LoadHistory();
        _alerts.Raised += OnAlert;

        if (!IsHandleCreated) CreateHandle();
        ListenForShowRequests();
        RegisterOverlayHotkey(notifyOnFailure: true);
        _ = PollLoop();
        _ = UpdateLoop();
        if (_cfg.PhoneEnabled) _phone.Start();
    }

    // ---------- Mise à jour ----------

    // GitHub accepte 60 demandes par heure et par connexion Internet : large, même avec plusieurs PC.
    static readonly TimeSpan UpdateEvery = TimeSpan.FromMinutes(30), UpdateRetry = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Cherche une nouvelle version au démarrage, puis toutes les 30 minutes (5 si GitHub n'a pas répondu),
    /// et quand la fenêtre revient au premier plan (voir OnActivated).
    /// </summary>
    async Task UpdateLoop()
    {
        _updater.Changed += OnUpdateChanged;
        var argv = Environment.GetCommandLineArgs();
        try
        {
            if (argv.Contains("--updated"))
                _alerts.Info("app.updated", "Mise à jour installée", $"Sentinel est maintenant en version {Application.ProductVersion.Split('+')[0]}.");
            else if (argv.Contains("--update-failed"))
                _alerts.Info("app.updated", "Mise à jour non installée", "Le fichier du logiciel n'a pas pu être remplacé. La version précédente a été gardée.");
            if (argv.Contains("--installed"))
            {
                bool startup = argv.Contains("--startup");
                string? err = Installer.Testing ? null : await Task.Run(() => Startup.Set(startup));
                _alerts.Info("app.installed", "Installation terminée",
                    err ?? "Sentinel est installé dans Program Files. Vous pouvez supprimer le fichier téléchargé.");
                SendInit();
            }
            await Task.Run(() => { Updater.CleanUp(); Installer.Refresh(); });
            await Task.Delay(TimeSpan.FromSeconds(5), _cts.Token);
            while (_updater.Current.State != "disabled")
            {
                bool ok = await _updater.CheckAsync(quiet: true, _cts.Token);
                var wait = ok ? UpdateEvery : UpdateRetry;
#if DEBUG
                if (argv.Contains("--fast-update")) wait /= 300; // essais : 6 s, ou 1 s après un échec
#endif
                await Task.Delay(wait, _cts.Token);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>La fenêtre est ouverte ou revient au premier plan : bon moment pour proposer une mise à jour.</summary>
    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (DateTime.UtcNow - _updater.LastCheck > UpdateRetry) _ = _updater.CheckAsync(quiet: true, _cts.Token);
    }

    void OnUpdateChanged()
    {
        if (_quitting) return;
        var u = _updater.Current;
        DebugLog($"update {u.State} {u.Version} {u.Pct}% {u.Message}");
        SendUpdate();
        if (u.State == "available" && _updateAnnounced != u.Version)
        {
            _updateAnnounced = u.Version;
            _alerts.Info("app.update", "Mise à jour disponible", $"La version {u.Version} est prête : ouvrez Sentinel et cliquez sur « Mettre à jour ».");
#if DEBUG
            if (Environment.GetCommandLineArgs().Contains("--auto-update"))
                _ = _web.CoreWebView2?.ExecuteScriptAsync("document.querySelector('#updateBanner button').click()");
#endif
        }
    }

    void SendUpdate()
    {
        if (_webReady) Post(new { type = "update", data = _updater.Current });
    }

    async void InstallUpdate()
    {
        if (await _updater.InstallAsync(showWindow: Visible, _cts.Token)) Quit();
    }

    bool _installing;

    async void InstallApp(bool startup)
    {
        if (_installing || Installer.IsInstalled) return;
        _installing = true;
        string state = "cancelled", message = "";
        try { if (await Installer.RequestAsync(startup)) { Quit(); return; } }
        catch (Exception ex) { state = "error"; message = ex.Message; }
        _installing = false;
        Post(new { type = "install", state, message });
    }

    // ---------- Téléphone ----------

    void EnablePhone(bool on)
    {
        _cfg.PhoneEnabled = on;
        _cfg.Save();
        if (on) _phone.Start(); else _phone.Stop(closeFirewall: true);
        SendInit();
    }

    /// <summary>État de la page « Téléphone », envoyé seulement quand il change.</summary>
    void SendPhone(bool force = false)
    {
        if (!_webReady || !Visible && !force) return;
        var json = JsonSerializer.Serialize(new { type = "phone", data = _phone.State(_cfg.PhoneEnabled, _cfg.PhoneKeepOn, _last?.Net?.Ip) }, Json.Options);
        if (json == _phoneSent && !force) return;
        _phoneSent = json;
        try { _web.CoreWebView2?.PostWebMessageAsJson(json); } catch { }
    }

    // ---------- Mini-fenêtre de jeu ----------

    void RegisterOverlayHotkey(bool notifyOnFailure)
    {
        UnregisterHotKey(Handle, HotkeyId);
        if (_cfg.OverlayHotkeyKey == 0) return;
        const uint MOD_NOREPEAT = 0x4000;
        bool ok = RegisterHotKey(Handle, HotkeyId, (uint)_cfg.OverlayHotkeyMods | MOD_NOREPEAT, (uint)_cfg.OverlayHotkeyKey);
        DebugLog($"RegisterHotKey mods={_cfg.OverlayHotkeyMods} key={_cfg.OverlayHotkeyKey} ok={ok} err={System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");
        if (!ok && notifyOnFailure)
            _tray.ShowBalloonTip(6000, "Raccourci indisponible",
                $"{_cfg.OverlayHotkeyLabel} est déjà utilisé par une autre application. Choisissez-en un autre dans Paramètres.", ToolTipIcon.Warning);
    }

    void ToggleOverlay()
    {
        if (_overlay.Visible) { _overlay.Hide(); _low.Close(); return; } // la batterie faible y était déjà affichée
        _lowOverlay.Hide();
        _overlay.UpdateData(_last, _cfg);
        _overlay.Show();
        _overlay.UpdateData(_last, _cfg);
        DebugLog($"overlay shown visible={_overlay.Visible} bounds={_overlay.Bounds} handle={_overlay.Handle}");
    }

    /// <summary>Batterie faible : la version réduite s'ouvre toute seule, sauf si la mini-fenêtre complète est déjà là.</summary>
    void ShowLowBattery()
    {
        if (!_cfg.LowBatteryPopup || _overlay.Visible || _low.Shown.Count == 0) { if (_lowOverlay.Visible) _lowOverlay.Hide(); return; }
        _lowOverlay.UpdateLow(_low.Shown, _cfg);
        if (_lowOverlay.Visible) return;
        _lowOverlay.Show();
        _lowOverlay.UpdateLow(_low.Shown, _cfg);
    }

    protected override void WndProc(ref Message m)
    {
        const int WM_HOTKEY = 0x0312;
        if (m.Msg == WM_HOTKEY && m.WParam == HotkeyId) 
        {
            DebugLog("WM_HOTKEY");
            if (_lowOverlay.Visible) { _low.Close(); _lowOverlay.Hide(); } else ToggleOverlay();
        }
        base.WndProc(ref m);
    }

    [System.Diagnostics.Conditional("DEBUG")]
    static void DebugLog(string msg)
    {
        try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "dragoncc-debug.log"), $"{DateTime.Now:HH:mm:ss} {msg}\n"); } catch { }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    // ---------- Fenêtre ----------

    protected override void SetVisibleCore(bool value)
    {
        if (!_allowShow) value = false; // démarrage discret dans la barre des tâches
        base.SetVisibleCore(value);
        if (value) InitWeb();
    }

    void ShowWindow(string? view = null)
    {
        _allowShow = true;
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
        if (view != null)
        {
            if (_webReady) Post(new { type = "navigate", view }); else _pendingView = view;
        }
        SendLatest();
    }

    /// <summary>Envoie l'historique des températures puis le dernier relevé (à l'ouverture de la fenêtre).</summary>
    void SendLatest()
    {
        if (!_webReady) return;
        Post(new { type = "history", data = _tempHistory });
        if (_last != null) Post(new { type = "snapshot", data = _last });
        Post(new { type = "games", data = _games.List() });
    }

    /// <summary>Températures des 2 dernières minutes, gardées même quand la fenêtre est masquée.</summary>
    void RecordHistory(Snapshot s)
    {
        void Push(string k, double? v)
        {
            var list = _tempHistory[k];
            list.Add(v);
            if (list.Count > HistoryLength) list.RemoveAt(0);
        }
        Push("cpu", s.Cpu?.Temp);
        Push("gpu", s.Gpu?.Temp);
        Push("ssd", s.Disks.FirstOrDefault(d => d.Temp != null)?.Temp);
        Push("vrm", s.Board?.Vrm);
        Push("fps", s.Fps);
        Push("ts", s.Ts);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_quitting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            if (!_hintShown)
            {
                _hintShown = true;
                _tray.ShowBalloonTip(4000, "Sentinel", "Toujours actif dans la barre des tâches. Clic droit sur l'icône pour quitter.", ToolTipIcon.Info);
            }
            return;
        }
        base.OnFormClosing(e);
    }

    void Quit()
    {
        _quitting = true;
        _cts.Cancel();
        _alerts.SaveHistory();
        _tray.Visible = false;
        _tray.Dispose();
        try { _hw?.Dispose(); } catch { }
        _fps.Dispose();
        _ghub.Dispose();
        _bluetooth.Dispose();
        _phone.Dispose();
        _games.Stop();
        UnregisterHotKey(Handle, HotkeyId);
        _overlay.Close();
        _lowOverlay.Close();
        try { _web.Dispose(); } catch { }
        Application.Exit();
    }

    void RelaunchAsAdmin()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--relaunch") { UseShellExecute = true, Verb = "runas" });
            Quit();
        }
        catch (Win32Exception) { /* UAC refusé */ }
    }

    /// <summary>Une 2e instance lancée par l'utilisateur demande à celle-ci de s'afficher.</summary>
    void ListenForShowRequests()
    {
        EventWaitHandle? wh = null;
        try { wh = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ShowEventName); } catch { }
        var t = new Thread(() =>
        {
            while (!_cts.IsCancellationRequested)
            {
                bool signaled = wh != null ? wh.WaitOne(1000) : _cts.Token.WaitHandle.WaitOne(1000);
                // Demande déposée par un lancement en mode standard (ne peut pas signaler un processus admin).
                if (ShowFlagRequested()) signaled = true;
                if (signaled && !_quitting) BeginInvoke(() => ShowWindow());
            }
        }) { IsBackground = true };
        t.Start();
    }

    static bool ShowFlagRequested()
    {
        try
        {
            var f = new FileInfo(Program.ShowFlagPath);
            if (!f.Exists) return false;
            bool fresh = DateTime.Now - f.LastWriteTime < TimeSpan.FromSeconds(60); // ignore une vieille demande
            f.Delete();
            return fresh;
        }
        catch { return false; }
    }

    // ---------- Barre des tâches ----------

    void SetupTray()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Ouvrir Sentinel", null, (_, _) => ShowWindow()).Font = new Font(menu.Font, FontStyle.Bold);
        menu.Items.Add("Voir les alertes", null, (_, _) => ShowWindow("alerts"));
        menu.Items.Add(new ToolStripSeparator());
        _miStartup.Click += (_, _) => ToggleStartup(!_miStartup.Checked);
        _miNotify.Click += (_, _) =>
        {
            bool on = !_miNotify.Checked;
            _cfg.NotifyInfo = _cfg.NotifyWarning = _cfg.NotifyCritical = on;
            _cfg.Save();
            SendInit();
        };
        _miAdmin.Click += (_, _) => RelaunchAsAdmin();
        _miAdmin.Visible = !HardwareService.IsAdmin;
        _miOverlay.Click += (_, _) => ToggleOverlay();
        menu.Items.AddRange(new ToolStripItem[] { _miOverlay, new ToolStripSeparator(), _miStartup, _miNotify, _miAdmin, new ToolStripSeparator() });
        menu.Items.Add("Quitter", null, (_, _) => Quit());
        menu.Opening += (_, _) =>
        {
            _miStartup.Checked = Startup.IsEnabled();
            _miNotify.Checked = _cfg.NotifyInfo || _cfg.NotifyWarning || _cfg.NotifyCritical;
            _miOverlay.Checked = _overlay.Visible;
            _miOverlay.Text = $"Mini-fenêtre de jeu ({_cfg.OverlayHotkeyLabel})";
        };

        _tray.ContextMenuStrip = menu;
        _tray.Icon = _icons["ok"];
        _tray.Text = "Sentinel — démarrage…";
        _tray.Visible = true;
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowWindow(); };
        _tray.BalloonTipClicked += (_, _) => ShowWindow("alerts");
    }

    void UpdateTray(Snapshot s)
    {
        var level = s.Status?.Level ?? "ok";
        if (level != _trayLevel) { _tray.Icon = _icons.GetValueOrDefault(level, _icons["ok"]); _trayLevel = level; }
        string T(double? v) => v is double d ? $"{d:0}°C" : "—";
        var state = level switch { "critical" => "CRITIQUE", "warning" => "Attention", _ => "Normal" };
        var text = $"Sentinel\nCPU {T(s.Cpu?.Temp)} · GPU {T(s.Gpu?.Temp)}\nÉtat : {state}";
        _tray.Text = text.Length > 127 ? text[..127] : text;
    }

    void OnAlert(AlertEvent e, bool notify)
    {
        if (notify)
        {
            var icon = e.Level switch { "critical" => ToolTipIcon.Error, "warning" => ToolTipIcon.Warning, _ => ToolTipIcon.Info };
            _tray.ShowBalloonTip(6000, e.Title, e.Message, icon);
        }
        if (_webReady) Post(new { type = "alert", data = e });
        _alerts.SaveHistory();
    }

    void ToggleStartup(bool on)
    {
        var err = Startup.Set(on);
        if (err != null) _tray.ShowBalloonTip(5000, "Démarrage avec Windows", err, ToolTipIcon.Warning);
        SendInit();
    }

    // ---------- Capteurs ----------

    async Task PollLoop()
    {
        try
        {
            _hw = await Task.Run(() => new HardwareService());
            _alerts.Info("app.start", "Sentinel démarré",
                HardwareService.IsAdmin ? "Surveillance active de tous les capteurs."
                                        : "Mode standard : relancez en administrateur pour les températures CPU et carte mère.");
            if (await Task.Run(Startup.RepairIfMoved))
                _alerts.Info("app.startup", "Démarrage avec Windows mis à jour",
                    Installer.IsInstalled
                        ? "Le lancement automatique utilise maintenant la version installée dans Program Files."
                        : "Le logiciel démarrera en mode standard. Installez-le pour retrouver tous les capteurs dès l'ouverture de Windows.");
            _fps.Start();
            _ghub.Start();
            _bluetooth.Start();
            _games.Load();
            _games.Changed += SendGames;
            SendGames(); // fenêtre ouverte dès le lancement : la page a été affichée avant la lecture du fichier
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            do
            {
                Snapshot snap;
                try { snap = await Task.Run(_hw.Read); }
                catch { continue; }
                snap.Fps = _fps.Sample();
                snap.FpsGame = _fps.Game;
                snap.Devices = BluetoothBatteries.Merge(_ghub.Current, _bluetooth.Current);
                int gamePid = _fps.GamePid;
#if DEBUG
                // Test : --fake-game <pid> simule une partie sur ce programme
                var argv = Environment.GetCommandLineArgs();
                int fi = Array.IndexOf(argv, "--fake-game");
                if (fi >= 0 && fi + 1 < argv.Length && int.TryParse(argv[fi + 1], out var fakePid))
                {
                    gamePid = fakePid;
                    snap.Fps = 100 + Random.Shared.Next(0, 40) - (DateTime.Now.Second is > 20 and < 28 ? 60 : 0);
                    snap.FpsGame = "test";
                }
#endif
                _games.Update(snap, gamePid);
                if (snap.Cpu?.Temp is double ct) _cpuMax = Math.Max(_cpuMax ?? ct, ct);
                if (snap.Gpu?.Temp is double gt) _gpuMax = Math.Max(_gpuMax ?? gt, gt);
                snap.CpuTempMax = _cpuMax;
                snap.GpuTempMax = _gpuMax;
                _alerts.Evaluate(snap, _cfg);
                snap.Status = _alerts.Status();
                _last = snap;
                RecordHistory(snap);
                UpdateTray(snap);
                _phone.Publish(snap, _cfg);
                SendPhone();
                _low.Update(snap, _cfg.BatteryWarn, Environment.TickCount64);
                ShowLowBattery();
                if (_overlay.Visible) _overlay.UpdateData(snap, _cfg);
#if DEBUG
                if (!_overlay.Visible && Environment.GetCommandLineArgs().Contains("--show-overlay")) ToggleOverlay();
#endif
                if (_webReady && Visible) Post(new { type = "snapshot", data = snap });
                if (_games.Active && ++_gamesTick % 10 == 0) SendGames(); // partie en cours : rapport mis à jour
            } while (await timer.WaitForNextTickAsync(_cts.Token));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_quitting)
                MessageBox.Show("Impossible de lire les capteurs :\n" + ex.Message, "Sentinel", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    // ---------- Interface web ----------

    int _webFailures;
    bool _loaderSet;
    DateTime _webLastFailure;
    Label? _webError;

    static WebView2 NewWebView() => new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(11, 13, 18) };

    /// <summary>Couleur de fond de chaque design (la même que --bg dans index.html).</summary>
    static readonly Dictionary<string, Color> ThemeBacks = new()
    {
        ["braise"] = Color.FromArgb(11, 13, 18), ["braise-plus"] = Color.FromArgb(10, 11, 15), ["carbone"] = Color.FromArgb(15, 15, 15),
        ["jour"] = Color.FromArgb(238, 241, 246), ["mosaique"] = Color.FromArgb(15, 16, 20), ["console"] = Color.FromArgb(12, 16, 19),
    };
    static string ThemeId(string? theme) => theme != null && ThemeBacks.ContainsKey(theme) ? theme : "braise";
    static Color ThemeBack(string? theme) => ThemeBacks[ThemeId(theme)];

    async void InitWeb()
    {
        if (_webInit) return;
        _webInit = true;
        var web = _web;
        try
        {
            var webDir = Path.Combine(Settings.Dir, "WebView2");
#if DEBUG
            if (Environment.GetCommandLineArgs().Contains("--test")) webDir += "-test"; // ne gêne pas l'instance normale
#endif
            if (!_loaderSet) // une seule fois par lancement
            {
                CoreWebView2Environment.SetLoaderDllFolderPath(await Task.Run(Installer.LoaderFolder));
                _loaderSet = true;
            }
            // Après deux plantages : affichage sans carte graphique, moins exposé aux programmes comme RivaTuner.
            var options = _webFailures >= 2 ? new CoreWebView2EnvironmentOptions("--disable-gpu") : null;
            var env = await CoreWebView2Environment.CreateAsync(null, webDir, options);
            await web.EnsureCoreWebView2Async(env).WaitAsync(TimeSpan.FromSeconds(30));
            if (web != _web || _quitting) return;
            web.DefaultBackgroundColor = BackColor;
            var ws = web.CoreWebView2.Settings;
            ws.AreDefaultContextMenusEnabled = false;
            ws.IsStatusBarEnabled = false;
            ws.IsZoomControlEnabled = false;
#if !DEBUG
            ws.AreDevToolsEnabled = false;
            ws.AreBrowserAcceleratorKeysEnabled = false;
#endif
            web.CoreWebView2.WebMessageReceived += OnWebMessage;
            web.CoreWebView2.ProcessFailed += (_, e) =>
            {
                DebugLog($"webview failed {e.ProcessFailedKind}");
                if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited
                    or CoreWebView2ProcessFailedKind.RenderProcessExited
                    or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
                    BeginInvoke(() => RestartWeb(web, e.ProcessFailedKind.ToString()));
            };
            web.CoreWebView2.NavigateToString(ReadResource("index.html")
                .Replace("<html lang=\"fr\">", $"<html lang=\"fr\" data-theme=\"{ThemeId(_cfg.Theme)}\">")); // bon design dès la première image
        }
        catch (Exception ex) { RestartWeb(web, ex.Message); }
    }

    /// <summary>
    /// Le moteur d'affichage s'est arrêté (par exemple à cause de RivaTuner, qui s'y accroche) :
    /// sans cela la fenêtre resterait noire. On le recrée, 5 fois au plus par minute.
    /// </summary>
    async void RestartWeb(WebView2 failed, string reason)
    {
        if (_quitting || failed != _web) return; // déjà remplacé
        DebugLog($"webview restart {_webFailures + 1}: {reason}");
        if (DateTime.Now - _webLastFailure > TimeSpan.FromMinutes(1)) _webFailures = 0;
        _webLastFailure = DateTime.Now;
        _webFailures++;

        _webReady = false;
        Controls.Remove(failed);
        _web = NewWebView();
        try { failed.Dispose(); } catch { }

        if (_webFailures > 5) { ShowWebError(reason); return; }
        await Task.Delay(_webFailures * 500);
        if (_quitting) return;
        Controls.Add(_web);
        _webInit = false;
        InitWeb();
    }

    void ShowWebError(string reason)
    {
        _webError = new Label
        {
            Dock = DockStyle.Fill,
            ForeColor = BackColor.GetBrightness() > .5f ? Color.FromArgb(26, 32, 48) : Color.FromArgb(230, 233, 239),
            Font = new Font("Segoe UI", 12),
            TextAlign = ContentAlignment.MiddleCenter,
            Cursor = Cursors.Hand,
            Text = "L'affichage n'arrive pas à démarrer.\n\nSi RivaTuner ou MSI Afterburner est ouvert, fermez-le,\npuis cliquez ici pour réessayer.\n\nLa surveillance et les alertes continuent.\n\n(" + reason + ")",
        };
        _webError.Click += (_, _) =>
        {
            Controls.Remove(_webError);
            _webError?.Dispose();
            _webError = null;
            _webFailures = 0;
            Controls.Add(_web);
            _webInit = false;
            InitWeb();
        };
        Controls.Add(_webError);
    }

    void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            switch (root.GetProperty("type").GetString())
            {
                case "ready":
                    _webReady = true;
                    SendInit();
                    SendLatest();
                    SendGames();
                    SendUpdate();
                    SendPhone(force: true);
                    if (_pendingView != null) { Post(new { type = "navigate", view = _pendingView }); _pendingView = null; }
#if DEBUG
                    if (Environment.GetCommandLineArgs().Contains("--auto-install")) _ = _web.CoreWebView2.ExecuteScriptAsync("setTimeout(() => document.querySelector('#installGo').click(), 3000)");
                    { var a = Environment.GetCommandLineArgs(); int vi = Array.IndexOf(a, "--view"); if (vi >= 0 && vi + 1 < a.Length) Post(new { type = "navigate", view = a[vi + 1] }); }
#endif
                    break;
                case "saveSettings":
                {
                    var old = _cfg;
                    _cfg = root.GetProperty("data").Deserialize<Settings>(Json.Options) ?? _cfg;
                    _cfg.Save();
                    BackColor = ThemeBack(_cfg.Theme);
                    if (old.OverlayHotkeyMods != _cfg.OverlayHotkeyMods || old.OverlayHotkeyKey != _cfg.OverlayHotkeyKey)
                        RegisterOverlayHotkey(notifyOnFailure: true);
                    if (_overlay.Visible) _overlay.UpdateData(_last, _cfg);
                    ShowLowBattery();
                    SendInit();
                }
                    break;
                case "setStartup":
                    ToggleStartup(root.GetProperty("on").GetBoolean());
                    break;
                case "relaunchAdmin":
                    RelaunchAsAdmin();
                    break;
                case "testNotification":
                    _alerts.Info("test", "Test de notification", "Les notifications Sentinel fonctionnent.", forceNotify: true);
                    break;
                case "checkUpdate":
                    _ = _updater.CheckAsync(quiet: false, _cts.Token);
                    break;
                case "installUpdate":
                    InstallUpdate();
                    break;
                case "install":
                    InstallApp(root.GetProperty("startup").GetBoolean());
                    break;
                case "openDiscord":
                    // Par l'Explorateur : le navigateur ne s'ouvre pas en administrateur.
                    try { Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), DiscordProfile) { UseShellExecute = false })?.Dispose(); } catch { }
                    break;
                case "copyDiscord":
                    try { Clipboard.SetText(DiscordUser); } catch { }
                    break;
                case "toggleOverlay":                    ToggleOverlay();
                    break;
                case "deleteGame":
                    _games.Delete(root.GetProperty("id").GetString() ?? "");
                    SendGames();
                    break;
                case "phoneEnable":
                    EnablePhone(root.GetProperty("on").GetBoolean());
                    SendPhone();
                    break;
                case "phoneKeepOn":
                    _cfg.PhoneKeepOn = root.GetProperty("on").GetBoolean();
                    _cfg.Save();
                    SendInit();
                    SendPhone();
                    break;
                case "phoneCode":
                    if (root.GetProperty("on").GetBoolean())
                    {
                        if (!_cfg.PhoneEnabled) EnablePhone(true);
                        _phone.ShowCode();
                    }
                    else _phone.HideCode();
                    SendPhone();
                    break;
                case "phoneAnswer":
                    _phone.Answer(root.GetProperty("id").GetString() ?? "", root.GetProperty("ok").GetBoolean());
                    SendPhone();
                    break;
                case "phoneForget":
                    _phone.Forget(root.GetProperty("id").GetString() ?? "");
                    SendPhone();
                    break;
                case "phoneSend":
                    _phone.SendUpdate(root.GetProperty("id").GetString() ?? "");
                    SendPhone();
                    break;
                case "clearHistory":
                    lock (_alerts.History) _alerts.History.Clear();
                    _alerts.SaveHistory();
                    SendInit();
                    break;
            }
        }
        catch { }
    }

    void SendInit()
    {
        if (!_webReady) return;
        List<AlertEvent> history;
        lock (_alerts.History) history = _alerts.History.ToList();
        Post(new
        {
            type = "init",
            settings = _cfg,
            history,
            startup = Startup.IsEnabled(),
            isAdmin = HardwareService.IsAdmin,
            installed = Installer.IsInstalled,
            version = Application.ProductVersion,
            notes = ReleaseNotes,
        });
    }

    const string DiscordProfile = "https://discord.com/users/199703695351480320";
    const string DiscordUser = "shivxrush";

    static readonly string ReleaseNotes = ReadResource("notes.md");

    static string ReadResource(string name)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        if (s == null) return "";
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    void SendGames()    {
        if (_webReady && Visible) Post(new { type = "games", data = _games.List() });
    }

    void Post(object msg)
    {
        try { _web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(msg, Json.Options)); } catch { }
    }
}
