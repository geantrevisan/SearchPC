using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SearchPC.App.Services;

/// <summary>Ícones do shell do Windows (SHGetFileInfo) com cache por extensão.</summary>
public static class ShellIcons
{
    private static readonly ConcurrentDictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    // extensões cujo ícone depende do próprio arquivo
    private static readonly string[] PerFile = { ".exe", ".lnk", ".ico", ".url", ".appref-ms", ".cpl", ".msc", ".scr" };

    public static bool HasOwnIcon(string name) => Array.Exists(PerFile, e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    /// <summary>Ícone genérico pelo tipo (rápido, não acessa o disco).</summary>
    public static ImageSource? ForType(string name, bool isDirectory, bool large = false)
    {
        string key = (large ? "L|" : "S|") + (isDirectory ? "<dir>" : Path.GetExtension(name));
        return Cache.GetOrAdd(key, _ =>
        {
            uint attrs = isDirectory ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;
            string probe = isDirectory ? "pasta" : "arquivo" + Path.GetExtension(name);
            return Load(probe, attrs, SHGFI_USEFILEATTRIBUTES | (large ? SHGFI_LARGEICON : SHGFI_SMALLICON));
        });
    }

    /// <summary>Ícone do arquivo em si (executáveis, atalhos…). Lento: chame fora da thread de UI.</summary>
    public static ImageSource? ForFile(string path, bool large = false)
    {
        string key = (large ? "FL|" : "FS|") + path;
        if (Cache.TryGetValue(key, out var cached)) return cached;
        var img = Load(path, 0, large ? SHGFI_LARGEICON : SHGFI_SMALLICON);
        if (Cache.Count < 20000) Cache[key] = img;
        return img;
    }

    private static ImageSource? Load(string path, uint attrs, uint flags)
    {
        var info = new SHFILEINFO();
        IntPtr res = SHGetFileInfo(path, attrs, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_ICON | flags);
        if (res == IntPtr.Zero || info.hIcon == IntPtr.Zero) return null;
        try
        {
            var src = Imaging.CreateBitmapSourceFromHIcon(info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        catch { return null; }
        finally { DestroyIcon(info.hIcon); }
    }

    private const uint SHGFI_ICON = 0x100, SHGFI_LARGEICON = 0x0, SHGFI_SMALLICON = 0x1, SHGFI_USEFILEATTRIBUTES = 0x10;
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

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    /// <summary>Descrição do tipo ("Documento do Microsoft Word"…), como no Explorer.</summary>
    public static string TypeName(string name, bool isDirectory)
    {
        var info = new SHFILEINFO();
        uint attrs = isDirectory ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;
        string probe = isDirectory ? "pasta" : "arquivo" + Path.GetExtension(name);
        SHGetFileInfo(probe, attrs, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_USEFILEATTRIBUTES | 0x400 /*SHGFI_TYPENAME*/);
        return info.szTypeName ?? "";
    }
}
