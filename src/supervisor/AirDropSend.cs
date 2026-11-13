using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

internal static class AirDropSend
{
    internal const string FileSwitch = "--send-file";
    internal const string PipePrefix = "send-file:";
    private const string VerbKey = @"Software\Classes\*\shell\DropBridge.AirDrop";

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint eventId, uint flags, IntPtr item1, IntPtr item2);

    internal static string ScriptPath(string root)
    {
        return Path.Combine(root, "backend", "airdrop", "airdrop_send.py");
    }

    internal static void SetExplorerMenu(bool enabled)
    {
        if (!enabled)
        {
            Registry.CurrentUser.DeleteSubKeyTree(VerbKey, false);
        }
        else
        {
            string executable = TrayApp.AutostartValue();
            using (RegistryKey verb = Registry.CurrentUser.CreateSubKey(VerbKey))
            {
                verb.SetValue("", "通过 AirDrop 发送…");
                verb.SetValue("Icon", executable + ",0");
                verb.SetValue("MultiSelectModel", "Single");
                using (RegistryKey command = verb.CreateSubKey("command"))
                    command.SetValue("", executable + " " + FileSwitch + " \"%1\"");
            }
        }
        // SHCNE_ASSOCCHANGED tells Explorer to refresh cached verbs.
        SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
    }

    internal static bool ExplorerMenuEnabled()
    {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(VerbKey + @"\command"))
            return key != null && (key.GetValue("") as string) ==
                TrayApp.AutostartValue() + " " + FileSwitch + " \"%1\"";
    }

    internal static Process Start(Supervisor supervisor, params string[] arguments)
    {
        var command = new StringBuilder("-u ");
        command.Append(Supervisor.QuoteArgument(ScriptPath(supervisor.Root)));
        command.Append(" --keys ").Append(Supervisor.QuoteArgument(
            Path.Combine(supervisor.DataDirectory, "keys")));
        foreach (string argument in arguments)
            command.Append(' ').Append(Supervisor.QuoteArgument(argument));
        var start = new ProcessStartInfo(supervisor.PythonPath(), command.ToString())
        {
            WorkingDirectory = supervisor.Root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        start.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
        Process process = Process.Start(start);
        ChildJob.Add(process);
        return process;
    }
}

internal sealed class AirDropSendDialog : Form
{
    private sealed class Device
    {
        internal string Name, Model, Address;
        internal int Port;
    }

    private readonly Supervisor _supervisor;
    private readonly string _file;
    private readonly ListView _devices;
    private readonly Label _status;
    private readonly ProgressBar _progress;
    private readonly Button _refresh, _send;
    private readonly Timer _readyTimer;
    private readonly JavaScriptSerializer _json = new JavaScriptSerializer();
    private Process _process;
    private bool _busy, _sent, _reported;
    private DateTime _readyDeadline;

