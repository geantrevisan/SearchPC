using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using SearchPC.App.Services;
using SearchPC.App.Views;
using SearchPC.Core;

namespace SearchPC.App;

public partial class App : Application
{
    private const string MutexName = "SearchPC.SingleInstance";
    private const string ShowEventName = "SearchPC.ShowWindow";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private HotkeyManager? _hotkeys;
    private System.Windows.Forms.NotifyIcon? _tray;
    private MainWindow? _main;
    private SpotlightWindow? _spotlight;
    private string _spotlightLayoutKey = "";
    private bool _spotlightHotkeyOk, _mainHotkeyOk;
    private DispatcherTimer? _saveTimer;
    private DispatcherTimer? _updateTimer;
    private UpdateWindow? _updateWindow;
    private WhatsNewWindow? _whatsNewWindow;
    private Action? _balloonAction;

    public static AppSettings Settings { get; private set; } = new();
    public static IndexManager Manager { get; private set; } = null!;
    public static bool IsExiting { get; private set; }
    public new static App Current => (App)Application.Current;
    public static string SpotlightGesture { get; private set; } = "Alt+Space";

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandled;

        bool restarted = e.Args.Contains("--restarted");
        bool tray = e.Args.Contains("--tray");
        bool spotlight = e.Args.Contains("--spotlight");

        // atalho "SearchPC (administrador)": pede elevação (UAC) e encerra esta cópia
        if (e.Args.Contains("--admin") && !IndexManager.CheckElevated())
        {
            try
            {
                string exe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule!.FileName;
                Process.Start(new ProcessStartInfo(exe, "--restarted") { UseShellExecute = true, Verb = "runas" });
            }
            catch (Win32Exception) { /* UAC cancelado */ }
            Shutdown();
            return;
        }

        if (!AcquireSingleInstance(restarted))
        {
            try { EventWaitHandle.OpenExisting(ShowEventName).Set(); } catch { }
            Shutdown();
            return;
        }

        Settings = AppSettings.Load();
        ThemeManager.Apply(Settings);
        Manager = new IndexManager(Settings);

        // acompanha a troca de tema/cor de destaque do Windows
        SystemEvents.UserPreferenceChanged += (_, a) =>
        {
            if (a.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)
                Dispatcher.BeginInvoke(() => ThemeManager.Apply(Settings));
        };

