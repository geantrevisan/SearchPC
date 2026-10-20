using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using SearchPC.Core;

namespace SearchPC.App.Services;

/// <summary>
/// Efeitos do DWM do Windows 11: Mica/Acrílico (DWMWA_SYSTEMBACKDROP_TYPE), modo escuro da moldura
/// e cantos arredondados. No Windows 10 retorna false e a janela usa fundo sólido.
/// </summary>
public static class WindowEffects
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMSBT_NONE = 1, DWMSBT_MAINWINDOW = 2 /* Mica */, DWMSBT_TRANSIENTWINDOW = 3 /* Acrílico */;
    private const int DWMWCP_ROUND = 2;

    /// <summary>Windows 11 22H2 (build 22621) ou superior.</summary>
    public static bool SupportsBackdrop => Environment.OSVersion.Version.Build >= 22621;
    public static bool SupportsRoundCorners => Environment.OSVersion.Version.Build >= 22000;

    /// <summary>Aplica o efeito. Retorna true se o fundo da janela deve ficar transparente.</summary>
    public static bool Apply(Window window, BackdropKind kind, bool dark)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return false;

        try
        {
            int d = dark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref d, sizeof(int));
            if (SupportsRoundCorners)
            {
                int corner = DWMWCP_ROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
            }

            if (!SupportsBackdrop || kind == BackdropKind.Solid)
            {
                int none = DWMSBT_NONE;
                if (SupportsBackdrop) DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref none, sizeof(int));
                SetTransparentComposition(hwnd, false);
                return false;
            }

            SetTransparentComposition(hwnd, true);
            var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            DwmExtendFrameIntoClientArea(hwnd, ref margins);
            int type = kind == BackdropKind.Mica ? DWMSBT_MAINWINDOW : DWMSBT_TRANSIENTWINDOW;
            return DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref type, sizeof(int)) == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Com WindowChrome + GlassFrameThickness=-1 o DWM ainda desenha os botões nativos (—, □, ×)
    /// por baixo dos nossos. Tirar WS_SYSMENU os esconde (minimizar/maximizar continuam funcionando).
    /// </summary>
    public static void HideNativeCaptionButtons(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        const int GWL_STYLE = -16;
        const long WS_SYSMENU = 0x00080000;
        long style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
        SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(style & ~WS_SYSMENU));
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    private static void SetTransparentComposition(IntPtr hwnd, bool transparent)
    {
        var src = HwndSource.FromHwnd(hwnd);
        if (src?.CompositionTarget != null)
            src.CompositionTarget.BackgroundColor = transparent ? Colors.Transparent : SystemColors.WindowColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS { public int Left, Right, Top, Bottom; }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);
}
