using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

[assembly: AssemblyVersion("0.2.0.0")]

internal sealed class GitHubUpdate
{
    internal const string Repository = "tyrantcwj/DropBridge";
    internal const string AssetName = "DropBridge-portable.zip";
    internal static readonly Version Current = Assembly.GetExecutingAssembly().GetName().Version;
    internal static string CurrentTag { get { return "v" + Current.ToString(3); } }
    internal string Tag;
    internal string Digest;
    internal long Size;

    private sealed class Asset
    {
        public string name { get; set; }
        public string digest { get; set; }
        public long size { get; set; }
    }

    private sealed class Release
    {
        public string tag_name { get; set; }
        public bool draft { get; set; }
        public bool prerelease { get; set; }
        public Asset[] assets { get; set; }
    }

    internal static Version ParseTag(string tag)
    {
        Version v;
        if (!Regex.IsMatch(tag ?? "", @"\Av[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}\z") ||
            !Version.TryParse(tag.Substring(1), out v) || "v" + v != tag ||
            Math.Max(v.Major, Math.Max(v.Minor, v.Build)) > 65534) return null;
        return new Version(v.Major, v.Minor, v.Build, 0);
    }

    internal static GitHubUpdate Select(string json)
    {
        var releases = new JavaScriptSerializer().Deserialize<Release[]>(json);
        if (releases == null) throw new InvalidDataException("GitHub 未返回版本列表。");
        Version newest = null;
        GitHubUpdate result = null;
        foreach (var release in releases)
        {
            if (release == null || release.draft || release.prerelease) continue;
            Version v = ParseTag(release.tag_name);
            if (v == null || (newest != null && v <= newest)) continue;
            newest = v;
            result = new GitHubUpdate { Tag = release.tag_name };
            foreach (var asset in release.assets ?? new Asset[0])
            {
                if (asset.name != AssetName) continue;
                result.Digest = asset.digest;
                result.Size = asset.size;
            }
        }
        if (result != null && newest > Current && (result.Size <= 0 || result.Size > 100 * 1024 * 1024 ||
            !Regex.IsMatch(result.Digest ?? "", @"\Asha256:[a-fA-F0-9]{64}\z")))
            throw new InvalidDataException(result.Tag + " 缺少可用的 " + AssetName + " 或 SHA-256 校验值。");
        return result;
    }

