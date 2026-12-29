// Run on a Windows desktop with F23 and F24 free: dotnet run --file Tests/HotkeyPriority.cs
// Sends synthetic F23/F24 presses only after the test has registered both keys.
#:property TargetFramework=net10.0-windows
#:property UseWPF=true
#:property PublishAot=false
#:project ../SnipPin.csproj

using System;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using SnipPin.Models;
using SnipPin.Services;

internal static class HotkeyPriority
{
    [DllImport("user32.dll")]
    private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extraInfo);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [STAThread]
    private static void Main()
    {
        const byte F23 = 0x86, F24 = 0x87;
        using var owner = new HotkeyService();
        using var app = new HotkeyService();
        int original = 0, priority = 0, unrelated = 0;
        Check(owner.Register("original", new(F24), () => original++), "F24 unavailable");
        Check(owner.Register("unrelated", new(F23), () => unrelated++), "F23 unavailable");
        Check(!app.Register("snip", new(F24), () => priority++), "Expected F24 conflict");
        Check(app.Register("pin", new(F23, ctrl: true), () => priority++), "Ctrl+F23 unavailable");
        app.EnablePriority();
        Check(app.RegistrationFailures.Count == 0 && app.PriorityOverrides.Count == 1,
            "Expected priority mode to resolve the conflict");

        Press(F24, repeat: true);
        Check(priority == 1 && original == 0, "Held F24 should fire once for SnipPin only");
        Press(F23);
        Check(unrelated == 1 && priority == 1, "Unmodified F23 should pass through");

        owner.EnablePriority();
        Press(F24);
        Check(original == 1 && priority == 1, "The newer hook should receive F24");
        app.EnablePriority();
        Press(F24);
        Check(priority == 2 && original == 1, "Reapplying priority should reclaim F24");

        app.UnregisterAll();
        Press(F24);
        Check(original == 2 && priority == 2, "Disabling priority should return F24");
        Console.WriteLine("Hotkey priority passed.");
    }

    private static void Press(byte key, bool repeat = false)
    {
        foreach (int modifier in new[] { 0x10, 0x11, 0x12, 0x5B, 0x5C })
            Check(GetAsyncKeyState(modifier) >= 0, "Release keyboard modifiers before testing");
        keybd_event(key, 0, 0, UIntPtr.Zero);
        if (repeat) keybd_event(key, 0, 0, UIntPtr.Zero);
        keybd_event(key, 0, 2, UIntPtr.Zero);

        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) => frame.Continue = false;
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
