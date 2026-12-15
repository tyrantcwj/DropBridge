using System;
using System.Collections.Generic;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

internal static partial class RadioBinding
{
    internal const string HardwareId = @"USB\VID_0BDA&PID_C820&MI_02";
    internal const int Missing = 3, Multiple = 4, NeedsChoice = 5, Restart = 6,
        Unhealthy = 7, InvalidPackage = 8, QueryFailed = 9, Cancelled = 10;
    private const int NoMoreItems = 259, RebootRequired = 3010, InstallFlagForce = 1;

    internal sealed class Device
    {
        internal string Id, Service, Inf;
        internal int Problem;
        internal bool IsWinUsb { get { return String.Equals(Service, "WinUSB", StringComparison.OrdinalIgnoreCase); } }
        internal bool Ready { get { return IsWinUsb && Problem == 0; } }

        internal bool SameAs(Device other)
        {
            return other != null && String.Equals(Id, other.Id, StringComparison.OrdinalIgnoreCase)
                && Service == other.Service && Inf == other.Inf && Problem == other.Problem;
        }
    }

    internal static bool Target(string instance, string[] ids)
    {
        return instance != null && instance.StartsWith(HardwareId + "\\", StringComparison.OrdinalIgnoreCase)
            && ids != null && Array.Exists(ids, id => String.Equals(id, HardwareId, StringComparison.OrdinalIgnoreCase));
    }

