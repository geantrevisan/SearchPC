using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using SearchPC.App.Controls;
using SearchPC.App.Platform;
using SearchPC.App.Services;
using SearchPC.Core;
using SearchPC.Core.Search;

namespace SearchPC.App.Views;

/// <summary>Página de configurações (estilo app Configurações do Windows 11). Tudo é salvo e aplicado na hora.</summary>
public partial class SettingsPage : UserControl
{
    private bool _loading = true;
    private Button? _recording;
    private static AppSettings Settings => App.Settings;
    private static SpotlightSettings Spot => App.Settings.Spotlight;
    private readonly List<Action> _refreshers = new();

    private static readonly (FileCategory Cat, Symbol Icon)[] Categories =
    {
        (FileCategory.Application, Symbol.Apps), (FileCategory.Folder, Symbol.Folder), (FileCategory.Document, Symbol.DocumentText),
        (FileCategory.Image, Symbol.Image), (FileCategory.Audio, Symbol.MusicNote2), (FileCategory.Video, Symbol.Video),
        (FileCategory.Archive, Symbol.FolderZip), (FileCategory.Code, Symbol.Code), (FileCategory.Other, Symbol.Document),
    };

    public SettingsPage()
    {
        InitializeComponent();
        string os = SystemIntegration.OsName;
        bool win = OperatingSystem.IsWindows();

        SpotlightIntro.Text = $"Uma barra flutuante que aparece com um atalho em qualquer lugar do {os} — abra apps, arquivos e pastas, faça contas e pesquise na web, como no macOS.";
        SpotlightBackdropRow.Description = win ? "Acrílico desfoca o que está atrás, como o vidro do macOS (Windows 11)."
            : OperatingSystem.IsMacOS() ? "Vidro desfocado do macOS ou fundo sólido." : "No Linux a barra usa fundo sólido com cantos arredondados.";
        SpotlightBackdropRow.IsVisible = !OperatingSystem.IsLinux();
        WindowBackdropRow.Description = win ? "Mica deixa a janela translúcida, tingida pelo papel de parede (Windows 11)." : "Vidro desfocado atrás da janela (se o sistema permitir).";
        WindowBackdropRow.IsVisible = !OperatingSystem.IsLinux();
        GlassRow.IsVisible = !OperatingSystem.IsLinux();
        PrioritizeAppsRow.Description = win ? "Atalhos do Menu Iniciar e programas aparecem primeiro."
            : OperatingSystem.IsMacOS() ? "Aplicativos (.app) aparecem primeiro." : "Aplicativos (.desktop, AppImage) aparecem primeiro.";
        HideSystemRow.Description = win ? "Ignora Windows, AppData\\Temp, node_modules, .git, obj…" : "Ignora /usr, /var, caches, node_modules, .git…";
        ThemeRow.Description = $"Acompanhar o {os} ou escolher claro/escuro.";
        AccentHint.Text = $"A primeira opção usa a cor de destaque do {os}.";
        AutostartRow.Title = $"Iniciar com o {os}";
        ExcludedHint.Text = win ? "Não são varridas no modo sem administrador." : "Não são varridas nem monitoradas.";

        // ---- ligações (valor ⇄ controle). Cada uma registra como recarregar o controle.
        BindSwitch(SpotlightEnabled, () => Spot.Enabled, v => Spot.Enabled = v);
        BindSwitch(ShowPreviewSwitch, () => Spot.ShowPreview, v => Spot.ShowPreview = v);
        BindSwitch(AnimationsSwitch, () => Spot.Animations, v => Spot.Animations = v);
        BindSwitch(PrioritizeAppsSwitch, () => Spot.PrioritizeApps, v => Spot.PrioritizeApps = v);
        BindSwitch(HideSystemSwitch, () => Spot.HideSystemFolders, v => Spot.HideSystemFolders = v);
        BindSwitch(ShowHiddenSwitch, () => Spot.ShowHiddenFiles, v => Spot.ShowHiddenFiles = v);
        BindSwitch(CalculatorSwitch, () => Spot.Calculator, v => Spot.Calculator = v);
        BindSwitch(WebSearchSwitch, () => Spot.WebSearch, v => Spot.WebSearch = v);
        BindSwitch(ShowRecentsSwitch, () => Spot.ShowRecents, v => Spot.ShowRecents = v);
        BindSwitch(LearnSwitch, () => Spot.LearnFromUsage, v => Spot.LearnFromUsage = v);
        BindSwitch(CompactSwitch, () => Settings.CompactRows, v => Settings.CompactRows = v);
        BindSwitch(StartMinimizedSwitch, () => Settings.StartMinimized, v => Settings.StartMinimized = v);
        BindSwitch(AutoUpdateSwitch, () => Settings.AutoCheckUpdates, v => Settings.AutoCheckUpdates = v);
        BindSwitch(AutostartSwitch, () => SafeAutostart(), v =>
        {
            try { SystemIntegration.AutostartEnabled = v; }
            catch (Exception ex) { Dialogs.Error(ex.Message); }
        }, apply: false);

        BindCombo(SpotlightPositionBox, new[] { (SpotlightPosition.Top, "Parte superior (como no macOS)"), (SpotlightPosition.Center, "Centro da tela") },
            () => Spot.Position, v => Spot.Position = v);
        BindCombo(SpotlightSizeBox, new[] { (SpotlightSize.Compact, "Compacto"), (SpotlightSize.Normal, "Normal"), (SpotlightSize.Wide, "Largo") },
            () => Spot.Size, v => Spot.Size = v);
        BindCombo(SpotlightBackdropBox, win
                ? new[] { (BackdropKind.Acrylic, "Acrílico (desfoque)"), (BackdropKind.Mica, "Mica"), (BackdropKind.Solid, "Sólido") }
                : new[] { (BackdropKind.Acrylic, "Vidro (desfoque)"), (BackdropKind.Solid, "Sólido") },
            () => Spot.Backdrop, v => Spot.Backdrop = v);
        BindCombo(MaxResultsBox, new[] { 8, 10, 14, 20, 30 }.Select(n => (n, n.ToString())).ToArray(), () => Spot.MaxResults, v => Spot.MaxResults = v);
        BindCombo(SearchEngineBox, new[] { (WebSearchEngine.Google, "Google"), (WebSearchEngine.Bing, "Bing"), (WebSearchEngine.DuckDuckGo, "DuckDuckGo") },
            () => Spot.SearchEngine, v => Spot.SearchEngine = v);
        BindCombo(ThemeBox, new[] { (ThemeMode.System, $"Usar configuração do {os}"), (ThemeMode.Light, "Claro"), (ThemeMode.Dark, "Escuro") },
            () => Settings.Theme, v => Settings.Theme = v);
        BindCombo(WindowBackdropBox, win
                ? new[] { (BackdropKind.Mica, "Mica"), (BackdropKind.Acrylic, "Acrílico"), (BackdropKind.Solid, "Sólido") }
                : new[] { (BackdropKind.Acrylic, "Vidro (desfoque)"), (BackdropKind.Solid, "Sólido") },
            () => Settings.WindowBackdrop, v => Settings.WindowBackdrop = v);

        _refreshers.Add(() => { GlassSlider.Value = Settings.GlassTransparency; GlassValue.Text = $"{Settings.GlassTransparency}%"; });
        GlassSlider.ValueChanged += (_, _) =>
        {
            int v = (int)Math.Round(GlassSlider.Value);
            GlassValue.Text = $"{v}%";
            if (_loading || v == Settings.GlassTransparency) return;
            Settings.GlassTransparency = v;
            App.Current?.ApplyAppearance();
        };

        RemovableCheck.IsCheckedChanged += (_, _) =>
        {
            if (_loading) return;
            Settings.IncludeRemovableDrives = RemovableCheck.IsChecked == true;
            Settings.Save();
            ShowReindexHint();
        };

        foreach (var b in new[] { SpotlightHotkeyButton, MainHotkeyButton })
        {
            b.Click += HotkeyButton_Click;
            b.AddHandler(KeyDownEvent, HotkeyButton_KeyDown, RoutingStrategies.Tunnel);
            b.LostFocus += (_, _) => { if (ReferenceEquals(_recording, b)) StopRecording(); };
        }
    }

