using System;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using SearchPC.Core;

namespace SearchPC.App.Services;

/// <summary>
/// Paleta claro/escuro no estilo Windows 11. Os pincéis ficam em Application.Resources
/// (chaves "Brush.*") e são trocados em tempo real — todos os controles usam DynamicResource.
/// </summary>
public static class ThemeManager
{
    public static bool IsDark { get; private set; }
    public static Color Accent { get; private set; } = Color.FromRgb(0x2B, 0x6D, 0xE8);
    public static event Action? Changed;

    public static readonly (string Name, string Hex)[] AccentPresets =
    {
        ("Azul", "#2B6DE8"), ("Índigo", "#5B5FC7"), ("Roxo", "#8E44D0"), ("Rosa", "#D13A8C"),
        ("Vermelho", "#D83B3B"), ("Laranja", "#E67E22"), ("Verde", "#2E9E5B"), ("Turquesa", "#0F9BA8"), ("Grafite", "#5D6B7A"),
    };

    public static void Apply(AppSettings s)
    {
        IsDark = s.Theme switch
        {
            ThemeMode.Dark => true,
            ThemeMode.Light => false,
            _ => SystemUsesDarkTheme(),
        };
        Accent = TryParse(s.Accent) ?? SystemAccent() ?? Color.FromRgb(0x2B, 0x6D, 0xE8);

        var r = Application.Current.Resources;
        void Set(string key, string hex) => r["Brush." + key] = Freeze(new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)));
        void SetC(string key, Color c) => r["Brush." + key] = Freeze(new SolidColorBrush(c));

        if (IsDark)
        {
            Set("WindowBg", "#202020");
            Set("LayerBg", "#4C3A3A3A");
            Set("NavBg", "#00000000");
            Set("CardBg", "#0DFFFFFF");
            Set("CardStroke", "#12FFFFFF");
            Set("ControlBg", "#0FFFFFFF");
            Set("ControlHover", "#15FFFFFF");
            Set("ControlPressed", "#08FFFFFF");
            Set("ControlStroke", "#18FFFFFF");
            Set("InputBg", "#0BFFFFFF");
            Set("InputFocusBg", "#E61C1C1C");
            Set("SubtleHover", "#0FFFFFFF");
            Set("SubtlePressed", "#0AFFFFFF");
            Set("TextPrimary", "#FFFFFFFF");
            Set("TextSecondary", "#C5FFFFFF");
            Set("TextTertiary", "#87FFFFFF");
            Set("Divider", "#15FFFFFF");
            Set("ScrollThumb", "#8BFFFFFF");
            Set("PopupBg", "#2C2C2C");
            Set("SpotTint", "#59202020");
            Set("SpotSolid", "#F5252528");
        }
        else
        {
            Set("WindowBg", "#F3F3F3");
            Set("LayerBg", "#80FFFFFF");
            Set("NavBg", "#00000000");
            Set("CardBg", "#B3FFFFFF");
            Set("CardStroke", "#0F000000");
            Set("ControlBg", "#B3FFFFFF");
            Set("ControlHover", "#80F9F9F9");
            Set("ControlPressed", "#4DF9F9F9");
            Set("ControlStroke", "#1F000000");
            Set("InputBg", "#B3FFFFFF");
            Set("InputFocusBg", "#FFFFFFFF");
            Set("SubtleHover", "#0A000000");
            Set("SubtlePressed", "#06000000");
            Set("TextPrimary", "#E4000000");
            Set("TextSecondary", "#9E000000");
            Set("TextTertiary", "#72000000");
            Set("Divider", "#14000000");
            Set("ScrollThumb", "#72000000");
            Set("PopupBg", "#F9F9F9");
            Set("SpotTint", "#40F3F3F3");
            Set("SpotSolid", "#F7F6F6F8");
        }

        SetC("Accent", Accent);
        SetC("AccentHover", Mix(Accent, IsDark ? Colors.White : Colors.Black, 0.12));
        SetC("AccentSubtle", Color.FromArgb((byte)(IsDark ? 0x48 : 0x30), Accent.R, Accent.G, Accent.B));
        SetC("OnAccent", Luminance(Accent) > 0.6 ? Colors.Black : Colors.White);

        r["RowHeight"] = s.CompactRows ? 28.0 : 36.0;
        Changed?.Invoke();
    }

    private static SolidColorBrush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

    public static bool SystemUsesDarkTheme()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return false; }
    }

    /// <summary>Cor de destaque do Windows (HKCU\Software\Microsoft\Windows\DWM\AccentColor, formato ABGR).</summary>
    public static Color? SystemAccent()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM");
            if (k?.GetValue("AccentColor") is int abgr)
            {
                uint v = unchecked((uint)abgr);
                return Color.FromRgb((byte)(v & 0xFF), (byte)((v >> 8) & 0xFF), (byte)((v >> 16) & 0xFF));
            }
        }
        catch { }
        return null;
    }

    public static Color? TryParse(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        try { return (Color)ColorConverter.ConvertFromString(hex); } catch { return null; }
    }

    private static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

    private static double Luminance(Color c) => (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255;
}
