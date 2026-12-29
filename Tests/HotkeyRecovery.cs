// Run on Windows with F23 and F24 free: dotnet run --file Tests/HotkeyRecovery.cs
#:property TargetFramework=net10.0-windows
#:property UseWPF=true
#:property PublishAot=false
#:project ../SnipPin.csproj

using System;
using System.Windows.Threading;
using SnipPin.Models;
using SnipPin.Services;

internal static class HotkeyRecovery
{
    [STAThread]
    private static void Main()
    {
        using var owner = new HotkeyService();
        using var app = new HotkeyService();
        var snip = new HotkeyBinding(0x87); // F24
        var pin = new HotkeyBinding(0x86);  // F23
        Check(owner.Register("owner", snip, () => { }), "F24 unavailable before test");
        Check(app.Register("pin", pin, () => { }), "F23 unavailable before test");
        Check(!app.Register("snip", snip, () => { }), "Expected a conflict");
        Check(app.RegistrationFailures.Count == 1, "Missing conflict warning");

        int changes = 0;
        app.RegistrationFailuresChanged += () => changes++;
        owner.UnregisterAll();
        PumpDispatcher();
        Check(changes == 1 && app.RegistrationFailures.Count == 0, "Conflict did not clear");
        Check(!owner.Register("probe", snip, () => { }), "F24 was not reclaimed");
        Check(!owner.Register("probe", pin, () => { }), "F23 was lost");

        // Simulate changing settings while the previous binding is still busy.
        owner.UnregisterAll();
        app.UnregisterAll();
        Check(owner.Register("owner", snip, () => { }), "F24 was not released");
        Check(!app.Register("snip", snip, () => { }), "Expected a conflict");
        app.UnregisterAll();
        Check(app.Register("snip", pin, () => { }), "Could not rebind");
        Check(!app.Register("duplicate", pin, () => { }), "Accepted duplicate binding");
        owner.UnregisterAll();
        PumpDispatcher();
        Check(owner.Register("probe", snip, () => { }), "Stale binding was reclaimed");
        Check(app.RegistrationFailures.Count == 1 && app.RegistrationFailures[0].Contains("snip"),
            "Duplicate warning must identify the first binding");
        Console.WriteLine("Hotkey recovery passed.");
    }

    private static void PumpDispatcher()
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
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
