using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using SearchPC.App.Services;

namespace SearchPC.App.Platform;

/// <summary>Abrir, mostrar na pasta, copiar etc. — com a implementação nativa de cada sistema.</summary>
public static class ShellActions
{
    public static bool CanOpenWith => OperatingSystem.IsWindows();
    public static bool CanShowProperties => OperatingSystem.IsWindows();

    public static string FileManagerName =>
        OperatingSystem.IsWindows() ? "Explorer" : OperatingSystem.IsMacOS() ? "Finder" : "gerenciador de arquivos";

    public static void Open(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path) ?? "" });
            else
                Run(OperatingSystem.IsMacOS() ? "open" : "xdg-open", path);
        }
        catch (Exception ex)
        {
            Dialogs.Error($"Não foi possível abrir:\n{path}\n\n{ex.Message}");
        }
    }

    public static void OpenUrl(string url)
    {
        try
        {
            if (OperatingSystem.IsWindows()) Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            else Run(OperatingSystem.IsMacOS() ? "open" : "xdg-open", url);
        }
        catch (Exception ex) { Log.Error("Abrir " + url, ex); }
    }

    /// <summary>Abre o gerenciador de arquivos com o item selecionado.</summary>
    public static void Reveal(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows()) Process.Start("explorer.exe", $"/select,\"{path}\"");
            else if (OperatingSystem.IsMacOS()) Run("open", "-R", path);
            else RevealLinux(path);
        }
        catch (Exception ex) { Dialogs.Error(ex.Message); }
    }

    /// <summary>Linux: interface padrão org.freedesktop.FileManager1 (Nautilus, Dolphin, Nemo…); senão abre a pasta.</summary>
    private static void RevealLinux(string path)
    {
        try
        {
            var uri = new Uri(path).AbsoluteUri;
            var p = Process.Start(new ProcessStartInfo("dbus-send",
                new[] { "--session", "--print-reply", "--dest=org.freedesktop.FileManager1", "/org/freedesktop/FileManager1",
                        "org.freedesktop.FileManager1.ShowItems", $"array:string:{uri}", "string:" })
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true });
            if (p != null && p.WaitForExit(3000) && p.ExitCode == 0) return;
        }
        catch { /* sem dbus-send */ }
        Run("xdg-open", Directory.Exists(path) ? path : Path.GetDirectoryName(path) ?? "/");
    }

    public static void OpenWith(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { Process.Start("rundll32.exe", $"shell32.dll,OpenAs_RunDLL \"{path}\""); } catch { }
    }

    public static void ShowProperties(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        var info = new SHELLEXECUTEINFO
        {
            cbSize = Marshal.SizeOf<SHELLEXECUTEINFO>(),
            lpVerb = "properties",
            lpFile = path,
            nShow = 5,
            fMask = 0x0000000C, // SEE_MASK_INVOKEIDLIST
        };
        ShellExecuteEx(ref info);
    }

    private static void Run(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process.Start(psi);
    }

    // ------------------------------------------------------------------ área de transferência

    private static IClipboard? Clipboard => App.Current?.ClipboardOwner?.Clipboard;

    public static async void CopyText(string text)
    {
        try { if (Clipboard is { } c) await c.SetTextAsync(text); } catch { }
    }

    /// <summary>Copia os arquivos (colar no gerenciador de arquivos cola os próprios arquivos).</summary>
    public static async void CopyFiles(IEnumerable<string> paths)
    {
        var owner = App.Current?.ClipboardOwner;
        if (owner?.Clipboard is not { } clipboard) return;
        try
        {
            var items = await ToStorageItems(owner, paths);
            if (items.Count > 0) await clipboard.SetFilesAsync(items);
        }
        catch { }
    }

    public static async Task<List<IStorageItem>> ToStorageItems(TopLevel owner, IEnumerable<string> paths)
    {
        var list = new List<IStorageItem>();
        foreach (var p in paths)
        {
            var uri = new Uri(p);
            IStorageItem? item = Directory.Exists(p)
                ? await owner.StorageProvider.TryGetFolderFromPathAsync(uri)
                : await owner.StorageProvider.TryGetFileFromPathAsync(uri);
            if (item != null) list.Add(item);
        }
        return list;
    }

    // ------------------------------------------------------------------ formatação

    public static string FormatSize(long size)
    {
        if (size < 0) return "";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = size;
        int u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return u == 0 ? $"{size:N0} B" : $"{v:N1} {units[u]}";
    }

    public static string FormatDate(long fileTimeUtc)
    {
        if (fileTimeUtc <= 0) return "";
        try { return DateTime.FromFileTimeUtc(fileTimeUtc).ToLocalTime().ToString("dd/MM/yyyy HH:mm"); }
        catch { return ""; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHELLEXECUTEINFO
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        public string? lpVerb;
        public string? lpFile;
        public string? lpParameters;
        public string? lpDirectory;
        public int nShow;
        public IntPtr hInstApp;
        public IntPtr lpIDList;
        public string? lpClass;
        public IntPtr hkeyClass;
        public uint dwHotKey;
        public IntPtr hIcon;
        public IntPtr hProcess;
    }

    [SupportedOSPlatform("windows")]
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool ShellExecuteEx(ref SHELLEXECUTEINFO lpExecInfo);
}
