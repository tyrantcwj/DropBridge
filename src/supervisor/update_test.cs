using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Forms;

internal static class UpdateTest
{
    private static void Expect(bool ok, string name)
    {
        if (!ok) throw new Exception(name);
    }

    private static void Reject(Action operation)
    {
        try { operation(); }
        catch (IOException) { return; }
        catch (InvalidDataException) { return; }
        throw new Exception("expected an update failure");
    }

    private static GitHubUpdate Release(byte[] bytes)
    {
        using (var hash = SHA256.Create())
            return new GitHubUpdate { Tag = GitHubUpdate.CurrentTag, Size = bytes.Length,
                Digest = "sha256:" + BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "") };
    }

    private static void CheckVersions()
    {
        Expect(GitHubUpdate.Select("[]") == null, "no releases");
        string asset = "{\"name\":\"DropBridge-portable.zip\",\"size\":123,\"digest\":\"sha256:" +
            new string('a', 64) + "\"}";
        string releases = "[{\"tag_name\":\"v3.0.0\",\"draft\":true}," +
            "{\"tag_name\":\"v2.0.0\",\"prerelease\":true},{\"tag_name\":\"v2.0.0-beta\"}," +
            "{\"tag_name\":\"v1.10.0\",\"assets\":[" + asset + "]},{\"tag_name\":\"v1.9.1\"}]";
        Expect(GitHubUpdate.Select(releases).Tag == "v1.10.0", "numeric ordering");
        Expect(GitHubUpdate.ParseTag(GitHubUpdate.CurrentTag) == GitHubUpdate.Current, "version round trip");
        Expect(GitHubUpdate.Select("[{\"tag_name\":\"v0.0.1\"}]").Tag == "v0.0.1", "older release");
        Reject(delegate { GitHubUpdate.Select(releases.Replace("sha256:", "sha1:")); });
        Reject(delegate { GitHubUpdate.Select(releases.Replace(".zip", ".exe")); });
    }

    private static void CheckArchive(string root)
    {
        foreach (string name in new[] { "backend/../../escape", "backend/../data/keys", "data/file",
            "backend/other:stream", "tools/CON", "DropBridge.exe" })
        {
            using (var bytes = new MemoryStream())
            {
                using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
                    zip.CreateEntry("DropBridge/" + name);
                byte[] data = bytes.ToArray();
                var release = Release(data);
                Reject(delegate { release.Extract(root, data); });
                data[0] ^= 1;
                Reject(delegate { release.Extract(root, data); });
            }
        }
        Expect(Directory.GetFileSystemEntries(root).Length == 0, "no staged or escaped file");
    }

    private static void CheckInstall(string root)
    {
        string stage = Directory.CreateDirectory(Path.Combine(root, "stage")).FullName;
        string exe = Path.Combine(root, "DropBridge.exe");
        File.WriteAllText(exe, "old");
        File.WriteAllText(Path.Combine(stage, "DropBridge.exe"), "new");
        File.WriteAllText(Path.Combine(stage, "README.txt"), "added");
        string locked = Path.Combine(root, "VERSION.txt");
        File.WriteAllText(locked, "original");
        File.WriteAllText(Path.Combine(stage, "VERSION.txt"), "replacement");
        using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            Reject(delegate { GitHubUpdate.Install(root, stage, delegate { }); });
        Expect(File.ReadAllText(exe) == "old" && !File.Exists(Path.Combine(root, "README.txt")), "locked rollback");
        Directory.Delete(Path.Combine(stage, "rollback"), true);
        Reject(delegate { GitHubUpdate.Install(root, stage, delegate { throw new IOException("bad self-check"); }); });
        Expect(File.ReadAllText(exe) == "old" && File.ReadAllText(locked) == "original", "check rollback");
        Directory.Delete(Path.Combine(stage, "rollback"), true);
        GitHubUpdate.Install(root, stage, delegate { });
        Expect(File.ReadAllText(exe) == "new", "successful install");
    }

    // Optional integration fixture. The replacement executable is this test
    // runner, so the child only writes a marker and never starts a radio.
    private static void CheckPackage(string root, string package, string oldExe)
    {
        var bytes = File.ReadAllBytes(package);
        var release = Release(bytes);
        release.Tag = "v9.9.9";
        Reject(delegate { release.Prepare(root, bytes); });
        release.Tag = GitHubUpdate.CurrentTag;
        string stage = release.Prepare(root, bytes);
        Expect(!Directory.Exists(Path.Combine(stage, "setup")), "skip setup");
        File.Copy(oldExe, Path.Combine(root, "DropBridge.exe"));
        foreach (string name in new[] { "setup/driver", "data/keys", "data/received", "data" })
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(root, name)).FullName, "keep"), "ok");
        File.Copy(Application.ExecutablePath, Path.Combine(stage, "DropBridge.exe"), true);
        using (var helper = GitHubUpdate.Run(stage, "--apply-update 2147483647"))
            Expect(helper.WaitForExit(30000) && helper.ExitCode == 0, "install helper");
        for (int i = 0; i < 100 && !File.Exists(Path.Combine(root, "started")); ++i) Thread.Sleep(100);
        Expect(File.Exists(Path.Combine(root, "started")) && !Directory.Exists(stage), "restart cleanup");
        foreach (string name in new[] { "setup/driver", "data/keys", "data/received", "data" })
            Expect(File.ReadAllText(Path.Combine(root, name, "keep")) == "ok", "protected " + name);
    }

    public static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--apply-update") return GitHubUpdate.Apply(args[1]);
        if (args.Length == 2 && args[0] == "--updated")
        {
            if (!GitHubUpdate.CleanUp(args[1])) return 1;
            File.WriteAllText("started", "ok");
            return 0;
        }
        if (args.Length == 3 && args[0] == "--check")
        {
            File.WriteAllText(args[2], "test");
            return 0;
        }
        if (args.Length == 1 && args[0] == "--live")
        {
            var result = GitHubUpdate.Check();
            Console.WriteLine(result == null ? "GitHub: no stable releases" : result.Tag);
            return 0;
        }
        string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),
            "DropBridge 测试 " + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            if (args.Length == 2) CheckPackage(root, args[0], args[1]);
            else { CheckVersions(); CheckArchive(root); CheckInstall(root); }
            Console.WriteLine(args.Length == 2 ? "PASS portable update and restart" : "PASS updates and rollback");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        finally { Directory.Delete(root, true); }
    }
}
