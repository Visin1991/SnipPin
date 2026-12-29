using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Threading;
using SnipPin.Native;

namespace SnipPin.Services;

// Keep the hook off the UI thread: capturing the screen can stall the UI message pump.
internal sealed class PriorityHotkeys : IDisposable
{
    private readonly IntPtr _target;
    private readonly Dictionary<(uint Key, uint Modifiers), int> _bindings;
    private readonly HashSet<uint> _keys;
    private readonly HashSet<uint> _held = new();
    private readonly Thread _thread;
    private readonly Dispatcher _dispatcher;
    private readonly Win32.KeyboardHookProc _callback;

    public int? Error { get; private set; }

    public bool Contains(int id) => _bindings.ContainsValue(id);

    public static bool Supports(uint key, uint modifiers)
    {
        // Leave Windows shortcuts, debugger F12 and plain text input to the normal path.
        if ((modifiers & Win32.MOD_WIN) != 0) return false;
        var vk = (Keys)key;
        if (vk is >= Keys.F1 and <= Keys.F24) return vk != Keys.F12;
        if (vk == Keys.PrintScreen) return true;
        return (modifiers & (Win32.MOD_CONTROL | Win32.MOD_ALT)) != 0
            && vk is (>= Keys.A and <= Keys.Z) or (>= Keys.D0 and <= Keys.D9);
    }

    public PriorityHotkeys(IntPtr target, Dictionary<(uint Key, uint Modifiers), int> bindings)
    {
        _target = target;
        _bindings = bindings;
        _keys = bindings.Keys.Select(b => b.Key).ToHashSet();
        _callback = OnKeyboard;
        var ready = new TaskCompletionSource<Dispatcher>();
        _thread = new Thread(() => Run(ready)) { IsBackground = true, Name = "SnipPin hotkeys" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _dispatcher = ready.Task.GetAwaiter().GetResult();
    }

    private void Run(TaskCompletionSource<Dispatcher> ready)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        IntPtr hook = Win32.SetWindowsHookEx(Win32.WH_KEYBOARD_LL, _callback, Win32.GetModuleHandle(null), 0);
        if (hook == IntPtr.Zero)
            Error = Marshal.GetLastPInvokeError();
        ready.SetResult(dispatcher);
        if (hook == IntPtr.Zero) return;

        try { Dispatcher.Run(); }
        finally { Win32.UnhookWindowsHookEx(hook); }
    }

    private static bool Down(Keys key) => Win32.GetAsyncKeyState((int)key) < 0;

    private IntPtr OnKeyboard(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code == 0)
        {
            uint key = (uint)Marshal.ReadInt32(lParam); // KBDLLHOOKSTRUCT.vkCode
            if (_keys.Contains(key) && HandleKey(key, wParam.ToInt32()))
                return 1;
        }
        return Win32.CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    private bool HandleKey(uint key, int message)
    {
        if (message is Win32.WM_KEYUP or Win32.WM_SYSKEYUP)
            return _held.Remove(key);
        if (message is not (Win32.WM_KEYDOWN or Win32.WM_SYSKEYDOWN)) return false;
        if (_held.Contains(key)) return true; // Suppress repeats until the matching key-up.
        if (Down(Keys.LWin) || Down(Keys.RWin)) return false;

        uint modifiers = 0;
        if (Down(Keys.ControlKey)) modifiers |= Win32.MOD_CONTROL;
        if (Down(Keys.Menu)) modifiers |= Win32.MOD_ALT;
        if (Down(Keys.ShiftKey)) modifiers |= Win32.MOD_SHIFT;
        if (!_bindings.TryGetValue((key, modifiers), out int id)) return false;

        // Only suppress input if the UI actually accepted the command.
        if (!Win32.PostMessage(_target, Win32.WM_PRIORITY_HOTKEY, id, IntPtr.Zero)) return false;
        _held.Add(key);
        return true;
    }

    public void Dispose()
    {
        if (Error == null)
            _dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
        _thread.Join();
    }
}
