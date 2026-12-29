using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using SnipPin.Models;
using SnipPin.Native;

namespace SnipPin.Services;

public sealed class HotkeyService : IDisposable
{
    private sealed record Registration(int Id, uint Modifiers, uint Key, string Name, Action Callback)
    {
        public int? Error { get; set; }
        public bool IsBusy => Error == Win32.ERROR_HOTKEY_ALREADY_REGISTERED;
    }

    private readonly HwndSource _source;
    private readonly Dictionary<int, Registration> _registrations = new();
    private readonly List<string> _duplicates = new();
    private readonly DispatcherTimer _retryTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private PriorityHotkeys? _priority;
    private int _nextId = 1000;

    public event Action? RegistrationFailuresChanged;

    public IReadOnlyList<string> RegistrationFailures
    {
        get
        {
            var failures = _registrations.Values
                .Where(r => r.Error.HasValue && !HasPriority(r))
                .Select(r => r.IsBusy ? $"{r.Name} 已被占用，将自动重试" : $"{r.Name} 注册失败（错误 {r.Error}）")
                .Concat(_duplicates).ToList();
            if (_priority?.Error is int error)
                failures.Add($"热键优先模式启动失败（错误 {error}），已使用常规注册");
            return failures;
        }
    }

    public IReadOnlyList<string> PriorityOverrides => _registrations.Values
        .Where(r => r.IsBusy && HasPriority(r)).Select(r => r.Name).ToList();

    private bool HasPriority(Registration registration)
        => _priority is { Error: null } && _priority.Contains(registration.Id);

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
        _retryTimer.Tick += RetryBusyHotkeys;
    }

    public void UnregisterAll()
    {
        _retryTimer.Stop();
        _priority?.Dispose();
        _priority = null;
        foreach (var registration in _registrations.Values)
            if (registration.Error == null)
                Win32.UnregisterHotKey(_source.Handle, registration.Id);
        _registrations.Clear();
        _duplicates.Clear();
    }

    public bool Register(string label, HotkeyBinding? binding, Action callback)
    {
        if (binding == null || binding.IsEmpty)
            return true;

        uint mods = 0;
        if (binding.Ctrl) mods |= Win32.MOD_CONTROL;
        if (binding.Alt) mods |= Win32.MOD_ALT;
        if (binding.Shift) mods |= Win32.MOD_SHIFT;
        if (binding.Win) mods |= Win32.MOD_WIN;

        uint key = (uint)binding.VirtualKey;
        string name = $"{label} ({binding.ToDisplayString()})";
        var existing = _registrations.Values.FirstOrDefault(r => r.Modifiers == mods && r.Key == key);
        if (existing != null)
        {
            _duplicates.Add($"{name} 与{existing.Name} 重复，请修改热键");
            return false;
        }

        var registration = new Registration(_nextId++, mods, key, name, callback);
        _registrations.Add(registration.Id, registration);
        RegisterWithWindows(registration);
        if (registration.IsBusy)
            _retryTimer.Start();
        return registration.Error == null;
    }

    private void RegisterWithWindows(Registration registration)
    {
        registration.Error = Win32.RegisterHotKey(
            _source.Handle, registration.Id, registration.Modifiers | Win32.MOD_NOREPEAT, registration.Key)
            ? null : Marshal.GetLastPInvokeError();
    }

    // Install after all bindings are registered. Reapplying puts this hook first again.
    public void EnablePriority()
    {
        _priority?.Dispose();
        var bindings = _registrations.Values
            .Where(r => (r.Error == null || r.IsBusy) && PriorityHotkeys.Supports(r.Key, r.Modifiers))
            .ToDictionary(r => (r.Key, r.Modifiers), r => r.Id);
        _priority = bindings.Count == 0 ? null : new PriorityHotkeys(_source.Handle, bindings);
        RegistrationFailuresChanged?.Invoke();
    }

    private void RetryBusyHotkeys(object? sender, EventArgs e)
    {
        bool changed = false;
        bool stillBusy = false;
        foreach (var registration in _registrations.Values)
        {
            if (!registration.IsBusy) continue;
            RegisterWithWindows(registration);
            if (registration.IsBusy) stillBusy = true;
            else changed = true;
        }

        if (!stillBusy)
            _retryTimer.Stop();
        if (changed)
            RegistrationFailuresChanged?.Invoke();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg is Win32.WM_HOTKEY or Win32.WM_PRIORITY_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (_registrations.TryGetValue(id, out var registration)
                && (msg == Win32.WM_HOTKEY ? registration.Error == null : HasPriority(registration)))
            {
                handled = true;
                registration.Callback();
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
