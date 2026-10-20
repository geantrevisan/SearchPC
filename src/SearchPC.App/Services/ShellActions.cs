using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;

namespace SearchPC.App.Services;

public static class ShellActions
{
    public static void Open(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path) ?? "" });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Não foi possível abrir:\n{path}\n\n{ex.Message}", "SearchPC", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    public static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "SearchPC"); }
    }

    /// <summary>Abre o Explorer com o item selecionado.</summary>
    public static void Reveal(string path)
    {
        try { Process.Start("explorer.exe", $"/select,\"{path}\""); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "SearchPC"); }
    }

    public static void OpenWith(string path)
    {
        try { Process.Start("rundll32.exe", $"shell32.dll,OpenAs_RunDLL \"{path}\""); }
        catch { }
    }

    public static void CopyText(string text)
    {
        try { Clipboard.SetText(text); } catch { }
    }

    public static void CopyFiles(IEnumerable<string> paths)
    {
        var list = new StringCollection();
        list.AddRange(paths.ToArray());
        try { Clipboard.SetFileDropList(list); } catch { }
    }

    public static void ShowProperties(string path)
    {
        var info = new SHELLEXECUTEINFO
        {
            cbSize = Marshal.SizeOf<SHELLEXECUTEINFO>(),
            lpVerb = "properties",
            lpFile = path,
            nShow = 5,
            fMask = SEE_MASK_INVOKEIDLIST,
        };
        ShellExecuteEx(ref info);
    }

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

    private const uint SEE_MASK_INVOKEIDLIST = 0x0000000C;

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

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool ShellExecuteEx(ref SHELLEXECUTEINFO lpExecInfo);
}
