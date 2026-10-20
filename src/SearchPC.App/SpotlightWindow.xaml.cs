using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using SearchPC.App.Services;
using SearchPC.Core;
using SearchPC.Core.Indexing;
using SearchPC.Core.Search;

namespace SearchPC.App;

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
    public string? Glyph { get; init; }
    public ImageSource? Icon { get; set; }
    public string Shortcut { get; set; } = "";
    public double CalcValue { get; init; }
    public double RowHeight => Kind == SpotlightRowKind.Calculator ? 52 : 36;
    public double NameSize => Kind == SpotlightRowKind.Calculator ? 22 : 14;
    public double MaxNameWidth { get; set; } = 260;

    public string? FullPath => Hit?.FullPath ?? Path;
    // usado pelo DataTemplate ("Kind" no XAML)
    public string KindLabel => KindText;
}

/// <summary>
/// Pesquisa rápida no estilo Spotlight do macOS: barra flutuante com vidro acrílico (Windows 11),
/// melhores resultados agrupados por tipo, calculadora, pesquisa na web, recentes, aprendizado com o uso
/// e pré-visualização. Todas as opções vêm de <see cref="SpotlightSettings"/>.
/// </summary>
public partial class SpotlightWindow : Window
{
    private CancellationTokenSource? _cts;
    private int _seq;
    private CancellationTokenSource? _previewCts;
    private readonly bool _fallback;      // sem acrílico/Mica: janela transparente desenhada pelo WPF
    private bool _hiding;

    private static SpotlightSettings Opt => App.Settings.Spotlight;

    public SpotlightWindow()
    {
        InitializeComponent();
        _fallback = !WindowEffects.SupportsBackdrop || Opt.Backdrop == BackdropKind.Solid;
        if (_fallback)
        {
            // Windows 10 ou "Sólido": cantos arredondados + sombra feitos pelo próprio WPF
            ClearValue(WindowChrome.WindowChromeProperty);
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Card.Margin = new Thickness(26);
            Card.CornerRadius = new CornerRadius(14);
            Card.BorderThickness = new Thickness(1);
            Card.SetResourceReference(Border.BackgroundProperty, "Brush.SpotSolid");
            Card.SetResourceReference(Border.BorderBrushProperty, "Brush.CardStroke");
            Card.Effect = new DropShadowEffect { BlurRadius = 34, ShadowDepth = 10, Direction = 270, Opacity = 0.35 };
        }
        ThemeManager.Changed += OnThemeChanged;
        Closed += (_, _) => ThemeManager.Changed -= OnThemeChanged;
        ApplyLayout();
    }

