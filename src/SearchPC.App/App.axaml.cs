using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using SearchPC.App.Platform;
using SearchPC.App.Services;
using SearchPC.App.Views;
using SearchPC.Core;

namespace SearchPC.App;

public partial class App : Application
{
    private GlobalHotkeys? _hotkeys;
    private MainWindow? _main;
    private SpotlightWindow? _spotlight;
    private string _spotlightLayoutKey = "";
    private bool _spotlightHotkeyOk, _mainHotkeyOk;
    private DispatcherTimer? _saveTimer;
    private DispatcherTimer? _updateTimer;
    private UpdateWindow? _updateWindow;
    private WhatsNewWindow? _whatsNewWindow;

    public static AppSettings Settings { get; private set; } = new();
    public static IndexManager Manager { get; private set; } = null!;
    public static bool IsExiting { get; private set; }
    public new static App? Current => Application.Current as App;
    public static string SpotlightGesture { get; private set; } = "";
    public static bool SnapshotMode { get; } = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SEARCHPC_SNAPSHOT"));

    /// <summary>Janela usada para área de transferência, diálogos e armazenamento.</summary>
    public TopLevel? ClipboardOwner => _spotlight is { IsVisible: true } s ? s : _main;
    public Window? ActiveWindow => _spotlight is { IsVisible: true } s ? s : _main is { IsVisible: true } m ? m : null;
    public string? HotkeysUnsupported => _hotkeys?.Unsupported;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime)
        {
            base.OnFrameworkInitializationCompleted();
            return;
        }
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            Log.Error("Erro não tratado", e.Exception);
            Dialogs.Error(e.Exception.Message);
            e.Handled = true;
        };

        var args = Program.Args;
        Settings = AppSettings.Load();
        ThemeManager.Apply(Settings);
        Manager = new IndexManager(Settings);
        FileIcons.Preload();

        // acompanha a troca de tema/cor de destaque do sistema
        if (PlatformSettings != null)
            PlatformSettings.ColorValuesChanged += (_, _) => Dispatcher.UIThread.Post(() => ThemeManager.Apply(Settings));

        _main = new MainWindow();
        _hotkeys = GlobalHotkeys.Create();
        RegisterHotkeys();

        if (Program.Instance != null)
        {
            Program.Instance.ArgumentsReceived += a => Dispatcher.UIThread.Post(() => HandleArguments(a));
            Program.Instance.Listen();
        }

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); Settings.Save(); };

        _ = Manager.StartAsync();
        Log.Info($"SearchPC {UpdateService.Format(UpdateService.CurrentVersion)} iniciado em {SystemIntegration.OsName} (admin: {Manager.IsElevated}).");

        if (args.Contains("--spotlight")) ShowSpotlight();
        else if (!args.Contains("--tray") && !Settings.StartMinimized) ShowMain();

        AnnounceNewVersion();
        StartUpdateChecks();
        ScheduleSnapshot();
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Pedido vindo de outra cópia ("searchpc", "searchpc --spotlight"…).</summary>
    private void HandleArguments(string[] args)
    {
        if (args.Contains("--spotlight")) ShowSpotlight();
        else if (args.Contains("--settings")) ShowMain(settings: true);
        else ShowMain();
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
                SpotlightGesture = "Ctrl+Alt+Space"; // Alt+Espaço pode estar ocupado (PowerToys Run, menu da janela no Linux…)
        }
        _mainHotkeyOk = _hotkeys.Register(Settings.MainWindowHotkey, () => ShowMain());
    }

    /// <summary>Desliga os atalhos enquanto o usuário grava um novo.</summary>
    /// <param name="onSystemGesture">Recebe as combinações que o sistema não entregaria à janela (Win+Espaço…).</param>
    public void SuspendHotkeys(bool suspend, Action<string>? onSystemGesture = null)
    {
        _hotkeys?.Capture(suspend ? onSystemGesture : null);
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
        _main?.ApplyBackdrop();
        Settings.Save();
    }

    /// <summary>Só a aparência (ex.: arrastando o controle de transparência): sem mexer nos atalhos e salvando ao parar.</summary>
    public void ApplyAppearance()
    {
        ThemeManager.Apply(Settings);
        _main?.ApplyBackdrop();
        SaveSettingsSoon();
    }

    private void SaveSettingsSoon()
    {
        _saveTimer?.Stop();
        _saveTimer?.Start();
    }

    private static string SpotlightLayoutKey() => $"{Settings.Spotlight.Backdrop}";

    /// <summary>Registra a abertura de um item (recentes + aprendizado), salvando em segundo plano.</summary>
    public void RecordLaunch(string path)
    {
        Settings.RecordLaunch(path);
        SaveSettingsSoon();
    }

    // ------------------------------------------------------------------ janelas

    public void ShowMain(string? query = null, bool settings = false)
    {
        if (_main == null) return;
        _spotlight?.HideNow();
        _main.ShowAndFocus(query, settings);
    }

    public void ShowSpotlight()
    {
        if (_spotlight == null)
        {
            _spotlight = new SpotlightWindow();
            _spotlightLayoutKey = SpotlightLayoutKey();
        }
        if (_spotlight.IsVisible) { _spotlight.HideNow(); return; }
        _spotlight.ShowAndFocus();
    }

    // ------------------------------------------------------------------ bandeja

    private void OnTrayClicked(object? sender, EventArgs e) => ShowMain();
    private void OnTrayOpen(object? sender, EventArgs e) => ShowMain();
    private void OnTraySpotlight(object? sender, EventArgs e) => ShowSpotlight();
    private void OnTraySettings(object? sender, EventArgs e) => ShowMain(settings: true);
    private void OnTrayUpdates(object? sender, EventArgs e) => CheckForUpdatesInteractive();
    private void OnTrayWhatsNew(object? sender, EventArgs e) => ShowWhatsNew();
    private void OnTrayReindex(object? sender, EventArgs e) => _ = Manager.RebuildAsync();
    private void OnTrayExit(object? sender, EventArgs e) => ExitApp();

    /// <summary>Notificação discreta no canto da tela; <paramref name="onClick"/> roda ao clicar nela.</summary>
    public void Notify(string text, Action? onClick = null, bool warning = false) => Toast.Show(text, onClick, warning);

    // ------------------------------------------------------------------ novidades

    /// <summary>Primeira execução depois de uma atualização: avisa e abre as novidades ao clicar.</summary>
    private void AnnounceNewVersion()
    {
        var current = UpdateService.CurrentVersion;
        string currentText = UpdateService.Format(current);
        var seen = UpdateService.ParseVersion(Settings.LastSeenVersion ?? "");

        if (seen == null && AppSettings.IsFirstRun)
        {
            Settings.LastSeenVersion = currentText; // instalação nova: nada "novo" a anunciar
            Settings.Save();
            DelayedNotify(string.IsNullOrEmpty(SpotlightGesture)
                ? "O SearchPC está na bandeja. Abra a pesquisa rápida pelo menu do ícone."
                : $"O SearchPC está na bandeja. Aperte {Pretty(SpotlightGesture)} em qualquer lugar para a pesquisa rápida.");
            return;
        }
        if (seen != null && seen >= current) return;
        DelayedNotify($"O SearchPC foi atualizado para a versão {currentText}. Clique aqui para ver as novidades.",
            () => ShowWhatsNew(justUpdated: true));
    }

    private void DelayedNotify(string text, Action? onClick = null) =>
        DispatcherTimer.RunOnce(() => Notify(text, onClick), TimeSpan.FromSeconds(3));

    public static string Pretty(string gesture) =>
        string.IsNullOrEmpty(gesture) ? "o atalho" : gesture.Replace("Space", "Espaço").Replace("+", " + ");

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
                Dialogs.Info($"Você já está usando a versão mais recente ({UpdateService.Format(UpdateService.CurrentVersion)}).");
                return;
            }
            ShowUpdate(info); // a verificação manual também oferece versões puladas antes
        }
        catch (Exception ex)
        {
            Log.Error("Verificar atualizações", ex);
            Dialogs.Warning("Não foi possível verificar atualizações agora.\n\n" + ex.Message);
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

    // ------------------------------------------------------------------ diagnóstico

    /// <summary>
    /// SEARCHPC_SNAPSHOT=arquivo.png: renderiza a janela aberta num PNG e fecha o app
    /// (SEARCHPC_SNAPSHOT_QUERY preenche a pesquisa). Usado para conferir a interface em cada sistema, inclusive no CI.
    /// </summary>
    private void ScheduleSnapshot()
    {
        var path = Environment.GetEnvironmentVariable("SEARCHPC_SNAPSHOT");
        if (string.IsNullOrEmpty(path)) return;
        Settings.WindowBackdrop = BackdropKind.Solid; // efeitos do sistema não aparecem na imagem
        Settings.Spotlight.Backdrop = BackdropKind.Solid;
        if (Environment.GetEnvironmentVariable("SEARCHPC_SNAPSHOT_THEME") is { Length: > 0 } theme && Enum.TryParse<ThemeMode>(theme, out var tm))
            Settings.Theme = tm;
        ThemeManager.Apply(Settings);
        _main?.ApplyBackdrop();
        var query = Environment.GetEnvironmentVariable("SEARCHPC_SNAPSHOT_QUERY");
        if (Environment.GetEnvironmentVariable("SEARCHPC_SNAPSHOT_SPOTLIGHT") is { Length: > 0 } sq)
        {
            ShowSpotlight();
            _spotlight?.ShowAndFocus(sq);
        }
        else if (query != null) ShowMain(query);
        else ShowMain();
        if (Environment.GetEnvironmentVariable("SEARCHPC_SNAPSHOT_PAGE") is { Length: > 0 } page) _main?.ShowPage(page);
        DispatcherTimer.RunOnce(() =>
        {
            try
            {
                if ((Window?)(_spotlight is { IsVisible: true } sp ? sp : _main) is { } w)
                {
                    var size = new PixelSize((int)w.Bounds.Width, (int)w.Bounds.Height);
                    using var bmp = new Avalonia.Media.Imaging.RenderTargetBitmap(size);
                    bmp.Render(w);
                    bmp.Save(path);
                }
            }
            catch (Exception ex) { Log.Error("Snapshot", ex); }
            ExitApp();
        }, TimeSpan.FromSeconds(double.TryParse(Environment.GetEnvironmentVariable("SEARCHPC_SNAPSHOT_DELAY"), out var d) ? d : 6));
    }

    // ------------------------------------------------------------------ sistema

    public void RestartAsAdmin()
    {
        if (SystemIntegration.StartElevated()) ExitApp();
    }

    public void ExitApp()
    {
        if (IsExiting) return;
        IsExiting = true;
        if (!SnapshotMode) // o modo de diagnóstico altera opções só para a imagem
        {
            try { _main?.SaveOptions(); } catch { }
            Settings.Save();
        }
        _hotkeys?.Dispose();
        try { Manager.Dispose(); } catch { }
        if (TrayIcon.GetIcons(this) is { } icons) foreach (var t in icons) t.IsVisible = false;
        (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }
}
