using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using SearchPC.App.Controls;
using SearchPC.App.Platform;

namespace SearchPC.App.Views;

/// <summary>
/// Renderiza o pequeno subconjunto de Markdown das notas de versão (títulos, listas,
/// **negrito**, `código`, [links](https://…)) no tema do app.
/// </summary>
public static class MarkdownView
{
    private static readonly Regex InlinePattern = new(@"\*\*(.+?)\*\*|`([^`]+)`|\[([^\]]+)\]\((https?://[^)\s]+)\)", RegexOptions.Compiled);
    private static readonly FontFamily Mono = new("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace");

    public static Control Create(string markdown) => new ScrollViewer
    {
        VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        Content = Render(markdown),
    };

    public static StackPanel Render(string markdown)
    {
        var doc = new StackPanel { Margin = new Thickness(2, 0, 12, 8) };
        int number = 0;
        foreach (var raw in Regex.Replace(markdown ?? "", "<!--.*?-->", "", RegexOptions.Singleline).Replace("\r", "").Split('\n'))
        {
            string line = raw.TrimEnd();
            if (line.Trim().Length == 0) { number = 0; continue; }

            var heading = Regex.Match(line, @"^(#{1,6})\s+(.*)$");
            if (heading.Success)
            {
                number = 0;
                int level = heading.Groups[1].Value.Length;
                var t = Text(heading.Groups[2].Value);
                t.FontWeight = FontWeight.SemiBold;
                t.FontSize = level <= 2 ? 18 : level == 3 ? 14 : 13.5;
                t.Margin = new Thickness(0, doc.Children.Count == 0 ? 0 : level <= 2 ? 20 : 12, 0, 4);
                if (level == 3) t.BindResource(TextBlock.ForegroundProperty, "Brush.Accent");
                doc.Children.Add(t);
                continue;
            }

            var bullet = Regex.Match(line, @"^\s*(?:([-*+])|(\d+)[.)])\s+(.*)$");
            if (bullet.Success)
            {
                string marker = bullet.Groups[2].Success ? $"{++number}." : "•";
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("22,*"), Margin = new Thickness(0, 2, 0, 3) };
                row.Children.Add(new TextBlock { Text = marker, FontSize = 13.5, HorizontalAlignment = HorizontalAlignment.Center });
                var body = Text(bullet.Groups[3].Value);
                Grid.SetColumn(body, 1);
                row.Children.Add(body);
                doc.Children.Add(row);
                continue;
            }

            number = 0;
            var para = Text(line.Trim());
            para.Margin = new Thickness(0, 4);
            doc.Children.Add(para);
        }
        return doc;
    }

    private static SelectableTextBlock Text(string text)
    {
        var tb = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13.5, LineHeight = 20 };
        var inlines = tb.Inlines ??= new InlineCollection();
        int pos = 0;
        foreach (Match m in InlinePattern.Matches(text))
        {
            if (m.Index > pos) inlines.Add(new Run(text[pos..m.Index]));
            if (m.Groups[1].Success)
            {
                inlines.Add(new Bold { Inlines = { new Run(m.Groups[1].Value) } });
            }
            else if (m.Groups[2].Success)
            {
                var code = new Run(m.Groups[2].Value) { FontFamily = Mono, FontSize = 12.5 };
                if (Application.Current?.TryFindResource("Brush.SubtleHover", Application.Current.ActualThemeVariant, out var bg) == true && bg is IBrush b)
                    code.Background = b;
                inlines.Add(code);
            }
            else
            {
                string url = m.Groups[4].Value;
                var link = new HyperlinkButton { Content = m.Groups[3].Value, Padding = new Thickness(0), Margin = new Thickness(0, 0, 0, -4) };
                link.Click += (_, _) => ShellActions.OpenUrl(url);
                inlines.Add(new InlineUIContainer { Child = link });
            }
            pos = m.Index + m.Length;
        }
        if (pos < text.Length) inlines.Add(new Run(text[pos..]));
        return tb;
    }
}
