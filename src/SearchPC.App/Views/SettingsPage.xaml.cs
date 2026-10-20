using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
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

    private static readonly (FileCategory Cat, string Glyph)[] Categories =
    {
        (FileCategory.Application, ""), (FileCategory.Folder, ""), (FileCategory.Document, ""),
        (FileCategory.Image, ""), (FileCategory.Audio, ""), (FileCategory.Video, ""),
        (FileCategory.Archive, ""), (FileCategory.Code, ""), (FileCategory.Other, ""),
    };

    public SettingsPage()
    {
        InitializeComponent();
    }

    /// <summary>Recarrega os valores (chamado ao abrir a página).</summary>
    public void Reload()
    {
        if (App.Manager == null) return;
        _loading = true;
        DataContext = null;
        DataContext = Settings;

        SpotlightHotkeyButton.Content = Pretty(Settings.Spotlight.Hotkey);
        MainHotkeyButton.Content = Pretty(Settings.MainWindowHotkey);
        try { AutostartSwitch.IsChecked = App.AutostartEnabled; } catch { }

        BuildCategoryChips();
        BuildAccentSwatches();
        BuildDrives();
        ExcludedList.ItemsSource = null;
        ExcludedList.ItemsSource = Settings.ExcludedFolders;

        bool admin = App.Manager.IsElevated;
        ModeRow.Description = admin
            ? "NTFS + USN Journal (instantâneo, como o Everything). Executando como administrador."
            : "Varredura de pastas + monitoramento. Reinicie como administrador para ler a MFT do NTFS diretamente.";
        AdminButton.Visibility = admin ? Visibility.Collapsed : Visibility.Visible;
        DataFolderRow.Description = AppSettings.DataFolder;
        VersionText.Text = $"SearchPC {UpdateService.Format(UpdateService.CurrentVersion)}";
        InstallKindText.Text = (UpdateService.IsInstalledCopy ? "Instalado" : "Versão portátil") +
            $"  ·  {App.Manager.Index.TotalCount:N0} itens indexados" +
            (Settings.LastUpdateCheckUtc is DateTime t ? $"  ·  última verificação {t.ToLocalTime():dd/MM HH:mm}" : "");
        AboutText.Text = "Projeto independente e de código aberto (MIT), inspirado no Everything (voidtools) e no Spotlight do macOS.";

        // os eventos de binding inicial chegam depois; só então liberamos o salvamento
        Dispatcher.BeginInvoke(() => _loading = false, DispatcherPriority.ContextIdle);
    }

    // ------------------------------------------------------------------ salvar/aplicar

    private void AnyChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || e.OriginalSource == ExcludedList) return;
        if (ReferenceEquals(e.OriginalSource, AutostartSwitch))
        {
            try { App.AutostartEnabled = AutostartSwitch.IsChecked == true; }
            catch (Exception ex) { MessageBox.Show(ex.Message, "SearchPC"); }
            return;
        }
        // espera os bindings atualizarem a origem antes de aplicar
        Dispatcher.BeginInvoke(() => App.Current.ApplySettings(), DispatcherPriority.Background);
    }

    // ------------------------------------------------------------------ categorias

    private void BuildCategoryChips()
    {
        CategoryChips.Children.Clear();
        var enabled = Settings.Spotlight.Categories;
        foreach (var (cat, glyph) in Categories)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(new TextBlock { Text = glyph, Style = (Style)FindResource("IconText"), FontSize = 13, Margin = new Thickness(0, 0, 7, 0) });
            panel.Children.Add(new TextBlock { Text = FileTypes.CategoryLabel(cat), VerticalAlignment = VerticalAlignment.Center });
            var chip = new ToggleButton
            {
                Style = (Style)FindResource("ChipToggle"),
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
        var on = CategoryChips.Children.OfType<ToggleButton>().Where(t => t.IsChecked == true).Select(t => t.Tag.ToString()!).ToList();
        Settings.Spotlight.Categories = on.Count == Categories.Length ? new() : on;
        App.Current.ApplySettings();
    }

    // ------------------------------------------------------------------ cor de destaque

    private void BuildAccentSwatches()
    {
        AccentSwatches.Children.Clear();
        var system = ThemeManager.SystemAccent() ?? Color.FromRgb(0x2B, 0x6D, 0xE8);
        AddSwatch("", "Cor do Windows", system);
        foreach (var (name, hex) in ThemeManager.AccentPresets)
            AddSwatch(hex, name, (Color)ColorConverter.ConvertFromString(hex));
    }

    private void AddSwatch(string value, string name, Color color)
    {
        var rb = new RadioButton
        {
            GroupName = "Accent",
            Style = (Style)FindResource("SwatchRadio"),
            Background = new SolidColorBrush(color),
            ToolTip = name,
            IsChecked = string.Equals(Settings.Accent ?? "", value, StringComparison.OrdinalIgnoreCase),
            Margin = new Thickness(0, 0, 8, 6),
        };
        rb.Click += (_, _) => { Settings.Accent = value; App.Current.ApplySettings(); };
        AccentSwatches.Children.Add(rb);
    }

    // ------------------------------------------------------------------ unidades e exclusões

    private void BuildDrives()
    {
        DrivesPanel.Children.Clear();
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
            var cb = new CheckBox
            {
                Content = label,
                IsChecked = Settings.Drives.Any(x => Same(x, root)),
                Tag = root,
            };
            cb.Click += (_, _) =>
            {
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

    private static bool Same(string a, string b) => string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private void ShowReindexHint() => AboutText.Text = "Alterações de unidades/pastas valem a partir da próxima indexação — use \"Reindexar agora\".";

    private void AddExcluded_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Escolha uma pasta para excluir da indexação", Multiselect = true };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        foreach (var f in dlg.FolderNames)
            if (!Settings.ExcludedFolders.Contains(f, StringComparer.OrdinalIgnoreCase)) Settings.ExcludedFolders.Add(f);
        Settings.Save();
        ExcludedList.ItemsSource = null;
        ExcludedList.ItemsSource = Settings.ExcludedFolders;
        ShowReindexHint();
    }

    private void RemoveExcluded_Click(object sender, RoutedEventArgs e)
    {
        if (ExcludedList.SelectedItem is not string s) return;
        Settings.ExcludedFolders.Remove(s);
        Settings.Save();
        ExcludedList.ItemsSource = null;
        ExcludedList.ItemsSource = Settings.ExcludedFolders;
        ShowReindexHint();
    }

    private void Reindex_Click(object sender, RoutedEventArgs e)
    {
        _ = App.Manager.RebuildAsync();
        AboutText.Text = "Reindexando… acompanhe o progresso na barra de status da pesquisa.";
    }

    private void RestartAdmin_Click(object sender, RoutedEventArgs e) => App.Current.RestartAsAdmin();

    private void OpenData_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppSettings.DataFolder);
        Process.Start(new ProcessStartInfo(AppSettings.DataFolder) { UseShellExecute = true });
    }

    private void TrySpotlight_Click(object sender, RoutedEventArgs e) => App.Current.ShowSpotlight();
    private void WhatsNew_Click(object sender, RoutedEventArgs e) => App.Current.ShowWhatsNew();
    private void CheckUpdates_Click(object sender, RoutedEventArgs e) => App.Current.CheckForUpdatesInteractive();
    private void GitHub_Click(object sender, RoutedEventArgs e) => ShellActions.OpenUrl(UpdateService.RepositoryUrl);

    private void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        Settings.LaunchCounts.Clear();
        Settings.Recents.Clear();
        Settings.Save();
        AboutText.Text = "Histórico de uso apagado.";
    }

    // ------------------------------------------------------------------ gravação de atalhos

    private void HotkeyButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b) return;
        _recording = b;
        b.Content = "Pressione o atalho…";
        b.SetResourceReference(BorderBrushProperty, "Brush.Accent");
        App.Current.SuspendHotkeys(true);
        b.Focus();
    }

    private void HotkeyButton_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_recording == null || !ReferenceEquals(sender, _recording)) return;
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape) { StopRecording(); return; }
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            return; // espera a tecla principal

        var mods = Keyboard.Modifiers;
        bool win = Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin);
        if (mods == ModifierKeys.None && !win) return; // exige ao menos um modificador

        string gesture = string.Join("+", new[]
        {
            (mods & ModifierKeys.Control) != 0 ? "Ctrl" : null,
            (mods & ModifierKeys.Alt) != 0 ? "Alt" : null,
            (mods & ModifierKeys.Shift) != 0 ? "Shift" : null,
            win ? "Win" : null,
            key.ToString(),
        }.Where(x => x != null));

        string which = (string)_recording.Tag;
        if (which == "spotlight") Settings.Spotlight.Hotkey = gesture;
        else Settings.MainWindowHotkey = gesture;
        StopRecording();
        App.Current.ApplySettings();
        if (!App.Current.HotkeyOk(which))
            AboutText.Text = $"Não foi possível registrar {Pretty(gesture)} — talvez outro programa já use esse atalho.";
    }

    private void HotkeyButton_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_recording != null && ReferenceEquals(sender, _recording)) StopRecording();
    }

    private void StopRecording()
    {
        if (_recording == null) return;
        var b = _recording;
        _recording = null;
        b.SetResourceReference(BorderBrushProperty, "Brush.ControlStroke");
        SpotlightHotkeyButton.Content = Pretty(Settings.Spotlight.Hotkey);
        MainHotkeyButton.Content = Pretty(Settings.MainWindowHotkey);
        App.Current.SuspendHotkeys(false);
    }

    private void ResetSpotlightHotkey_Click(object sender, RoutedEventArgs e)
    {
        Settings.Spotlight.Hotkey = "Alt+Space";
        SpotlightHotkeyButton.Content = Pretty(Settings.Spotlight.Hotkey);
        App.Current.ApplySettings();
    }

    public static string Pretty(string gesture) => string.Join("  +  ", gesture.Split('+').Select(p => p.Trim() switch
    {
        "Space" => "Espaço",
        "Return" or "Enter" => "Enter",
        "OemPeriod" => ".",
        "OemComma" => ",",
        "Oem3" => "'",
        var x => x,
    }));
}
