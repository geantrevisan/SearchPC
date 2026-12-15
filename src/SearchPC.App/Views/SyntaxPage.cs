using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using SearchPC.App.Controls;

namespace SearchPC.App.Views;

/// <summary>Referência da sintaxe de pesquisa (F1), em cartões.</summary>
public sealed class SyntaxPage : UserControl
{
    private static string Cmd => OperatingSystem.IsMacOS() ? "⌘" : "Ctrl+";

    private static (string Title, Symbol Icon, (string Code, string Text)[] Rows)[] Sections() => new[]
    {
        ("Operadores", Symbol.BranchFork, new[]
        {
            ("foto praia", "E — nomes que contêm \"foto\" e \"praia\""),
            ("*.jpg | *.png", "OU"),
            ("relatorio !rascunho", "NÃO"),
            ("<foto | video> 2024", "agrupamento com < > ou ( )"),
            ("\"nota fiscal\"", "frase exata (com espaço)"),
            ("IMG_????.jpg   rel*.pdf", "curingas: * qualquer sequência, ? um caractere"),
        }),
        ("Modificadores", Symbol.Options, new[]
        {
            ("case:Readme", "diferencia maiúsculas  (nocase: desliga)"),
            ("ww:nota", "palavra inteira"),
            (OperatingSystem.IsWindows() ? "path:projetos\\src" : "path:projetos/src", "procura no caminho completo — uma barra no termo já faz isso"),
            ("regex:^IMG_\\d+\\.jpg$", "expressão regular"),
            ("file:   folder:", "só arquivos / só pastas"),
            ("diacritics:ação", "diferencia acentos (padrão: \"acao\" encontra \"ação\")"),
        }),
        ("Tamanho e datas", Symbol.Calendar, new[]
        {
            ("size:>10mb   size:1mb..50mb", "tamanho  ( <  <=  >  >=  =  a..b )"),
            ("size:empty|tiny|small|medium|large|huge|gigantic", "faixas prontas"),
            ("dm:today   dm:thisweek   dm:lastmonth", "data de modificação"),
            ("dm:2024   dm:10/03/2024   dm:>2024-01-01", "anos, datas pt-BR e ISO"),
            ("dc:last7days   dm:últimos30dias", "períodos relativos (dc: = data de criação)"),
            ("dm:hoje   dm:ontem", "atalhos em português"),
        }),
        ("Pastas e nomes", Symbol.FolderOpen, new[]
        {
            (OperatingSystem.IsWindows() ? "parent:C:\\Users\\Eu" : "parent:/home/eu", "itens diretamente na pasta"),
            (OperatingSystem.IsWindows() ? "inpath:\"C:\\Meus Projetos\"" : "inpath:\"/home/eu/Meus Projetos\"", "itens na pasta e subpastas"),
            ("ext:pdf;docx", "extensões"),
            ("startwith:IMG_   endwith:_final", "início/fim do nome"),
            ("len:>100   depth:2   root:", "tamanho do nome, profundidade, raiz da unidade"),
            ("audio:  video:  pic:  doc:  zip:  exe:  code:", "macros de tipo"),
        }),
        ("Teclado", Symbol.Keyboard, new[]
        {
            ($"Enter  ·  {Cmd}Enter", "abrir  ·  mostrar na pasta"),
            ($"{Cmd}C  ·  {Cmd}Shift+C", "copiar arquivo  ·  copiar caminho"),
            ($"{Cmd}I / B / U / M / R", "maiúsculas / palavra / caminho / acentos / regex"),
            ($"{Cmd}D  ·  {Cmd}S  ·  {Cmd},", "favoritar  ·  exportar CSV  ·  configurações"),
            (string.IsNullOrEmpty(App.SpotlightGesture) ? "searchpc --spotlight" : App.Pretty(App.SpotlightGesture),
                "pesquisa rápida (Spotlight) em qualquer lugar"),
        }),
    };

    public SyntaxPage()
    {
        var stack = new StackPanel { Margin = new Thickness(36, 26, 36, 40), MaxWidth = 980 };
        stack.Children.Add(new TextBlock { Text = "Sintaxe de pesquisa", Classes = { "title" } });
        stack.Children.Add(new TextBlock
        {
            Text = "Compatível com o Everything. Combine tudo livremente: ext:pdf dm:thisyear relatorio !rascunho",
            Classes = { "caption" },
            Margin = new Thickness(0, 4, 0, 10),
        });

        var mono = new FontFamily("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace");
        foreach (var (title, icon, rows) in Sections())
        {
            var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 18, 0, 8) };
            header.Children.Add(new SymbolIcon { Symbol = icon, FontSize = 17, Margin = new Thickness(0, 0, 10, 0) });
            header.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            stack.Children.Add(header);

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,1.2*") };
            grid.ColumnDefinitions[0].MinWidth = 300;
            for (int i = 0; i < rows.Length; i++)
            {
                grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                var code = new Border
                {
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(8, 3),
                    Margin = new Thickness(0, 4, 16, 4),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Child = new SelectableTextBlock { Text = rows[i].Code, FontFamily = mono, FontSize = 12.5, TextWrapping = TextWrapping.Wrap },
                }.BindResource(Border.BackgroundProperty, "Brush.SubtleHover");
                var text = new TextBlock { Text = rows[i].Text, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap }
                    .BindResource(TextBlock.ForegroundProperty, "Brush.TextSecondary");
                Grid.SetRow(code, i);
                Grid.SetRow(text, i);
                Grid.SetColumn(text, 1);
                grid.Children.Add(code);
                grid.Children.Add(text);
            }
            stack.Children.Add(new Border { Classes = { "card" }, Padding = new Thickness(16, 10), Child = grid });
        }

        Content = new ScrollViewer { VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, Content = stack };
    }
}
