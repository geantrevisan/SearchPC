using System.Buffers;
using System.Globalization;
using System.Text;

namespace SearchPC.Core.Search;

/// <summary>
/// "Dobra" de texto para comparação: minúsculas e sem acentos ("Relatório" → "relatorio").
/// Nomes e termos passam pela mesma dobra, então a pesquisa vira uma busca de bytes.
/// </summary>
public static class TextFold
{
    /// <summary>Bytes UTF-8 suficientes para a dobra de <paramref name="chars"/> caracteres.</summary>
    public static int MaxBytes(int chars) => chars * 9; // uma sílaba coreana vira 3 letras de 3 bytes

    public static int Fold(ReadOnlySpan<char> text, Span<byte> into)
    {
        // caminho comum (nomes ASCII): vetorizado e sem alocação
        if (Ascii.ToLower(text, into, out int written) == OperationStatus.Done) return written;
        return Encoding.UTF8.GetBytes(FoldString(text, keepCase: false), into);
    }

    public static byte[] Fold(string text)
    {
        var buffer = new byte[MaxBytes(text.Length)];
        return buffer.AsSpan(0, Fold(text, buffer)).ToArray();
    }

    /// <summary>Remove acentos e, se <paramref name="keepCase"/> for falso, passa para minúsculas.</summary>
    public static string FoldString(ReadOnlySpan<char> text, bool keepCase)
    {
        string s = text.ToString();
        if (!Ascii.IsValid(text))
        {
            try { s = s.Normalize(NormalizationForm.FormD); }
            catch (ArgumentException) { /* nome com UTF-16 inválido: compara como está */ }
        }
        // a decomposição só acrescenta marcas (removidas abaixo) ou separa letras: nunca passa de s.Length
        return string.Create(CountKept(s), (s, keepCase), static (dst, state) =>
        {
            int n = 0;
            foreach (char c in state.s)
            {
                if (IsMark(c)) continue;
                dst[n++] = state.keepCase ? c : char.ToLowerInvariant(char.ToUpperInvariant(c));
            }
        });
    }

    private static int CountKept(string s)
    {
        int n = 0;
        foreach (char c in s) if (!IsMark(c)) n++;
        return n;
    }

    private static bool IsMark(char c) => c >= 0x300 && CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark;
}
