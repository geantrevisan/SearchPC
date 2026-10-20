using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SearchPC.App.Views;

/// <summary>Referência da sintaxe de pesquisa (F1), em cartões.</summary>
public sealed class SyntaxPage : UserControl
{
    private static readonly (string Title, string Glyph, (string Code, string Text)[] Rows)[] Sections =
    {
        ("Operadores", "\uE71C", new[]
        {
            ("foto praia", "E — nomes que contêm \"foto\" e \"praia\""),
            ("*.jpg | *.png", "OU"),
            ("relatorio !rascunho", "NÃO"),
            ("<foto | video> 2024", "agrupamento com < > ou ( )"),
            ("\"nota fiscal\"", "frase exata (com espaço)"),
            ("IMG_????.jpg   rel*.pdf", "curingas: * qualquer sequência, ? um caractere"),
        }),
        ("Modificadores", "\uE8D2", new[]
        {
            ("case:Readme", "diferencia maiúsculas  (nocase: desliga)"),
            ("ww:nota", "palavra inteira"),
            ("path:projetos\\src", "procura no caminho completo — um \\ no termo já faz isso"),
            ("regex:^IMG_\\d+\\.jpg$", "expressão regular"),
            ("file:   folder:", "só arquivos / só pastas"),
            ("diacritics:ação", "diferencia acentos (padrão: \"acao\" encontra \"ação\")"),
        }),
        ("Tamanho e datas", "\uE787", new[]
        {
            ("size:>10mb   size:1mb..50mb", "tamanho  ( <  <=  >  >=  =  a..b )"),
            ("size:empty|tiny|small|medium|large|huge|gigantic", "faixas prontas"),
            ("dm:today   dm:thisweek   dm:lastmonth", "data de modificação"),
            ("dm:2024   dm:10/03/2024   dm:>2024-01-01", "anos, datas pt-BR e ISO"),
            ("dc:last7days   dm:últimos30dias", "períodos relativos (dc: = data de criação)"),
            ("dm:hoje   dm:ontem", "atalhos em português"),
        }),
        ("Pastas e nomes", "\uE8B7", new[]
        {
            ("parent:C:\\Users\\Eu", "itens diretamente na pasta"),
            ("inpath:\"C:\\Meus Projetos\"", "itens na pasta e subpastas"),
            ("ext:pdf;docx", "extensões"),
            ("startwith:IMG_   endwith:_final", "início/fim do nome"),
            ("len:>100   depth:2   root:", "tamanho do nome, profundidade, raiz da unidade"),
            ("audio:  video:  pic:  doc:  zip:  exe:  code:", "macros de tipo"),
        }),
        ("Teclado", "\uE765", new[]
        {
            ("Enter  ·  Ctrl+Enter", "abrir  ·  mostrar na pasta"),
            ("Ctrl+C  ·  Ctrl+Shift+C", "copiar arquivo  ·  copiar caminho"),
            ("Ctrl+I / B / U / M / R", "maiúsculas / palavra / caminho / acentos / regex"),
            ("Ctrl+D  ·  Ctrl+S  ·  Ctrl+,", "favoritar  ·  exportar CSV  ·  configurações"),
            ("Alt+Espaço", "pesquisa rápida (Spotlight) em qualquer lugar"),
        }),
    };

    public SyntaxPage()
    {
        var stack = new StackPanel { Margin = new Thickness(36, 26, 36, 40), MaxWidth = 980 };
        stack.Children.Add(new TextBlock { Text = "Sintaxe de pesquisa", Style = (Style)FindResource("TitleText") });
        stack.Children.Add(new TextBlock
        {
            Text = "Compatível com o Everything. Combine tudo livremente: ext:pdf dm:thisyear relatorio !rascunho",
            Style = (Style)FindResource("CaptionText"),
            Margin = new Thickness(0, 4, 0, 10),
        });

        var mono = new FontFamily("Cascadia Mono, Consolas");
        foreach (var (title, glyph, rows) in Sections)
        {
            var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 18, 0, 8) };
            header.Children.Add(new TextBlock { Text = glyph, Style = (Style)FindResource("IconText"), FontSize = 15, Margin = new Thickness(0, 0, 10, 0) });
            header.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold });
            stack.Children.Add(header);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 300 });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
            for (int i = 0; i < rows.Length; i++)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var code = new Border
                {
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(8, 3, 8, 3),
                    Margin = new Thickness(0, 4, 16, 4),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Child = new TextBlock { Text = rows[i].Code, FontFamily = mono, FontSize = 12.5, TextWrapping = TextWrapping.Wrap },
                };
                code.SetResourceReference(Border.BackgroundProperty, "Brush.SubtleHover");
                var text = new TextBlock { Text = rows[i].Text, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
                text.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
                Grid.SetRow(code, i);
                Grid.SetRow(text, i);
                Grid.SetColumn(text, 1);
                grid.Children.Add(code);
                grid.Children.Add(text);
            }
            var card = new Border { Style = (Style)FindResource("Card"), Padding = new Thickness(16, 10, 16, 10), Child = grid };
            stack.Children.Add(card);
        }

        Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = stack };
    }
}