    private static string DriverInf(string instance)
    {
        const string control = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\";
        string key = Registry.GetValue(control + @"Enum\" + instance, "Driver", null) as string;
        return key == null ? null : Registry.GetValue(control + @"Control\Class\" + key, "InfPath", null) as string;
    }

    // newdev matches a hardware ID, so never offer a selection with multiple
    // matching adapters. Ignore disconnected instances cached by Windows.
    internal static int Inspect(string log, out Device device)
    {
        device = null;
        try
        {
            using (var searcher = new ManagementObjectSearcher(
                "SELECT DeviceID,HardwareID,Service,ConfigManagerErrorCode FROM Win32_PnPEntity " +
                "WHERE Present=TRUE AND DeviceID LIKE '" + HardwareId.Replace("\\", "\\\\") + "%'"))
            using (var items = searcher.Get())
            {
                foreach (ManagementObject item in items)
                using (item)
                {
                    string id = item["DeviceID"] as string;
                    if (!Target(id, item["HardwareID"] as string[])) continue;
                    if (device != null)
                    {
                        Log(log, "install: multiple matching MI_02 adapters; stopped");
                        device = null;
                        return Multiple;
                    }
                    device = new Device {
                        Id = id, Service = item["Service"] as string ?? "",
                        Inf = DriverInf(id) ?? "", Problem = item["ConfigManagerErrorCode"] == null
                            ? -1 : Convert.ToInt32(item["ConfigManagerErrorCode"])
                    };
                }
            }
            if (device == null)
            {
                Log(log, "install: no present MI_02 with matching hardware ID");
                return Missing;
            }
            Log(log, "install: " + device.Id + " service=" + device.Service +
                " inf=" + device.Inf + " problem=" + device.Problem);
            return 0;
        }
        catch (Exception error)
        {
            Log(log, "install: device query failed: " + error.Message);
            device = null;
            return QueryFailed;
        }
    }

    // Match the exact build inputs before trusting a certificate or selecting
    // an INF. Keep the files open read-only throughout both installation paths.
    internal static void VerifyDriverFile(Stream file, string name)
    {
        using (var expected = typeof(RadioBinding).Assembly.GetManifestResourceStream(name))
        {
            if (expected == null || file.Length != expected.Length)
                throw new InvalidDataException("driver length mismatch: " + name);
            for (int b; (b = expected.ReadByte()) != -1;)
                if (b != file.ReadByte()) throw new InvalidDataException("driver bytes mismatch: " + name);
        }
    }

    private static int InstallVerified(string directory, string log, bool quiet, Device before)
    {
        var handles = new List<FileStream>();
        try
        {
            foreach (string name in new[] { "airbridge-winusb.inf", "airbridge-winusb.cat", "dropbridge-driver.cer" })
            {
                var file = File.OpenRead(Path.Combine(directory, name));
                handles.Add(file);
                VerifyDriverFile(file, name);
            }
            Device current;
            int result = Inspect(log, out current);
            if (result != 0) return result;
            if (!before.SameAs(current)) return current.Ready ? 0 : QueryFailed;
            string cer = Supervisor.QuoteArgument(Path.Combine(directory, "dropbridge-driver.cer"));
            string inf = Path.GetFullPath(Path.Combine(directory, "airbridge-winusb.inf"));
            string certutil = Path.Combine(Environment.SystemDirectory, "certutil.exe");
            if (Run(certutil, "-addstore -f Root " + cer, log) != 0 ||
                Run(certutil, "-addstore -f TrustedPublisher " + cer, log) != 0) return 1;
            int code = Run(Path.Combine(Environment.SystemDirectory, "pnputil.exe"),
                "/add-driver " + Supervisor.QuoteArgument(inf) + " /install", log);
            return Finish(code, before.Id, quiet, inf, log);
        }
        catch (Exception error)
        {
            Log(log, "install: " + error.Message);
            return handles.Count < 3 || error is InvalidDataException ? InvalidPackage : 1;
        }
        finally { foreach (var file in handles) file.Dispose(); }
    }

    internal static int BindingStatus(int query, Device device)
    {
        if (query != 0) return query;
        if (device == null) return QueryFailed;
        if (device.Problem == 14) return Restart;
        if (!device.IsWinUsb) return NeedsChoice;
        return device.Ready ? 0 : Unhealthy;
    }

    internal static int Decide(int code, int query, Device device, string expected)
    {
        if (code == RebootRequired || code == 1641) return Restart;
        if (code != 0 && code != NoMoreItems) return 1;
        if (query != 0) return query;
        if (device == null || !String.Equals(device.Id, expected, StringComparison.OrdinalIgnoreCase)) return QueryFailed;
        return BindingStatus(query, device);
    }

    [DllImport("newdev.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool UpdateDriverForPlugAndPlayDevicesW(IntPtr owner, string hardwareId,
        string inf, int flags, out bool reboot);

    private static int Finish(int code, string expected, bool quiet, string inf, string log)
    {
        Device after;
        int query = Inspect(log, out after);
        int result = Decide(code, query, after, expected);
        // A restart can momentarily remove the device from the PnP tree.
        for (int i = 0; i < 8 && (result == Missing || result == Unhealthy ||
            (result == NeedsChoice && code == 0)); i++)
        {
            Thread.Sleep(500);
            query = Inspect(log, out after);
            result = Decide(code, query, after, expected);
        }
        if (result != NeedsChoice || quiet) return result;

        if (MessageBox.Show(
            "Windows 保留了当前驱动。是否明确指定这张网卡使用 WinUSB？\n\n" +
            after.Id + "\n当前服务：" + after.Service + "   驱动：" + after.Inf +
            "\n\n只切换 RTL8821CU 的 Wi-Fi 接口 MI_02，蓝牙 MI_00 保持不变。" +
            "这张网卡将不能用于上网，请确认已有其他网络。操作期间请勿插拔网卡。\n\n" +
            "恢复时可在设备管理器中对该接口使用「回退驱动程序」，或手动选回原 Realtek 驱动。",
            "DropBridge · 指定 WinUSB 驱动", MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            Log(log, "install: user declined explicit WinUSB selection");
            return Cancelled;
        }
        Device latest;
        query = Inspect(log, out latest);
        if (query != 0) return query;
        if (!after.SameAs(latest))
        {
            Log(log, "install: target changed during confirmation; stopped");
            return QueryFailed;
        }
        bool reboot;
        bool ok = UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, HardwareId, inf, InstallFlagForce, out reboot);
        int error = ok ? 0 : Marshal.GetLastWin32Error();
        Log(log, "install: explicit WinUSB selection ok=" + ok + " error=0x" +
            error.ToString("X8") + " reboot=" + reboot);
        // A second pass is verification only. Never repeat the driver change.
        return Finish(!ok ? 1 : reboot ? RebootRequired : 0, expected, true, inf, log);
    }
}
