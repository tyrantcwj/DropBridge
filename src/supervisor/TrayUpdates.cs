using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows.Forms;

internal sealed partial class TrayApp
{
    private readonly ToolStripMenuItem _updateItem = new ToolStripMenuItem();
    private readonly System.Windows.Forms.Timer _updateTimer = new System.Windows.Forms.Timer();
    private const string CheckLabel = "检查更新…  ";

    private void AddUpdateMenu(ContextMenuStrip menu)
    {
        if (!Application.ExecutablePath.Equals(Path.Combine(_supervisor.Root, "DropBridge.exe"),
                StringComparison.OrdinalIgnoreCase) ||
            !_supervisor.DataDirectory.Equals(Path.Combine(_supervisor.Root, "data"), StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.Combine(_supervisor.Root, "VERSION.txt"))) return;

        menu.Items.Add(new ToolStripSeparator());
        _updateItem.Text = CheckLabel + GitHubUpdate.CurrentTag;
        _updateItem.Click += delegate { CheckForUpdate(false); };
        menu.Items.Add(_updateItem);
        var automatic = new ToolStripMenuItem("自动检查更新")
            { CheckOnClick = true, Checked = _prefs.AutoCheckUpdates };
        automatic.Click += delegate
        {
            _prefs.SetAutoCheckUpdates(automatic.Checked);
            _updateTimer.Enabled = automatic.Checked;
        };
        menu.Items.Add(automatic);
        _updateTimer.Interval = 30000;
        _updateTimer.Tick += delegate
        {
            _updateTimer.Interval = 24 * 60 * 60 * 1000;
            CheckForUpdate(true);
        };
        _updateTimer.Enabled = automatic.Checked;
        menu.Items.Add(new ToolStripSeparator());
    }

    private void CheckForUpdate(bool background)
    {
        if (!_updateItem.Enabled || _exiting) return;
        _updateItem.Enabled = false;
        _updateItem.Text = "正在检查 GitHub 更新…";
        ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                GitHubUpdate release = GitHubUpdate.Check();
                Ui(delegate
                {
                    if (_exiting) return;
                    _updateItem.Enabled = true;
                    _updateItem.Text = CheckLabel + GitHubUpdate.CurrentTag;
                    if (background && !_prefs.AutoCheckUpdates) return;
                    if (release == null || GitHubUpdate.ParseTag(release.Tag) <= GitHubUpdate.Current)
                    {
                        if (!background) MessageBox.Show(release == null
                            ? GitHubUpdate.Repository + " 暂无正式发布版本。"
                            : "当前已是最新版本。", "DropBridge " + GitHubUpdate.CurrentTag);
                        return;
                    }
                    _updateItem.Text = "更新到 " + release.Tag + "…";
                    if (background)
                    {
                        _icon.ShowBalloonTip(7000, "DropBridge 有新版本 " + release.Tag,
                            "右键托盘图标，选择「更新到 " + release.Tag + "…」。", ToolTipIcon.Info);
                        return;
                    }
                    _updateItem.Enabled = false;
                    var answer = MessageBox.Show("从 " + GitHubUpdate.Repository + " 下载 " +
                        release.Tag + "（" + (release.Size / 1048576.0).ToString("0.0") +
                        " MB）并重启？\n\n请先完成正在进行的投送。更新保留设置、密钥、已收文件和驱动。",
                        "DropBridge " + GitHubUpdate.CurrentTag, MessageBoxButtons.YesNo,
                        MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
                    if (answer != DialogResult.Yes || _exiting) { _updateItem.Enabled = true; return; }
                    DownloadUpdate(release);
                });
            }
            catch (Exception e) { UpdateError(e, background); }
        });
    }

    private void DownloadUpdate(GitHubUpdate release)
    {
        _updateItem.Text = "正在下载 " + release.Tag + "…";
        _icon.ShowBalloonTip(4000, "正在下载 DropBridge " + release.Tag,
            "可在托盘菜单查看进度。校验通过后程序会自动重启。", ToolTipIcon.Info);
        ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                string stage = release.Download(_supervisor.Root, delegate(int percent)
                {
                    if (_exiting) throw new OperationCanceledException();
                    Ui(delegate
                    {
                        if (!_exiting) _updateItem.Text = percent < 100 ?
                            "正在下载更新 " + percent + "%" : "正在校验更新…";
                    });
                });
                Ui(delegate
                {
                    try
                    {
                        if (_exiting) { Directory.Delete(stage, true); return; }
                        using (var current = Process.GetCurrentProcess())
                            GitHubUpdate.Run(stage, "--apply-update " + current.Id).Dispose();
                        Exit();
                    }
                    catch (Exception e) { UpdateError(e, false); }
                });
            }
            catch (Exception e) { UpdateError(e, false); }
        });
    }

    private void UpdateError(Exception e, bool background)
    {
        Ui(delegate
        {
            if (_exiting) return;
            _updateItem.Enabled = true;
            _updateItem.Text = CheckLabel + GitHubUpdate.CurrentTag;
            LogLine("GitHub update: " + e.Message);
            if (!background) MessageBox.Show("无法更新，当前版本仍可使用。\n" + e.Message,
                "DropBridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        });
    }
}