    // Never follow an asset URL supplied by the release body. GitHub redirects
    // its canonical download URL to a short-lived release-assets URL.
    private static byte[] Read(string url, int limit, Action<int> progress)
    {
        // The in-box csc targets the older CLR networking defaults.
        if (ServicePointManager.SecurityProtocol != SecurityProtocolType.SystemDefault)
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        for (int redirect = 0; redirect < 4; ++redirect)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.UserAgent = "DropBridge/" + Current.ToString(3);
            request.AllowAutoRedirect = false;
            request.Timeout = request.ReadWriteTimeout = 20000;
            using (var response = (HttpWebResponse)request.GetResponse())
            {
                int code = (int)response.StatusCode;
                if (code >= 300 && code < 400)
                {
                    var next = new Uri(response.Headers["Location"]);
                    if (progress == null || next.Scheme != "https" || !next.IsDefaultPort ||
                        (next.Host != "release-assets.githubusercontent.com" &&
                         next.Host != "objects.githubusercontent.com"))
                        throw new InvalidDataException("GitHub 下载地址异常。");
                    url = next.AbsoluteUri;
                    continue;
                }
                if (code != 200 || response.ContentLength > limit)
                    throw new InvalidDataException("GitHub 返回的内容或大小异常。");
                using (var stream = response.GetResponseStream())
                using (var buffer = new MemoryStream())
                {
                    byte[] block = new byte[65536];
                    int count, last = -1;
                    while ((count = stream.Read(block, 0, block.Length)) > 0)
                    {
                        if (buffer.Length + count > limit) throw new InvalidDataException("下载超过大小限制。");
                        buffer.Write(block, 0, count);
                        int percent = (int)(100 * buffer.Length / limit);
                        if (progress != null && percent != last) progress(last = percent);
                    }
                    return buffer.ToArray();
                }
            }
        }
        throw new InvalidDataException("GitHub 下载重定向次数过多。");
    }

    internal static GitHubUpdate Check()
    {
        return Select(System.Text.Encoding.UTF8.GetString(Read(
            "https://api.github.com/repos/" + Repository + "/releases?per_page=30", 2000000, null)));
    }

    internal string Download(string root, Action<int> progress)
    {
        byte[] bytes = Read("https://github.com/" + Repository + "/releases/download/" + Tag +
            "/" + AssetName, (int)Size, progress);
        return Prepare(root, bytes);
    }

    internal string Prepare(string root, byte[] bytes)
    {
        string stage = Extract(root, bytes);
        try
        {
            if (AssemblyName.GetAssemblyName(Path.Combine(stage, "DropBridge.exe")).Version != ParseTag(Tag))
                throw new InvalidDataException("安装包的程序版本与发布标签不一致。");
            Validate(stage, stage);
            return stage;
        }
        catch { Directory.Delete(stage, true); throw; }
    }

    internal const string Prefix = ".dropbridge-update-";
    internal string Extract(string root, byte[] bytes)
    {
        using (var sha = SHA256.Create())
        {
            string actual = "sha256:" + BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
            if (Size != bytes.Length || !actual.Equals(Digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("下载不完整或 SHA-256 不匹配。");
        }
        string stage = Path.Combine(root, Prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            using (var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read))
            {
                long available = 300 * 1024 * 1024;
                if (archive.Entries.Count > 5000) throw new InvalidDataException("压缩包文件过多。");
                foreach (var entry in archive.Entries)
                {
                    string name = entry.FullName.Replace('\\', '/');
                    if (!name.StartsWith("DropBridge/", StringComparison.Ordinal))
                        throw new InvalidDataException("安装包目录不正确。");
                    name = name.Substring("DropBridge/".Length);
                    if (name.EndsWith("/") || name == "" || name.StartsWith("setup/", StringComparison.Ordinal)) continue;
                    CheckPath(name);
                    string file = Path.Combine(stage, name);
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    using (var source = entry.Open())
                    using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write))
                    {
                        byte[] block = new byte[65536];
                        int n;
                        while ((n = source.Read(block, 0, block.Length)) > 0)
                        {
                            available -= n;
                            if (available < 0) throw new InvalidDataException("解压文件过大。");
                            output.Write(block, 0, n);
                        }
                    }
                }
            }
            foreach (string name in new[] { "DropBridge.exe", "VERSION.txt", "backend/airbridge_radio.exe",
                "backend/awdl_netd.exe", "backend/awdld.exe", "backend/radio_pipe_bridge.exe",
                "backend/libusb-1.0.dll", "backend/python/python.exe", "backend/airdrop/receiver.py",
                "backend/airdrop/airdrop_send.py", "tools/register.ps1" })
                if (!File.Exists(Path.Combine(stage, name))) throw new InvalidDataException("缺少文件 " + name);
            return stage;
        }
        catch { Directory.Delete(stage, true); throw; }
    }

    private static void CheckPath(string name)
    {
        if (!(name == "DropBridge.exe" || name == "DropBridge.ico" || name == "VERSION.txt" ||
            name == "README.txt" || name.StartsWith("backend/", StringComparison.Ordinal) ||
            name.StartsWith("tools/", StringComparison.Ordinal) || name.StartsWith("licenses/", StringComparison.Ordinal)))
            throw new InvalidDataException("更新包包含非程序文件。");
        foreach (var part in name.Split('/'))
            if (part.Length == 0 || part.EndsWith(".") || part.EndsWith(" ") ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                Regex.IsMatch(part, @"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\.|$)", RegexOptions.IgnoreCase))
                throw new InvalidDataException("更新包路径不合法。");
    }

    internal static Process Run(string folder, string args)
    {
        return Process.Start(new ProcessStartInfo(Path.Combine(folder, "DropBridge.exe"), args)
            { WorkingDirectory = folder, UseShellExecute = false });
    }

    private static void Validate(string root, string stage)
    {
        string report = Path.Combine(stage, "check.tmp");
        try
        {
            using (var p = Run(root, "--check --out " + Supervisor.QuoteArgument(report)))
            {
                if (!p.WaitForExit(20000))
                {
                    p.Kill();
                    p.WaitForExit(5000);
                    throw new IOException("新版自检超时。");
                }
                if (p.ExitCode != 0 || !File.Exists(report)) throw new IOException("新版自检未通过。");
            }
        }
        finally { if (File.Exists(report)) File.Delete(report); }
    }

    private static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("更新目录包含链接，已停止。");
    }

    // Keep an undo record for each file. Do not swap the portable directory:
    // it can contain user files and the active WinUSB setup package.
    internal static void Install(string root, string stage, Action verify)
    {
        RejectLink(root);
        RejectLink(stage);
        string backup = Path.Combine(stage, "rollback");
        if (Directory.Exists(backup)) throw new IOException("更新目录中已有恢复备份。");
        var undo = new Stack<Action>();
        var files = Directory.GetFiles(stage, "*", SearchOption.AllDirectories);
        Array.Sort(files, StringComparer.Ordinal);
        try
        {
            foreach (string file in files)
            {
                string name = file.Substring(stage.Length + 1);
                CheckPath(name.Replace('\\', '/'));
                string target = Path.Combine(root, name);
                string saved = Path.Combine(backup, name);
                string parent = root;
                foreach (string part in name.Split('\\'))
                {
                    parent = Path.Combine(parent, part);
                    if (File.Exists(parent) || Directory.Exists(parent)) RejectLink(parent);
                }
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                if (File.Exists(target))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(saved));
                    File.Move(target, saved);
                    undo.Push(delegate { File.Move(saved, target); });
                }
                using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write))
                {
                    undo.Push(delegate { File.Delete(target); });
                    using (var input = File.OpenRead(file)) input.CopyTo(output);
                }
            }
            verify();
        }
        catch
        {
            bool failed = false;
            while (undo.Count != 0)
            {
                try { undo.Pop()(); }
                catch { failed = true; }
            }
            if (failed) throw new IOException("恢复未完成，请保留备份目录 " + backup);
            throw;
        }
    }

    // The staged process cannot remove its EXE until Windows releases it.
    internal static bool CleanUp(string token)
    {
        if (!Regex.IsMatch(token, @"\A[a-f0-9]{32}:[0-9]{1,10}\z")) return false;
        var parts = token.Split(':');
        int pid;
        if (!int.TryParse(parts[1], out pid)) return false;
        string stage = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), Prefix + parts[0]);
        try
        {
            using (var helper = Process.GetProcessById(pid))
                if (!helper.WaitForExit(15000)) return true;
        }
        catch (ArgumentException) { /* The updater has already exited. */ }
        catch (System.ComponentModel.Win32Exception) { return true; }
        for (int i = 0; i < 20; i++)
        {
            try
            {
                if (!Directory.Exists(stage)) break;
                RejectLink(stage);
                File.Delete(Path.Combine(stage, "DropBridge.exe"));
                Directory.Delete(stage, false);
                break;
            }
            catch (IOException) { Thread.Sleep(100); }
            catch (UnauthorizedAccessException) { Thread.Sleep(100); }
        }
        return true;
    }

    // The verified new EXE runs from staging while the old tray shuts down.
    // Derive the target from our location, never from a command-line path.
    internal static int Apply(string parentId)
    {
        try
        {
            var stage = new DirectoryInfo(Path.GetDirectoryName(Application.ExecutablePath));
            if (!Regex.IsMatch(stage.Name, @"^\.dropbridge-update-[a-f0-9]{32}$")) return 2;
            string root = stage.Parent.FullName;
            try
            {
                using (var parent = Process.GetProcessById(int.Parse(parentId)))
                    if (!parent.WaitForExit(60000)) throw new IOException("等待旧版退出超时。");
            }
            catch (ArgumentException) { /* The tray already exited. */ }

            bool created;
            var mutex = new Mutex(true, @"Local\DropBridge-tray", out created);
            try
            {
                if (!created) throw new IOException("请先退出其他 DropBridge 实例。");
                if (AssemblyName.GetAssemblyName(Path.Combine(root, "DropBridge.exe")).Version >= Current)
                    throw new InvalidOperationException("当前程序版本已变化，取消更新。");
                Install(root, stage.FullName, delegate
                {
                    Validate(root, stage.FullName);
                    // Keep the backup until the new process has actually started.
                    mutex.Dispose();
                    using (var self = Process.GetCurrentProcess())
                        Run(root, "--updated " + stage.Name.Substring(Prefix.Length) + ":" + self.Id).Dispose();
                });
            }
            finally { mutex.Dispose(); }
            try
            {
                foreach (var dir in stage.GetDirectories()) dir.Delete(true);
                foreach (var file in stage.GetFiles())
                    if (!file.Name.Equals("DropBridge.exe", StringComparison.OrdinalIgnoreCase)) file.Delete();
            }
            catch (IOException) { /* Staging can be removed later. */ }
            catch (UnauthorizedAccessException) { }
            return 0;
        }
        catch (Exception e)
        {
            MessageBox.Show("更新失败。请检查程序目录后重新打开 DropBridge。\n" + e.Message, "DropBridge");
            return 1;
        }
    }
}