    private static bool SafeAutostart()
    {
        try { return SystemIntegration.AutostartEnabled; } catch { return false; }
    }

    private void BindSwitch(ToggleSwitch s, Func<bool> get, Action<bool> set, bool apply = true)
    {
        _refreshers.Add(() => s.IsChecked = get());
        s.IsCheckedChanged += (_, _) =>
        {
            if (_loading) return;
            set(s.IsChecked == true);
            if (apply) App.Current?.ApplySettings();
        };
    }

    private void BindCombo<T>(ComboBox box, (T Value, string Label)[] options, Func<T> get, Action<T> set)
    {
        box.ItemsSource = options.Select(o => o.Label).ToList();
        _refreshers.Add(() =>
        {
            int i = Array.FindIndex(options, o => EqualityComparer<T>.Default.Equals(o.Value, get()));
            box.SelectedIndex = Math.Max(0, i);
        });
        box.SelectionChanged += (_, _) =>
        {
            if (_loading || box.SelectedIndex < 0) return;
            set(options[box.SelectedIndex].Value);
            App.Current?.ApplySettings();
        };
    }

    /// <summary>Recarrega os valores (chamado ao abrir a página).</summary>
    public void Reload()
    {
        if (App.Manager == null) return;
        _loading = true;
        try
        {
            foreach (var r in _refreshers) r();
            RemovableCheck.IsChecked = Settings.IncludeRemovableDrives;

            SpotlightHotkeyButton.Content = Pretty(Spot.Hotkey);
            MainHotkeyButton.Content = Pretty(Settings.MainWindowHotkey);
            string? unsupported = App.Current?.HotkeysUnsupported;
            SpotlightHotkeyRow.Description = unsupported ?? (OperatingSystem.IsMacOS()
                ? "Clique e pressione a combinação desejada. No Mac, Cmd+Espaço é do Spotlight do sistema — use, por exemplo, Option+Espaço."
                : "Clique e pressione a combinação desejada. Alt+Espaço lembra o Cmd+Espaço do Mac.");
            MainHotkeyRow.Description = unsupported;

            BuildCategoryChips();
            BuildAccentSwatches();
            BuildDrives();
            ExcludedList.ItemsSource = Settings.ExcludedFolders.ToList();

            bool win = OperatingSystem.IsWindows();
            bool admin = App.Manager.IsElevated;
            ModeRow.Description = !win
                ? (OperatingSystem.IsMacOS()
                    ? "Varredura das pastas + FSEvents: as mudanças entram no índice em segundos."
                    : "Varredura das pastas + verificação periódica das mudanças (a cada 10 minutos e ao reindexar).")
                : admin
                    ? "NTFS + USN Journal (instantâneo, como o Everything). Executando como administrador."
                    : "Varredura de pastas + monitoramento. Reinicie como administrador para ler a MFT do NTFS diretamente.";
            AdminButton.IsVisible = win && !admin;
            DataFolderRow.Description = AppSettings.DataFolder;
            VersionText.Text = $"SearchPC {UpdateService.Format(UpdateService.CurrentVersion)}";
            InstallKindText.Text = (UpdateService.IsInstalledCopy ? "Instalado" : "Versão portátil") + $"  ·  {SystemIntegration.OsName}" +
                $"  ·  {App.Manager.Index.TotalCount:N0} itens indexados" +
                (Settings.LastUpdateCheckUtc is DateTime t ? $"  ·  última verificação {t.ToLocalTime():dd/MM HH:mm}" : "");
            AboutText.Text = "Projeto independente e de código aberto (MIT), inspirado no Everything (voidtools) e no Spotlight do macOS.";
        }
        finally
        {
            _loading = false;
        }
    }

