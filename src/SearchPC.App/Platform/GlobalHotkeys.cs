using System.Runtime.InteropServices;
using Avalonia.Threading;
using SearchPC.Core.Input;

namespace SearchPC.App.Platform;

/// <summary>
/// Atalhos de teclado globais (funcionam com o SearchPC em segundo plano).
/// Windows: RegisterHotKey (ou gancho de teclado para os atalhos do sistema, como Win+Espaço) · Linux: XGrabKey (X11/XWayland) · macOS: RegisterEventHotKey (Carbon).
/// No Wayland puro não existe atalho global para apps: o usuário cria um atalho do sistema
/// que executa "searchpc --spotlight" (a instância aberta recebe o pedido).
/// </summary>
public abstract class GlobalHotkeys : IDisposable
{
    public static GlobalHotkeys Create()
    {
        try
        {
            if (OperatingSystem.IsWindows()) return new Win32Hotkeys();
            if (OperatingSystem.IsMacOS()) return new MacHotkeys();
            if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("DISPLAY") is { Length: > 0 }) return new X11Hotkeys();
        }
        catch (Exception ex) { Services.Log.Error("Atalhos globais", ex); }
        return new NoHotkeys();
    }

    /// <summary>Por que os atalhos não funcionam neste sistema (null se funcionam).</summary>
    public virtual string? Unsupported => null;

    /// <summary>Registra "Ctrl+Alt+F", "Alt+Space", "Win+Shift+S"… Retorna false se o atalho estiver ocupado.</summary>
    public abstract bool Register(string gesture, Action handler);
    public abstract void UnregisterAll();
    /// <summary>
    /// Enquanto um atalho é gravado, entrega as combinações que o sistema não deixa chegar à janela
    /// (no Windows, as com a tecla Windows). null desliga.
    /// </summary>
    public virtual void Capture(Action<string>? onGesture) { }
    public virtual void Dispose() => UnregisterAll();

    [Flags]
    protected enum Mods { None = 0, Ctrl = 1, Alt = 2, Shift = 4, Meta = 8 }

    /// <summary>Divide o atalho em modificadores e o nome da tecla (no formato do enum Key do Avalonia).</summary>
    protected static bool TryParse(string gesture, out Mods mods, out string key)
    {
        mods = Mods.None; key = "";
        if (string.IsNullOrWhiteSpace(gesture)) return false;
        foreach (var raw in gesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl": case "control": mods |= Mods.Ctrl; break;
                case "alt": case "option": mods |= Mods.Alt; break;
                case "shift": mods |= Mods.Shift; break;
                case "win": case "windows": case "meta": case "cmd": case "super": mods |= Mods.Meta; break;
                default: key = raw; break;
            }
        }
        return key.Length > 0;
    }

    /// <summary>"D1" → '1', "A" → 'A'; teclas com nome ficam como estão.</summary>
    protected static char? CharOf(string key)
    {
        if (key.Length == 1 && char.IsLetterOrDigit(key[0])) return char.ToUpperInvariant(key[0]);
        if (key.Length == 2 && key[0] == 'D' && char.IsDigit(key[1])) return key[1];
        if (key.StartsWith("NumPad", StringComparison.Ordinal) && key.Length == 7 && char.IsDigit(key[6])) return key[6];
        return null;
    }

    protected static void Raise(Action handler) => Dispatcher.UIThread.Post(handler);
}

internal sealed class NoHotkeys : GlobalHotkeys
{
    public override string? Unsupported => OperatingSystem.IsLinux()
        ? "No Wayland os apps não podem registrar atalhos globais. Crie um atalho do sistema que execute: searchpc --spotlight"
        : "Atalhos globais indisponíveis neste sistema.";
    public override bool Register(string gesture, Action handler) => false;
    public override void UnregisterAll() { }
}

