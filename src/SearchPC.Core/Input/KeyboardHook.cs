using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace SearchPC.Core.Input;

[Flags]
public enum HotkeyModifiers { None = 0, Ctrl = 1, Alt = 2, Shift = 4, Win = 8 }

/// <summary>
/// Atalhos que o Windows reserva para si (Win+Espaço troca o idioma do teclado, Win+S abre a busca…).
/// O RegisterHotKey os recusa, então a tecla é interceptada antes de chegar ao sistema (WH_KEYBOARD_LL),
/// como fazem o PowerToys e o AutoHotkey. Só as combinações registradas são retidas; nada é gravado.
/// Roda numa thread própria: o Windows espera a resposta a cada tecla, e a interface pode estar ocupada.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class KeyboardHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x100, WM_SYSKEYDOWN = 0x104, WM_TIMER = 0x113, WM_QUIT = 0x12;
    private const uint KEYEVENTF_KEYUP = 2;
    private const ushort VK_UNASSIGNED = 0xE8; // não faz nada, mas conta como "outra tecla apertada"
    private static readonly IntPtr OwnInput = new(0x53504348);
    private const int NewPressMs = 1200;       // maior que a maior espera de repetição do teclado
    private const uint RenewMs = 5 * 60 * 1000;

    private readonly HookProc _proc;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private IntPtr _hook;
    private uint _threadId;
    private int _error;
    private volatile Dictionary<(HotkeyModifiers, uint), Action> _handlers = new();
    private volatile Action<HotkeyModifiers, uint>? _capture;
    private uint _held;      // tecla retida: a repetição e a soltura dela também não chegam ao sistema
    private uint _heldTime;

    public KeyboardHook()
    {
        _proc = OnKey;
        _thread = new Thread(Loop) { IsBackground = true, Name = "Keyboard hook", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
        _ready.Wait();
        if (_error != 0) throw new Win32Exception(_error);
    }

    public bool IsIdle => _handlers.Count == 0 && _capture == null;

    /// <summary>Os manipuladores rodam na thread do gancho e precisam voltar na hora.</summary>
    public void Add(HotkeyModifiers mods, uint key, Action handler)
        => _handlers = new Dictionary<(HotkeyModifiers, uint), Action>(_handlers) { [(mods, key)] = handler };

    public void Clear() => _handlers = new();

    /// <summary>Entrega (e retém) a próxima combinação com a tecla Windows: usado para gravar um atalho. null desliga.</summary>
    public void Capture(Action<HotkeyModifiers, uint>? handler) => _capture = handler;

    /// <summary>
    /// O Windows só deixa uma janela tomar o foco se o processo participou da última entrada do usuário;
    /// o RegisterHotKey dá essa permissão sozinho, o gancho não. Uma entrada vazia resolve (mesma técnica do PowerToys).
    /// </summary>
    public static void AllowForeground()
    {
        var input = new[] { new INPUT { type = 0 } };
        SendInput(1, input, Marshal.SizeOf<INPUT>());
    }

    private void Loop()
    {
        _threadId = GetCurrentThreadId();
        PeekMessage(out _, IntPtr.Zero, 0, 0, 0); // cria a fila antes de alguém mandar WM_QUIT
        _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero) _error = Math.Max(1, Marshal.GetLastWin32Error());
        _ready.Set();
        if (_hook == IntPtr.Zero) return;

        // o Windows remove em silêncio um gancho que demorou a responder algumas vezes: renova de tempos em tempos
        SetTimer(IntPtr.Zero, IntPtr.Zero, RenewMs, IntPtr.Zero);
        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.message != WM_TIMER) continue;
            var fresh = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
            if (fresh == IntPtr.Zero) continue;
            UnhookWindowsHookEx(_hook);
            _hook = fresh;
        }
        UnhookWindowsHookEx(_hook);
    }

    private IntPtr OnKey(int code, IntPtr wParam, ref KBDLLHOOKSTRUCT k)
    {
        if (code == 0 && k.dwExtraInfo != OwnInput && Handle(wParam.ToInt32() is WM_KEYDOWN or WM_SYSKEYDOWN, k.vkCode, k.time)) return new IntPtr(1);
        return CallNextHookEx(IntPtr.Zero, code, wParam, ref k);
    }

    private bool Handle(bool down, uint key, uint time)
    {
        if (key == _held)
        {
            if (!down) { _held = 0; return true; }
            bool repeat = time - _heldTime < NewPressMs;
            _heldTime = time;
            if (repeat) return true;
            _held = 0; // a soltura se perdeu (ex.: tela bloqueada): é um novo aperto
        }
        if (!down || IsModifier(key)) return false;

        var mods = Pressed();
        var capture = _capture;
        if (capture != null && mods.HasFlag(HotkeyModifiers.Win)) capture(mods, key);
        else if (capture == null && _handlers.TryGetValue((mods, key), out var handler)) handler();
        else return false;

        _held = key;
        _heldTime = time;
        // sem isto, soltar a tecla Windows abriria o menu Iniciar (para o sistema, ela foi apertada sozinha)
        var tap = new INPUT[2];
        for (int i = 0; i < 2; i++)
            tap[i] = new INPUT { type = 1, u = { ki = new KEYBDINPUT { wVk = VK_UNASSIGNED, dwFlags = i == 0 ? 0 : KEYEVENTF_KEYUP, dwExtraInfo = OwnInput } } };
        SendInput(2, tap, Marshal.SizeOf<INPUT>());
        return true;
    }

    private static bool IsModifier(uint vk) => vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or (>= 0xA0 and <= 0xA5);

    private static HotkeyModifiers Pressed()
    {
        static bool Down(int vk) => GetAsyncKeyState(vk) < 0;
        return (Down(0x11) ? HotkeyModifiers.Ctrl : 0) | (Down(0x12) ? HotkeyModifiers.Alt : 0)
               | (Down(0x10) ? HotkeyModifiers.Shift : 0) | (Down(0x5B) || Down(0x5C) ? HotkeyModifiers.Win : 0);
    }

    public void Dispose()
    {
        Clear();
        _capture = null;
        PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        if (Thread.CurrentThread != _thread) _thread.Join(1000);
    }

    private delegate IntPtr HookProc(int code, IntPtr wParam, ref KBDLLHOOKSTRUCT k);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit)]
    internal struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct INPUT { public uint type; public InputUnion u; }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, ref KBDLLHOOKSTRUCT k);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr SetTimer(IntPtr hwnd, IntPtr id, uint ms, IntPtr proc);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll", SetLastError = true)] internal static extern uint SendInput(uint count, INPUT[] inputs, int size);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
}