        _main = new MainWindow();
        CreateTray();
        _hotkeys = new HotkeyManager();
        RegisterHotkeys();
        ListenForSecondInstance();

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); Settings.Save(); };

        _ = Manager.StartAsync();
        Log.Info($"SearchPC {UpdateService.Format(UpdateService.CurrentVersion)} iniciado (admin: {Manager.IsElevated}).");

        if (spotlight) ShowSpotlight();
        else if (!tray && !Settings.StartMinimized) ShowMain();

        AnnounceNewVersion();
        StartUpdateChecks();
    }

    private bool AcquireSingleInstance(bool waitForPrevious)
    {
        _mutex = new Mutex(false, MutexName);
        try
        {
            return _mutex.WaitOne(waitForPrevious ? TimeSpan.FromSeconds(15) : TimeSpan.Zero);
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
    }

    private void ListenForSecondInstance()
    {
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        var t = new Thread(() =>
        {
            while (!IsExiting)
            {
                if (_showEvent.WaitOne(500) && !IsExiting) Dispatcher.BeginInvoke(() => ShowMain());
            }
        }) { IsBackground = true, Name = "SingleInstance" };
        t.Start();
    }

    // ------------------------------------------------------------------ atalhos globais

    private void RegisterHotkeys()
    {
        if (_hotkeys == null) return;
        _hotkeys.UnregisterAll();
        _spotlightHotkeyOk = false;
        SpotlightGesture = "";
        if (Settings.Spotlight.Enabled)
        {
            _spotlightHotkeyOk = _hotkeys.Register(Settings.Spotlight.Hotkey, ShowSpotlight);
            if (_spotlightHotkeyOk) SpotlightGesture = Settings.Spotlight.Hotkey;
            else if (Settings.Spotlight.Hotkey == "Alt+Space" && _hotkeys.Register("Ctrl+Alt+Space", ShowSpotlight))
                SpotlightGesture = "Ctrl+Alt+Space"; // Alt+Espaço pode estar ocupado (ex.: PowerToys Run)
        }
        _mainHotkeyOk = _hotkeys.Register(Settings.MainWindowHotkey, () => ShowMain());
    }

    /// <summary>Desliga os atalhos enquanto o usuário grava um novo.</summary>
    public void SuspendHotkeys(bool suspend)
    {
        if (suspend) _hotkeys?.UnregisterAll();
        else RegisterHotkeys();
    }

    public bool HotkeyOk(string which) => which == "spotlight" ? _spotlightHotkeyOk || !Settings.Spotlight.Enabled : _mainHotkeyOk;

    // ------------------------------------------------------------------ configurações

    /// <summary>Aplica tema, atalhos e opções do Spotlight e salva.</summary>
    public void ApplySettings()
    {
        ThemeManager.Apply(Settings);
        RegisterHotkeys();
        // mudanças de efeito de fundo/tamanho exigem recriar a janela do Spotlight
        if (_spotlight != null && SpotlightLayoutKey() != _spotlightLayoutKey && !_spotlight.IsVisible)
        {
            _spotlight.Close();
            _spotlight = null;
        }
        Settings.Save();
    }

    private static string SpotlightLayoutKey() => $"{Settings.Spotlight.Backdrop}|{WindowEffects.SupportsBackdrop}";

    /// <summary>Registra a abertura de um item (recentes + aprendizado), salvando em segundo plano.</summary>
    public void RecordLaunch(string path)
    {
        Settings.RecordLaunch(path);
        _saveTimer?.Stop();
        _saveTimer?.Start();
    }

    // ------------------------------------------------------------------ janelas

    public void ShowMain(string? query = null, bool settings = false)
    {
        if (_main == null) return;
        _spotlight?.Hide();
        _main.ShowAndFocus(query, settings);
    }

    public void ShowSpotlight()
    {
        if (_spotlight == null)
        {
            _spotlight = new SpotlightWindow();
            _spotlightLayoutKey = SpotlightLayoutKey();
        }
        if (_spotlight.IsVisible) { _spotlight.HideAnimated(); return; }
        _spotlight.ShowAndFocus();
    }

    // ------------------------------------------------------------------ bandeja

    private void CreateTray()
    {
        System.Drawing.Icon icon;
        try
        {
            using var s = GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"))!.Stream;
            icon = new System.Drawing.Icon(s);
        }
        catch { icon = System.Drawing.SystemIcons.Application; }

        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Abrir SearchPC", null, (_, _) => ShowMain());
        menu.Items.Add("Pesquisa rápida", null, (_, _) => ShowSpotlight());
        menu.Items.Add("Configurações", null, (_, _) => ShowMain(settings: true));
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Verificar atualizações", null, (_, _) => CheckForUpdatesInteractive());
        menu.Items.Add("Novidades", null, (_, _) => ShowWhatsNew());
        menu.Items.Add("Reindexar tudo", null, (_, _) => _ = Manager.RebuildAsync());
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Sair", null, (_, _) => ExitApp());

        _tray = new System.Windows.Forms.NotifyIcon
        {
            Icon = icon,
            Text = "SearchPC",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _tray.MouseClick += (_, a) =>
        {
            if (a.Button == System.Windows.Forms.MouseButtons.Left) ShowMain();
        };
        _tray.BalloonTipClicked += (_, _) =>
        {
            var action = _balloonAction;
            _balloonAction = null;
            Dispatcher.BeginInvoke(() => action?.Invoke());
        };
    }

    /// <summary>Notificação da bandeja; <paramref name="onClick"/> roda ao clicar no balão.</summary>
    public void Notify(string text, Action? onClick = null, bool warning = false)
    {
        _balloonAction = onClick;
        _tray?.ShowBalloonTip(warning ? 8000 : 5000, "SearchPC", text,
            warning ? System.Windows.Forms.ToolTipIcon.Warning : System.Windows.Forms.ToolTipIcon.Info);
    }

    // ------------------------------------------------------------------ novidades

    /// <summary>Primeira execução depois de uma atualização: avisa pela bandeja e abre as novidades ao clicar.</summary>
    private void AnnounceNewVersion()
    {
        var current = UpdateService.CurrentVersion;
        string currentText = UpdateService.Format(current);
        var seen = UpdateService.ParseVersion(Settings.LastSeenVersion ?? "");

        if (seen == null && AppSettings.IsFirstRun)
        {
            Settings.LastSeenVersion = currentText; // instalação nova: nada "novo" a anunciar
            Settings.Save();
            DelayedNotify($"O SearchPC está na bandeja. Aperte {Pretty(SpotlightGesture)} em qualquer lugar para a pesquisa rápida.");
            return;
        }
        if (seen != null && seen >= current) return;
        DelayedNotify($"O SearchPC foi atualizado para a versão {currentText}. Clique aqui para ver as novidades.",
            () => ShowWhatsNew(justUpdated: true));
    }

    private void DelayedNotify(string text, Action? onClick = null)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += (_, _) => { timer.Stop(); Notify(text, onClick); };
        timer.Start();
    }

    private static string Pretty(string gesture) => string.IsNullOrEmpty(gesture) ? "o atalho" : gesture.Replace("Space", "Espaço").Replace("+", " + ");

    public void ShowWhatsNew() => ShowWhatsNew(justUpdated: false);

    private void ShowWhatsNew(bool justUpdated)
    {
        if (_whatsNewWindow != null) { _whatsNewWindow.Activate(); return; }
        _whatsNewWindow = new WhatsNewWindow(justUpdated);
        _whatsNewWindow.Closed += (_, _) => _whatsNewWindow = null;
        _whatsNewWindow.Show();
        _whatsNewWindow.Activate();
        Settings.LastSeenVersion = UpdateService.Format(UpdateService.CurrentVersion);
        Settings.Save();
    }

    // ------------------------------------------------------------------ atualizações

    /// <summary>Verifica o GitHub ~20 s após abrir e depois a cada 6 h (no máximo 1x por dia).</summary>
    private void StartUpdateChecks()
    {
        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _updateTimer.Tick += (_, _) =>
        {
            _updateTimer.Interval = TimeSpan.FromHours(6);
            CheckForUpdatesInBackground();
        };
        _updateTimer.Start();
    }

    private async void CheckForUpdatesInBackground()
    {
        if (!Settings.AutoCheckUpdates || _updateWindow != null) return;
        if (Settings.LastUpdateCheckUtc is DateTime last && DateTime.UtcNow - last < TimeSpan.FromHours(20)) return;
        try
        {
            var info = await UpdateService.CheckAsync();
            Settings.LastUpdateCheckUtc = DateTime.UtcNow;
            Settings.Save();
            if (info == null || info.VersionText == Settings.SkippedUpdateVersion) return;
            Log.Info($"Nova versão disponível: {info.VersionText}");
            Notify($"SearchPC {info.VersionText} está disponível. Clique aqui para ver as novidades e atualizar.", () => ShowUpdate(info));
        }
        catch (Exception ex)
        {
            // offline, proxy, limite do GitHub…: tenta de novo na próxima rodada, em silêncio
            Log.Info("Verificação de atualização falhou: " + ex.Message);
        }
    }

    /// <summary>Menu da bandeja / Configurações: sempre responde, mesmo sem novidade.</summary>
    public async void CheckForUpdatesInteractive()
    {
        if (_updateWindow != null) { _updateWindow.Activate(); return; }
        try
        {
            var info = await UpdateService.CheckAsync();
            Settings.LastUpdateCheckUtc = DateTime.UtcNow;
            Settings.Save();
            if (info == null)
            {
                MessageBox.Show($"Você já está usando a versão mais recente ({UpdateService.Format(UpdateService.CurrentVersion)}).",
                    "SearchPC", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            ShowUpdate(info); // a verificação manual também oferece versões puladas antes
        }
        catch (Exception ex)
        {
            Log.Error("Verificar atualizações", ex);
            MessageBox.Show("Não foi possível verificar atualizações agora.\n\n" + ex.Message, "SearchPC",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ShowUpdate(UpdateInfo info)
    {
        if (_updateWindow != null) { _updateWindow.Activate(); return; }
        _updateWindow = new UpdateWindow(info, ExitApp);
        _updateWindow.Closed += (_, _) =>
        {
            if (_updateWindow?.Skipped == true)
            {
                Settings.SkippedUpdateVersion = info.VersionText;
                Settings.Save();
            }
            _updateWindow = null;
        };
        _updateWindow.Show();
        _updateWindow.Activate();
    }

    // ------------------------------------------------------------------ sistema

    public void RestartAsAdmin()
    {
        try
        {
            string exe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule!.FileName;
            Process.Start(new ProcessStartInfo(exe, "--restarted") { UseShellExecute = true, Verb = "runas" });
        }
        catch (Win32Exception)
        {
            return; // usuário cancelou o UAC
        }
        ExitApp();
    }

    public static bool AutostartEnabled
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue("SearchPC") != null;
        }
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) k.SetValue("SearchPC", $"\"{Environment.ProcessPath}\" --tray");
            else k.DeleteValue("SearchPC", false);
        }
    }

    public void ExitApp()
    {
        if (IsExiting) return;
        IsExiting = true;
        try { _main?.SaveOptions(); } catch { }
        Settings.Save();
        _hotkeys?.Dispose();
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
        try { Manager.Dispose(); } catch { }
        try { _mutex?.ReleaseMutex(); } catch { }
        Shutdown();
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("Erro não tratado", e.Exception);
        MessageBox.Show(e.Exception.Message, "SearchPC — erro inesperado", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
