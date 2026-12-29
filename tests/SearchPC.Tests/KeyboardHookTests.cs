using System.Runtime.InteropServices;
using SearchPC.Core.Input;
using Xunit;

namespace SearchPC.Tests;

public class KeyboardHookTests
{
    private const ushort Win = 0x5B, Space = 0x20, F13 = 0x7C;

    /// <summary>Aperta as teclas de verdade (só faz sentido no Windows).</summary>
    [Fact]
    public void CapturesWinSpace_OncePerPress_AndLetsOtherKeysThrough()
    {
        if (!OperatingSystem.IsWindows()) return;
        int hits = 0;
        string captured = "";
        using var hook = new KeyboardHook();
        hook.Add(HotkeyModifiers.Win, Space, () => Interlocked.Increment(ref hits));

        void Key(ushort vk, bool down)
        {
            var input = new[] { new KeyboardHook.INPUT { type = 1, u = { ki = new KeyboardHook.KEYBDINPUT { wVk = vk, dwFlags = down ? 0u : 2u } } } };
            Assert.Equal(1u, KeyboardHook.SendInput(1, input, Marshal.SizeOf<KeyboardHook.INPUT>()));
            Thread.Sleep(60);
        }

        try
        {
            Key(Win, true);
            Key(Space, true);
            Key(Space, true); // repetição de tecla segurada
            Key(Space, false);
            Key(Win, false);
            Assert.Equal(1, hits);

            Key(Space, true); // sem a tecla Windows não é o atalho
            Key(Space, false);
            Assert.Equal(1, hits);

            Key(Win, true);
            Key(Space, true);
            Key(Space, false);
            Key(Win, false);
            Assert.Equal(2, hits);

            hook.Capture((m, k) => captured = $"{m} {k}"); // gravando um atalho novo: não dispara o atual
            Key(Win, true);
            Key(F13, true);
            Key(F13, false);
            Key(Win, false);
            Assert.Equal($"Win {F13}", captured);
            Assert.Equal(2, hits);
        }
        finally { Key(Win, false); }
    }
}
