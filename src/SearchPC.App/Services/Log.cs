using System;
using System.IO;
using SearchPC.Core;

namespace SearchPC.App.Services;

/// <summary>Log simples em %LOCALAPPDATA%\SearchPC\searchpc.log (limitado a ~1 MB).</summary>
public static class Log
{
    private static readonly object Gate = new();
    private static string FilePath => Path.Combine(AppSettings.DataFolder, "searchpc.log");

    public static void Info(string message) => Write("INFO", message);
    public static void Error(string context, Exception ex) => Write("ERRO", $"{context}: {ex}");

    private static void Write(string level, string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(AppSettings.DataFolder);
                var fi = new FileInfo(FilePath);
                if (fi.Exists && fi.Length > 1_000_000) File.Move(FilePath, FilePath + ".old", overwrite: true);
                File.AppendAllText(FilePath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {level} {message}{Environment.NewLine}");
            }
        }
        catch { /* log nunca derruba o app */ }
    }
}
