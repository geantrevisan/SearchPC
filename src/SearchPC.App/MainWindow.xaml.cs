using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using SearchPC.App.Services;
using SearchPC.App.ViewModels;
using SearchPC.Core;
using SearchPC.Core.Search;

namespace SearchPC.App;

public partial class MainWindow : Window
{
    private static readonly (string Label, string Glyph, string Filter)[] Filters =
    {
        ("Tudo", "", ""),
        ("Pastas", "", "folder:"),
        ("Documentos", "", "doc:"),
        ("Imagens", "", "pic:"),
        ("Áudio", "", "audio:"),
        ("Vídeos", "", "video:"),
        ("Compactados", "", "zip:"),
        ("Executáveis", "", "exe:"),
        ("Código", "", "code:"),
        ("Hoje", "", "dm:today"),
        ("Grandes", "", "size:>100mb"),
    };

    private readonly ResultList _list = new();
    private readonly DispatcherTimer _refreshTimer;
    private CancellationTokenSource? _cts;
    private int _searchSeq;
    private int _filterIndex;
    private SortKey _sort = SortKey.Name;
    private bool _descending;
    private volatile bool _indexDirty;
    private Point _dragStart;
    private bool _dragArmed;

    private static IndexManager Manager => App.Manager;
    private static AppSettings Settings => App.Settings;

