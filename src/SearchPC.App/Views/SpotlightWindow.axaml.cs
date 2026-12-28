using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using FluentIcons.Common;
using SearchPC.App.Controls;
using SearchPC.App.Platform;
using SearchPC.App.Services;
using SearchPC.Core;
using SearchPC.Core.Indexing;
using SearchPC.Core.Search;

namespace SearchPC.App.Views;

public enum SpotlightRowKind { Header, File, Calculator, Web }

/// <summary>Linha do painel Spotlight.</summary>
public sealed class SpotlightRow
{
    public SpotlightRowKind Kind { get; init; }
    public bool IsHeader => Kind == SpotlightRowKind.Header;
    public string Header { get; init; } = "";
    public RankedHit? Hit { get; init; }
    public string? Path { get; init; }          // para "Recentes" (fora do índice)
    public string Name { get; init; } = "";
    public string KindText { get; init; } = "";
    public Symbol Glyph { get; init; }
    public bool HasGlyph => Kind is SpotlightRowKind.Calculator or SpotlightRowKind.Web;
    public bool IsDirectory { get; init; }
    public IImage? Icon { get; set; }
    public string Shortcut { get; set; } = "";
    public double CalcValue { get; init; }
    public double RowHeight => Kind == SpotlightRowKind.Calculator ? 52 : 36;
    public double NameSize => Kind == SpotlightRowKind.Calculator ? 22 : 14;
    public double MaxNameWidth { get; set; } = 260;

    public string? FullPath => Hit?.FullPath ?? Path;
    /// <summary>Identifica a linha entre uma atualização e outra.</summary>
    public string Key => $"{Kind}|{Header}|{Name}|{FullPath}";
}

/// <summary>
/// Pesquisa rápida no estilo Spotlight do macOS: barra flutuante com vidro (acrílico no Windows/macOS),
/// melhores resultados agrupados por tipo, calculadora, pesquisa na web, recentes, aprendizado com o uso
/// e pré-visualização. Todas as opções vêm de <see cref="SpotlightSettings"/>.
/// </summary>
public partial class SpotlightWindow : Window
{
    private CancellationTokenSource? _cts;
    private int _seq;
    private CancellationTokenSource? _previewCts;
    private List<SpotlightRow> _rows = new();
    private bool _drawnCard;   // cantos e sombra desenhados por nós (sem vidro do sistema)
    private volatile bool _indexDirty;
    private readonly DispatcherTimer _refreshTimer;

    private static SpotlightSettings Opt => App.Settings.Spotlight;
    private static string Mod => OperatingSystem.IsMacOS() ? "⌘" : "Ctrl+";

