using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using SearchPC.Core;

namespace SearchPC.App.Services;

/// <summary>
/// Tema claro/escuro e cor de destaque. A paleta fica em Styles/Theme.axaml (ThemeDictionaries);
/// aqui só escolhemos a variante e trocamos os recursos que dependem da cor de destaque —
/// tanto os nossos ("Brush.Accent"…) quanto os do tema Fluent ("SystemAccentColor"…).
/// </summary>
public static class ThemeManager
{
    public static readonly Color DefaultAccent = Color.FromRgb(0x2B, 0x6D, 0xE8);
    public static event Action? Changed;

    public static readonly (string Name, string Hex)[] AccentPresets =
    {
        ("Azul", "#2B6DE8"), ("Índigo", "#5B5FC7"), ("Roxo", "#8E44D0"), ("Rosa", "#D13A8C"),
        ("Vermelho", "#D83B3B"), ("Laranja", "#E67E22"), ("Verde", "#2E9E5B"), ("Turquesa", "#0F9BA8"), ("Grafite", "#5D6B7A"),
    };

    public static bool IsDark => Application.Current?.ActualThemeVariant == ThemeVariant.Dark;
    public static Color Accent { get; private set; } = DefaultAccent;

    /// <summary>Cor de destaque do sistema (Windows e macOS informam; no Linux depende do ambiente).</summary>
    public static Color? SystemAccent()
    {
        try
        {
            var values = Application.Current?.PlatformSettings?.GetColorValues();
            return values?.AccentColor1 is { A: > 0 } c ? c : null;
        }
        catch { return null; }
    }

    public static void Apply(AppSettings s)
    {
        var app = Application.Current;
        if (app == null) return;
        app.RequestedThemeVariant = s.Theme switch
        {
            ThemeMode.Dark => ThemeVariant.Dark,
            ThemeMode.Light => ThemeVariant.Light,
            _ => ThemeVariant.Default,
        };

        Accent = TryParse(s.Accent) ?? SystemAccent() ?? DefaultAccent;
        bool dark = IsDark;
        var r = app.Resources;
        r["Brush.Accent"] = new SolidColorBrush(Accent);
        r["Brush.AccentSubtle"] = new SolidColorBrush(Color.FromArgb((byte)(dark ? 0x48 : 0x30), Accent.R, Accent.G, Accent.B));
        r["Brush.OnAccent"] = new SolidColorBrush(Luminance(Accent) > 0.6 ? Colors.Black : Colors.White);

        // tema Fluent: botões de destaque, ToggleSwitch, seleção etc.
        r["SystemAccentColor"] = Accent;
        r["SystemAccentColorLight1"] = Mix(Accent, Colors.White, 0.15);
        r["SystemAccentColorLight2"] = Mix(Accent, Colors.White, 0.30);
        r["SystemAccentColorLight3"] = Mix(Accent, Colors.White, 0.45);
        r["SystemAccentColorDark1"] = Mix(Accent, Colors.Black, 0.15);
        r["SystemAccentColorDark2"] = Mix(Accent, Colors.Black, 0.30);
        r["SystemAccentColorDark3"] = Mix(Accent, Colors.Black, 0.45);

        r["RowHeight"] = s.CompactRows ? 28.0 : 36.0;
        Changed?.Invoke();
    }

    public static Color? TryParse(string? hex) =>
        !string.IsNullOrWhiteSpace(hex) && Color.TryParse(hex, out var c) ? c : null;

    private static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

    private static double Luminance(Color c) => (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255;
}
