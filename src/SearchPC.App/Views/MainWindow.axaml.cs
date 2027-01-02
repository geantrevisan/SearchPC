using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using SearchPC.App.Controls;
using SearchPC.App.Platform;
using SearchPC.App.Services;
using SearchPC.App.ViewModels;
using SearchPC.Core;
using SearchPC.Core.Search;

namespace SearchPC.App.Views;

public partial class MainWindow : Window
{
    private static readonly (string Label, Symbol Icon, string Filter)[] Filters =
    {
        ("Tudo", Symbol.Grid, ""),
        ("Pastas", Symbol.Folder, "folder:"),
        ("Documentos", Symbol.DocumentText, "doc:"),
        ("Imagens", Symbol.Image, "pic:"),
        ("Áudio", Symbol.MusicNote2, "audio:"),
        ("Vídeos", Symbol.Video, "video:"),
        ("Compactados", Symbol.FolderZip, "zip:"),
        ("Executáveis", Symbol.Apps, "exe:"),
        ("Código", Symbol.Code, "code:"),
        ("Hoje", Symbol.CalendarToday, "dm:today"),
        ("Grandes", Symbol.ArrowMaximize, "size:>100mb"),
    };

    private static readonly (string Title, SortKey Key, bool AlignRight)[] Columns =
    {
        ("Nome", SortKey.Name, false), ("Caminho", SortKey.Path, false), ("Tamanho", SortKey.Size, true),
        ("Tipo", SortKey.Extension, false), ("Modificado", SortKey.DateModified, false),
    };

    private readonly ResultList _list = new();
    private readonly DispatcherTimer _refreshTimer;
    private readonly List<TextBlock> _headerTitles = new();
    private CancellationTokenSource? _cts;
    private int _searchSeq;
    private int _filterIndex;
    private SortKey _sort = SortKey.Name;
    private bool _descending;
    private volatile bool _indexDirty;
    private long _nextRefresh; // Environment.TickCount64
    private ScrollViewer? _resultsScroll;
    private PointerPressedEventArgs? _dragPress;
    private Point _dragStart;
    private bool _loaded;
    private SettingsPage? _settingsPage;
    private SyntaxPage? _syntaxPage;

    private static IndexManager Manager => App.Manager;
    private static AppSettings Settings => App.Settings;

    public MainWindow()
    {
        InitializeComponent();
        SetupChrome();
        Results.ItemsSource = _list;
        BuildHeader();
        BuildFilterChips();

        MatchCaseToggle.IsChecked = Settings.MatchCase;
        WholeWordToggle.IsChecked = Settings.WholeWord;
        MatchPathToggle.IsChecked = Settings.MatchPath;
        DiacriticsToggle.IsChecked = Settings.MatchDiacritics;
        RegexToggle.IsChecked = Settings.Regex;

        OpenWithItem.IsVisible = ShellActions.CanOpenWith;
        PropertiesItem.IsVisible = ShellActions.CanShowProperties;
        RevealItem.Header = $"Mostrar no {ShellActions.FileManagerName}";

        SearchBox.TextChanged += SearchBox_TextChanged;
        SearchBox.GotFocus += (_, _) => SearchCard.BindResource(Border.BorderBrushProperty, "Brush.Accent");
        SearchBox.LostFocus += (_, _) => SearchCard.BindResource(Border.BorderBrushProperty, "Brush.ControlStroke");
        SearchBox.AddHandler(KeyDownEvent, SearchBox_KeyDown, RoutingStrategies.Tunnel);
        Results.AddHandler(KeyDownEvent, Results_KeyDown, RoutingStrategies.Tunnel);
        Results.AddHandler(PointerPressedEvent, Results_PointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        Results.AddHandler(PointerMovedEvent, Results_PointerMoved, RoutingStrategies.Tunnel);
        Results.DoubleTapped += Results_DoubleTapped;
        AddHandler(KeyDownEvent, Window_KeyDown, RoutingStrategies.Tunnel);

        Manager.Index.Changed += (_, _) => _indexDirty = true;
        Manager.StatusChanged += s => Dispatcher.UIThread.Post(() => UpdateStatus(s));
        ThemeManager.Changed += () => Dispatcher.UIThread.Post(ApplyBackdrop);

        // resultados ao vivo: reaplica a pesquisa quando o índice muda (no máximo 1x/s)
        _refreshTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) =>
        {
            if (_indexDirty && IsVisible && SearchView.IsVisible && WindowState != WindowState.Minimized && Environment.TickCount64 >= _nextRefresh)
            {
                _indexDirty = false;
                RunSearch(preserveScroll: true);
            }
        });
        _refreshTimer.Start();

