using System;
using System.Collections.Generic;
using System.Windows.Interop;
using SnipPin.Models;
using SnipPin.Native;

namespace SnipPin.Services;

public sealed class HotkeyService : IDisposable
{
    private readonly HwndSource _source;
    private readonly Dictionary<int, Action> _callbacks = new();
    private int _nextId = 1000;

    public List<string> RegistrationFailures { get; } = new();

    public HotkeyService()
    {
        var parameters = new HwndSourceParameters("SnipPin_HotkeySink")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };
        _source = new HwndSource(parameters);
        _source.AddHook(WndProc);
    }

    public void UnregisterAll()
    {
        foreach (int id in _callbacks.Keys)
            Win32.UnregisterHotKey(_source.Handle, id);
        _callbacks.Clear();
        RegistrationFailures.Clear();
    }

    public bool Register(string label, HotkeyBinding? binding, Action callback)
    {
        if (binding == null || binding.IsEmpty)
            return true;

        uint mods = Win32.MOD_NOREPEAT;
        if (binding.Ctrl) mods |= Win32.MOD_CONTROL;
        if (binding.Alt) mods |= Win32.MOD_ALT;
        if (binding.Shift) mods |= Win32.MOD_SHIFT;
        if (binding.Win) mods |= Win32.MOD_WIN;

        int id = _nextId++;
        bool ok = Win32.RegisterHotKey(_source.Handle, id, mods, (uint)binding.VirtualKey);
        if (ok)
        {
            _callbacks[id] = callback;
            return true;
        }
        RegistrationFailures.Add($"{label} ({binding.ToDisplayString()})");
        return false;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (_callbacks.TryGetValue(id, out var cb))
            {
                handled = true;
                cb.Invoke();
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        UnregisterAll();
        _source.RemoveHook(WndProc);
        _source.Dispose();
    }
}
