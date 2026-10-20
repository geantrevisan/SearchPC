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

        if (spotlight) ShowSpotlight();
        else if (!tray && !Settings.StartMinimized) ShowMain();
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
        try
        {
            Directory.CreateDirectory(AppSettings.DataFolder);
            File.AppendAllText(Path.Combine(AppSettings.DataFolder, "erros.log"), $"[{DateTime.Now:s}] {e.Exception}\n\n");
        }
        catch { }
        MessageBox.Show(e.Exception.Message, "SearchPC — erro inesperado", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