    private void OnThemeChanged() => Dispatcher.BeginInvoke(() =>
    {
        if (!_fallback) WindowEffects.Apply(this, Opt.Backdrop, ThemeManager.IsDark);
    });

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        if (_fallback) return;
        WindowEffects.HideNativeCaptionButtons(this);
        bool ok = WindowEffects.Apply(this, Opt.Backdrop, ThemeManager.IsDark);
        if (!ok) Card.SetResourceReference(Border.BackgroundProperty, "Brush.SpotSolid");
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
        ListColumn.Width = new GridLength(list);
        PreviewColumn.Width = new GridLength(preview);
        PreviewPane.Visibility = preview > 0 ? Visibility.Visible : Visibility.Collapsed;
        ResultsGrid.Height = height;
        Width = list + preview + (_fallback ? 52 : 0);
    }

    // ------------------------------------------------------------------ mostrar / esconder

    public void ShowAndFocus()
    {
        ApplyLayout();
        var screen = System.Windows.Forms.Screen.FromPoint(System.Windows.Forms.Cursor.Position).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(this);
        double sx = dpi.DpiScaleX <= 0 ? 1 : dpi.DpiScaleX, sy = dpi.DpiScaleY <= 0 ? 1 : dpi.DpiScaleY;
        double w = screen.Width / sx, h = screen.Height / sy;
        double expected = 62 + ResultsGrid.Height + 36 + (_fallback ? 52 : 0);
        Left = screen.Left / sx + (w - Width) / 2;
        Top = Opt.Position == SpotlightPosition.Center
            ? screen.Top / sy + Math.Max(0, (h - expected) / 2)
            : screen.Top / sy + h * 0.2;

        _hiding = false;
        Body.BeginAnimation(OpacityProperty, null);
        Body.Opacity = 1;
        Show();
        Activate();
        Query.Focus();
        Keyboard.Focus(Query);
        Query.SelectAll();

        if (Opt.Animations)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            Body.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease });
            BodyShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-10, 0, TimeSpan.FromMilliseconds(190)) { EasingFunction = ease });
        }
        Search();
    }

    public void HideAnimated()
    {
        if (!IsVisible || _hiding) return;
        if (!Opt.Animations) { Hide(); return; }
        _hiding = true;
        var a = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(90));
        a.Completed += (_, _) => { if (_hiding) { Hide(); _hiding = false; } };
        Body.BeginAnimation(OpacityProperty, a);
    }

    private void Window_Deactivated(object? sender, EventArgs e) => Hide();

    // ------------------------------------------------------------------ pesquisa

    private void Query_TextChanged(object sender, TextChangedEventArgs e)
    {
        Placeholder.Visibility = Query.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Search();
    }

    private void Search()
    {
        _cts?.Cancel();
        string text = Query.Text.Trim();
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
                Glyph = "\uE8EF",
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
            return (result, hits: Ranker.Rank(result, max, rankOptions));
        }, cts.Token).ContinueWith(t =>
        {
            if (seq != _seq || t.IsCanceled) return;
            if (t.IsFaulted) { ShowRows(rows, text, null); return; }
            ShowRows(rows, text, t.Result.result, t.Result.hits);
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

    private void ShowRows(List<SpotlightRow> extra, string text, SearchResult? result, List<RankedHit>? hits = null)
    {
        var rows = new List<SpotlightRow>(extra);
        hits ??= new List<RankedHit>();

        if (hits.Count > 0)
        {
            rows.Add(new SpotlightRow { Kind = SpotlightRowKind.Header, Header = "Melhor resultado" });
            rows.Add(MakeRow(hits[0]));
            foreach (var group in hits.Skip(1).GroupBy(h => h.Category))
            {
                rows.Add(new SpotlightRow { Kind = SpotlightRowKind.Header, Header = FileTypes.CategoryLabel(group.Key) });
                rows.AddRange(group.Select(MakeRow));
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
                Glyph = "\uE774",
            });
        }

        Timing.Text = result == null ? "" : $"{result.Count:N0} itens  ·  {result.Elapsed.TotalMilliseconds:0} ms";
        Present(rows, emptyMessage: "Nenhum resultado");
    }

    private void ShowRecents()
    {
        var rows = new List<SpotlightRow>();
        if (Opt.ShowRecents)
        {
            var recent = App.Settings.Recents.Where(p => File.Exists(p) || Directory.Exists(p)).Take(8).ToList();
            if (recent.Count > 0)
            {
                rows.Add(new SpotlightRow { Kind = SpotlightRowKind.Header, Header = "Recentes" });
                foreach (var p in recent)
                {
                    bool dir = Directory.Exists(p);
                    string name = System.IO.Path.GetFileName(p.TrimEnd('\\')) is { Length: > 0 } n ? n : p;
                    var row = new SpotlightRow
                    {
                        Kind = SpotlightRowKind.File,
                        Path = p,
                        Name = name,
                        KindText = "— " + (System.IO.Path.GetDirectoryName(p) ?? ""),
                        Icon = !dir && ShellIcons.HasOwnIcon(name) ? ShellIcons.ForFile(p, true) : ShellIcons.ForType(name, dir, true),
                    };
                    rows.Add(row);
                }
            }
        }
        Timing.Text = "";
        Present(rows, emptyMessage: null);
    }

    private void Present(List<SpotlightRow> rows, string? emptyMessage)
    {
        // atalhos Ctrl+1…9 nos 9 primeiros itens
        int n = 1;
        double nameWidth = ListColumn.Width.Value * 0.58;
        foreach (var r in rows)
        {
            r.MaxNameWidth = Math.Max(120, nameWidth);
            if (!r.IsHeader && n <= 9) r.Shortcut = $"Ctrl+{n++}";
        }

        bool any = rows.Count > 0 || emptyMessage != null;
        HitList.ItemsSource = rows;
        ResultsArea.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        Footer.Visibility = any ? Visibility.Visible : Visibility.Collapsed;

        int first = rows.FindIndex(r => !r.IsHeader);
        if (first >= 0) HitList.SelectedIndex = first;
        else
        {
            TopIcon.Source = null;
            ClearPreview(emptyMessage ?? "");
        }
    }

    private static SpotlightRow MakeRow(RankedHit h)
    {
        string parent = h.Volume.GetParentPath(h.Slot);
        var row = new SpotlightRow
        {
            Kind = SpotlightRowKind.File,
            Hit = h,
            // atalhos aparecem sem ".lnk", como no Menu Iniciar e no Spotlight
            Name = h.Name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? h.Name[..^4] : h.Name,
            KindText = "— " + ShortPath(parent),
            Icon = ShellIcons.ForType(h.Name, h.IsDirectory, large: true),
        };
        if (!h.IsDirectory && ShellIcons.HasOwnIcon(h.Name))
            row.Icon = ShellIcons.ForFile(h.FullPath, large: true) ?? row.Icon;
        return row;
    }

    /// <summary>"C:\Users\Gean\Documents\Projetos" → "Documents › Projetos" (como o macOS mostra).</summary>
    private static string ShortPath(string path)
    {
        var parts = path.TrimEnd('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 2) return path;
        return string.Join(" › ", parts.Skip(Math.Max(0, parts.Length - 2)));
    }

    // ------------------------------------------------------------------ pré-visualização

    private SpotlightRow? Current => HitList.SelectedItem as SpotlightRow;

    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Current is not { IsHeader: false } row) return;
        HitList.ScrollIntoView(row);
        _previewCts?.Cancel();
        var cts = _previewCts = new CancellationTokenSource();

        PreviewImage.Visibility = Visibility.Collapsed;
        PreviewGlyph.Visibility = Visibility.Collapsed;
        PreviewBig.Visibility = Visibility.Collapsed;
        TopIcon.Source = row.Icon;

        switch (row.Kind)
        {
            case SpotlightRowKind.Calculator:
                PreviewBig.Text = Calculator.Format(row.CalcValue);
                PreviewBig.Visibility = Visibility.Visible;
                PreviewName.Text = Query.Text.Trim();
                PreviewKind.Text = "Calculadora  ·  Enter copia o resultado";
                PreviewProps.Visibility = Visibility.Collapsed;
                return;
            case SpotlightRowKind.Web:
                PreviewGlyph.Text = "\uE774";
                PreviewGlyph.Visibility = Visibility.Visible;
                PreviewName.Text = Query.Text.Trim();
                PreviewKind.Text = $"Abrir no navegador com {Opt.SearchEngine}";
                PreviewProps.Visibility = Visibility.Collapsed;
                return;
        }

        string? path = row.FullPath;
        if (path == null) return;
        bool isDir = row.Hit?.IsDirectory ?? Directory.Exists(path);
        PreviewName.Text = row.Name;
        PreviewKind.Text = ShellIcons.TypeName(row.Name, isDir);
        PreviewPath.Text = System.IO.Path.GetDirectoryName(path) ?? path;
        PreviewImage.Source = row.Icon;
        PreviewImage.Width = PreviewImage.Height = 64;
        PreviewImage.Visibility = Visibility.Visible;
        PreviewProps.Visibility = Visibility.Visible;

        if (row.Hit is { } hit)
            SetMeta(isDir, hit.Volume.Size(hit.Slot), hit.Volume.ModifiedTime(hit.Slot), hit.Volume.CreatedTime(hit.Slot));
        else SetMeta(isDir, -1, 0, 0);

        var category = row.Hit?.Category ?? FileTypes.Categorize(row.Name, isDir);
        Task.Run(() =>
        {
            var meta = SearchPC.Core.Ntfs.FileStat.Get(path);
            ImageSource? thumb = null;
            if (category == FileCategory.Image && meta is { Size: < 40 * 1024 * 1024 } && !cts.IsCancellationRequested)
                thumb = LoadThumbnail(path);
            return (meta, thumb);
        }).ContinueWith(t =>
        {
            if (cts.IsCancellationRequested || t.IsFaulted) return;
            var (meta, thumb) = t.Result;
            if (meta != null) SetMeta(meta.Value.IsDirectory, meta.Value.Size, meta.Value.Modified, meta.Value.Created);
            if (thumb != null)
            {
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

    private static ImageSource? LoadThumbnail(string path)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.DecodePixelWidth = 480;
            bmp.UriSource = new Uri(path);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    private void ClearPreview(string message)
    {
        PreviewImage.Visibility = Visibility.Collapsed;
        PreviewBig.Visibility = Visibility.Collapsed;
        PreviewGlyph.Text = "\uE721";
        PreviewGlyph.Visibility = message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        PreviewName.Text = message;
        PreviewKind.Text = message.Length > 0 ? "Tente outro termo ou ajuste as categorias em Configurações." : "";
        PreviewProps.Visibility = Visibility.Collapsed;
    }

    // ------------------------------------------------------------------ teclado e ações

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        switch (e.Key)
        {
            case Key.Escape:
                if (Query.Text.Length > 0) Query.Clear(); else HideAnimated();
                e.Handled = true;
                break;
            case Key.Down:
                Move(+1); e.Handled = true;
                break;
            case Key.Up:
                Move(-1); e.Handled = true;
                break;
            case Key.Enter:
                OpenRow(Current, reveal: (mods & ModifierKeys.Control) != 0);
                e.Handled = true;
                break;
            case Key.Tab:
                App.Current.ShowMain(Query.Text);
                e.Handled = true;
                break;
            case Key.OemComma when mods == ModifierKeys.Control:
                Settings_Click(this, e);
                e.Handled = true;
                break;
            case Key.C when mods == ModifierKeys.Control && Query.SelectionLength == 0:
                if (Current is { } c)
                {
                    if (c.Kind == SpotlightRowKind.Calculator) ShellActions.CopyText(Calculator.Format(c.CalcValue));
                    else if (c.FullPath != null) ShellActions.CopyText(c.FullPath);
                }
                e.Handled = true;
                break;
            case >= Key.D1 and <= Key.D9 when mods == ModifierKeys.Control:
            {
                int n = e.Key - Key.D1;
                var target = (HitList.ItemsSource as List<SpotlightRow>)?.Where(r => !r.IsHeader).Skip(n).FirstOrDefault();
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
                Hide();
                return;
            case SpotlightRowKind.Web:
                Hide();
                ShellActions.OpenUrl(WebUrl(Query.Text.Trim()));
                return;
        }
        string? path = row.FullPath;
        if (path == null) return;
        Hide();
        if (reveal) ShellActions.Reveal(path);
        else
        {
            ShellActions.Open(path);
            if (Opt.LearnFromUsage || Opt.ShowRecents) App.Current.RecordLaunch(path);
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
        if (HitList.ItemsSource is not List<SpotlightRow> rows || rows.Count == 0) return;
        int i = HitList.SelectedIndex;
        do { i += delta; } while (i >= 0 && i < rows.Count && rows[i].IsHeader);
        if (i >= 0 && i < rows.Count) HitList.SelectedIndex = i;
    }

    private void List_MouseDoubleClick(object sender, MouseButtonEventArgs e) => OpenRow(Current, reveal: false);

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        App.Current.ShowMain(settings: true);
    }
}
