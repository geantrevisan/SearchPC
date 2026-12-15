using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Win32;
using SearchPC.Core;

namespace SearchPC.App.Platform;

/// <summary>Iniciar com o sistema, reiniciar como administrador e outros detalhes de cada SO.</summary>
public static class SystemIntegration
{
    public static string OsName => OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux";

    private static string ExePath => Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule!.FileName;

    // ------------------------------------------------------------------ iniciar com o sistema

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static string LinuxAutostartFile => Path.Combine(
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x ? x : Path.Combine(Home, ".config"), "autostart", "searchpc.desktop");
    private static string MacLaunchAgent => Path.Combine(Home, "Library", "LaunchAgents", "io.github.geantrevisan.searchpc.plist");
    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static bool AutostartEnabled
    {
        get
        {
            if (OperatingSystem.IsWindows()) return WinRun() != null;
            return File.Exists(OperatingSystem.IsMacOS() ? MacLaunchAgent : LinuxAutostartFile);
        }
        set
        {
            if (OperatingSystem.IsWindows()) { SetWinRun(value); return; }
            string file = OperatingSystem.IsMacOS() ? MacLaunchAgent : LinuxAutostartFile;
            if (!value) { File.Delete(file); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, OperatingSystem.IsMacOS()
                ? $"""
                  <?xml version="1.0" encoding="UTF-8"?>
                  <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                  <plist version="1.0"><dict>
                    <key>Label</key><string>io.github.geantrevisan.searchpc</string>
                    <key>ProgramArguments</key><array><string>{System.Security.SecurityElement.Escape(ExePath)}</string><string>--tray</string></array>
                    <key>RunAtLoad</key><true/>
                  </dict></plist>
                  """
                : $"""
                  [Desktop Entry]
                  Type=Application
                  Name=SearchPC
                  Comment=Pesquisa instantânea de arquivos
                  Exec="{ExePath}" --tray
                  X-GNOME-Autostart-enabled=true
                  """);
        }
    }

    [SupportedOSPlatform("windows")]
    private static object? WinRun()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue("SearchPC");
    }

    [SupportedOSPlatform("windows")]
    private static void SetWinRun(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) k.SetValue("SearchPC", $"\"{ExePath}\" --tray");
        else k.DeleteValue("SearchPC", false);
    }

    // ------------------------------------------------------------------ administrador (só Windows: leitura da MFT)

    public static bool CanElevate => OperatingSystem.IsWindows() && !IndexManager.CheckElevated();

    /// <summary>Abre uma cópia elevada (UAC). Retorna false se o usuário cancelou.</summary>
    public static bool StartElevated()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            Process.Start(new ProcessStartInfo(ExePath, "--restarted") { UseShellExecute = true, Verb = "runas" });
            return true;
        }
        catch (Win32Exception) { return false; }
    }

    /// <summary>Abre uma pasta no gerenciador de arquivos.</summary>
    public static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        ShellActions.Open(path);
    }
}
