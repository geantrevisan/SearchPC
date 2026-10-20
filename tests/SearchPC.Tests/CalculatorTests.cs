using SearchPC.Core.Search;
using Xunit;

namespace SearchPC.Tests;

public class CalculatorTests
{
    [Theory]
    [InlineData("2+3*4", 14)]
    [InlineData("(2+3)*4", 20)]
    [InlineData("2^10", 1024)]
    [InlineData("10/4", 2.5)]
    [InlineData("2,5*4", 10)]
    [InlineData("1.234,5 + 0,5", 1235)]
    [InlineData("15% de 200", 30)]
    [InlineData("15% of 200", 30)]
    [InlineData("200 + 10%", 220)]
    [InlineData("200 - 10%", 180)]
    [InlineData("sqrt(81)", 9)]
    [InlineData("raiz(16)+1", 5)]
    [InlineData("=7*6", 42)]
    [InlineData("-3+5", 2)]
    [InlineData("3 × 4 ÷ 2", 6)]
    [InlineData("10 mod 3", 1)]
    public void Evaluates(string expr, double expected)
    {
        Assert.True(Calculator.TryEvaluate(expr, out double v), expr);
        Assert.Equal(expected, v, 6);
    }

    [Theory]
    [InlineData("relatorio")]
    [InlineData("2024")]
    [InlineData("foto-2024")]
    [InlineData("*.mp3")]
    [InlineData("ext:pdf")]
    [InlineData("C:\\Users")]
    [InlineData("1/0")]
    [InlineData("(2+3")]
    public void IgnoresNonExpressions(string text) => Assert.False(Calculator.TryEvaluate(text, out _), text);
}
