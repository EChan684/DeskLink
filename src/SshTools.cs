using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;

// Resolve once per process. No PATH search or machine-wide configuration.
internal sealed class SshTools {
    internal readonly string Client;
    internal readonly string Keygen;
    internal readonly bool Bundled;
    internal static readonly string SystemDir = Path.Combine(Environment.SystemDirectory, "OpenSSH");
    internal static readonly string PackageDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "OpenSSH");
    private static readonly Lazy<SshTools> selected =
        new Lazy<SshTools>(() => Select(SystemDir, PackageDir), LazyThreadSafetyMode.ExecutionAndPublication);
    internal static SshTools Current { get { return selected.Value; } }

    private SshTools(string dir, bool bundled) {
        Client = Path.Combine(dir, "ssh.exe");
        Keygen = Path.Combine(dir, "ssh-keygen.exe");
        Bundled = bundled;
    }

    private static bool Probe(string exe, string arguments, out string output, string input = null) {
        output = "";
        var si = new ProcessStartInfo(exe, arguments) {
            WorkingDirectory = Path.GetDirectoryName(exe), UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        using (var p = Process.Start(si)) {
            if (input != null) p.StandardInput.WriteLine(input);
            p.StandardInput.Close();
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(3500)) {
                try { p.Kill(); } catch (InvalidOperationException) {}
                return false;
            }
            if (p.ExitCode != 0) return false;
            output = stdout.Result + "\n" + stderr.Result;
            return true;
        }
    }

    private bool Usable() {
        if (!File.Exists(Client) || !File.Exists(Keygen)) return false;
        try {
            if (Bundled && !VerifyFiles(Path.GetDirectoryName(Client))) return false;
            string version, config;
            if (!Probe(Client, "-V", out version)) return false;
            var m = Regex.Match(version, @"OpenSSH(?:_for_Windows)?_(\d+)\.(\d+)", RegexOptions.IgnoreCase);
            if (!m.Success) return false;
            // The password flow requires SSH_ASKPASS_REQUIRE=force (OpenSSH 8.4).
            if (new Version(int.Parse(m.Groups[1].Value),int.Parse(m.Groups[2].Value)) < new Version(8,4)) return false;
            // Fingerprint fixed public test data via stdin. No user's key files are read or created.
            string fingerprint;
            if (!Probe(Keygen, "-l -f -", out fingerprint,
                "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIAABAgMEBQYHCAkKCwwNDg8QERITFBUWFxgZGhscHR4f")
                || !fingerprint.Contains("ED25519")) return false;
            return Probe(Client, "-G -F none -o BatchMode=yes -o StrictHostKeyChecking=accept-new -L 127.0.0.1:42301:127.0.0.1:5901 localhost", out config)
                && config.Contains("hostname localhost") && config.Contains("42301");
        } catch (Exception) { return false; }
    }

    internal static SshTools Select(string systemDir, string packageDir) {
        var system = new SshTools(systemDir, false);
        if (system.Usable()) return system;
        var bundled = new SshTools(packageDir, true);
        if (bundled.Usable()) return bundled;
        throw new InvalidOperationException("系统 OpenSSH 不可用，DeskLink 自带的 OpenSSH 也未通过启动或完整性检查。请重新打开安装包，选择“修复”。");
    }
    internal static bool VerifyFiles(string directory) {
        using (var sha = SHA256.Create()) {
            foreach (var pair in SshHashes.Files) {
                var file = Path.Combine(directory, pair[0]);
                if (!File.Exists(file)) return false;
                using (var stream = File.OpenRead(file)) {
                    if (BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "") != pair[1]) return false;
                }
            }
        }
        return true;
    }
}