    public SpotlightWindow()
    {
        InitializeComponent();
        SetupChrome();
        Query.TextChanged += (_, _) => Search();
        HitList.SelectionChanged += List_SelectionChanged;
        HitList.DoubleTapped += (_, _) => OpenRow(Current, reveal: false);
        HitList.ContainerPrepared += (_, e) => e.Container.IsEnabled = e.Container.DataContext is SpotlightRow { IsHeader: false };
        AddHandler(KeyDownEvent, Window_KeyDown, RoutingStrategies.Tunnel);
        Deactivated += (_, _) => { if (IsVisible && !App.SnapshotMode) HideNow(); };
        // índice mudou (ex.: terminou de carregar) com o painel aberto: refaz a pesquisa, no máximo 1x/s
        App.Manager.Index.Changed += (_, _) => _indexDirty = true;
        _refreshTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) =>
        {
            if (!_indexDirty || !IsVisible || string.IsNullOrWhiteSpace(Query.Text)) return;
            _indexDirty = false;
            Search(refresh: true);
        });
        Opened += (_, _) => _refreshTimer.Start();
        Closed += (_, _) => _refreshTimer.Stop();
        Hint.Text = $"↵ Abrir     {Mod}↵ Mostrar na pasta     {Mod}C Copiar caminho     Tab Abrir no SearchPC";
        ApplyLayout();
    }

    /// <summary>
    /// Vidro do sistema (Windows 11 / macOS): janela sem barra de título, com cantos e sombra do sistema.
    /// Sem vidro (Linux, "Sólido"): janela transparente e o cartão arredondado com sombra é desenhado aqui.
    /// </summary>
    private void SetupChrome()
    {
        bool glass = Opt.Backdrop != BackdropKind.Solid && (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS());
        if (glass)
        {
            WindowDecorations = WindowDecorations.BorderOnly;
            ExtendClientAreaToDecorationsHint = true;
            ExtendClientAreaTitleBarHeightHint = 0;
            TransparencyLevelHint = Opt.Backdrop == BackdropKind.Mica
                ? new[] { WindowTransparencyLevel.Mica, WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.None }
                : new[] { WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Mica, WindowTransparencyLevel.None };
        }
        else
        {
            WindowDecorations = WindowDecorations.None;
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent, WindowTransparencyLevel.None };
        }
        Opened += (_, _) => UpdateCard();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ActualTransparencyLevelProperty && IsVisible) UpdateCard();
    }

    /// <summary>Ajusta o cartão ao que o sistema realmente entregou (sem compositor no Linux não há transparência).</summary>
    private void UpdateCard()
    {
        var level = ActualTransparencyLevel;
        bool glass = level == WindowTransparencyLevel.AcrylicBlur || level == WindowTransparencyLevel.Mica || level == WindowTransparencyLevel.Blur;
        bool transparent = level == WindowTransparencyLevel.Transparent;
        _drawnCard = transparent;
        Card.Margin = transparent ? new Thickness(26) : default;
        Card.CornerRadius = transparent ? new CornerRadius(14) : default;
        Card.BorderThickness = transparent ? new Thickness(1) : default;
        Card.BoxShadow = transparent ? BoxShadows.Parse("0 10 34 0 #59000000") : default;
        Card.BindResource(Border.BackgroundProperty, glass ? "Brush.SpotTint" : "Brush.SpotSolid");
        Card.BindResource(Border.BorderBrushProperty, "Brush.CardStroke");
        ApplyLayout();
    }

    /// <summary>Largura da lista/pré-visualização conforme o tamanho escolhido.</summary>
    private void ApplyLayout()
    {
        (double list, double preview, double height) = Opt.Size switch
        {
            SpotlightSize.Compact => (360.0, 270.0, 360.0),
            SpotlightSize.Wide => (540.0, 400.0, 500.0),
            _ => (430.0, 330.0, 430.0),
        };
        if (!Opt.ShowPreview) { list += preview; preview = 0; }
        ResultsGrid.ColumnDefinitions[0].Width = new GridLength(list);
        ResultsGrid.ColumnDefinitions[1].Width = new GridLength(preview);
        PreviewPane.IsVisible = preview > 0;
        ResultsGrid.Height = height;
        Width = list + preview + (_drawnCard ? 52 : 0);
    }

    // ------------------------------------------------------------------ mostrar / esconder

    public void ShowAndFocus(string? query = null)
    {
        if (query != null) Query.Text = query;
        ApplyLayout();
        var screen = ScreenUnderCursor();
        if (screen != null)
        {
            var area = screen.WorkingArea;
            double scale = screen.Scaling;
            double expected = (62 + ResultsGrid.Height + 36 + (_drawnCard ? 52 : 0)) * scale;
            int x = area.X + (int)((area.Width - Width * scale) / 2);
            int y = Opt.Position == SpotlightPosition.Center
                ? area.Y + (int)Math.Max(0, (area.Height - expected) / 2)
                : area.Y + (int)(area.Height * 0.2);
            Position = new PixelPoint(x, y);
        }

        Body.Opacity = Opt.Animations ? 0 : 1;
        Show();
        Activate();
        Dispatcher.UIThread.Post(() =>
        {
            Body.Opacity = 1;
            Query.Focus();
            Query.SelectAll();
        }, DispatcherPriority.Input);
        Search();
    }

    public void HideNow()
    {
        _previewCts?.Cancel();
        Hide();
    }

    private Avalonia.Platform.Screen? ScreenUnderCursor()
    {
        if (OperatingSystem.IsWindows() && GetCursorPos(out var p))
            return Screens.ScreenFromPoint(new PixelPoint(p.X, p.Y)) ?? Screens.Primary;
        return Screens.Primary ?? Screens.All.FirstOrDefault();
    }

    // ------------------------------------------------------------------ pesquisa

    /// <param name="refresh">Mesma pesquisa de novo porque o índice mudou: mantém o item selecionado.</param>
    private void Search(bool refresh = false)
    {
        _cts?.Cancel();
        string text = (Query.Text ?? "").Trim();
        int seq = ++_seq;

        if (text.Length == 0)
        {
            ShowRecents();
            return;
        }

        var rows = new List<SpotlightRow>();
        if (Opt.Calculator && Calculator.TryEvaluate(text, out double value))
        {
            rows.Add(new SpotlightRow
            {
                Kind = SpotlightRowKind.Calculator,
                Name = "= " + Calculator.Format(value),
                KindText = "Calculadora",
                Glyph = Symbol.Calculator,
                CalcValue = value,
            });
        }

        var cts = _cts = new CancellationTokenSource();
        var rankOptions = BuildRankOptions();
        int max = Math.Clamp(Opt.MaxResults, 4, 50);
        Task.Run(() =>
        {
            var result = SearchEngine.Search(App.Manager.Index, new SearchRequest { Query = text }, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            var hits = Ranker.Rank(result, max, rankOptions, cts.Token);
            // ícones carregados aqui, fora da thread de UI
            var icons = hits.Select(h => !h.IsDirectory && FileIcons.HasOwnIcon(h.Name)
                ? FileIcons.ForFile(h.FullPath, large: true) ?? FileIcons.ForType(h.Name, false, large: true)
                : FileIcons.ForType(h.Name, h.IsDirectory, large: true)).ToList();
            return (result, hits, icons);
        }, cts.Token).ContinueWith(t =>
        {
            if (seq != _seq || t.IsCanceled) return;
            if (t.IsFaulted) { ShowRows(rows, text, null, refresh); return; }
            ShowRows(rows, text, t.Result.result, refresh, t.Result.hits, t.Result.icons);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private RankOptions BuildRankOptions()
    {
        IReadOnlySet<FileCategory>? cats = null;
        if (Opt.Categories.Count > 0)
            cats = Opt.Categories.Select(c => Enum.TryParse<FileCategory>(c, out var v) ? v : (FileCategory?)null)
                                 .Where(v => v != null).Select(v => v!.Value).ToHashSet();

        Func<VolumeIndex, int, double>? boost = null;
        if (Opt.LearnFromUsage && App.Settings.LaunchCounts.Count > 0)
        {
            var counts = new Dictionary<string, int>(App.Settings.LaunchCounts, StringComparer.OrdinalIgnoreCase);
            var names = counts.Keys.Select(System.IO.Path.GetFileName).Where(n => !string.IsNullOrEmpty(n)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            boost = (v, s) => names.Contains(v.Name(s)) && counts.TryGetValue(v.GetFullPath(s), out int n) ? Math.Min(n, 10) * 90 : 0;
        }

        return new RankOptions
        {
            PrioritizeApps = Opt.PrioritizeApps,
            IncludeHidden = Opt.ShowHiddenFiles,
            ExcludeSystemFolders = Opt.HideSystemFolders,
            Categories = cats,
            Boost = boost,
        };
    }

    private void ShowRows(List<SpotlightRow> extra, string text, SearchResult? result, bool refresh, List<RankedHit>? hits = null, List<IImage?>? icons = null)
    {
        var rows = new List<SpotlightRow>(extra);
        hits ??= new List<RankedHit>();
        IImage? IconOf(int i) => icons != null && i < icons.Count ? icons[i] : null;

        if (hits.Count > 0)
        {
            rows.Add(new SpotlightRow { Kind = SpotlightRowKind.Header, Header = "Melhor resultado" });
            rows.Add(MakeRow(hits[0], IconOf(0)));
            foreach (var group in hits.Select((h, i) => (h, i)).Skip(1).GroupBy(x => x.h.Category))
            {
                rows.Add(new SpotlightRow { Kind = SpotlightRowKind.Header, Header = FileTypes.CategoryLabel(group.Key) });
                rows.AddRange(group.Select(x => MakeRow(x.h, IconOf(x.i))));
            }
        }

        if (Opt.WebSearch)
        {
            rows.Add(new SpotlightRow { Kind = SpotlightRowKind.Header, Header = "Web" });
            rows.Add(new SpotlightRow
            {
                Kind = SpotlightRowKind.Web,
                Name = $"Pesquisar “{text}”",
                KindText = $"— {Opt.SearchEngine}",
                Glyph = Symbol.Globe,
            });
        }

        Timing.Text = result == null ? "" : $"{result.Count:N0} itens  ·  {result.Elapsed.TotalMilliseconds:0} ms";
        Present(rows, emptyMessage: "Nenhum resultado", refresh);
    }

    private void ShowRecents()
    {
        Timing.Text = "";
        if (!Opt.ShowRecents || App.Settings.Recents.Count == 0)
        {
            Present(new List<SpotlightRow>(), emptyMessage: null);
            return;
        }
        int seq = _seq;
        var recents = App.Settings.Recents.ToArray();
        // consulta o disco fora da thread de UI: um item numa unidade de rede fora do ar travaria a janela
        Task.Run(() =>
        {
            var rows = new List<SpotlightRow>();
            foreach (var p in recents)
            {
                bool dir = Directory.Exists(p);
                if (!dir && !File.Exists(p)) continue;
                string name = System.IO.Path.GetFileName(p.TrimEnd('\\', '/')) is { Length: > 0 } n ? n : p;
                rows.Add(new SpotlightRow
                {
                    Kind = SpotlightRowKind.File,
                    Path = p,
                    Name = DisplayName(name),
                    IsDirectory = dir,
                    KindText = "— " + ShortPath(System.IO.Path.GetDirectoryName(p) ?? ""),
                    Icon = !dir && FileIcons.HasOwnIcon(name) ? FileIcons.ForFile(p, true) : FileIcons.ForType(name, dir, true),
                });
                if (rows.Count == 8) break;
            }
            if (rows.Count > 0) rows.Insert(0, new SpotlightRow { Kind = SpotlightRowKind.Header, Header = "Recentes" });
            return rows;
        }).ContinueWith(t =>
        {
            if (seq == _seq && t.IsCompletedSuccessfully) Present(t.Result, emptyMessage: null);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void Present(List<SpotlightRow> rows, string? emptyMessage, bool refresh = false)
    {
        string? selected = null;
        if (refresh)
        {
            if (_rows.Count > 0 && _rows.Select(r => r.Key).SequenceEqual(rows.Select(r => r.Key))) return;
            // quem já desceu na lista continua no mesmo item; quem está no primeiro acompanha o melhor resultado
            if (HitList.SelectedIndex > _rows.FindIndex(r => !r.IsHeader)) selected = Current?.Key;
        }
        // atalhos Ctrl+1…9 nos 9 primeiros itens
        int n = 1;
        double nameWidth = ResultsGrid.ColumnDefinitions[0].Width.Value * 0.58;
        foreach (var r in rows)
        {
            r.MaxNameWidth = Math.Max(120, nameWidth);
            if (!r.IsHeader && n <= 9) r.Shortcut = $"{Mod}{n++}";
        }

        bool any = rows.Count > 0 || emptyMessage != null;
        _rows = rows;
        HitList.ItemsSource = rows;
        ResultsArea.IsVisible = any;
        Footer.IsVisible = any;

        int first = selected == null ? -1 : rows.FindIndex(r => r.Key == selected);
        if (first < 0) first = rows.FindIndex(r => !r.IsHeader);
        if (first >= 0) HitList.SelectedIndex = first;
        else
        {
            TopIcon.Source = null;
            ClearPreview(emptyMessage ?? "");
        }
    }

    private static SpotlightRow MakeRow(RankedHit h, IImage? icon) => new()
    {
        Kind = SpotlightRowKind.File,
        Hit = h,
        IsDirectory = h.IsDirectory,
        Name = DisplayName(h.Name),
        KindText = "— " + ShortPath(h.Volume.GetParentPath(h.Slot)),
        Icon = icon ?? FileIcons.ForType(h.Name, h.IsDirectory, large: true),
    };

    /// <summary>Atalhos e apps aparecem sem extensão, como no Menu Iniciar, no Spotlight e nos lançadores do Linux.</summary>
    private static string DisplayName(string name)
    {
        foreach (var ext in new[] { ".lnk", ".app", ".desktop" })
            if (name.Length > ext.Length && name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return name[..^ext.Length];
        return name;
    }

    /// <summary>"C:\Users\Gean\Documents\Projetos" → "Documents › Projetos" (como o macOS mostra).</summary>
    private static string ShortPath(string path)
    {
        var parts = path.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 2) return path;
        return string.Join(" › ", parts.Skip(parts.Length - 2));
    }

    // ------------------------------------------------------------------ pré-visualização

    private SpotlightRow? Current => HitList.SelectedItem as SpotlightRow;

    private void List_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (Current is not { IsHeader: false } row) return;
        HitList.ScrollIntoView(row);
        _previewCts?.Cancel();
        var cts = _previewCts = new CancellationTokenSource();

        PreviewImage.IsVisible = false;
        PreviewGlyph.IsVisible = false;
        PreviewBig.IsVisible = false;
        TopIcon.Source = row.Icon;

        switch (row.Kind)
        {
            case SpotlightRowKind.Calculator:
                PreviewBig.Text = Calculator.Format(row.CalcValue);
                PreviewBig.IsVisible = true;
                PreviewName.Text = (Query.Text ?? "").Trim();
                PreviewKind.Text = "Calculadora  ·  Enter copia o resultado";
                PreviewProps.IsVisible = false;
                return;
            case SpotlightRowKind.Web:
                PreviewGlyph.Symbol = Symbol.Globe;
                PreviewGlyph.IsVisible = true;
                PreviewName.Text = (Query.Text ?? "").Trim();
                PreviewKind.Text = $"Abrir no navegador com {Opt.SearchEngine}";
                PreviewProps.IsVisible = false;
                return;
        }

        string? path = row.FullPath;
        if (path == null || !Opt.ShowPreview) return;
        bool isDir = row.IsDirectory;
        PreviewName.Text = row.Name;
        PreviewKind.Text = FileIcons.TypeName(row.Hit?.Name ?? System.IO.Path.GetFileName(path), isDir);
        PreviewPath.Text = System.IO.Path.GetDirectoryName(path) ?? path;
        PreviewImage.Source = row.Icon;
        PreviewImage.Width = PreviewImage.Height = 64;
        PreviewImage.IsVisible = true;
        PreviewProps.IsVisible = true;

        if (row.Hit is { } hit)
            SetMeta(isDir, hit.Volume.Size(hit.Slot), hit.Volume.ModifiedTime(hit.Slot), hit.Volume.CreatedTime(hit.Slot));
        else SetMeta(isDir, -1, 0, 0);

        var category = row.Hit?.Category ?? FileTypes.Categorize(row.Name, isDir);
        Task.Run(() =>
        {
            var meta = Core.Ntfs.FileStat.Get(path);
            Bitmap? thumb = null;
            if (category == FileCategory.Image && meta is { Size: < 40 * 1024 * 1024 } && !cts.IsCancellationRequested)
                thumb = LoadThumbnail(path);
            return (meta, thumb);
        }).ContinueWith(t =>
        {
            if (cts.IsCancellationRequested || t.IsFaulted) { if (t.IsCompletedSuccessfully) t.Result.thumb?.Dispose(); return; }
            var (meta, thumb) = t.Result;
            if (meta != null) SetMeta(meta.Value.IsDirectory, meta.Value.Size, meta.Value.Modified, meta.Value.Created);
            if (thumb != null)
            {
                (PreviewImage.Source as Bitmap)?.Let(old => { if (old != row.Icon) old.Dispose(); });
                PreviewImage.Source = thumb;
                PreviewImage.Width = double.NaN;
                PreviewImage.Height = double.NaN;
                PreviewImage.MaxHeight = 150;
            }
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void SetMeta(bool isDir, long size, long mt, long ct)
    {
        PreviewSize.Text = isDir ? "—" : ShellActions.FormatSize(size);
        PreviewModified.Text = ShellActions.FormatDate(mt);
        PreviewCreated.Text = ShellActions.FormatDate(ct);
    }

    /// <summary>Miniatura reduzida na decodificação (não carrega a foto inteira na memória).</summary>
    private static Bitmap? LoadThumbnail(string path)
    {
        try
        {
            using var s = File.OpenRead(path);
            return Bitmap.DecodeToWidth(s, 480, BitmapInterpolationMode.MediumQuality);
        }
        catch { return null; }
    }

    private void ClearPreview(string message)
    {
        PreviewImage.IsVisible = false;
        PreviewBig.IsVisible = false;
        PreviewGlyph.Symbol = Symbol.Search;
        PreviewGlyph.IsVisible = message.Length > 0;
        PreviewName.Text = message;
        PreviewKind.Text = message.Length > 0 ? "Tente outro termo ou ajuste as categorias em Configurações." : "";
        PreviewProps.IsVisible = false;
    }

    // ------------------------------------------------------------------ teclado e ações

    private static bool IsCmd(KeyModifiers m) => m == (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control);

    private void Window_KeyDown(object? sender, KeyEventArgs e)
    {
        var mods = e.KeyModifiers;
        switch (e.Key)
        {
            case Key.Escape:
                if (!string.IsNullOrEmpty(Query.Text)) Query.Text = ""; else HideNow();
                e.Handled = true;
                break;
            case Key.Down:
                Move(+1); e.Handled = true;
                break;
            case Key.Up:
                Move(-1); e.Handled = true;
                break;
            case Key.Enter:
                OpenRow(Current, reveal: IsCmd(mods));
                e.Handled = true;
                break;
            case Key.Tab:
                App.Current?.ShowMain(Query.Text ?? "");
                e.Handled = true;
                break;
            case Key.OemComma when IsCmd(mods):
                Settings_Click(this, e);
                e.Handled = true;
                break;
            case Key.C when IsCmd(mods) && Query.SelectionStart == Query.SelectionEnd:
                if (Current is { } c)
                {
                    if (c.Kind == SpotlightRowKind.Calculator) ShellActions.CopyText(Calculator.Format(c.CalcValue));
                    else if (c.FullPath != null) ShellActions.CopyText(c.FullPath);
                }
                e.Handled = true;
                break;
            case >= Key.D1 and <= Key.D9 when IsCmd(mods):
            {
                int n = e.Key - Key.D1;
                var target = _rows.Where(r => !r.IsHeader).Skip(n).FirstOrDefault();
                if (target != null) OpenRow(target, reveal: false);
                e.Handled = true;
                break;
            }
        }
    }

    private void OpenRow(SpotlightRow? row, bool reveal)
    {
        if (row == null || row.IsHeader) return;
        switch (row.Kind)
        {
            case SpotlightRowKind.Calculator:
                ShellActions.CopyText(Calculator.Format(row.CalcValue));
                HideNow();
                return;
            case SpotlightRowKind.Web:
                HideNow();
                ShellActions.OpenUrl(WebUrl((Query.Text ?? "").Trim()));
                return;
        }
        string? path = row.FullPath;
        if (path == null) return;
        HideNow();
        if (reveal) ShellActions.Reveal(path);
        else
        {
            ShellActions.Open(path);
            if (Opt.LearnFromUsage || Opt.ShowRecents) App.Current?.RecordLaunch(path);
        }
    }

    private static string WebUrl(string q)
    {
        string e = Uri.EscapeDataString(q);
        return Opt.SearchEngine switch
        {
            WebSearchEngine.Bing => "https://www.bing.com/search?q=" + e,
            WebSearchEngine.DuckDuckGo => "https://duckduckgo.com/?q=" + e,
            _ => "https://www.google.com/search?q=" + e,
        };
    }

    private void Move(int delta)
    {
        if (_rows.Count == 0) return;
        int i = HitList.SelectedIndex;
        do { i += delta; } while (i >= 0 && i < _rows.Count && _rows[i].IsHeader);
        if (i >= 0 && i < _rows.Count) HitList.SelectedIndex = i;
    }

    private void Settings_Click(object? sender, RoutedEventArgs e)
    {
        HideNow();
        App.Current?.ShowMain(settings: true);
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
}

internal static class ObjectExtensions
{
    public static void Let<T>(this T value, Action<T> action) => action(value);
}