    public MainWindow()
    {
        InitializeComponent();
        Results.ItemsSource = _list;
        Results.SizeChanged += (_, _) => FitPathColumn();
        BuildFilterChips();

        MatchCaseToggle.IsChecked = Settings.MatchCase;
        WholeWordToggle.IsChecked = Settings.WholeWord;
        MatchPathToggle.IsChecked = Settings.MatchPath;
        DiacriticsToggle.IsChecked = Settings.MatchDiacritics;
        RegexToggle.IsChecked = Settings.Regex;

        Manager.Index.Changed += (_, _) => _indexDirty = true;
        Manager.StatusChanged += s => Dispatcher.BeginInvoke(() => UpdateStatus(s));
        ThemeManager.Changed += () => Dispatcher.BeginInvoke(ApplyWindowTheme);

        // resultados ao vivo: reaplica a pesquisa quando o índice muda (no máximo 1x/s)
        _refreshTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) =>
        {
            if (_indexDirty && IsVisible && SearchView.Visibility == Visibility.Visible)
            {
                _indexDirty = false;
                RunSearch(preserveScroll: true);
            }
        }, Dispatcher);
        _refreshTimer.Start();

        Loaded += (_, _) =>
        {
            UpdateStatus(Manager.Status);
            RunSearch();
        };
    }

    // ------------------------------------------------------------------ janela / tema

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        WindowEffects.HideNativeCaptionButtons(this);
        ApplyWindowTheme();
    }

    /// <summary>A coluna "Caminho" ocupa a largura que sobrar.</summary>
    private void FitPathColumn()
    {
        if (Results.View is not GridView gv || gv.Columns.Count < 2) return;
        double others = gv.Columns.Where((c, i) => i != 1).Sum(c => double.IsNaN(c.Width) ? c.ActualWidth : c.Width);
        double w = Results.ActualWidth - others - 36;
        if (w > 160) gv.Columns[1].Width = w;
    }

    private void ApplyWindowTheme()
    {
        bool transparent = WindowEffects.Apply(this, Settings.WindowBackdrop, ThemeManager.IsDark);
        if (transparent) Background = Brushes.Transparent;
        else SetResourceReference(BackgroundProperty, "Brush.WindowBg");
        ThemeButton.Content = ThemeManager.IsDark ? "" : "";
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        // com WindowChrome a janela maximizada "vaza" pelas bordas da tela
        Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
        MaxButton.Content = WindowState == WindowState.Maximized ? "" : "";
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void CloseWindow_Click(object sender, RoutedEventArgs e) => Hide();

    private void ThemeToggle_Click(object sender, RoutedEventArgs e)
    {
        Settings.Theme = ThemeManager.IsDark ? ThemeMode.Light : ThemeMode.Dark;
        App.Current.ApplySettings();
        SettingsView.Reload();
    }

    public void ShowAndFocus(string? query, bool settings = false)
    {
        if (query != null) SearchBox.Text = query;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true; Topmost = false;
        if (settings) NavSettings.IsChecked = true;
        else
        {
            NavSearch.IsChecked = true;
            SearchBox.Focus();
            SearchBox.SelectAll();
        }
        if (_indexDirty) { _indexDirty = false; RunSearch(); }
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (SearchView == null) return;
        SearchView.Visibility = NavSearch.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SyntaxView.Visibility = NavHelp.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (NavSettings.IsChecked == true) SettingsView.Reload();
        if (NavSearch.IsChecked == true) Dispatcher.BeginInvoke(() => SearchBox.Focus(), DispatcherPriority.Input);
    }

    private void BuildFilterChips()
    {
        for (int i = 0; i < Filters.Length; i++)
        {
            var (label, glyph, _) = Filters[i];
            int index = i;
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(new TextBlock { Text = glyph, Style = (Style)FindResource("IconText"), FontSize = 13, Margin = new Thickness(0, 0, 7, 0) });
            panel.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
            var chip = new RadioButton { GroupName = "Filters", Style = (Style)FindResource("ChipRadio"), Content = panel, IsChecked = i == 0 };
            chip.Checked += (_, _) => { _filterIndex = index; if (IsLoaded) RunSearch(); };
            FilterChips.Children.Add(chip);
        }
    }

    // ------------------------------------------------------------------ pesquisa

    private SearchOptions CurrentOptions() => new()
    {
        MatchCase = MatchCaseToggle.IsChecked == true,
        WholeWord = WholeWordToggle.IsChecked == true,
        MatchPath = MatchPathToggle.IsChecked == true,
        MatchDiacritics = DiacriticsToggle.IsChecked == true,
        Regex = RegexToggle.IsChecked == true,
    };

    private void RunSearch(bool preserveScroll = false)
    {
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        int seq = ++_searchSeq;
        var request = new SearchRequest
        {
            Query = SearchBox.Text,
            Filter = Filters[_filterIndex].Filter,
            Options = CurrentOptions(),
            Sort = _sort,
            Descending = _descending,
        };

        Task.Run(() => SearchEngine.Search(Manager.Index, request, cts.Token), cts.Token).ContinueWith(t =>
        {
            if (seq != _searchSeq || t.IsCanceled) return;
            if (t.IsFaulted)
            {
                StatusText.Text = "Erro na pesquisa: " + t.Exception?.GetBaseException().Message;
                return;
            }
            ApplyResult(t.Result, preserveScroll);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void ApplyResult(SearchResult result, bool preserveScroll)
    {
        var sv = FindVisualChildren<ScrollViewer>(Results).FirstOrDefault();
        double offset = sv?.VerticalOffset ?? 0;
        var selectedPaths = preserveScroll
            ? Results.SelectedItems.Cast<ResultItem>().Select(i => i.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        _list.Reset(result);

        if (preserveScroll && sv != null)
        {
            sv.ScrollToVerticalOffset(offset);
            if (selectedPaths is { Count: > 0 })
            {
                int start = Math.Max(0, (int)offset - 50), end = Math.Min(_list.Count, (int)offset + 200);
                for (int i = start; i < end; i++)
                    if (selectedPaths.Contains(_list.Get(i).FullPath)) Results.SelectedItems.Add(_list.Get(i));
            }
        }
        else if (_list.Count > 0)
        {
            sv?.ScrollToTop();
        }

        CountText.Text = result.Count == 1 ? "1 objeto" : $"{result.Count:N0} objetos";
        TimingText.Text = $"{result.Elapsed.TotalMilliseconds:0} ms  ·  {Manager.Index.TotalCount:N0} indexados";
        UpdateEmptyState(result.Count);
    }

    private void UpdateEmptyState(int count)
    {
        if (count > 0) { EmptyState.Visibility = Visibility.Collapsed; return; }
        EmptyState.Visibility = Visibility.Visible;
        if (Manager.Index.TotalCount == 0)
        {
            EmptyGlyph.Text = "";
            EmptyTitle.Text = "Indexando seus arquivos…";
            EmptyHint.Text = Manager.IsElevated
                ? "Lendo a MFT do NTFS. Isso leva só alguns segundos."
                : "No modo varredura a primeira indexação pode levar alguns minutos. Em Ajustes → Indexação você pode reiniciar como administrador para o modo NTFS instantâneo.";
        }
        else
        {
            EmptyGlyph.Text = "";
            EmptyTitle.Text = "Nenhum resultado";
            EmptyHint.Text = "Tente outro termo, remova o filtro ou use curingas (*.pdf). Pressione F1 para ver a sintaxe completa.";
        }
    }

    private void UpdateStatus(string status)
    {
        BusyBar.Visibility = Manager.IsBusy || !string.IsNullOrEmpty(status) ? Visibility.Visible : Visibility.Collapsed;
        StatusText.Text = string.IsNullOrEmpty(status)
            ? (Manager.IsElevated ? "Monitorando alterações em tempo real" : "Monitorando alterações (modo varredura)")
            : status;
        ModeBadgeText.Text = Manager.IsElevated ? "NTFS · tempo real" : "Varredura";
        if (!string.IsNullOrEmpty(status) && _list.Count == 0) _indexDirty = true;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        Placeholder.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearButton.Visibility = SearchBox.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        RunSearch();
    }

    private void SearchBox_FocusChanged(object sender, KeyboardFocusChangedEventArgs e)
    {
        SearchCard.SetResourceReference(Border.BorderBrushProperty, SearchBox.IsKeyboardFocused ? "Brush.Accent" : "Brush.ControlStroke");
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void Option_Click(object sender, RoutedEventArgs e)
    {
        SaveOptions();
        RunSearch();
    }

    public void SaveOptions()
    {
        Settings.MatchCase = MatchCaseToggle.IsChecked == true;
        Settings.WholeWord = WholeWordToggle.IsChecked == true;
        Settings.MatchPath = MatchPathToggle.IsChecked == true;
        Settings.MatchDiacritics = DiacriticsToggle.IsChecked == true;
        Settings.Regex = RegexToggle.IsChecked == true;
    }

    private void Header_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Tag: string tag }) return;
        if (!Enum.TryParse<SortKey>(tag, out var key)) return;
        if (key == _sort) _descending = !_descending;
        else
        {
            _sort = key;
            _descending = key is SortKey.Size or SortKey.DateModified or SortKey.DateCreated;
        }
        foreach (var h in FindVisualChildren<GridViewColumnHeader>(Results))
        {
            if (h.Tag is string t && h.Content is string c)
            {
                c = c.TrimEnd(' ', '↑', '↓');
                h.Content = t == tag ? c + (_descending ? "  ↓" : "  ↑") : c;
            }
        }
        RunSearch();
    }

    // ------------------------------------------------------------------ teclado

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        if (e.Key == Key.Escape)
        {
            if (NavSearch.IsChecked != true) NavSearch.IsChecked = true;
            else if (SearchBox.Text.Length > 0 && SearchBox.IsKeyboardFocused) SearchBox.Clear();
            else Hide();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F1) { NavHelp.IsChecked = true; e.Handled = true; return; }
        if (e.Key == Key.F5) { RunSearch(); e.Handled = true; return; }
        if (mods == ModifierKeys.Control)
        {
            ToggleButton? toggle = e.Key switch
            {
                Key.I => MatchCaseToggle,
                Key.B => WholeWordToggle,
                Key.U => MatchPathToggle,
                Key.M => DiacriticsToggle,
                Key.R => RegexToggle,
                _ => null,
            };
            if (toggle != null)
            {
                toggle.IsChecked = toggle.IsChecked != true;
                Option_Click(toggle, e);
                e.Handled = true;
                return;
            }
            switch (e.Key)
            {
                case Key.F: case Key.L: NavSearch.IsChecked = true; SearchBox.Focus(); SearchBox.SelectAll(); e.Handled = true; break;
                case Key.D: AddBookmark(); e.Handled = true; break;
                case Key.S: Export(); e.Handled = true; break;
                case Key.OemComma: NavSettings.IsChecked = true; e.Handled = true; break;
            }
        }
    }

    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_list.Count == 0) return;
        switch (e.Key)
        {
            case Key.Down:
            case Key.PageDown:
                FocusResult(Results.SelectedIndex < 0 ? 0 : Results.SelectedIndex);
                e.Handled = true;
                break;
            case Key.Enter:
                if (Results.SelectedIndex < 0) Results.SelectedIndex = 0;
                if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) Reveal_Click(sender, e); else Open_Click(sender, e);
                e.Handled = true;
                break;
        }
    }

    private void Results_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        if (e.Key == Key.System && e.SystemKey == Key.Enter) { Properties_Click(sender, e); e.Handled = true; return; }
        if (e.Key == Key.Enter)
        {
            if ((mods & ModifierKeys.Control) != 0) Reveal_Click(sender, e); else Open_Click(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.C && mods == (ModifierKeys.Control | ModifierKeys.Shift)) { CopyPath_Click(sender, e); e.Handled = true; }
        else if (e.Key == Key.C && mods == ModifierKeys.Control) { CopyFiles_Click(sender, e); e.Handled = true; }
        else if (e.Key == Key.Up && Results.SelectedIndex <= 0) { SearchBox.Focus(); e.Handled = true; }
    }

    private void FocusResult(int index)
    {
        if (index < 0 || index >= _list.Count) return;
        Results.SelectedIndex = index;
        Results.ScrollIntoView(_list.Get(index));
        Results.UpdateLayout();
        if (Results.ItemContainerGenerator.ContainerFromIndex(index) is ListViewItem item) item.Focus();
    }

    // ------------------------------------------------------------------ ações

    private List<ResultItem> Selected() => Results.SelectedItems.Cast<ResultItem>().ToList();

    private void Results_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && FindParent<ListViewItem>(d) != null) Open_Click(sender, e);
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        foreach (var i in Selected().Take(20))
        {
            ShellActions.Open(i.FullPath);
            App.Current.RecordLaunch(i.FullPath);
        }
    }

    private void OpenWith_Click(object sender, RoutedEventArgs e)
    {
        var i = Selected().FirstOrDefault();
        if (i != null) ShellActions.OpenWith(i.FullPath);
    }

    private void Reveal_Click(object sender, RoutedEventArgs e)
    {
        var i = Selected().FirstOrDefault();
        if (i != null) ShellActions.Reveal(i.FullPath);
    }

    private void CopyFiles_Click(object sender, RoutedEventArgs e) => ShellActions.CopyFiles(Selected().Select(i => i.FullPath));
    private void CopyPath_Click(object sender, RoutedEventArgs e) => ShellActions.CopyText(string.Join(Environment.NewLine, Selected().Select(i => i.FullPath)));
    private void CopyName_Click(object sender, RoutedEventArgs e) => ShellActions.CopyText(string.Join(Environment.NewLine, Selected().Select(i => i.Name)));

    private void Properties_Click(object sender, RoutedEventArgs e)
    {
        var i = Selected().FirstOrDefault();
        if (i != null) ShellActions.ShowProperties(i.FullPath);
    }

    private void SearchInFolder_Click(object sender, RoutedEventArgs e)
    {
        var i = Selected().FirstOrDefault();
        if (i == null) return;
        string folder = i.IsDirectory ? i.FullPath : i.Folder;
        SearchBox.Text = $"inpath:\"{folder}\" ";
        SearchBox.Focus();
        SearchBox.CaretIndex = SearchBox.Text.Length;
    }

    // arrastar resultados para o Explorer / outros apps
    private void Results_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(Results);
        _dragArmed = e.OriginalSource is DependencyObject d && FindParent<ListViewItem>(d) != null;
    }

    private void Results_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragArmed || e.LeftButton != MouseButtonState.Pressed) return;
        var pos = e.GetPosition(Results);
        if (Math.Abs(pos.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _dragArmed = false;
        var paths = Selected().Select(i => i.FullPath).ToArray();
        if (paths.Length == 0) return;
        DragDrop.DoDragDrop(Results, new DataObject(DataFormats.FileDrop, paths), DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
    }

    // ------------------------------------------------------------------ menus "mais" e favoritos

    private static MenuItem Item(string header, string glyph, Action action, string? gesture = null, bool enabled = true)
    {
        var m = new MenuItem { Header = header, Tag = glyph, IsEnabled = enabled };
        if (gesture != null) m.InputGestureText = gesture;
        m.Click += (_, _) => action();
        return m;
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = MoreButton, Placement = PlacementMode.Bottom };
        menu.Items.Add(Item("Pesquisa rápida", "", () => App.Current.ShowSpotlight(), App.SpotlightGesture));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Exportar resultados (CSV)…", "", Export, "Ctrl+S"));
        menu.Items.Add(Item("Reindexar tudo", "", () => _ = Manager.RebuildAsync()));
        menu.Items.Add(Item("Reiniciar como administrador", "", () => App.Current.RestartAsAdmin(), enabled: !Manager.IsElevated));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Configurações", "", () => NavSettings.IsChecked = true, "Ctrl+,"));
        menu.Items.Add(Item("Sintaxe de pesquisa", "", () => NavHelp.IsChecked = true, "F1"));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Sair do SearchPC", "", () => App.Current.ExitApp()));
        menu.IsOpen = true;
    }

    private void Bookmarks_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = BookmarkButton, Placement = PlacementMode.Bottom };
        menu.Items.Add(Item("Adicionar pesquisa atual", "", AddBookmark, "Ctrl+D", enabled: SearchBox.Text.Trim().Length > 0));
        if (Settings.Bookmarks.Count > 0)
        {
            menu.Items.Add(new Separator());
            foreach (var b in Settings.Bookmarks)
                menu.Items.Add(Item(b.Replace("_", "__"), "", () => { NavSearch.IsChecked = true; SearchBox.Text = b; SearchBox.Focus(); }));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Limpar favoritos", "", () => { Settings.Bookmarks.Clear(); Settings.Save(); }));
        }
        menu.IsOpen = true;
    }

    private void AddBookmark()
    {
        string q = SearchBox.Text.Trim();
        if (q.Length == 0 || Settings.Bookmarks.Contains(q)) return;
        Settings.Bookmarks.Add(q);
        Settings.Save();
    }

    private void Export()
    {
        var dlg = new SaveFileDialog { Filter = "CSV (*.csv)|*.csv", FileName = "resultados.csv" };
        if (dlg.ShowDialog(this) != true) return;
        var result = _list.Result;
        var sb = new StringBuilder("Nome;Caminho;Tamanho;Modificado\r\n");
        for (int i = 0; i < result.Count; i++)
        {
            var (v, s) = result.Resolve(i);
            sb.Append('"').Append(v.Name(s).Replace("\"", "\"\"")).Append("\";\"")
              .Append(v.GetParentPath(s).Replace("\"", "\"\"")).Append("\";")
              .Append(v.IsDirectory(s) ? "" : v.Size(s).ToString()).Append(';')
              .Append(ShellActions.FormatDate(v.ModifiedTime(s))).Append("\r\n");
        }
        File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
    }

    private void OpenSpotlight_Click(object sender, RoutedEventArgs e) => App.Current.ShowSpotlight();

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (App.IsExiting) return;
        e.Cancel = true; // fechar a janela mantém o SearchPC na bandeja, como o Everything
        Hide();
    }

    // ------------------------------------------------------------------ utilitários visuais

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        int n = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T t) yield return t;
            foreach (var c in FindVisualChildren<T>(child)) yield return c;
        }
    }

    private static T? FindParent<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null && d is not T)
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as T;
    }
}
