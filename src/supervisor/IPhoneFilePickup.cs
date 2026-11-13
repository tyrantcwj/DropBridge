using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Management;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed class PickupShare
{
    internal readonly string Name;
    internal readonly string Folder;

    internal PickupShare(string name, string folder)
    {
        Name = name;
        Folder = folder;
    }

    internal static List<PickupShare> FindLocal()
    {
        var shares = new List<PickupShare>();
        using (var query = new ManagementObjectSearcher("SELECT Name, Path FROM Win32_Share WHERE Type = 0"))
        using (ManagementObjectCollection rows = query.Get())
        {
            foreach (ManagementObject row in rows)
            using (row)
            {
                string name = row["Name"] as string;
                string folder = row["Path"] as string;
                if (!string.IsNullOrEmpty(name) && !name.EndsWith("$", StringComparison.Ordinal) &&
                    !string.IsNullOrEmpty(folder) && Directory.Exists(folder))
                    shares.Add(new PickupShare(name, folder));
            }
        }
        shares.Sort((left, right) => StringComparer.CurrentCultureIgnoreCase.Compare(left.Name, right.Name));
        return shares;
    }

    public override string ToString()
    {
        return Name + "  (" + Folder + ")";
    }

    internal string Stage(string source)
    {
        string name = Path.GetFileName(source);
        string stem = Path.GetFileNameWithoutExtension(name);
        string extension = Path.GetExtension(name);
        string target = Path.Combine(Folder, name);
        string pending = Path.Combine(Folder, ".dropbridge-" + Guid.NewGuid().ToString("N") + ".part");
        bool ownsPending = false;
        try
        {
            // Copy into the share so the file inherits its destination permissions.
            // Publish the final filename only after the copy is complete.
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsPending = true;
                File.SetAttributes(pending, FileAttributes.Hidden);
                input.CopyTo(output);
            }
            File.SetAttributes(pending, FileAttributes.Normal);
            for (int suffix = 2; ; suffix++)
            {
                try
                {
                    File.Move(pending, target);
                    ownsPending = false;
                    return Path.GetFileName(target);
                }
                catch (IOException)
                {
                    if (!File.Exists(target) && !Directory.Exists(target)) throw;
                    string number = " (" + suffix + ")";
                    // Keep the filename within NTFS's component length even on a collision.
                    int length = Math.Min(stem.Length, 255 - extension.Length - number.Length);
                    if (length < 1) throw;
                    if (char.IsHighSurrogate(stem[length - 1])) length--;
                    target = Path.Combine(Folder, stem.Substring(0, length) + number + extension);
                }
            }
        }
        finally
        {
            if (ownsPending)
            {
                try { File.Delete(pending); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}

internal sealed class IPhoneFilePickupDialog : Form
{
    private readonly string _file;
    private readonly ComboBox _shares;
    private readonly Label _status;
    private readonly Button _publish, _refresh;
    private bool _copying;

    internal IPhoneFilePickupDialog(string file)
    {
        _file = file;
        Text = "用 iPhone「文件」取件";
        Font = SystemFonts.MessageBoxFont;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(550, 295);
        MinimumSize = new Size(550, 315);
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1, RowCount = 6,
        };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 56));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 33));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 35));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 39));
        Controls.Add(layout);
        layout.Controls.Add(new Label { Text = Path.GetFileName(file), AutoEllipsis = true, Dock = DockStyle.Fill }, 0, 0);
        layout.Controls.Add(new Label
        {
            Dock = DockStyle.Fill,
            Text = "让两台设备连到同一个局域网。在 iPhone「文件」里选择「浏览」→「…」→「连接服务器」，再用 Windows 账号以「注册用户」登录。",
        }, 0, 1);

        var address = new TextBox { Text = "smb://" + Environment.MachineName, ReadOnly = true, Dock = DockStyle.Fill };
        address.AccessibleName = "SMB 服务器地址";
        layout.Controls.Add(address, 0, 2);
        _shares = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        _shares.AccessibleName = "选择共享文件夹";
        _shares.SelectedIndexChanged += delegate { _publish.Enabled = !_copying && _shares.SelectedItem != null; };
        layout.Controls.Add(_shares, 0, 3);
        _status = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
        layout.Controls.Add(_status, 0, 4);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        var close = new Button { Text = "关闭", AutoSize = true };
        close.Click += delegate { Close(); };
        _publish = new Button { Text = "放入共享", AutoSize = true, Enabled = false };
        _publish.Click += delegate { Publish(); };
        _refresh = new Button { Text = "刷新共享", AutoSize = true };
        _refresh.Click += delegate { RefreshShares(); };
        buttons.Controls.AddRange(new Control[] { close, _publish, _refresh });
        layout.Controls.Add(buttons, 0, 5);
        CancelButton = close;
        Shown += delegate { RefreshShares(); };
        FormClosing += delegate(object sender, FormClosingEventArgs args)
        {
            if (_copying && args.CloseReason == CloseReason.UserClosing) args.Cancel = true;
        };
    }

    private async void RefreshShares()
    {
        _shares.Items.Clear();
        _refresh.Enabled = false;
        _status.Text = "正在读取 Windows 已有的共享…";
        try
        {
            List<PickupShare> shares = await Task.Run(() => PickupShare.FindLocal());
            if (IsDisposed) return;
            _shares.Items.AddRange(shares.ToArray());
            _status.Text = shares.Count == 0
                ? "没有可用的共享。在资源管理器里将一个专用文件夹共享给指定用户，然后点「刷新共享」。"
                : "选择你信任的共享。取件后可以从共享中删除副本。";
        }
        catch (Exception)
        {
            if (!IsDisposed) _status.Text = "无法读取 Windows 共享。请确认文件共享服务正在运行。";
        }
        finally
        {
            if (!IsDisposed) _refresh.Enabled = true;
        }
    }

    private async void Publish()
    {
        var share = _shares.SelectedItem as PickupShare;
        if (share == null || _copying) return;
        _copying = true;
        _shares.Enabled = _publish.Enabled = _refresh.Enabled = false;
        _status.Text = "正在复制文件…";
        try
        {
            string name = await Task.Run(() =>
            {
                PickupShare current = PickupShare.FindLocal().Find(candidate =>
                    string.Equals(candidate.Name, share.Name, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(candidate.Folder, share.Folder, StringComparison.OrdinalIgnoreCase));
                if (current == null) throw new IOException("共享已更改。请刷新后重试。");
                return current.Stage(_file);
            });
            if (!IsDisposed)
                _status.Text = "已放入「" + share.Name + "」：" + name + "。请在 iPhone「文件」中打开。";
        }
        catch (Exception error)
        {
            if (!IsDisposed) _status.Text = "复制失败：" + error.Message;
        }
        finally
        {
            _copying = false;
            if (!IsDisposed) _shares.Enabled = _publish.Enabled = _refresh.Enabled = true;
        }
    }
}