// ====================================================================== Windows

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class Win32Hotkeys : GlobalHotkeys
{
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_WIN = 0x8, MOD_NOREPEAT = 0x4000;
    private readonly WndProc _proc;
    private readonly IntPtr _hwnd;
    private readonly Dictionary<int, Action> _handlers = new();
    private int _nextId = 0x5EA0;
    private KeyboardHook? _hook; // só existe enquanto algum atalho precisa dele

    public Win32Hotkeys()
    {
        // janela de mensagens oculta; o laço de mensagens do Avalonia (mesma thread) entrega o WM_HOTKEY
        _proc = Proc;
        var wc = new WNDCLASSEX
        {
            cbSize = Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
            hInstance = GetModuleHandle(null),
            lpszClassName = "SearchPC.Hotkeys." + Environment.ProcessId,
        };
        RegisterClassEx(ref wc);
        _hwnd = CreateWindowEx(0, wc.lpszClassName, "", 0, 0, 0, 0, 0, new IntPtr(-3) /* HWND_MESSAGE */, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
    }

    public override bool Register(string gesture, Action handler)
    {
        if (_hwnd == IntPtr.Zero || !TryParse(gesture, out var mods, out var key)) return false;
        uint vk = VirtualKey(key);
        if (vk == 0) return false;
        uint m = MOD_NOREPEAT | (mods.HasFlag(Mods.Ctrl) ? MOD_CONTROL : 0) | (mods.HasFlag(Mods.Alt) ? MOD_ALT : 0)
                 | (mods.HasFlag(Mods.Shift) ? MOD_SHIFT : 0) | (mods.HasFlag(Mods.Meta) ? MOD_WIN : 0);
        int id = _nextId++;
        // Win+Espaço é tratado pelo próprio Windows mesmo quando o registro é aceito
        if (!(mods.HasFlag(Mods.Meta) && key == "Space") && RegisterHotKey(_hwnd, id, m, vk))
        {
            _handlers[id] = handler;
            return true;
        }
        // atalhos com a tecla Windows costumam ser do sistema: intercepta antes dele.
        // Nos demais, quem ocupa é outro programa, e tomar o atalho dele seria surpresa.
        if (!mods.HasFlag(Mods.Meta) || !EnsureHook()) return false;
        _hook!.Add((HotkeyModifiers)(int)mods, vk, () => Raise(() => { KeyboardHook.AllowForeground(); handler(); }));
        return true;
    }

    private bool EnsureHook()
    {
        try { _hook ??= new KeyboardHook(); }
        catch (Exception ex) { Services.Log.Error("Gancho de teclado", ex); }
        return _hook != null;
    }

    /// <summary>Remove o gancho se ninguém voltou a usá-lo (trocar um atalho cancela e registra tudo de novo).</summary>
    private void ReleaseHookIfIdle() => Dispatcher.UIThread.Post(() =>
    {
        if (_hook is not { IsIdle: true } idle) return;
        _hook = null;
        idle.Dispose();
    }, DispatcherPriority.Background);

    public override void Capture(Action<string>? onGesture)
    {
        if (onGesture == null)
        {
            _hook?.Capture(null);
            ReleaseHookIfIdle();
        }
        else if (EnsureHook())
        {
            _hook!.Capture((mods, vk) =>
            {
                if (KeyName(vk) is not { } key) return;
                var parts = new[] { HotkeyModifiers.Ctrl, HotkeyModifiers.Alt, HotkeyModifiers.Shift, HotkeyModifiers.Win }.Where(x => mods.HasFlag(x));
                string gesture = string.Join("+", parts.Select(x => x.ToString()).Append(key));
                Raise(() => onGesture(gesture));
            });
        }
    }

    public override void UnregisterAll()
    {
        foreach (var id in _handlers.Keys) UnregisterHotKey(_hwnd, id);
        _handlers.Clear();
        _hook?.Clear();
        ReleaseHookIfIdle();
    }

    public override void Dispose()
    {
        UnregisterAll();
        _hook?.Dispose();
        _hook = null;
        if (_hwnd != IntPtr.Zero) DestroyWindow(_hwnd);
    }

    private IntPtr Proc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_HOTKEY && _handlers.TryGetValue(wParam.ToInt32(), out var h)) { Raise(h); return IntPtr.Zero; }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private static readonly string[] NamedKeys =
    {
        "Space", "Enter", "Tab", "Back", "Insert", "Delete", "Home", "End", "PageUp", "PageDown", "Left", "Up", "Right", "Down",
        "OemComma", "OemPeriod", "OemMinus", "OemPlus", "Oem1", "Oem2", "Oem3", "Oem4", "Oem5", "Oem6", "Oem7",
    };

    /// <summary>Inverso de <see cref="VirtualKey"/>.</summary>
    private static string? KeyName(uint vk) => vk switch
    {
        >= 'A' and <= 'Z' => ((char)vk).ToString(),
        >= '0' and <= '9' => "D" + (char)vk,
        >= 0x70 and <= 0x87 => "F" + (vk - 0x6F),
        _ => Array.Find(NamedKeys, k => VirtualKey(k) == vk),
    };

    private static uint VirtualKey(string key)
    {
        if (CharOf(key) is char c) return c;
        if (key.Length >= 2 && key[0] == 'F' && int.TryParse(key.AsSpan(1), out int f) && f is >= 1 and <= 24) return (uint)(0x70 + f - 1);
        return key switch
        {
            "Space" => 0x20, "Enter" or "Return" => 0x0D, "Tab" => 0x09, "Escape" => 0x1B, "Back" => 0x08,
            "Insert" => 0x2D, "Delete" => 0x2E, "Home" => 0x24, "End" => 0x23, "PageUp" or "Prior" => 0x21, "PageDown" or "Next" => 0x22,
            "Left" => 0x25, "Up" => 0x26, "Right" => 0x27, "Down" => 0x28,
            "OemComma" => 0xBC, "OemPeriod" => 0xBE, "OemMinus" => 0xBD, "OemPlus" => 0xBB,
            "Oem1" or "OemSemicolon" => 0xBA, "Oem2" or "OemQuestion" => 0xBF, "Oem3" or "OemTilde" => 0xC0,
            "Oem4" or "OemOpenBrackets" => 0xDB, "Oem5" or "OemPipe" => 0xDC, "Oem6" or "OemCloseBrackets" => 0xDD, "Oem7" or "OemQuotes" => 0xDE,
            _ => 0,
        };
    }

    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public int cbSize; public uint style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string? lpszMenuName; public string lpszClassName; public IntPtr hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(int exStyle, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}

// ====================================================================== Linux (X11)

internal sealed class X11Hotkeys : GlobalHotkeys
{
    private const int KeyPress = 2, GrabModeAsync = 1;
    private const uint ShiftMask = 1, LockMask = 2, ControlMask = 4, Mod1Mask = 8 /* Alt */, Mod2Mask = 16 /* NumLock */, Mod4Mask = 64 /* Super */;
    private static readonly uint[] IgnoredCombos = { 0, LockMask, Mod2Mask, LockMask | Mod2Mask };

    private readonly IntPtr _display;
    private readonly IntPtr _root;
    private readonly object _gate = new();
    private readonly List<(int Keycode, uint Mods, Action Handler)> _grabs = new();
    private readonly Thread _thread;
    private volatile bool _stop;
    private static volatile bool _grabFailed;
    private static readonly XErrorHandler ErrorHandler = (_, _) => { _grabFailed = true; return 0; };

    public X11Hotkeys()
    {
        XInitThreads();
        _display = XOpenDisplay(IntPtr.Zero);
        if (_display == IntPtr.Zero) throw new InvalidOperationException("Não foi possível conectar ao servidor X.");
        _root = XDefaultRootWindow(_display);
        XSetErrorHandler(ErrorHandler);
        _thread = new Thread(Loop) { IsBackground = true, Name = "X11 hotkeys" };
        _thread.Start();
    }

    public override bool Register(string gesture, Action handler)
    {
        if (!TryParse(gesture, out var mods, out var key)) return false;
        var sym = XStringToKeysym(KeysymName(key));
        if (sym == IntPtr.Zero) return false;
        int code = XKeysymToKeycode(_display, sym);
        if (code == 0) return false;
        uint m = (mods.HasFlag(Mods.Ctrl) ? ControlMask : 0) | (mods.HasFlag(Mods.Alt) ? Mod1Mask : 0)
                 | (mods.HasFlag(Mods.Shift) ? ShiftMask : 0) | (mods.HasFlag(Mods.Meta) ? Mod4Mask : 0);
        lock (_gate)
        {
            _grabFailed = false;
            foreach (var extra in IgnoredCombos) XGrabKey(_display, code, m | extra, _root, true, GrabModeAsync, GrabModeAsync);
            XSync(_display, false);
            if (_grabFailed)
            {
                foreach (var extra in IgnoredCombos) XUngrabKey(_display, code, m | extra, _root);
                XSync(_display, false);
                return false;
            }
            _grabs.Add((code, m, handler));
        }
        return true;
    }

    public override void UnregisterAll()
    {
        lock (_gate)
        {
            foreach (var (code, m, _) in _grabs)
                foreach (var extra in IgnoredCombos) XUngrabKey(_display, code, m | extra, _root);
            _grabs.Clear();
            XSync(_display, false);
        }
    }

    public override void Dispose()
    {
        UnregisterAll();
        _stop = true;
        _thread.Join(500);
        XCloseDisplay(_display);
    }

    private void Loop()
    {
        var ev = new byte[192]; // XEvent
        while (!_stop)
        {
            bool pending;
            lock (_gate) pending = XPending(_display) > 0;
            if (!pending) { Thread.Sleep(40); continue; }
            lock (_gate) XNextEvent(_display, ev);
            if (BitConverter.ToInt32(ev, 0) != KeyPress) continue;
            // XKeyEvent (64 bits): state em 80, keycode em 84
            uint state = BitConverter.ToUInt32(ev, 80) & (ShiftMask | ControlMask | Mod1Mask | Mod4Mask);
            int keycode = BitConverter.ToInt32(ev, 84);
            Action? hit = null;
            lock (_gate)
                foreach (var g in _grabs)
                    if (g.Keycode == keycode && g.Mods == state) { hit = g.Handler; break; }
            if (hit != null) Raise(hit);
        }
    }

    private static string KeysymName(string key)
    {
        if (CharOf(key) is char c) return char.IsLetter(c) ? char.ToLowerInvariant(c).ToString() : c.ToString();
        return key switch
        {
            "Space" => "space", "Enter" or "Return" => "Return", "Tab" => "Tab", "Escape" => "Escape", "Back" => "BackSpace",
            "OemComma" => "comma", "OemPeriod" => "period", "OemMinus" => "minus", "OemPlus" => "equal",
            "Oem3" or "OemTilde" => "grave", "Oem1" or "OemSemicolon" => "semicolon", "Oem2" or "OemQuestion" => "slash",
            "PageUp" or "Prior" => "Prior", "PageDown" or "Next" => "Next",
            _ => key, // F1…F12, Home, End, Insert, Delete, Left, Up…
        };
    }

    private delegate int XErrorHandler(IntPtr display, IntPtr error);
    private const string Lib = "libX11.so.6";
    [DllImport(Lib)] private static extern int XInitThreads();
    [DllImport(Lib)] private static extern IntPtr XOpenDisplay(IntPtr name);
    [DllImport(Lib)] private static extern int XCloseDisplay(IntPtr display);
    [DllImport(Lib)] private static extern IntPtr XDefaultRootWindow(IntPtr display);
    [DllImport(Lib)] private static extern IntPtr XSetErrorHandler(XErrorHandler handler);
    [DllImport(Lib)] private static extern IntPtr XStringToKeysym(string name);
    [DllImport(Lib)] private static extern byte XKeysymToKeycode(IntPtr display, IntPtr keysym);
    [DllImport(Lib)] private static extern int XGrabKey(IntPtr display, int keycode, uint modifiers, IntPtr window, bool ownerEvents, int pointerMode, int keyboardMode);
    [DllImport(Lib)] private static extern int XUngrabKey(IntPtr display, int keycode, uint modifiers, IntPtr window);
    [DllImport(Lib)] private static extern int XSync(IntPtr display, bool discard);
    [DllImport(Lib)] private static extern int XPending(IntPtr display);
    [DllImport(Lib)] private static extern int XNextEvent(IntPtr display, byte[] ev);
}

// ====================================================================== macOS (Carbon)

internal sealed class MacHotkeys : GlobalHotkeys
{
    private const uint cmdKey = 0x100, shiftKey = 0x200, optionKey = 0x800, controlKey = 0x1000;
    private const uint kEventClassKeyboard = 0x6B657962; // 'keyb'
    private const uint kEventHotKeyPressed = 5;
    private const uint kEventParamDirectObject = 0x2D2D2D2D; // '----'
    private const uint typeEventHotKeyID = 0x686B6964; // 'hkid'
    private const uint Signature = 0x53504321; // 'SPC!'

    private readonly Dictionary<uint, (IntPtr Ref, Action Handler)> _keys = new();
    private readonly EventHandlerProc _proc;
    private uint _nextId = 1;

    public MacHotkeys()
    {
        _proc = OnEvent;
        var spec = new EventTypeSpec { eventClass = kEventClassKeyboard, eventKind = kEventHotKeyPressed };
        InstallEventHandler(GetApplicationEventTarget(), Marshal.GetFunctionPointerForDelegate(_proc), 1, ref spec, IntPtr.Zero, out _);
    }

    public override bool Register(string gesture, Action handler)
    {
        if (!TryParse(gesture, out var mods, out var key)) return false;
        int code = KeyCode(key);
        if (code < 0) return false;
        uint m = (mods.HasFlag(Mods.Ctrl) ? controlKey : 0) | (mods.HasFlag(Mods.Alt) ? optionKey : 0)
                 | (mods.HasFlag(Mods.Shift) ? shiftKey : 0) | (mods.HasFlag(Mods.Meta) ? cmdKey : 0);
        uint id = _nextId++;
        var hk = new EventHotKeyID { signature = Signature, id = id };
        if (RegisterEventHotKey((uint)code, m, hk, GetApplicationEventTarget(), 0, out var r) != 0) return false;
        _keys[id] = (r, handler);
        return true;
    }

    public override void UnregisterAll()
    {
        foreach (var (r, _) in _keys.Values) UnregisterEventHotKey(r);
        _keys.Clear();
    }

    private int OnEvent(IntPtr next, IntPtr ev, IntPtr data)
    {
        if (GetEventParameter(ev, kEventParamDirectObject, typeEventHotKeyID, IntPtr.Zero, (uint)Marshal.SizeOf<EventHotKeyID>(), IntPtr.Zero, out var hk) == 0
            && hk.signature == Signature && _keys.TryGetValue(hk.id, out var entry))
            Raise(entry.Handler);
        return 0;
    }

    /// <summary>Códigos virtuais do teclado ANSI do Mac (kVK_*).</summary>
    private static int KeyCode(string key)
    {
        const string letters = "ASDFHGZXCV?BQWERYT123465=97-80]OU[IP?LJ'K;\\,/NM.";
        if (CharOf(key) is char c)
        {
            int i = letters.IndexOf(c);
            return i >= 0 && letters[i] != '?' ? i : -1;
        }
        if (key.Length >= 2 && key[0] == 'F' && int.TryParse(key.AsSpan(1), out int f))
            return f switch { 1 => 122, 2 => 120, 3 => 99, 4 => 118, 5 => 96, 6 => 97, 7 => 98, 8 => 100, 9 => 101, 10 => 109, 11 => 103, 12 => 111, _ => -1 };
        return key switch
        {
            "Space" => 49, "Enter" or "Return" => 36, "Tab" => 48, "Escape" => 53, "Back" => 51, "Delete" => 117,
            "Home" => 115, "End" => 119, "PageUp" or "Prior" => 116, "PageDown" or "Next" => 121,
            "Left" => 123, "Right" => 124, "Down" => 125, "Up" => 126,
            "OemComma" => 43, "OemPeriod" => 47, "OemMinus" => 27, "OemPlus" => 24, "Oem3" or "OemTilde" => 50,
            _ => -1,
        };
    }

    private delegate int EventHandlerProc(IntPtr nextHandler, IntPtr theEvent, IntPtr userData);

    [StructLayout(LayoutKind.Sequential)] private struct EventTypeSpec { public uint eventClass, eventKind; }
    [StructLayout(LayoutKind.Sequential)] private struct EventHotKeyID { public uint signature, id; }

    private const string Carbon = "/System/Library/Frameworks/Carbon.framework/Carbon";
    [DllImport(Carbon)] private static extern IntPtr GetApplicationEventTarget();
    [DllImport(Carbon)] private static extern int InstallEventHandler(IntPtr target, IntPtr handler, uint numTypes, ref EventTypeSpec list, IntPtr userData, out IntPtr handlerRef);
    [DllImport(Carbon)] private static extern int RegisterEventHotKey(uint keyCode, uint modifiers, EventHotKeyID id, IntPtr target, uint options, out IntPtr hotKeyRef);
    [DllImport(Carbon)] private static extern int UnregisterEventHotKey(IntPtr hotKeyRef);
    [DllImport(Carbon)]
    private static extern int GetEventParameter(IntPtr ev, uint name, uint desiredType, IntPtr actualType, uint bufferSize, IntPtr actualSize, out EventHotKeyID data);
}
