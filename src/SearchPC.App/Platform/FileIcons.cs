using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using SearchPC.Core.Search;

namespace SearchPC.App.Platform;

/// <summary>
/// Ícones de arquivos. Windows: ícones reais do shell (SHGetFileInfo), com cache por extensão.
/// Linux/macOS: ícones vetoriais Fluent coloridos por categoria (leves e nítidos em qualquer escala).
/// </summary>
public static class FileIcons
{
    private static readonly ConcurrentDictionary<string, IImage?> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string[] PerFile = { ".exe", ".lnk", ".ico", ".url", ".appref-ms", ".cpl", ".msc", ".scr" };

    /// <summary>O ícone depende do próprio arquivo (executáveis e atalhos do Windows).</summary>
    public static bool HasOwnIcon(string name) =>
        OperatingSystem.IsWindows() && Array.Exists(PerFile, e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Linux/macOS: os ícones vetoriais pertencem à thread que os cria, então são todos criados aqui, na de UI
    /// (a pesquisa rápida pede ícones em segundo plano).
    /// </summary>
    public static void Preload()
    {
        if (OperatingSystem.IsWindows()) return;
        foreach (var c in Enum.GetValues<FileCategory>()) Cache["G|" + c] = Glyph(c);
    }

    /// <summary>Ícone genérico pelo tipo (rápido, não acessa o disco).</summary>
    public static IImage? ForType(string name, bool isDirectory, bool large = false)
    {
        if (!OperatingSystem.IsWindows())
        {
            var cat = FileTypes.Categorize(name, isDirectory);
            return Cache.GetOrAdd("G|" + cat, _ => Glyph(cat));
        }
        string ext = isDirectory ? "<dir>" : Path.GetExtension(name);
        string key = (large ? "L|" : "S|") + ext;
        return Cache.GetOrAdd(key, _ =>
        {
            uint attrs = isDirectory ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;
            string probe = isDirectory ? "pasta" : "arquivo" + ext;
            return LoadWin(probe, attrs, SHGFI_USEFILEATTRIBUTES | (large ? SHGFI_LARGEICON : SHGFI_SMALLICON));
        });
    }

    /// <summary>Ícone do arquivo em si (executáveis, atalhos…). Lento: chame fora da thread de UI.</summary>
    public static IImage? ForFile(string path, bool large = false)
    {
        if (!OperatingSystem.IsWindows()) return ForType(Path.GetFileName(path), Directory.Exists(path), large);
        string key = (large ? "FL|" : "FS|") + path;
        if (Cache.TryGetValue(key, out var cached)) return cached;
        var img = LoadWin(path, 0, large ? SHGFI_LARGEICON : SHGFI_SMALLICON);
        if (Cache.Count < 20000) Cache[key] = img;
        return img;
    }

    /// <summary>Descrição do tipo ("Documento do Microsoft Word"…), como no gerenciador de arquivos.</summary>
    public static string TypeName(string name, bool isDirectory)
        => TypeNames.GetOrAdd(isDirectory ? (name.EndsWith(".app", StringComparison.OrdinalIgnoreCase) ? "<app>" : "<dir>") : Path.GetExtension(name),
            _ => LoadTypeName(name, isDirectory));

    private static readonly ConcurrentDictionary<string, string> TypeNames = new(StringComparer.OrdinalIgnoreCase);

    private static string LoadTypeName(string name, bool isDirectory)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = new SHFILEINFO();
            uint attrs = isDirectory ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;
            string probe = isDirectory ? "pasta" : "arquivo" + Path.GetExtension(name);
            SHGetFileInfo(probe, attrs, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_USEFILEATTRIBUTES | SHGFI_TYPENAME);
            if (!string.IsNullOrEmpty(info.szTypeName)) return info.szTypeName;
        }
        if (isDirectory) return name.EndsWith(".app", StringComparison.OrdinalIgnoreCase) ? "Aplicativo" : "Pasta";
        var ext = FileTypes.ExtensionOf(name).ToString();
        return ext.Length == 0 ? "Arquivo" : $"Arquivo {ext.ToUpperInvariant()}";
    }

    // ------------------------------------------------------------------ ícones vetoriais

    private static readonly Dictionary<FileCategory, (Symbol Symbol, uint Color)> Glyphs = new()
    {
        [FileCategory.Folder] = (Symbol.Folder, 0xFFE8A93A),
        [FileCategory.Application] = (Symbol.Apps, 0xFF4F7FE6),
        [FileCategory.Document] = (Symbol.DocumentText, 0xFF3D7BD9),
        [FileCategory.Image] = (Symbol.Image, 0xFF2E9E6A),
        [FileCategory.Audio] = (Symbol.MusicNote2, 0xFFD1478A),
        [FileCategory.Video] = (Symbol.Video, 0xFF8E5BD6),
        [FileCategory.Archive] = (Symbol.FolderZip, 0xFFB7862F),
        [FileCategory.Code] = (Symbol.Code, 0xFF2F9BA8),
        [FileCategory.Other] = (Symbol.Document, 0xFF8A8F98),
    };

    public static IImage Glyph(FileCategory category)
    {
        var (symbol, color) = Glyphs.TryGetValue(category, out var g) ? g : Glyphs[FileCategory.Other];
        return new SymbolImage
        {
            Symbol = symbol,
            IconVariant = category == FileCategory.Folder ? IconVariant.Filled : IconVariant.Regular,
            Foreground = new SolidColorBrush(Color.FromUInt32(color)),
        };
    }

    // ------------------------------------------------------------------ Windows (SHGetFileInfo)

    private static IImage? LoadWin(string path, uint attrs, uint flags)
    {
        var info = new SHFILEINFO();
        IntPtr res = SHGetFileInfo(path, attrs, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_ICON | flags);
        if (res == IntPtr.Zero || info.hIcon == IntPtr.Zero) return null;
        try { return IconToBitmap(info.hIcon); }
        catch { return null; }
        finally { DestroyIcon(info.hIcon); }
    }

    /// <summary>HICON → Bitmap BGRA (lê a imagem colorida e, se ela não tiver alfa, aplica a máscara).</summary>
    private static unsafe Bitmap? IconToBitmap(IntPtr hIcon)
    {
        if (!GetIconInfo(hIcon, out var ii)) return null;
        try
        {
            if (ii.hbmColor == IntPtr.Zero) return null;
            BITMAP bm;
            if (GetObject(ii.hbmColor, sizeof(BITMAP), &bm) == 0) return null;
            int w = bm.bmWidth, h = bm.bmHeight;
            var pixels = new byte[w * h * 4];
            var bi = new BITMAPINFO();
            bi.bmiHeader = new BITMAPINFOHEADER { biSize = sizeof(BITMAPINFOHEADER), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
            IntPtr dc = GetDC(IntPtr.Zero);
            try
            {
                fixed (byte* p = pixels)
                {
                    if (GetDIBits(dc, ii.hbmColor, 0, (uint)h, p, &bi, 0) == 0) return null;
                    bool hasAlpha = false;
                    for (int i = 3; i < pixels.Length; i += 4) if (pixels[i] != 0) { hasAlpha = true; break; }
                    if (!hasAlpha)
                    {
                        bool masked = false;
                        if (ii.hbmMask != IntPtr.Zero)
                        {
                            var mask = new byte[w * h * 4];
                            fixed (byte* m = mask)
                            {
                                var mi = bi;
                                if (GetDIBits(dc, ii.hbmMask, 0, (uint)h, m, &mi, 0) != 0)
                                {
                                    for (int i = 0; i < pixels.Length; i += 4) pixels[i + 3] = mask[i] == 0 ? (byte)255 : (byte)0;
                                    masked = true;
                                }
                            }
                        }
                        if (!masked) for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
                    }
                    return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Unpremul, (IntPtr)p, new PixelSize(w, h), new Vector(96, 96), w * 4);
                }
            }
            finally { ReleaseDC(IntPtr.Zero, dc); }
        }
        finally
        {
            if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
            if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
        }
    }

    private const uint SHGFI_ICON = 0x100, SHGFI_LARGEICON = 0x0, SHGFI_SMALLICON = 0x1, SHGFI_USEFILEATTRIBUTES = 0x10, SHGFI_TYPENAME = 0x400;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x10, FILE_ATTRIBUTE_NORMAL = 0x80;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO { public int fIcon; public int xHotspot; public int yHotspot; public IntPtr hbmMask; public IntPtr hbmColor; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP { public int bmType, bmWidth, bmHeight, bmWidthBytes; public ushort bmPlanes, bmBitsPixel; public IntPtr bmBits; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public fixed uint bmiColors[256]; // espaço para a tabela de cores que o GetDIBits pode escrever
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr hIcon);
    [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO info);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern unsafe int GetObject(IntPtr h, int size, void* obj);
    [DllImport("gdi32.dll")] private static extern unsafe int GetDIBits(IntPtr dc, IntPtr bmp, uint start, uint lines, void* bits, void* info, uint usage);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
}