    // ------------------------------------------------------------------ categorias

    private void BuildCategoryChips()
    {
        CategoryChips.Children.Clear();
        var enabled = Spot.Categories;
        foreach (var (cat, icon) in Categories)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(new SymbolIcon { Symbol = icon, FontSize = 14, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center });
            panel.Children.Add(new TextBlock { Text = FileTypes.CategoryLabel(cat), VerticalAlignment = VerticalAlignment.Center });
            var chip = new ToggleButton
            {
                Classes = { "chip" },
                Content = panel,
                Margin = new Thickness(0, 0, 8, 8),
                IsChecked = enabled.Count == 0 || enabled.Contains(cat.ToString()),
                Tag = cat,
            };
            chip.Click += (_, _) => SaveCategories();
            CategoryChips.Children.Add(chip);
        }
    }

    private void SaveCategories()
    {
        var on = CategoryChips.Children.OfType<ToggleButton>().Where(t => t.IsChecked == true).Select(t => t.Tag!.ToString()!).ToList();
        Spot.Categories = on.Count == Categories.Length ? new() : on;
        App.Current?.ApplySettings();
    }

    // ------------------------------------------------------------------ cor de destaque

    private void BuildAccentSwatches()
    {
        AccentSwatches.Children.Clear();
        AddSwatch("", $"Cor do {SystemIntegration.OsName}", ThemeManager.SystemAccent() ?? ThemeManager.DefaultAccent);
        foreach (var (name, hex) in ThemeManager.AccentPresets)
            AddSwatch(hex, name, Color.Parse(hex));
    }

    private void AddSwatch(string value, string name, Color color)
    {
        var rb = new RadioButton
        {
            GroupName = "Accent",
            Classes = { "swatch" },
            Background = new SolidColorBrush(color),
            IsChecked = string.Equals(Settings.Accent ?? "", value, StringComparison.OrdinalIgnoreCase),
        };
        ToolTip.SetTip(rb, name);
        rb.Click += (_, _) => { Settings.Accent = value; App.Current?.ApplySettings(); };
        AccentSwatches.Children.Add(rb);
    }

    // ------------------------------------------------------------------ unidades e exclusões

    private void BuildDrives()
    {
        DrivesPanel.Children.Clear();
        if (!OperatingSystem.IsWindows())
        {
            DrivesTitle.Text = "Locais indexados";
            DrivesHint.Text = "Todo o sistema de arquivos a partir de /, exceto pastas de sistema e virtuais (/proc, /sys, /dev…). Use as pastas excluídas para pular mais coisas.";
            return;
        }
        DrivesHint.Text = "Desmarque todas para indexar automaticamente todas as unidades fixas.";
        foreach (var d in DriveInfo.GetDrives())
        {
            string label;
            try
            {
                if (!d.IsReady || d.DriveType is DriveType.CDRom or DriveType.NoRootDirectory) continue;
                string vol = string.IsNullOrWhiteSpace(d.VolumeLabel) ? TypeLabel(d.DriveType) : d.VolumeLabel;
                label = $"{d.Name}  {vol}  ·  {d.DriveFormat}  ·  {ShellActions.FormatSize(d.TotalSize - d.TotalFreeSpace)} de {ShellActions.FormatSize(d.TotalSize)}";
            }
            catch { continue; }

            string root = d.RootDirectory.FullName;
            var cb = new CheckBox { Content = label, IsChecked = Settings.Drives.Any(x => Same(x, root)) };
            cb.IsCheckedChanged += (_, _) =>
            {
                if (_loading) return;
                Settings.Drives.RemoveAll(x => Same(x, root));
                if (cb.IsChecked == true) Settings.Drives.Add(root);
                Settings.Save();
                ShowReindexHint();
            };
            DrivesPanel.Children.Add(cb);
        }
    }

    private static string TypeLabel(DriveType t) => t switch
    {
        DriveType.Fixed => "Disco local",
        DriveType.Removable => "Removível",
        DriveType.Network => "Rede",
        _ => t.ToString(),
    };

    private static bool Same(string a, string b) => string.Equals(a.TrimEnd('\\', '/'), b.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private void ShowReindexHint() => AboutText.Text = "Alterações de unidades/pastas valem a partir da próxima indexação — use \"Reindexar agora\".";

    private async void AddExcluded_Click(object? sender, RoutedEventArgs e)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top == null) return;
        var folders = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Escolha uma pasta para excluir da indexação",
            AllowMultiple = true,
        });
        foreach (var f in folders)
        {
            var path = f.TryGetLocalPath();
            if (path != null && !Settings.ExcludedFolders.Contains(path, StringComparer.OrdinalIgnoreCase)) Settings.ExcludedFolders.Add(path);
        }
        if (folders.Count == 0) return;
        Settings.Save();
        ExcludedList.ItemsSource = Settings.ExcludedFolders.ToList();
        ShowReindexHint();
    }

    private void RemoveExcluded_Click(object? sender, RoutedEventArgs e)
    {
        if (ExcludedList.SelectedItem is not string s) return;
        Settings.ExcludedFolders.Remove(s);
        Settings.Save();
        ExcludedList.ItemsSource = Settings.ExcludedFolders.ToList();
        ShowReindexHint();
    }

    private void Reindex_Click(object? sender, RoutedEventArgs e)
    {
        _ = App.Manager.RebuildAsync();
        AboutText.Text = "Reindexando… acompanhe o progresso na barra de status da pesquisa.";
    }

    private void RestartAdmin_Click(object? sender, RoutedEventArgs e) => App.Current?.RestartAsAdmin();
    private void OpenData_Click(object? sender, RoutedEventArgs e) => SystemIntegration.OpenFolder(AppSettings.DataFolder);
    private void TrySpotlight_Click(object? sender, RoutedEventArgs e) => App.Current?.ShowSpotlight();
    private void WhatsNew_Click(object? sender, RoutedEventArgs e) => App.Current?.ShowWhatsNew();
    private void CheckUpdates_Click(object? sender, RoutedEventArgs e) => App.Current?.CheckForUpdatesInteractive();
    private void GitHub_Click(object? sender, RoutedEventArgs e) => ShellActions.OpenUrl(UpdateService.RepositoryUrl);

    private void ClearHistory_Click(object? sender, RoutedEventArgs e)
    {
        Settings.LaunchCounts.Clear();
        Settings.Recents.Clear();
        Settings.Save();
        AboutText.Text = "Histórico de uso apagado.";
    }

    // ------------------------------------------------------------------ gravação de atalhos

    private void HotkeyButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button b) return;
        _recording = b;
        b.Content = "Pressione o atalho…";
        b.BindResource(Button.BorderBrushProperty, "Brush.Accent");
        App.Current?.SuspendHotkeys(true, SetRecorded);
        b.Focus();
    }

    private void HotkeyButton_KeyDown(object? sender, KeyEventArgs e)
    {
        if (_recording == null || !ReferenceEquals(sender, _recording)) return;
        e.Handled = true;
        var key = e.Key;
        if (key == Key.Escape) { StopRecording(); return; }
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            return; // espera a tecla principal

        var mods = e.KeyModifiers;
        if (mods == KeyModifiers.None) return; // exige ao menos um modificador

        string gesture = string.Join("+", new[]
        {
            mods.HasFlag(KeyModifiers.Control) ? "Ctrl" : null,
            mods.HasFlag(KeyModifiers.Alt) ? "Alt" : null,
            mods.HasFlag(KeyModifiers.Shift) ? "Shift" : null,
            mods.HasFlag(KeyModifiers.Meta) ? (OperatingSystem.IsMacOS() ? "Cmd" : "Win") : null,
            key.ToString(),
        }.Where(x => x != null));
        SetRecorded(gesture);
    }

    private void SetRecorded(string gesture)
    {
        if (_recording == null) return;
        string which = (string)_recording.Tag!;
        if (which == "spotlight") Spot.Hotkey = gesture;
        else Settings.MainWindowHotkey = gesture;
        StopRecording();
        App.Current?.ApplySettings();
        if (App.Current?.HotkeyOk(which) == false)
            AboutText.Text = $"Não foi possível registrar {Pretty(gesture)} — talvez outro programa já use esse atalho.";
    }

    private void StopRecording()
    {
        if (_recording == null) return;
        var b = _recording;
        _recording = null;
        b.ClearValue(Button.BorderBrushProperty);
        SpotlightHotkeyButton.Content = Pretty(Spot.Hotkey);
        MainHotkeyButton.Content = Pretty(Settings.MainWindowHotkey);
        App.Current?.SuspendHotkeys(false);
    }

    private void ResetSpotlightHotkey_Click(object? sender, RoutedEventArgs e)
    {
        Spot.Hotkey = "Alt+Space";
        SpotlightHotkeyButton.Content = Pretty(Spot.Hotkey);
        App.Current?.ApplySettings();
    }

    public static string Pretty(string gesture) => string.Join("  +  ", gesture.Split('+').Select(p => p.Trim() switch
    {
        "Space" => "Espaço",
        "Return" or "Enter" => "Enter",
        "OemPeriod" => ".",
        "OemComma" => ",",
        "Oem3" or "OemTilde" => "'",
        "Alt" when OperatingSystem.IsMacOS() => "Option",
        var x when x.Length == 2 && x[0] == 'D' && char.IsDigit(x[1]) => x[1..],
        var x => x,
    }));
}
