using Avalonia;
using Avalonia.Controls;

namespace SearchPC.App.Controls;

/// <summary>Larguras das colunas da lista de resultados, compartilhadas entre o cabeçalho e todas as linhas.</summary>
public sealed class ColumnLayout
{
    public static readonly ColumnLayout Results = new(new double[] { 340, double.NaN, 100, 72, 140 });

    private readonly double[] _widths;

    public ColumnLayout(double[] widths) => _widths = widths;

    public event Action? Changed;
    public int Count => _widths.Length;

    /// <summary>Largura fixa da coluna; NaN = ocupa o espaço que sobrar.</summary>
    public double this[int i] => _widths[i];

    public void Resize(int i, double width)
    {
        width = Math.Max(48, width);
        if (double.IsNaN(_widths[i]) || Math.Abs(_widths[i] - width) < 0.5) return;
        _widths[i] = width;
        Changed?.Invoke();
    }

    /// <summary>Larguras efetivas para a largura disponível.</summary>
    public void Compute(double available, Span<double> result)
    {
        double fixedSum = 0;
        int fill = -1;
        for (int i = 0; i < _widths.Length; i++)
        {
            if (double.IsNaN(_widths[i])) fill = i;
            else fixedSum += _widths[i];
        }
        for (int i = 0; i < _widths.Length; i++)
            result[i] = i == fill ? Math.Max(120, available - fixedSum) : _widths[i];
    }
}

/// <summary>Dispõe os filhos lado a lado com as larguras de um <see cref="ColumnLayout"/>.</summary>
public sealed class ColumnsPanel : Panel
{
    private ColumnLayout _layout = ColumnLayout.Results;

    public ColumnLayout Layout
    {
        get => _layout;
        set { _layout = value; InvalidateMeasure(); }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _layout.Changed += OnChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _layout.Changed -= OnChanged;
    }

    private void OnChanged() => InvalidateMeasure();

    protected override Size MeasureOverride(Size availableSize)
    {
        Span<double> w = stackalloc double[_layout.Count];
        double avail = double.IsInfinity(availableSize.Width) ? 1000 : availableSize.Width;
        _layout.Compute(avail, w);
        double height = 0;
        for (int i = 0; i < Children.Count && i < w.Length; i++)
        {
            Children[i].Measure(new Size(w[i], availableSize.Height));
            height = Math.Max(height, Children[i].DesiredSize.Height);
        }
        return new Size(double.IsInfinity(availableSize.Width) ? Sum(w) : availableSize.Width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Span<double> w = stackalloc double[_layout.Count];
        _layout.Compute(finalSize.Width, w);
        double x = 0;
        for (int i = 0; i < Children.Count; i++)
        {
            double cw = i < w.Length ? w[i] : 0;
            Children[i].Arrange(new Rect(x, 0, Math.Max(0, Math.Min(cw, finalSize.Width - x)), finalSize.Height));
            x += cw;
        }
        return finalSize;
    }

    private static double Sum(Span<double> w)
    {
        double s = 0;
        foreach (var v in w) s += v;
        return s;
    }
}