    internal AirDropSendDialog(Supervisor supervisor, string file)
    {
        _supervisor = supervisor;
        _file = file;
        Text = "通过 AirDrop 发送";
        StartPosition = FormStartPosition.CenterScreen;
        Font = SystemFonts.MessageBoxFont;
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(510, 340);
        MinimumSize = new Size(485, 350);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1, RowCount = 5,
        };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 43));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 21));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
        Controls.Add(layout);

        layout.Controls.Add(new Label { Text = Path.GetFileName(file), AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft, Dock = DockStyle.Fill }, 0, 0);
        _devices = new ListView
        {
            Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true,
            MultiSelect = false, HideSelection = false,
        };
        _devices.Columns.Add("设备", 194);
        _devices.Columns.Add("型号", 104);
        _devices.Columns.Add("地址", 166);
        _devices.SelectedIndexChanged += delegate { UpdateButtons(); };
        layout.Controls.Add(_devices, 0, 1);
        _status = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
        layout.Controls.Add(_status, 0, 2);
        _progress = new ProgressBar { Dock = DockStyle.Fill };
        layout.Controls.Add(_progress, 0, 3);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false,
        };
        var close = new Button { Text = "关闭", AutoSize = true };
        close.Click += delegate { Close(); };
        _send = new Button { Text = "发送", AutoSize = true, Enabled = false };
        _send.Click += delegate { SendSelected(); };
        _refresh = new Button { Text = "重新搜索", AutoSize = true };
        _refresh.Click += delegate { Search(); };
        var pickup = new Button { Text = "用 iPhone「文件」取件…", AutoSize = true };
        pickup.Click += delegate
        {
            using (var dialog = new IPhoneFilePickupDialog(_file)) dialog.ShowDialog(this);
        };
        buttons.Controls.AddRange(new Control[] { close, _send, _refresh, pickup });
        layout.Controls.Add(buttons, 0, 4);
        CancelButton = close;

        _readyTimer = new Timer { Interval = 400 };
        _readyTimer.Tick += delegate { CheckReady(); };
        Shown += delegate { Search(); };
        FormClosed += delegate
        {
            _readyTimer.Dispose();
            StopProcess();
        };
    }

    internal bool IsSendingFile(string path)
    {
        return string.Equals(path, _file, StringComparison.OrdinalIgnoreCase);
    }

    private void Search()
    {
        _devices.Items.Clear();
        _progress.Value = 0;
        _readyDeadline = DateTime.UtcNow.AddMinutes(3);
        _busy = true;
        UpdateButtons();
        CheckReady();
    }

    private void CheckReady()
    {
        if (!_supervisor.Running)
        {
            if (DateTime.UtcNow < _readyDeadline && string.IsNullOrEmpty(_supervisor.LastError))
            {
                _status.Text = "正在等待 DropBridge 启动…";
                _readyTimer.Start();
                return;
            }
            _readyTimer.Stop();
            _busy = false;
            _status.Text = "DropBridge 尚未就绪。请查看托盘状态，启动后再搜索。";
            UpdateButtons();
            return;
        }
        _readyTimer.Stop();
        _status.Text = "正在搜索。请解锁 iPhone 并开启「所有人（10 分钟）」。";
        Run("--devices", "--search", "5", "--local-address-file", _supervisor.AddressFile());
    }

    private void SendSelected()
    {
        if (_busy || _sent || _devices.SelectedItems.Count != 1) return;
        if (!_supervisor.Running)
        {
            _status.Text = "DropBridge 尚未就绪，请稍后重新搜索。";
            return;
        }
        if (!File.Exists(_file))
        {
            _status.Text = "找不到这个文件，请检查它是否已移动。";
            return;
        }
        var device = (Device)_devices.SelectedItems[0].Tag;
        _progress.Value = 0;
        _status.Text = "正在联系 " + device.Name + "…";
        Run("--transfer", "--address", device.Address, "--port",
            device.Port.ToString(CultureInfo.InvariantCulture),
            "--name=" + _supervisor.Prefs.DeviceName, "--", _file);
    }

    private void UpdateButtons()
    {
        _refresh.Enabled = !_busy && !_sent;
        _send.Enabled = !_busy && !_sent && _devices.SelectedItems.Count == 1;
    }

    private async void Run(params string[] arguments)
    {
        _busy = true;
        _reported = false;
        UpdateButtons();
        Process process = null;
        try
        {
            process = AirDropSend.Start(_supervisor, arguments);
            _process = process;
            Task<string> errors = process.StandardError.ReadToEndAsync();
            string line;
            while ((line = await process.StandardOutput.ReadLineAsync()) != null)
            {
                if (IsDisposed) continue;
                if (line.StartsWith("{", StringComparison.Ordinal)) ReadEvent(line);
                else _supervisor.Log("AirDrop: " + line);
            }
            await Task.Run(() => process.WaitForExit());
            string error = await errors;
            if (!string.IsNullOrWhiteSpace(error) && !IsDisposed)
                _supervisor.Log("AirDrop: " + error.Trim());
            if (!IsDisposed && !_reported)
                _status.Text = "AirDrop 未能完成。请查看 DropBridge 日志后重试。";
        }
        catch (Exception error)
        {
            if (!IsDisposed)
            {
                _supervisor.Log("AirDrop: " + error);
                _status.Text = "AirDrop 未能启动或已中断。请查看 DropBridge 日志。";
            }
            StopProcess();
        }
        finally
        {
            _process = null;
            if (process != null) process.Dispose();
            _busy = false;
            if (!IsDisposed) UpdateButtons();
        }
    }

    private void StopProcess()
    {
        try { if (_process != null && !_process.HasExited) _process.Kill(); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static string DisplayText(string value)
    {
        var safe = new StringBuilder();
        foreach (char character in value)
        {
            if (safe.Length >= 100) break;
            if (!char.IsControl(character) && char.GetUnicodeCategory(character) != UnicodeCategory.Format)
                safe.Append(character);
        }
        return safe.ToString().Trim();
    }

    private void ReadEvent(string line)
    {
        var item = _json.Deserialize<Dictionary<string, object>>(line);
        switch ((string)item["event"])
        {
            case "device":
                IPAddress address;
                int port = (int)item["port"];
                if (!IPAddress.TryParse((string)item["address"], out address) ||
                    !address.IsIPv6LinkLocal || port < 1 || port > 65535) return;
                var device = new Device { Name = DisplayText((string)item["name"]),
                    Model = DisplayText((string)item["model"]), Address = address.ToString(), Port = port };
                if (device.Name.Length == 0) return;
                var row = new ListViewItem(new[] { device.Name, device.Model, device.Address }) { Tag = device };
                _devices.Items.Add(row);
                break;
            case "scan":
                _reported = true;
                if (_devices.Items.Count != 0)
                    _status.Text = "请选择接收设备，然后点击「发送」。";
                else if ((int)item["tls"] > 0)
                    _status.Text = "附近设备拒绝了连接。请确认 iPhone 已开启「所有人（10 分钟）」再搜索。";
                else
                    _status.Text = "未找到可接收的设备。请解锁 iPhone 并开启「所有人（10 分钟）」。";
                break;
            case "asking":
                _status.Text = "请在接收设备上点「接受」。";
                break;
            case "accepted":
                _status.Text = "正在发送文件…";
                break;
            case "progress":
                _progress.Value = (int)item["percent"];
                break;
            case "confirming":
                _status.Text = "正在等待接收设备确认…";
                break;
            case "transfer":
                _reported = true;
                switch ((string)item["result"])
                {
                    case "sent": _sent = true; _progress.Value = 100; _status.Text = "发送完成。"; break;
                    case "declined": _status.Text = "接收设备未接受。可以重新发送。"; break;
                    case "refused": _status.Text = "接收设备未接收文件。请检查手机上的提示。"; break;
                    case "timeout": _status.Text = "接收超时。请解锁手机并重新搜索。"; break;
                    case "tls": _status.Text = "接收设备拒绝了证书。请查看手机设置和日志。"; break;
                    default: _status.Text = "连接中断。请重新搜索设备。"; break;
                }
                break;
        }
    }
}