        Opened += (_, _) =>
        {
            if (_loaded) return;
            _loaded = true;
            ApplyBackdrop();
            UpdateStatus(Manager.Status);
            RunSearch();
        };
    }

    // ------------------------------------------------------------------ janela / tema

    /// <summary>Barra de título integrada no Windows e no macOS; no Linux fica a do gerenciador de janelas.</summary>
    private void SetupChrome()
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            ExtendClientAreaToDecorationsHint = true;
            ExtendClientAreaTitleBarHeightHint = 44;
            // só os botões da janela: o nome e o ícone já estão na nossa barra (senão o título aparece duplicado)
            var buttons = Avalonia.Controls.Chrome.TitleBarDecorations.MinimizeButton | Avalonia.Controls.Chrome.TitleBarDecorations.MaximizeButton
                          | Avalonia.Controls.Chrome.TitleBarDecorations.CloseButton;
            // no Windows o botão de tela cheia seria um quarto botão, em cima do botão de tema
            if (OperatingSystem.IsMacOS()) buttons |= Avalonia.Controls.Chrome.TitleBarDecorations.FullScreenButton;
            Avalonia.Controls.Chrome.WindowDrawnDecorations.SetTitleBarDecorations(this, buttons);
            if (OperatingSystem.IsWindows()) ThemeButton.Margin = new Thickness(0, 0, 3 * 46 + 16, 0); // 3 botões nativos de 46px + folga
            else TitleContent.Margin = new Thickness(80, 0, 0, 0); // depois dos "semáforos" do macOS
            TitleBar.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
                if (e.ClickCount == 2) WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                else BeginMoveDrag(e);
            };
        }
        else
        {
            Root.RowDefinitions[0].Height = new GridLength(40);
        }
    }

    public void ApplyBackdrop()
    {
        TransparencyLevelHint = Settings.WindowBackdrop switch
        {
            BackdropKind.Mica => new[] { WindowTransparencyLevel.Mica, WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.None },
            BackdropKind.Acrylic => new[] { WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.None },
            _ => new[] { WindowTransparencyLevel.None },
        };
        UpdateBackdropVisuals();
        ThemeIcon.Symbol = ThemeManager.IsDark ? Symbol.WeatherSunny : Symbol.WeatherMoon;
    }

    /// <summary>
    /// Deixa o fundo transparente quando o sistema entrega Mica/acrílico. O nível real só é conhecido
    /// depois que o sistema aplica o efeito, por isso também roda quando ActualTransparencyLevel muda.
    /// </summary>
    private void UpdateBackdropVisuals()
    {
        bool transparent = ActualTransparencyLevel != WindowTransparencyLevel.None;
        Background = transparent ? Brushes.Transparent : null;
        // Mica já é tingida pelo sistema; no acrílico, só um véu leve da cor do tema por cima do vidro
        Backdrop.Opacity = transparent ? (ActualTransparencyLevel == WindowTransparencyLevel.Mica ? 0.0 : 0.6 * ThemeManager.GlassTint) : 1.0;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ActualTransparencyLevelProperty) UpdateBackdropVisuals();
    }

    private void ThemeToggle_Click(object? sender, RoutedEventArgs e)
    {
        Settings.Theme = ThemeManager.IsDark ? ThemeMode.Light : ThemeMode.Dark;
        App.Current?.ApplySettings();
        _settingsPage?.Reload();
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
            FocusSearch();
        }
        if (_indexDirty) { _indexDirty = false; RunSearch(); }
    }

    /// <summary>Abre uma página pelo nome ("search", "settings", "syntax").</summary>
    public void ShowPage(string page)
    {
        (page switch { "settings" => NavSettings, "syntax" => NavHelp, _ => NavSearch }).IsChecked = true;
    }

    private void FocusSearch() => Dispatcher.UIThread.Post(() => { SearchBox.Focus(); SearchBox.SelectAll(); }, DispatcherPriority.Input);

    private void Nav_Checked(object? sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { IsChecked: true } rb) return;
        SearchView.IsVisible = rb == NavSearch;
        PageHost.IsVisible = rb != NavSearch;
        if (rb == NavSettings)
        {
            _settingsPage ??= new SettingsPage();
            _settingsPage.Reload();
            PageHost.Content = _settingsPage;
        }
        else if (rb == NavHelp)
        {
            _syntaxPage ??= new SyntaxPage();
            PageHost.Content = _syntaxPage;
        }
        else
        {
            PageHost.Content = null;
            FocusSearch();
        }
    }

    private void BuildFilterChips()
    {
        for (int i = 0; i < Filters.Length; i++)
        {
            var (label, icon, _) = Filters[i];
            int index = i;
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(new SymbolIcon { Symbol = icon, FontSize = 14, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center });
            panel.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
            var chip = new RadioButton { GroupName = "Filters", Classes = { "chip" }, Content = panel, IsChecked = i == 0 };
            chip.IsCheckedChanged += (_, _) =>
            {
                if (chip.IsChecked != true) return;
                _filterIndex = index;
                if (_loaded) RunSearch();
            };
            FilterChips.Children.Add(chip);
        }
    }

    /// <summary>Cabeçalho: clique ordena; a alça na borda direita redimensiona a coluna.</summary>
    private void BuildHeader()
    {
        var layout = ColumnLayout.Results;
        for (int i = 0; i < Columns.Length; i++)
        {
            var (title, key, right) = Columns[i];
            int index = i;
            var text = new TextBlock { Text = title, FontSize = 12 }.BindResource(TextBlock.ForegroundProperty, "Brush.TextSecondary");
            _headerTitles.Add(text);
            var button = new Button
            {
                Classes = { "subtle" },
                Content = text,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                HorizontalContentAlignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                VerticalContentAlignment = VerticalAlignment.Center,
                Padding = right ? new Thickness(8, 0, 14, 0) : new Thickness(8, 0),
                CornerRadius = new CornerRadius(4),
            };
            button.Click += (_, _) => SortBy(key);
            var cell = new Grid();
            cell.Children.Add(button);
            if (!double.IsNaN(layout[i]))
            {
                var grip = new Thumb
                {
                    Width = 7,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Background = Brushes.Transparent,
                    Cursor = new Cursor(StandardCursorType.SizeWestEast),
                    Template = new Avalonia.Controls.Templates.FuncControlTemplate<Thumb>((_, _) =>
                        new Border { Background = Brushes.Transparent, Child = new Border { Width = 1, Margin = new Thickness(0, 9), HorizontalAlignment = HorizontalAlignment.Center, }.BindResource(Border.BackgroundProperty, "Brush.Divider") }),
                };
                double start = 0;
                grip.DragStarted += (_, _) => start = layout[index];
                grip.DragDelta += (_, e) => { start += e.Vector.X; layout.Resize(index, start); };
                cell.Children.Add(grip);
            }
            Header.Children.Add(cell);
        }
        UpdateSortGlyphs();
    }

    private void SortBy(SortKey key)
    {
        if (key == _sort) _descending = !_descending;
        else
        {
            _sort = key;
            _descending = key is SortKey.Size or SortKey.DateModified or SortKey.DateCreated;
        }
        UpdateSortGlyphs();
        RunSearch();
    }

    private void UpdateSortGlyphs()
    {
        for (int i = 0; i < Columns.Length; i++)
            _headerTitles[i].Text = Columns[i].Key == _sort ? Columns[i].Title + (_descending ? "  ↓" : "  ↑") : Columns[i].Title;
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
            Query = SearchBox.Text ?? "",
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

    private ScrollViewer? ResultsScroll => _resultsScroll ??= Results.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();

    private void ApplyResult(SearchResult result, bool preserveScroll)
    {
        // pesquisas pesadas (regex, milhões de itens) se repetem mais devagar: no máximo ~10% do tempo
        _nextRefresh = Environment.TickCount64 + (long)(result.Elapsed.TotalMilliseconds * 10);
        CountText.Text = result.Count == 1 ? "1 objeto" : $"{result.Count:N0} objetos";
        TimingText.Text = $"{result.Elapsed.TotalMilliseconds:0} ms  ·  {Manager.Index.TotalCount:N0} indexados";
        UpdateEmptyState(result.Count);
        if (preserveScroll && _list.TryUpdate(result)) return;

        var sv = ResultsScroll;
        var offset = sv?.Offset ?? default;
        var selectedPaths = preserveScroll
            ? Results.SelectedItems?.OfType<ResultItem>().Select(i => i.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        _list.Reset(result);

        if (preserveScroll && sv != null)
        {
            Dispatcher.UIThread.Post(() =>
            {
                sv.Offset = offset;
                if (selectedPaths is { Count: > 0 })
                {
                    double row = this.TryFindResource("RowHeight", out var rh) && rh is double d ? d : 36.0;
                    int first = (int)(offset.Y / row);
                    int start = Math.Max(0, first - 50), end = Math.Min(_list.Count, first + 200);
                    for (int i = start; i < end; i++)
                        if (selectedPaths.Contains(_list.Get(i).FullPath)) Results.Selection.Select(i);
                }
            }, DispatcherPriority.Loaded);
        }
        else if (_list.Count > 0 && sv != null)
        {
            sv.Offset = default;
        }
    }

    private void UpdateEmptyState(int count)
    {
        if (count > 0) { EmptyState.IsVisible = false; return; }
        EmptyState.IsVisible = true;
        if (Manager.Index.TotalCount == 0)
        {
            EmptyGlyph.Symbol = Symbol.ArrowSync;
            EmptyTitle.Text = "Indexando seus arquivos…";
            EmptyHint.Text = Manager.IsElevated && OperatingSystem.IsWindows()
                ? "Lendo a MFT do NTFS. Isso leva só alguns segundos."
                : OperatingSystem.IsWindows()
                    ? "No modo varredura a primeira indexação pode levar alguns minutos. Em Ajustes → Indexação você pode reiniciar como administrador para o modo NTFS instantâneo."
                    : "A primeira indexação percorre o disco e pode levar alguns minutos. Depois o SearchPC só acompanha as alterações.";
        }
        else
        {
            EmptyGlyph.Symbol = Symbol.Search;
            EmptyTitle.Text = "Nenhum resultado";
            EmptyHint.Text = "Tente outro termo, remova o filtro ou use curingas (*.pdf). Pressione F1 para ver a sintaxe completa.";
        }
    }

    private void UpdateStatus(string status)
    {
        BusyBar.IsVisible = Manager.IsBusy || !string.IsNullOrEmpty(status);
        bool ntfs = Manager.IsElevated && OperatingSystem.IsWindows();
        StatusText.Text = string.IsNullOrEmpty(status)
            ? (ntfs ? "Monitorando alterações em tempo real" : "Monitorando alterações (modo varredura)")
            : status;
        ModeBadgeText.Text = ntfs ? "NTFS · tempo real" : "Varredura";
        if (!string.IsNullOrEmpty(status) && _list.Count == 0) _indexDirty = true;
    }

    private void SearchBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        ClearButton.IsVisible = !string.IsNullOrEmpty(SearchBox.Text);
        if (_loaded) RunSearch();
    }

    private void Clear_Click(object? sender, RoutedEventArgs e)
    {
        SearchBox.Text = "";
        SearchBox.Focus();
    }

    private void Option_Click(object? sender, RoutedEventArgs e)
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

    // ------------------------------------------------------------------ teclado

    private static bool IsCtrl(KeyModifiers m) => m == (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control);

    private void Window_KeyDown(object? sender, KeyEventArgs e)
    {
        var mods = e.KeyModifiers;
        if (e.Key == Key.Escape)
        {
            if (NavSearch.IsChecked != true) NavSearch.IsChecked = true;
            else if (!string.IsNullOrEmpty(SearchBox.Text) && SearchBox.IsFocused) SearchBox.Text = "";
            else Hide();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F1) { NavHelp.IsChecked = true; e.Handled = true; return; }
        if (e.Key == Key.F5) { RunSearch(); e.Handled = true; return; }
        if (IsCtrl(mods))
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
                case Key.F: case Key.L: NavSearch.IsChecked = true; FocusSearch(); e.Handled = true; break;
                case Key.D: AddBookmark(); e.Handled = true; break;
                case Key.S: Export(); e.Handled = true; break;
                case Key.OemComma: NavSettings.IsChecked = true; e.Handled = true; break;
            }
        }
    }

    private void SearchBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (_list.Count == 0) return;
        switch (e.Key)
        {
            case Key.Down:
            case Key.PageDown:
                FocusResult(Math.Max(0, Results.SelectedIndex));
                e.Handled = true;
                break;
            case Key.Enter:
                if (Results.SelectedIndex < 0) Results.SelectedIndex = 0;
                if (IsCtrl(e.KeyModifiers)) Reveal_Click(sender, e); else Open_Click(sender, e);
                e.Handled = true;
                break;
        }
    }

    private void Results_KeyDown(object? sender, KeyEventArgs e)
    {
        var mods = e.KeyModifiers;
        if (e.Key == Key.Enter && mods == KeyModifiers.Alt) { Properties_Click(sender, e); e.Handled = true; return; }
        if (e.Key == Key.Enter)
        {
            if (IsCtrl(mods)) Reveal_Click(sender, e); else Open_Click(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.C && mods == ((OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control) | KeyModifiers.Shift)) { CopyPath_Click(sender, e); e.Handled = true; }
        else if (e.Key == Key.C && IsCtrl(mods)) { CopyFiles_Click(sender, e); e.Handled = true; }
        else if (e.Key == Key.Up && Results.SelectedIndex <= 0) { SearchBox.Focus(); e.Handled = true; }
    }

    private void FocusResult(int index)
    {
        if (index < 0 || index >= _list.Count) return;
        Results.SelectedIndex = index;
        Results.ScrollIntoView(index);
        Dispatcher.UIThread.Post(() => Results.ContainerFromIndex(index)?.Focus(), DispatcherPriority.Loaded);
    }

    // ------------------------------------------------------------------ ações

    private List<ResultItem> Selected() => Results.SelectedItems?.OfType<ResultItem>().ToList() ?? new();

    private void Results_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Visual v && v.FindAncestorOfType<ListBoxItem>(includeSelf: true) != null) Open_Click(sender, e);
    }

    private void Open_Click(object? sender, RoutedEventArgs e)
    {
        foreach (var i in Selected().Take(20))
        {
            ShellActions.Open(i.FullPath);
            App.Current?.RecordLaunch(i.FullPath);
        }
    }

    private void OpenWith_Click(object? sender, RoutedEventArgs e)
    {
        var i = Selected().FirstOrDefault();
        if (i != null) ShellActions.OpenWith(i.FullPath);
    }

    private void Reveal_Click(object? sender, RoutedEventArgs e)
    {
        var i = Selected().FirstOrDefault();
        if (i != null) ShellActions.Reveal(i.FullPath);
    }

    private void CopyFiles_Click(object? sender, RoutedEventArgs e) => ShellActions.CopyFiles(Selected().Select(i => i.FullPath));
    private void CopyPath_Click(object? sender, RoutedEventArgs e) => ShellActions.CopyText(string.Join(Environment.NewLine, Selected().Select(i => i.FullPath)));
    private void CopyName_Click(object? sender, RoutedEventArgs e) => ShellActions.CopyText(string.Join(Environment.NewLine, Selected().Select(i => i.Name)));

    private void Properties_Click(object? sender, RoutedEventArgs e)
    {
        var i = Selected().FirstOrDefault();
        if (i != null) ShellActions.ShowProperties(i.FullPath);
    }

    private void SearchInFolder_Click(object? sender, RoutedEventArgs e)
    {
        var i = Selected().FirstOrDefault();
        if (i == null) return;
        string folder = i.IsDirectory ? i.FullPath : i.Folder;
        SearchBox.Text = $"inpath:\"{folder}\" ";
        SearchBox.Focus();
        SearchBox.CaretIndex = SearchBox.Text.Length;
    }

    // arrastar resultados para o gerenciador de arquivos / outros apps
    private void Results_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        bool onItem = e.Source is Visual v && v.FindAncestorOfType<ListBoxItem>(includeSelf: true) != null;
        _dragPress = onItem && e.GetCurrentPoint(Results).Properties.IsLeftButtonPressed ? e : null;
        _dragStart = e.GetPosition(Results);
    }

    private async void Results_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragPress == null || !e.GetCurrentPoint(Results).Properties.IsLeftButtonPressed) return;
        var pos = e.GetPosition(Results);
        if (Math.Abs(pos.X - _dragStart.X) < 6 && Math.Abs(pos.Y - _dragStart.Y) < 6) return;
        var press = _dragPress;
        _dragPress = null;
        var paths = Selected().Select(i => i.FullPath).Take(500).ToArray();
        if (paths.Length == 0) return;
        try
        {
            var items = await ShellActions.ToStorageItems(this, paths);
            if (items.Count == 0) return;
            var data = new DataTransfer();
            foreach (var item in items) data.Add(DataTransferItem.CreateFile(item));
            await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
        }
        catch (Exception ex) { Log.Error("Arrastar", ex); }
    }

    // ------------------------------------------------------------------ menus "mais" e favoritos

    private static MenuItem Item(string header, Symbol icon, Action action, string? gesture = null, bool enabled = true)
    {
        var m = new MenuItem { Header = header, Icon = new SymbolIcon { Symbol = icon }, IsEnabled = enabled };
        if (gesture != null)
            try { m.InputGesture = KeyGesture.Parse(gesture); } catch { /* atalho não representável */ }
        m.Click += (_, _) => action();
        return m;
    }

    private void More_Click(object? sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        menu.Items.Add(Item("Pesquisa rápida", Symbol.Flash, () => App.Current?.ShowSpotlight(), string.IsNullOrEmpty(App.SpotlightGesture) ? null : App.SpotlightGesture));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Exportar resultados (CSV)…", Symbol.ArrowExport, Export, "Ctrl+S"));
        menu.Items.Add(Item("Reindexar tudo", Symbol.ArrowSync, () => _ = Manager.RebuildAsync()));
        if (OperatingSystem.IsWindows())
            menu.Items.Add(Item("Reiniciar como administrador", Symbol.Shield, () => App.Current?.RestartAsAdmin(), enabled: !Manager.IsElevated));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Configurações", Symbol.Settings, () => NavSettings.IsChecked = true, "Ctrl+OemComma"));
        menu.Items.Add(Item("Sintaxe de pesquisa", Symbol.BookQuestionMark, () => NavHelp.IsChecked = true, "F1"));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Sair do SearchPC", Symbol.Power, () => App.Current?.ExitApp()));
        menu.ShowAt(MoreButton);
    }

    private void Bookmarks_Click(object? sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        menu.Items.Add(Item("Adicionar pesquisa atual", Symbol.StarAdd, AddBookmark, "Ctrl+D", enabled: (SearchBox.Text ?? "").Trim().Length > 0));
        if (Settings.Bookmarks.Count > 0)
        {
            menu.Items.Add(new Separator());
            foreach (var b in Settings.Bookmarks)
                menu.Items.Add(Item(b, Symbol.Star, () => { NavSearch.IsChecked = true; SearchBox.Text = b; SearchBox.Focus(); }));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Limpar favoritos", Symbol.Delete, () => { Settings.Bookmarks.Clear(); Settings.Save(); }));
        }
        menu.ShowAt(BookmarkButton);
    }

    private void AddBookmark()
    {
        string q = (SearchBox.Text ?? "").Trim();
        if (q.Length == 0 || Settings.Bookmarks.Contains(q)) return;
        Settings.Bookmarks.Add(q);
        Settings.Save();
    }

    private async void Export()
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Exportar resultados",
            SuggestedFileName = "resultados.csv",
            DefaultExtension = "csv",
            FileTypeChoices = new[] { new FilePickerFileType("CSV") { Patterns = new[] { "*.csv" } } },
        });
        if (file == null) return;
        var result = _list.Result;
        try
        {
            await using var stream = await file.OpenWriteAsync();
            await using var w = new StreamWriter(stream, new UTF8Encoding(true));
            await w.WriteAsync("Nome;Caminho;Tamanho;Modificado\r\n");
            var sb = new StringBuilder();
            for (int i = 0; i < result.Count; i++)
            {
                var (v, s) = result.Resolve(i);
                sb.Append('"').Append(v.Name(s).Replace("\"", "\"\"")).Append("\";\"")
                  .Append(v.GetParentPath(s).Replace("\"", "\"\"")).Append("\";")
                  .Append(v.IsDirectory(s) ? "" : v.Size(s).ToString()).Append(';')
                  .Append(ShellActions.FormatDate(v.ModifiedTime(s))).Append("\r\n");
                if (sb.Length > 1 << 16) { await w.WriteAsync(sb.ToString()); sb.Clear(); }
            }
            await w.WriteAsync(sb.ToString());
        }
        catch (Exception ex) { Dialogs.Error("Não foi possível exportar:\n" + ex.Message); }
    }

    private void OpenSpotlight_Click(object? sender, RoutedEventArgs e) => App.Current?.ShowSpotlight();

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (App.IsExiting) return;
        e.Cancel = true; // fechar a janela mantém o SearchPC na bandeja, como o Everything
        Hide();
        // libera páginas pesadas enquanto a janela está escondida
        PageHost.Content = null;
        _settingsPage = null;
        _syntaxPage = null;
        NavSearch.IsChecked = true;
    }
}
