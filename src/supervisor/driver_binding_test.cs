// Offline only. Never invoke Install, certutil, PnPUtil or newdev.
using System;
using System.IO;

internal static class DriverBindingTest
{
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception(name);
    }

    public static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--simulate-radio-exit") return 3;
        string hw = RadioBinding.HardwareId;
        string id = hw + @"\test&0&0002";
        var device = new RadioBinding.Device { Id = id, Service = "RtlWlanu", Problem = 0 };
        Check(RadioBinding.BindingStatus(0, device) == RadioBinding.NeedsChoice, "wait for driver before launch");
        Check(RadioBinding.BindingStatus(RadioBinding.Missing, null) == RadioBinding.Missing, "missing at launch");
        Check(RadioBinding.BindingStatus(RadioBinding.Multiple, null) == RadioBinding.Multiple, "ambiguous at launch");
        Check(RadioBinding.BindingStatus(0, null) == RadioBinding.QueryFailed, "no device snapshot");
        Check(RadioBinding.Target(id, new[] { hw.ToLowerInvariant() }), "exact id");
        Check(!RadioBinding.Target(id.Replace("MI_02", "MI_00"), new[] { hw }), "never Bluetooth");
        Check(!RadioBinding.Target(id, new[] { hw + "0" }), "never prefix matches");
        Check(!RadioBinding.Target(id, null), "missing hardware ID");
        Check(RadioBinding.Decide(259, 0, device, id) == RadioBinding.NeedsChoice, "259 retained vendor driver");
        Check(RadioBinding.Decide(0, 0, device, id) == RadioBinding.NeedsChoice, "staging alone insufficient");
        Check(RadioBinding.Decide(-536870325, 0, device, id) == 1, "hash failure cannot trigger selection");
        Check(RadioBinding.Decide(259, RadioBinding.Missing, null, id) == RadioBinding.Missing, "absent");
        Check(RadioBinding.Decide(259, RadioBinding.Multiple, null, id) == RadioBinding.Multiple, "ambiguous");
        Check(RadioBinding.Decide(259, 0, device, id + "2") == RadioBinding.QueryFailed, "device changed");
        Check(RadioBinding.Decide(3010, 0, device, id) == RadioBinding.Restart, "restart required");
        device.Service = "WINUSB";
        Check(RadioBinding.BindingStatus(0, device) == 0, "ready to launch");
        Check(RadioBinding.Decide(259, 0, device, id) == 0, "259 but healthy");
        Check(RadioBinding.Decide(0, 0, device, id) == 0, "healthy");
        device.Problem = 10;
        Check(RadioBinding.BindingStatus(0, device) == RadioBinding.Unhealthy, "device unavailable at launch");
        Check(RadioBinding.Decide(0, 0, device, id) == RadioBinding.Unhealthy, "failed to start");
        device.Problem = 14;
        Check(RadioBinding.BindingStatus(0, device) == RadioBinding.Restart, "restart before launch");
        Check(RadioBinding.Decide(259, 0, device, id) == RadioBinding.Restart, "device restart");
        foreach (string name in new[] { "airbridge-winusb.inf", "airbridge-winusb.cat", "dropbridge-driver.cer" })
        {
            byte[] bytes = File.ReadAllBytes(Path.Combine(args[0], name));
            RadioBinding.VerifyDriverFile(new MemoryStream(bytes), name);
            bytes[0] ^= 1;
            try { RadioBinding.VerifyDriverFile(new MemoryStream(bytes), name); }
            catch (InvalidDataException) { continue; }
            throw new Exception("modified driver file accepted: " + name);
        }
        Console.WriteLine("PASS MI_02 identity, 259 decisions, reboot, status and driver file checks");
        string exe = typeof(DriverBindingTest).Assembly.Location;
        var child = new Child("radio", exe, "--simulate-radio-exit", null,
            Path.GetDirectoryName(exe), "never ready", new LogSink(Path.GetTempPath(), false));
        string error;
        Check(child.Start(out error), "launch exit fixture");
        Check(!child.WaitReady(5000, out error) && error.Contains("3") &&
            error.Contains("USB") && error.Contains("radio.log"), "early exit diagnostic");
        Check(Child.EarlyExit("radio", 6).Contains("47900"), "local listener failure");
        Check(Child.EarlyExit("radio", -1).Contains("0xFFFFFFFF"), "native exit status");
        Check(!Child.EarlyExit("netd", 3).Contains("USB"), "radio-only translation");
        Console.WriteLine("PASS radio startup gate and simulated process exit");
        return 0;
    }
}
