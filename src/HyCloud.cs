using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal sealed class HyCloudOptions
{
    public string User;
    public string Password;
    public string RemoteDir;
    public string RemotePath;
    public string LocalDir;
    public string CustomOssExe;
    public bool AutoExtract = true;
    public bool DeleteCloudRelay;
}

internal sealed class HyCloudStats
{
    public string ArchiveName;
    public long ArchiveBytes;
    public bool PackedTemp;
    public double ElapsedSeconds;
}

internal static class HyCloud
{
    internal const string OfficialWinOssUrl = "https://gpucloud-static-public-prod.gpushare.com/installation/oss/oss_windows_x86_64.exe";
    internal const string CredUserId = "hycloud_user";
    internal const string CredPassId = "hycloud_pass";
    internal const string DefaultRemoteDir = "/hy-tmp/transbox";

    internal static string DefaultOssExePath
    {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskLink", "hy_oss.exe"); }
    }

    internal static bool IsHyCloudHost(string host)
    {
        return !string.IsNullOrEmpty(host) && host.IndexOf("gpushare.com", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    static readonly string[] SupportedExts = { ".tar.gz", ".tar.xz", ".tar.bz2", ".tar.bz", ".tar.z", ".tgz", ".tar", ".zip", ".gzip", ".gz", ".xz", ".bz2", ".bz", ".7z", ".rar" };

    internal static bool IsSupportedArchive(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        string lower = path.ToLowerInvariant();
        foreach (string ext in SupportedExts)
            if (lower.EndsWith(ext, StringComparison.Ordinal)) return true;
        return false;
    }

    internal static bool TryParseOssPercent(string line, out double pct)
    {
        pct = 0;
        if (string.IsNullOrEmpty(line)) return false;
        var m = Regex.Match(line, @"(\d{1,3}(?:\.\d+)?)\s*%");
        if (!m.Success) return false;
        double v;
        if (!double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v))
            return false;
        if (v < 0 || v > 100) return false;
        pct = v;
        return true;
    }

    // ---- Pure-C# uncompressed TAR writer (PAX UTF-8 + GNU large file size) ----

    static void WriteOctal(byte[] buf, int offset, int length, long value)
    {
        string s = Convert.ToString(Math.Max(0, value), 8);
        if (s.Length > length - 1) s = s.Substring(s.Length - (length - 1));
        int pad = (length - 1) - s.Length;
        for (int i = 0; i < pad; i++) buf[offset + i] = (byte)'0';
        for (int i = 0; i < s.Length; i++) buf[offset + pad + i] = (byte)s[i];
        buf[offset + length - 1] = 0;
    }

    static void WriteSize(byte[] buf, int offset, long size)
    {
        if (size < 8589934592L) // < 8 GiB
        {
            WriteOctal(buf, offset, 12, size);
            return;
        }
        buf[offset] = 0x80; // GNU base-256 marker
        for (int i = 1; i < 4; i++) buf[offset + i] = 0;
        ulong u = (ulong)size;
        for (int i = 11; i >= 4; i--)
        {
            buf[offset + i] = (byte)(u & 0xFF);
            u >>= 8;
        }
    }

    static void FinalizeTarChecksum(byte[] hdr)
    {
        for (int i = 148; i < 156; i++) hdr[i] = (byte)' ';
        long sum = 0;
        for (int i = 0; i < 512; i++) sum += hdr[i];
        string oct = Convert.ToString(sum, 8).PadLeft(6, '0');
        for (int i = 0; i < 6; i++) hdr[148 + i] = (byte)oct[i];
        hdr[154] = 0;
        hdr[155] = (byte)' ';
    }

    static byte[] BuildPaxRecord(string key, string value)
    {
        string body = " " + key + "=" + value + "\n";
        int bodyLen = Encoding.UTF8.GetByteCount(body);
        int totalLen = bodyLen + 2;
        while (true)
        {
            string line = totalLen.ToString() + body;
            int actual = Encoding.UTF8.GetByteCount(line);
            if (actual == totalLen) return Encoding.UTF8.GetBytes(line);
            totalLen = actual;
        }
    }

    static byte[] BuildHeader(string asciiName, long size, long mtimeUnix, byte typeFlag)
    {
        var hdr = new byte[512];
        byte[] nameBytes = Encoding.ASCII.GetBytes(asciiName);
        Array.Copy(nameBytes, 0, hdr, 0, Math.Min(100, nameBytes.Length));
        WriteOctal(hdr, 100, 8, typeFlag == (byte)'5' ? 493 /* 0755 */ : 420 /* 0644 */);
        WriteOctal(hdr, 108, 8, 0);
        WriteOctal(hdr, 116, 8, 0);
        WriteSize(hdr, 124, size);
        WriteOctal(hdr, 136, 12, mtimeUnix);
        hdr[156] = typeFlag;
        Encoding.ASCII.GetBytes("ustar").CopyTo(hdr, 257);
        hdr[262] = 0;
        hdr[263] = (byte)'0';
        hdr[264] = (byte)'0';
        FinalizeTarChecksum(hdr);
        return hdr;
    }

    static string MakeSafeAsciiName(string relPath, int index)
    {
        var sb = new StringBuilder();
        foreach (char c in relPath)
        {
            if (c >= 32 && c <= 126) sb.Append(c);
            else sb.Append('_');
        }
        string s = sb.ToString();
        if (s.Length > 90) s = "entry_" + index + "_" + s.Substring(s.Length - 60);
        return s;
    }

    internal static void CreateTar(IList<TransferItem> items, string tarPath, Action<long, long, string> onProgress, CancellationToken cancel)
    {
        long totalBytes = items.Sum(x => x.Size);
        long doneBytes = 0;
        byte[] copyBuf = new byte[4 * 1024 * 1024];
        byte[] zeroPad = new byte[512];

        using (var outFs = new FileStream(tarPath, FileMode.Create, FileAccess.Write, FileShare.None, 4 * 1024 * 1024))
        {
            for (int i = 0; i < items.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                var item = items[i];
                string rel = item.RelPath.Replace('\\', '/').TrimStart('/');
                byte[] utf8Rel = Encoding.UTF8.GetBytes(rel);
                bool needPax = utf8Rel.Length > 99 || rel.Any(c => c > 127);

                if (needPax)
                {
                    byte[] paxData = BuildPaxRecord("path", rel);
                    byte[] paxHdr = BuildHeader("PaxHeaders/f" + i, paxData.Length, item.MtimeUnix, (byte)'x');
                    outFs.Write(paxHdr, 0, 512);
                    outFs.Write(paxData, 0, paxData.Length);
                    int pRem = (512 - (paxData.Length % 512)) % 512;
                    if (pRem > 0) outFs.Write(zeroPad, 0, pRem);
                }

                string asciiName = needPax ? MakeSafeAsciiName(rel, i) : rel;
                byte[] fileHdr = BuildHeader(asciiName, item.Size, item.MtimeUnix, (byte)'0');
                outFs.Write(fileHdr, 0, 512);

                using (var inFs = new FileStream(item.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4 * 1024 * 1024))
                {
                    long written = 0;
                    int read;
                    while ((read = inFs.Read(copyBuf, 0, copyBuf.Length)) > 0)
                    {
                        cancel.ThrowIfCancellationRequested();
                        outFs.Write(copyBuf, 0, read);
                        written += read;
                        doneBytes += read;
                        if (onProgress != null) onProgress(doneBytes, totalBytes, rel);
                    }
                    if (written != item.Size)
                        throw new IOException("打包过程中文件大小发生变化：" + rel);
                    int rem = (int)((512 - (written % 512)) % 512);
                    if (rem > 0) outFs.Write(zeroPad, 0, rem);
                }
            }
            // End-of-archive two 512-byte zero blocks
            outFs.Write(zeroPad, 0, 512);
            outFs.Write(zeroPad, 0, 512);
            outFs.Flush();
        }
    }

    // ---- Pure-C# safe TAR / TAR.GZ / ZIP extractor (PAX UTF-8 + GNU LongName + GNU >8GB) ----

    static bool ReadExactStream(Stream s, byte[] buf, int count)
    {
        int pos = 0;
        while (pos < count)
        {
            int got = s.Read(buf, pos, count - pos);
            if (got <= 0)
            {
                if (pos == 0) return false;
                throw new EndOfStreamException("归档流意外结束。");
            }
            pos += got;
        }
        return true;
    }

    static void SkipStreamBytes(Stream s, long count)
    {
        if (count <= 0) return;
        byte[] skip = new byte[(int)Math.Min(65536, count)];
        long left = count;
        while (left > 0)
        {
            int toRead = (int)Math.Min(skip.Length, left);
            int got = s.Read(skip, 0, toRead);
            if (got <= 0) throw new EndOfStreamException("归档流填充区意外结束。");
            left -= got;
        }
    }

    static string ReadNullTermString(byte[] buf, int offset, int length, Encoding enc)
    {
        int end = offset;
        int limit = offset + length;
        while (end < limit && buf[end] != 0) end++;
        return enc.GetString(buf, offset, end - offset);
    }

    static long ParseTarSize(byte[] buf, int offset, int length)
    {
        if ((buf[offset] & 0x80) != 0)
        {
            ulong u = 0;
            for (int i = 1; i < length; i++) u = (u << 8) | buf[offset + i];
            return checked((long)u);
        }
        string s = ReadNullTermString(buf, offset, length, Encoding.ASCII).Trim();
        if (s.Length == 0) return 0;
        return Convert.ToInt64(s, 8);
    }

    static long ParseTarOctal(byte[] buf, int offset, int length)
    {
        string s = ReadNullTermString(buf, offset, length, Encoding.ASCII).Trim();
        if (s.Length == 0) return 0;
        return Convert.ToInt64(s, 8);
    }

    static void ParsePaxBlock(byte[] data, ref string paxPath, ref long paxSize)
    {
        int pos = 0;
        while (pos < data.Length)
        {
            int sp = Array.IndexOf(data, (byte)' ', pos);
            if (sp <= pos) break;
            int recLen;
            if (!int.TryParse(Encoding.ASCII.GetString(data, pos, sp - pos), out recLen) || recLen <= 0 || pos + recLen > data.Length)
                break;
            string kv = Encoding.UTF8.GetString(data, sp + 1, (pos + recLen) - (sp + 1));
            if (kv.EndsWith("\n")) kv = kv.Substring(0, kv.Length - 1);
            int eq = kv.IndexOf('=');
            if (eq > 0)
            {
                string key = kv.Substring(0, eq);
                string val = kv.Substring(eq + 1);
                if (key == "path") paxPath = val;
                else if (key == "size")
                {
                    long sz;
                    if (long.TryParse(val, out sz) && sz >= 0) paxSize = sz;
                }
            }
            pos += recLen;
        }
    }

    internal static void ExtractTarStream(Stream stream, string destDir, Action<long, long, string> onProgress, CancellationToken cancel)
    {
        Directory.CreateDirectory(destDir);
        byte[] hdr = new byte[512];
        byte[] copyBuf = new byte[4 * 1024 * 1024];
        string paxPath = null;
        long paxSize = -1;
        string gnuLongName = null;
        long extractedBytes = 0;
        var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        while (ReadExactStream(stream, hdr, 512))
        {
            cancel.ThrowIfCancellationRequested();
            bool allZero = true;
            for (int i = 0; i < 512; i++) { if (hdr[i] != 0) { allZero = false; break; } }
            if (allZero) break;

            string rawName = ReadNullTermString(hdr, 0, 100, Encoding.UTF8);
            string prefix = ReadNullTermString(hdr, 345, 155, Encoding.UTF8);
            long size = ParseTarSize(hdr, 124, 12);
            long mtime = ParseTarOctal(hdr, 136, 12);
            byte typeFlag = hdr[156];
            long pad = (512 - (size % 512)) % 512;

            if (typeFlag == (byte)'x') // PAX per-file extended header
            {
                byte[] paxBuf = new byte[(int)size];
                if (size > 0 && !ReadExactStream(stream, paxBuf, (int)size)) throw new EndOfStreamException("PAX 头意外结束。");
                SkipStreamBytes(stream, pad);
                ParsePaxBlock(paxBuf, ref paxPath, ref paxSize);
                continue;
            }
            if (typeFlag == (byte)'L') // GNU LongName
            {
                byte[] nameBuf = new byte[(int)size];
                if (size > 0 && !ReadExactStream(stream, nameBuf, (int)size)) throw new EndOfStreamException("GNU 长文件名意外结束。");
                SkipStreamBytes(stream, pad);
                gnuLongName = ReadNullTermString(nameBuf, 0, nameBuf.Length, Encoding.UTF8);
                continue;
            }
            if (typeFlag == (byte)'g') // Global PAX header (skip)
            {
                SkipStreamBytes(stream, size + pad);
                continue;
            }

            string entryPath = paxPath ?? gnuLongName ?? (string.IsNullOrEmpty(prefix) ? rawName : (prefix.TrimEnd('/') + "/" + rawName));
            long entrySize = paxSize >= 0 ? paxSize : size;
            paxPath = null;
            paxSize = -1;
            gnuLongName = null;
            long entryPad = (512 - (entrySize % 512)) % 512;

            entryPath = entryPath.Replace('\\', '/');
            while (entryPath.StartsWith("./")) entryPath = entryPath.Substring(2);
            entryPath = entryPath.TrimEnd('/');

            if (typeFlag == (byte)'5') // Directory
            {
                if (!string.IsNullOrEmpty(entryPath) && entryPath != ".")
                {
                    string dirTarget = TransferEngine.SafeLocalPath(destDir, entryPath);
                    Directory.CreateDirectory(dirTarget);
                }
                SkipStreamBytes(stream, entrySize + entryPad);
                continue;
            }
            if (typeFlag != (byte)'0' && typeFlag != 0)
            {
                SkipStreamBytes(stream, entrySize + entryPad);
                continue;
            }

            string target = TransferEngine.SafeLocalPath(destDir, entryPath);
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            using (var outFs = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 4 * 1024 * 1024))
            {
                long left = entrySize;
                while (left > 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    int toRead = (int)Math.Min(copyBuf.Length, left);
                    int got = stream.Read(copyBuf, 0, toRead);
                    if (got <= 0) throw new EndOfStreamException("解压归档文件内容意外结束：" + entryPath);
                    outFs.Write(copyBuf, 0, got);
                    left -= got;
                    extractedBytes += got;
                    if (onProgress != null) onProgress(extractedBytes, 0, entryPath);
                }
                outFs.Flush();
            }
            if (mtime > 0)
            {
                try { File.SetLastWriteTimeUtc(target, epoch.AddSeconds(mtime)); } catch { }
            }
            SkipStreamBytes(stream, entryPad);
        }
    }

    internal static bool CanExtractLocally(string archivePath)
    {
        if (string.IsNullOrEmpty(archivePath)) return false;
        string low = archivePath.ToLowerInvariant();
        return low.EndsWith(".tar") || low.EndsWith(".tar.gz") || low.EndsWith(".tgz") || low.EndsWith(".zip");
    }

    internal static void ExtractArchiveLocal(string archivePath, string destDir, Action<long, long, string> onProgress, CancellationToken cancel)
    {
        Directory.CreateDirectory(destDir);
        string low = archivePath.ToLowerInvariant();
        if (low.EndsWith(".tar"))
        {
            using (var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4 * 1024 * 1024))
                ExtractTarStream(fs, destDir, onProgress, cancel);
            return;
        }
        if (low.EndsWith(".tar.gz") || low.EndsWith(".tgz"))
        {
            using (var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4 * 1024 * 1024))
            using (var gz = new GZipStream(fs, CompressionMode.Decompress))
                ExtractTarStream(gz, destDir, onProgress, cancel);
            return;
        }
        if (low.EndsWith(".zip"))
        {
            long done = 0;
            byte[] buf = new byte[4 * 1024 * 1024];
            using (var zip = ZipFile.OpenRead(archivePath))
            {
                foreach (var entry in zip.Entries)
                {
                    cancel.ThrowIfCancellationRequested();
                    string rel = entry.FullName.Replace('\\', '/');
                    while (rel.StartsWith("./")) rel = rel.Substring(2);
                    if (string.IsNullOrEmpty(rel) || rel == "/") continue;
                    if (rel.EndsWith("/"))
                    {
                        string dTarget = TransferEngine.SafeLocalPath(destDir, rel.TrimEnd('/'));
                        Directory.CreateDirectory(dTarget);
                        continue;
                    }
                    string target = TransferEngine.SafeLocalPath(destDir, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    using (var es = entry.Open())
                    using (var outFs = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 4 * 1024 * 1024))
                    {
                        int n;
                        while ((n = es.Read(buf, 0, buf.Length)) > 0)
                        {
                            cancel.ThrowIfCancellationRequested();
                            outFs.Write(buf, 0, n);
                            done += n;
                            if (onProgress != null) onProgress(done, 0, rel);
                        }
                    }
                }
            }
            return;
        }
        throw new NotSupportedException("当前暂不支持自动解压此格式：" + Path.GetFileName(archivePath));
    }

    // ---- Official Windows oss.exe downloader ----

    internal static string EnsureLocalOssExe(string customPath, Action<string> onLog, CancellationToken cancel)
    {
        if (!string.IsNullOrWhiteSpace(customPath))
        {
            if (!File.Exists(customPath))
                throw new FileNotFoundException("找不到指定的 oss.exe 文件：" + customPath);
            return customPath;
        }
        string target = DefaultOssExePath;
        if (File.Exists(target) && new FileInfo(target).Length > 1024 * 1024)
            return target;

        Directory.CreateDirectory(Path.GetDirectoryName(target));
        string tmp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        if (onLog != null) onLog("[下载] 正在从恒源云官方地址下载 Windows OSS 工具（约 9.2 MB）…");
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        try
        {
            var req = (HttpWebRequest)WebRequest.Create(OfficialWinOssUrl);
            req.Timeout = 30000;
            req.ReadWriteTimeout = 30000;
            req.UserAgent = "DeskLink/3.0";
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var src = resp.GetResponseStream())
            using (var dst = File.Create(tmp))
            {
                byte[] buf = new byte[128 * 1024];
                int n;
                while ((n = src.Read(buf, 0, buf.Length)) > 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    dst.Write(buf, 0, n);
                }
            }
            if (new FileInfo(tmp).Length < 1024 * 1024)
                throw new IOException("下载的 oss.exe 文件不完整。");
            if (File.Exists(target)) File.Replace(tmp, target, null);
            else File.Move(tmp, target);
            if (onLog != null) onLog("[下载] 已保存至：" + target);
            return target;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    // ---- Helper to run oss.exe commands ----

    [StructLayout(LayoutKind.Sequential)]
    struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetProcessIoCounters(IntPtr hProcess, out IO_COUNTERS ioCounters);

    internal static bool TryParseIoStat(string line, string tag, out double pct, out long done, out long total, out double mbps, out double eta)
    {
        pct = 0; done = 0; total = 0; mbps = 0; eta = 0;
        if (string.IsNullOrEmpty(line) || string.IsNullOrEmpty(tag)) return false;
        string prefix = "[" + tag + "_STAT] ";
        if (!line.StartsWith(prefix, StringComparison.Ordinal)) return false;
        string[] parts = line.Substring(prefix.Length).Trim().Split('|');
        if (parts.Length != 5) return false;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        return double.TryParse(parts[0], System.Globalization.NumberStyles.Float, inv, out pct)
            && long.TryParse(parts[1], System.Globalization.NumberStyles.Integer, inv, out done)
            && long.TryParse(parts[2], System.Globalization.NumberStyles.Integer, inv, out total)
            && double.TryParse(parts[3], System.Globalization.NumberStyles.Float, inv, out mbps)
            && double.TryParse(parts[4], System.Globalization.NumberStyles.Float, inv, out eta);
    }

    internal static int RunTrackedOssTransfer(
        string exe,
        string args,
        string workDir,
        long totalBytes,
        bool trackWrite,
        double startPct,
        double endPct,
        string stageLabel,
        string detail,
        Action<double, string, string> onProgress,
        Action<string> onLog,
        CancellationToken cancel)
    {
        var si = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (!string.IsNullOrWhiteSpace(workDir) && Directory.Exists(workDir))
            si.WorkingDirectory = workDir;

        double maxPct = startPct;
        object pctLock = new object();
        var stopPoll = new ManualResetEventSlim(false);
        using (var p = new Process { StartInfo = si })
        {
            Action<string> handleLine = line =>
            {
                if (string.IsNullOrEmpty(line)) return;
                double ossPct;
                if (TryParseOssPercent(line, out ossPct))
                {
                    if (ossPct <= 0.01) return; // Ignore buffered 0.0% emitted on exit
                    double mapped = startPct + (ossPct / 100.0) * (endPct - startPct);
                    lock (pctLock)
                    {
                        if (mapped > maxPct) maxPct = Math.Min(endPct, mapped);
                    }
                    return;
                }
                if (line.Length < 220 && onLog != null) onLog("[OSS] " + line);
            };
            p.OutputDataReceived += (s, e) => handleLine(e.Data);
            p.ErrorDataReceived += (s, e) => handleLine(e.Data);
            p.Start();
            try { p.StandardInput.Close(); } catch { }

            Task pollTask = Task.Run(() =>
            {
                var sw = Stopwatch.StartNew();
                var samples = new Queue<KeyValuePair<double, long>>();
                samples.Enqueue(new KeyValuePair<double, long>(0.0, 0L));
                while (!stopPoll.Wait(400))
                {
                    try
                    {
                        if (p.HasExited) break;
                        IO_COUNTERS io;
                        if (!GetProcessIoCounters(p.Handle, out io)) continue;
                        long raw = (long)(trackWrite ? io.WriteTransferCount : io.ReadTransferCount);
                        long done = totalBytes > 0 ? Math.Min(totalBytes, raw) : raw;
                        double now = sw.Elapsed.TotalSeconds;
                        samples.Enqueue(new KeyValuePair<double, long>(now, done));
                        while (samples.Count > 2 && (now - samples.Peek().Key) > 3.0)
                            samples.Dequeue();
                        var oldest = samples.Peek();
                        double dt = now - oldest.Key;
                        double mbps = dt > 0.1 ? Math.Max(0, (done - oldest.Value) / (1024.0 * 1024.0) / dt) : 0;
                        double frac = totalBytes > 0 ? Math.Min(0.995, (double)done / totalBytes) : 0;
                        double mapped = startPct + frac * (endPct - startPct);
                        double cap = Math.Max(startPct, endPct - 0.5);
                        if (mapped > cap) mapped = cap;
                        lock (pctLock)
                        {
                            if (mapped < maxPct) mapped = maxPct;
                            else maxPct = mapped;
                        }
                        double eta = (totalBytes > 0 && mbps > 0.05) ? Math.Max(0, (totalBytes - done) / (1024.0 * 1024.0) / mbps) : 0;
                        if (onProgress != null)
                        {
                            string info = stageLabel + "  " + mbps.ToString("0.0") + " MB/s" +
                                (totalBytes > 0 ? ("  ·  " + Transfer.FormatSize(done) + " / " + Transfer.FormatSize(totalBytes)) : ("  ·  " + Transfer.FormatSize(done))) +
                                (eta > 0 ? ("  ·  预计剩余 " + Transfer.FormatEta(eta)) : "");
                            onProgress(mapped, info, detail);
                        }
                    }
                    catch { break; }
                }
            });

            using (cancel.Register(() => { try { if (!p.HasExited) p.Kill(); } catch { } }))
            {
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                p.WaitForExit();
                stopPoll.Set();
                try { pollTask.Wait(1500); } catch { }
                return p.ExitCode;
            }
        }
    }

    static int RunSimpleProcess(string exe, string args, Action<string> onLine, CancellationToken cancel, int timeoutMs = 0)
    {
        var si = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        using (var p = new Process { StartInfo = si })
        {
            p.OutputDataReceived += (s, e) => { if (!string.IsNullOrEmpty(e.Data) && onLine != null) onLine(e.Data); };
            p.ErrorDataReceived += (s, e) => { if (!string.IsNullOrEmpty(e.Data) && onLine != null) onLine(e.Data); };
            p.Start();
            try { p.StandardInput.Close(); } catch { }
            using (cancel.Register(() => { try { if (!p.HasExited) p.Kill(); } catch { } }))
            {
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                if (timeoutMs > 0)
                {
                    if (!p.WaitForExit(timeoutMs))
                    {
                        try { p.Kill(); } catch { }
                        return -1;
                    }
                }
                else
                {
                    p.WaitForExit();
                }
                return p.ExitCode;
            }
        }
    }

    // ---- Win32 ConPTY login for oss.exe login ----

    internal static string GetOssConfigPath()
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".hycloud_ossutil_config");
    }

    internal static string ReadOssConfigUsername(string configPath)
    {
        try
        {
            if (string.IsNullOrEmpty(configPath) || !File.Exists(configPath)) return "";
            foreach (string raw in File.ReadAllLines(configPath, Encoding.UTF8))
            {
                var m = Regex.Match(raw, @"^\s*hyCloudUsername\s*=(.*)$");
                if (m.Success) return m.Groups[1].Value.Trim();
            }
        }
        catch { }
        return "";
    }

    internal static void ClearOssConfigIdentity(string configPath)
    {
        if (string.IsNullOrEmpty(configPath) || !File.Exists(configPath)) return;
        string text = File.ReadAllText(configPath, Encoding.UTF8);
        string nl = text.Contains("\r\n") ? "\r\n" : "\n";
        bool hadTrailingNl = text.EndsWith("\n");
        string[] lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        if (hadTrailingNl && lines.Length > 0 && lines[lines.Length - 1].Length == 0)
            lines = lines.Take(lines.Length - 1).ToArray();
        bool changed = false;
        for (int i = 0; i < lines.Length; i++)
        {
            if (Regex.IsMatch(lines[i], @"^\s*hyCloudUsername\s*="))
            {
                if (lines[i] != "hyCloudUsername=") { lines[i] = "hyCloudUsername="; changed = true; }
            }
            else if (Regex.IsMatch(lines[i], @"^\s*hyCloudToken\s*="))
            {
                if (lines[i] != "hyCloudToken=") { lines[i] = "hyCloudToken="; changed = true; }
            }
        }
        if (changed)
            File.WriteAllText(configPath, string.Join(nl, lines) + (hadTrailingNl ? nl : ""), new UTF8Encoding(false));
    }

    static string EnsureLocalLogin(string ossExe, string user, string pass, Action<string> onLog, CancellationToken cancel)
    {
        if (onLog != null) onLog("[认证] 检查本地恒源云 OSS 登录状态…");
        string cfgPath = GetOssConfigPath();
        string savedUser = ReadOssConfigUsername(cfgPath);
        string trimmedUser = (user ?? "").Trim();
        bool switchUser = !string.IsNullOrEmpty(trimmedUser) && !string.IsNullOrEmpty(savedUser) && !string.Equals(savedUser, trimmedUser, StringComparison.OrdinalIgnoreCase);
        if (!switchUser)
        {
            int chk = RunSimpleProcess(ossExe, "ls oss://", null, cancel, 12000);
            if (chk == 0)
            {
                if (onLog != null) onLog("[认证] 本地 OSS 会话有效，无需重新登录。");
                return null;
            }
        }
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrEmpty(pass))
            throw new Exception("请先填写恒源云账号（手机号）和登录密码。");

        // hy_oss.exe login prefills saved hyCloudUsername in promptui; clear it so ConPTY input is not concatenated.
        try { ClearOssConfigIdentity(cfgPath); } catch { }
        if (onLog != null) onLog(switchUser ? "[认证] 检测到账号变更，正在重新登录恒源云 OSS…" : "[认证] 正在登录恒源云 OSS…");
        string conErr = RunWinConPtyLogin(ossExe, trimmedUser, pass, cancel);
        int verify = RunSimpleProcess(ossExe, "ls oss://", null, cancel, 12000);
        if (verify == 0)
        {
            if (onLog != null) onLog("[认证] 本地恒源云 OSS 登录成功。");
            return null;
        }
        if (!string.IsNullOrWhiteSpace(conErr)) return conErr;
        return "恒源云 OSS 登录未成功，请检查账号（手机号）与密码是否正确。";
    }

    [StructLayout(LayoutKind.Sequential)] struct COORD { public short X; public short Y; }
    [StructLayout(LayoutKind.Sequential)] struct SECURITY_ATTRIBUTES { public int nLength; public IntPtr lpSecurityDescriptor; public int bInheritHandle; }
    [StructLayout(LayoutKind.Sequential)] struct STARTUPINFOEX { public STARTUPINFO StartupInfo; public IntPtr lpAttributeList; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO
    {
        public int cb; public string lpReserved; public string lpDesktop; public string lpTitle;
        public int dwX; public int dwY; public int dwXSize; public int dwYSize;
        public int dwXCountChars; public int dwYCountChars; public int dwFillAttribute;
        public int dwFlags; public short wShowWindow; public short cbReserved2;
        public IntPtr lpReserved2; public IntPtr hStdInput; public IntPtr hStdOutput; public IntPtr hStdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION { public IntPtr hProcess; public IntPtr hThread; public int dwProcessId; public int dwThreadId; }

    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CreatePipe(out IntPtr hReadPipe, out IntPtr hWritePipe, ref SECURITY_ATTRIBUTES sa, uint nSize);
    [DllImport("kernel32.dll", SetLastError = true)] static extern int CreatePseudoConsole(COORD size, IntPtr hInput, IntPtr hOutput, uint dwFlags, out IntPtr phPC);
    [DllImport("kernel32.dll", SetLastError = true)] static extern void ClosePseudoConsole(IntPtr hPC);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr Attribute, IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);
    [DllImport("kernel32.dll", SetLastError = true)] static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessW(string app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string cwd, ref STARTUPINFOEX si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint WaitForSingleObject(IntPtr hHandle, uint ms);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool TerminateProcess(IntPtr hProcess, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr hObject);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool PeekNamedPipe(IntPtr hNamedPipe, IntPtr buf, uint bufSize, IntPtr read, out uint avail, IntPtr left);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool ReadFile(IntPtr hFile, byte[] buf, uint toRead, out uint read, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool WriteFile(IntPtr hFile, byte[] buf, uint toWrite, out uint written, IntPtr overlapped);

    static string RunWinConPtyLogin(string ossExe, string user, string pass, CancellationToken cancel)
    {
        IntPtr inRead = IntPtr.Zero, inWrite = IntPtr.Zero, outRead = IntPtr.Zero, outWrite = IntPtr.Zero;
        IntPtr hPC = IntPtr.Zero, attrList = IntPtr.Zero;
        var pi = new PROCESS_INFORMATION();
        var captured = new StringBuilder();
        try
        {
            var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf(typeof(SECURITY_ATTRIBUTES)), bInheritHandle = 0 };
            if (!CreatePipe(out inRead, out inWrite, ref sa, 0) || !CreatePipe(out outRead, out outWrite, ref sa, 0))
                return "创建登录管道失败。";

            int hr = CreatePseudoConsole(new COORD { X = 120, Y = 30 }, inRead, outWrite, 0, out hPC);
            if (hr != 0) return "当前 Windows 版本不支持伪终端（ConPTY），请先在终端手动执行一次 oss login。";

            CloseHandle(inRead); inRead = IntPtr.Zero;
            CloseHandle(outWrite); outWrite = IntPtr.Zero;

            IntPtr lpSize = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref lpSize);
            attrList = Marshal.AllocHGlobal(lpSize);
            if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref lpSize))
                return "初始化进程属性失败。";
            // PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = 0x00020016
            if (!UpdateProcThreadAttribute(attrList, 0, (IntPtr)0x00020016, hPC, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                return "绑定伪终端属性失败。";

            var si = new STARTUPINFOEX();
            si.StartupInfo.cb = Marshal.SizeOf(typeof(STARTUPINFOEX));
            si.StartupInfo.dwFlags = 0x100; // STARTF_USESTDHANDLES (zeroed handles bind cleanly to ConPTY)
            si.lpAttributeList = attrList;
            var cmd = new StringBuilder("\"" + ossExe + "\" login");
            // EXTENDED_STARTUPINFO_PRESENT = 0x00080000
            if (!CreateProcessW(null, cmd, IntPtr.Zero, IntPtr.Zero, false, 0x00080000, IntPtr.Zero, null, ref si, out pi))
                return "启动 oss.exe login 失败。";

            byte[] buf = new byte[4096];
            bool sentUser = false, sentPass = false;
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < 25)
            {
                cancel.ThrowIfCancellationRequested();
                uint avail = 0;
                if (PeekNamedPipe(outRead, IntPtr.Zero, 0, IntPtr.Zero, out avail, IntPtr.Zero) && avail > 0)
                {
                    uint read;
                    if (ReadFile(outRead, buf, (uint)Math.Min(buf.Length, avail), out read, IntPtr.Zero) && read > 0)
                    {
                        string chunk = Encoding.UTF8.GetString(buf, 0, (int)read);
                        captured.Append(chunk);
                        string all = captured.ToString();
                        if (!sentUser && all.IndexOf("Username", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            byte[] uBytes = Encoding.UTF8.GetBytes(user + "\r");
                            uint wr;
                            WriteFile(inWrite, uBytes, (uint)uBytes.Length, out wr, IntPtr.Zero);
                            sentUser = true;
                        }
                        else if (sentUser && !sentPass && all.IndexOf("Password", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            byte[] pBytes = Encoding.UTF8.GetBytes(pass + "\r");
                            uint wr;
                            WriteFile(inWrite, pBytes, (uint)pBytes.Length, out wr, IntPtr.Zero);
                            sentPass = true;
                        }
                    }
                }
                if (WaitForSingleObject(pi.hProcess, 100) == 0)
                {
                    Thread.Sleep(150);
                    while (PeekNamedPipe(outRead, IntPtr.Zero, 0, IntPtr.Zero, out avail, IntPtr.Zero) && avail > 0)
                    {
                        uint rd;
                        if (ReadFile(outRead, buf, (uint)Math.Min(buf.Length, avail), out rd, IntPtr.Zero) && rd > 0)
                            captured.Append(Encoding.UTF8.GetString(buf, 0, (int)rd));
                        else
                            break;
                    }
                    break;
                }
            }
            string clean = Regex.Replace(captured.ToString(), @"\x1b\[[0-9;?]*[A-Za-z]", "");
            var errMatch = Regex.Match(clean, @"Error:[^\r\n]+");
            if (errMatch.Success) return errMatch.Value.Trim();
            return null;
        }
        finally
        {
            if (pi.hProcess != IntPtr.Zero)
            {
                if (WaitForSingleObject(pi.hProcess, 200) != 0) TerminateProcess(pi.hProcess, 1);
                CloseHandle(pi.hProcess);
            }
            if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
            if (hPC != IntPtr.Zero) ClosePseudoConsole(hPC);
            if (attrList != IntPtr.Zero) { DeleteProcThreadAttributeList(attrList); Marshal.FreeHGlobal(attrList); }
            if (inRead != IntPtr.Zero) CloseHandle(inRead);
            if (inWrite != IntPtr.Zero) CloseHandle(inWrite);
            if (outRead != IntPtr.Zero) CloseHandle(outRead);
            if (outWrite != IntPtr.Zero) CloseHandle(outWrite);
        }
    }

    // ---- Remote Python 3 pull + auto-extract script (credentials passed via stdin JSON) ----

    internal static readonly string RemotePullPy = string.Join("\n", new[]
    {
        "import json, os, pty, re, select, shutil, subprocess, sys, threading, time",
        "cfg = json.loads(sys.stdin.buffer.read().decode('utf-8-sig'))",
        "oss = '/usr/local/bin/oss' if os.path.exists('/usr/local/bin/oss') else (shutil.which('oss') or '')",
        "if not oss:",
        "    print('ERR:远端实例未找到 oss 工具', flush=True); sys.exit(2)",
        "cfg_path = os.path.expanduser('~/.hycloud_ossutil_config')",
        "def saved_oss_user():",
        "    if not os.path.exists(cfg_path): return ''",
        "    try:",
        "        for ln in open(cfg_path, 'r', encoding='utf-8', errors='replace'):",
        "            m = re.match(r'^\\s*hyCloudUsername\\s*=(.*)$', ln)",
        "            if m: return m.group(1).strip()",
        "    except OSError: pass",
        "    return ''",
        "def clear_oss_identity():",
        "    if not os.path.exists(cfg_path): return",
        "    try:",
        "        raw = open(cfg_path, 'r', encoding='utf-8', errors='replace').read()",
        "        nl = '\\r\\n' if '\\r\\n' in raw else '\\n'",
        "        out = []",
        "        for ln in raw.splitlines():",
        "            if re.match(r'^\\s*hyCloudUsername\\s*=', ln): out.append('hyCloudUsername=')",
        "            elif re.match(r'^\\s*hyCloudToken\\s*=', ln): out.append('hyCloudToken=')",
        "            else: out.append(ln)",
        "        open(cfg_path, 'w', encoding='utf-8').write(nl.join(out) + (nl if raw.endswith('\\n') else ''))",
        "    except OSError: pass",
        "def logged_in():",
        "    r = subprocess.run([oss, 'ls', 'oss://'], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)",
        "    return r.returncode == 0",
        "want_user = (cfg.get('user') or '').strip()",
        "cur_user = saved_oss_user()",
        "switch_user = bool(want_user and cur_user and cur_user.lower() != want_user.lower())",
        "if switch_user or not logged_in():",
        "    clear_oss_identity()",
        "    print('[远端] 正在登录恒源云 OSS...', flush=True)",
        "    pid, fd = pty.fork()",
        "    if pid == 0:",
        "        os.execv(oss, [oss, 'login'])",
        "    out = b''",
        "    su = sp = False",
        "    t0 = time.time()",
        "    while time.time() - t0 < 25:",
        "        r, _, _ = select.select([fd], [], [], 0.3)",
        "        if r:",
        "            try:",
        "                d = os.read(fd, 4096)",
        "                if not d: break",
        "                out += d",
        "                if not su and b'Username' in out:",
        "                    os.write(fd, (cfg['user'] + '\\n').encode('utf-8')); su = True",
        "                elif su and not sp and b'Password' in out:",
        "                    os.write(fd, (cfg['pass'] + '\\n').encode('utf-8')); sp = True",
        "            except OSError:",
        "                break",
        "    try: os.close(fd)",
        "    except OSError: pass",
        "    try: os.waitpid(pid, 0)",
        "    except ChildProcessError: pass",
        "    if not logged_in():",
        "        clean = re.sub(r'\\x1b\\[[0-9;?]*[A-Za-z]', '', out.decode('utf-8', 'replace'))",
        "        m = re.search(r'Error:[^\\r\\n]+', clean)",
        "        print('ERR:' + (m.group(0) if m else '远端 OSS 登录失败'), flush=True); sys.exit(3)",
        "def run_oss_tracked(cmd, total_bytes, field_name, tag):",
        "    p = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, errors='replace')",
        "    stop = threading.Event()",
        "    def poll():",
        "        t_start = time.time()",
        "        samples = [(0.0, 0)]",
        "        while not stop.wait(0.5):",
        "            if p.poll() is not None: break",
        "            val = 0",
        "            try:",
        "                with open(f'/proc/{p.pid}/io', 'r') as f:",
        "                    for ln in f:",
        "                        if ln.startswith(field_name + ':'):",
        "                            val = int(ln.split(':', 1)[1].strip())",
        "                            break",
        "            except OSError: continue",
        "            done = min(total_bytes, val) if total_bytes > 0 else val",
        "            now = time.time() - t_start",
        "            samples.append((now, done))",
        "            while len(samples) > 2 and now - samples[0][0] > 3.0:",
        "                samples.pop(0)",
        "            dt = now - samples[0][0]",
        "            mbps = max(0.0, (done - samples[0][1]) / (1024.0 * 1024.0) / dt) if dt > 0.1 else 0.0",
        "            pct = min(99.5, done * 100.0 / total_bytes) if total_bytes > 0 else 0.0",
        "            eta = max(0.0, (total_bytes - done) / (1024.0 * 1024.0) / mbps) if (total_bytes > 0 and mbps > 0.05) else 0.0",
        "            print(f'[{tag}_STAT] {pct:.2f}|{done}|{total_bytes}|{mbps:.2f}|{eta:.1f}', flush=True)",
        "    th = threading.Thread(target=poll, daemon=True)",
        "    th.start()",
        "    for line in p.stdout:",
        "        line = line.strip()",
        "        if line: print(f'[{tag}] ' + line, flush=True)",
        "    p.wait()",
        "    stop.set()",
        "    th.join(timeout=1.5)",
        "    return p.returncode",
        "rdir = os.path.expanduser(cfg['remoteDir'] or '/hy-tmp/transbox')",
        "os.makedirs(rdir, exist_ok=True)",
        "rname = cfg['remoteName']",
        "cloud_url = 'oss://desklink/' + rname",
        "local_arc = os.path.join(rdir, rname)",
        "print(f'[远端] 正在内网拉取 {cloud_url} -> {rdir}', flush=True)",
        "rc = run_oss_tracked([oss, 'cp', cloud_url, local_arc, '-f', '-u'], int(cfg.get('archiveBytes') or 0), 'wchar', 'PULL')",
        "if rc != 0:",
        "    print(f'ERR:远端 OSS 拉取失败（退出码 {rc}）', flush=True); sys.exit(4)",
        "if cfg.get('autoExtract'):",
        "    low = rname.lower()",
        "    extracted = False",
        "    if low.endswith('.tar') or low.endswith('.tar.gz') or low.endswith('.tgz') or low.endswith('.tar.xz') or low.endswith('.tar.bz2') or low.endswith('.tar.bz'):",
        "        print('REBOT_EXTRACT_START', flush=True)",
        "        print('[远端] 正在解压归档包...', flush=True)",
        "        ex = subprocess.run(['tar', '-xf', local_arc, '-C', rdir])",
        "        extracted = (ex.returncode == 0)",
        "    elif low.endswith('.zip'):",
        "        print('REBOT_EXTRACT_START', flush=True)",
        "        print('[远端] 正在解压 ZIP 包...', flush=True)",
        "        if shutil.which('unzip'):",
        "            ex = subprocess.run(['unzip', '-oq', local_arc, '-d', rdir])",
        "            extracted = (ex.returncode == 0)",
        "        else:",
        "            import zipfile",
        "            with zipfile.ZipFile(local_arc, 'r') as zf: zf.extractall(rdir)",
        "            extracted = True",
        "    if extracted:",
        "        try: os.remove(local_arc)",
        "        except OSError: pass",
        "        print('[远端] 已解压还原目录并清理本地临时归档包。', flush=True)",
        "if cfg.get('deleteCloudRelay'):",
        "    print(f'[远端] 正在清理个人数据中转包 {cloud_url}...', flush=True)",
        "    subprocess.run([oss, 'rm', cloud_url, '-f'], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)",
        "print('HY_TRANSFER_OK', flush=True)"
    });

    // ---- Full 4-stage pipeline ----

    internal static HyCloudStats RunUpload(
        Machine m,
        List<TransferItem> items,
        HyCloudOptions opt,
        Action<double, string, string> onProgress,
        Action<string> onLog,
        CancellationToken cancel,
        Func<string, string> promptSshPassword)
    {
        if (items == null || items.Count == 0)
            throw new Exception("请先选择要传输的文件或文件夹。");

        var sw = Stopwatch.StartNew();
        bool packedTemp = !(items.Count == 1 && IsSupportedArchive(items[0].LocalPath));
        string archivePath = null;
        string remoteName;
        var stats = new HyCloudStats { PackedTemp = packedTemp };

        try
        {
            // Stage 1 (0% - 5%): Package into uncompressed .tar if needed
            if (packedTemp)
            {
                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                remoteName = "desklink_" + stamp + ".tar";
                archivePath = Path.Combine(Path.GetTempPath(), remoteName);
                long total = items.Sum(x => x.Size);
                if (onLog != null) onLog("[打包] 恒源云 OSS 仅支持归档包，正在无压缩封装为 " + remoteName + "（" + Transfer.FormatSize(total) + "，不重压视频）…");
                CreateTar(items, archivePath, (done, tot, cur) =>
                {
                    double pct = tot > 0 ? Math.Min(5.0, (done * 5.0) / tot) : 5.0;
                    if (onProgress != null) onProgress(pct, "正在封装无压缩 .tar…  " + Transfer.FormatSize(done) + " / " + Transfer.FormatSize(tot), cur);
                }, cancel);
            }
            else
            {
                archivePath = items[0].LocalPath;
                remoteName = Path.GetFileName(archivePath);
                if (onLog != null) onLog("[准备] 已是支持的归档格式，直接上传：" + remoteName);
                if (onProgress != null) onProgress(5, "准备上传归档包…", remoteName);
            }

            stats.ArchiveName = remoteName;
            stats.ArchiveBytes = new FileInfo(archivePath).Length;

            // Stage 2 (5% - 78%): Ensure local hy_oss.exe, login, upload to oss://desklink/<remoteName>
            string ossExe = EnsureLocalOssExe(opt.CustomOssExe, onLog, cancel);
            string loginErr = EnsureLocalLogin(ossExe, opt.User, opt.Password, onLog, cancel);
            if (!string.IsNullOrEmpty(loginErr)) throw new Exception(loginErr);

            RunSimpleProcess(ossExe, "mkdir oss://desklink", null, cancel, 15000);
            if (onLog != null) onLog("[上传] 正在上传至恒源云个人数据 oss://desklink/" + remoteName + " …");
            int upRc = RunTrackedOssTransfer(
                ossExe,
                "cp \"" + archivePath + "\" \"oss://desklink/" + remoteName + "\" -f -u",
                null,
                stats.ArchiveBytes,
                false,
                5.0,
                78.0,
                "正在上传至恒源云个人数据…",
                remoteName,
                onProgress,
                onLog,
                cancel);
            if (upRc != 0) throw new Exception("上传至恒源云个人数据失败（退出码 " + upRc + "）。");
            if (onLog != null) onLog("[上传] 已成功上传至 oss://desklink/" + remoteName);
            if (onProgress != null) onProgress(78, "已上传至个人数据，准备通知云端内网拉取…", remoteName);

            // Stage 3 (78% - 98%): Remote internal pull via /usr/local/bin/oss (78-95) + auto-extract (95-98) + relay cleanup (98-100)
            if (!Vault.Has(m.Id) && !m.Silent && promptSshPassword != null)
            {
                string entered = promptSshPassword(null);
                if (string.IsNullOrEmpty(entered)) throw new OperationCanceledException();
            }

            string remoteDir = string.IsNullOrWhiteSpace(opt.RemoteDir) ? DefaultRemoteDir : opt.RemoteDir.Trim();
            var payloadObj = new Dictionary<string, object>
            {
                { "user", opt.User ?? "" },
                { "pass", opt.Password ?? "" },
                { "remoteName", remoteName },
                { "remoteDir", remoteDir },
                { "archiveBytes", stats.ArchiveBytes },
                { "autoExtract", opt.AutoExtract },
                { "deleteCloudRelay", opt.DeleteCloudRelay },
                { "packedTemp", packedTemp }
            };
            string jsonCfg = new JavaScriptSerializer().Serialize(payloadObj);
            string pyGz = Provision.GzipBase64(RemotePullPy);
            string remoteCmd = "python3 -c \"import base64,gzip;exec(gzip.decompress(base64.b64decode('" + pyGz + "')).decode())\"";
            bool useAskPass = Vault.Has(m.Id);
            var sshArgs = Provision.BuildSshBaseArgs(m, !useAskPass);
            sshArgs.AddRange(new[] { "-T", m.Host, remoteCmd });
            var sshSi = new ProcessStartInfo(Session.Ssh, string.Join(" ", sshArgs.Select(a => "\"" + a.Replace("\"", "\\\"") + "\"")))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
            };
            if (useAskPass) Vault.AttachAskPass(sshSi, m.Id);

            bool okFlag = false;
            string errMsg = null;
            using (var ssh = new Process { StartInfo = sshSi })
            {
                ssh.OutputDataReceived += (s, e) =>
                {
                    if (e.Data == null) return;
                    if (e.Data == "HY_TRANSFER_OK") { okFlag = true; return; }
                    if (e.Data == "REBOT_EXTRACT_START")
                    {
                        if (onProgress != null) onProgress(95, "云端正在解压还原目录…", remoteDir);
                        return;
                    }
                    if (e.Data.StartsWith("ERR:")) { errMsg = e.Data.Substring(4).Trim(); return; }
                    double spct, smbps, seta;
                    long sdone, stot;
                    if (TryParseIoStat(e.Data, "PULL", out spct, out sdone, out stot, out smbps, out seta))
                    {
                        double mapped = 78.0 + (spct / 100.0) * 17.0;
                        string info = "云端正在内网高速拉取…  " + smbps.ToString("0.0") + " MB/s" +
                            (stot > 0 ? ("  ·  " + Transfer.FormatSize(sdone) + " / " + Transfer.FormatSize(stot)) : "") +
                            (seta > 0 ? ("  ·  预计剩余 " + Transfer.FormatEta(seta)) : "");
                        if (onProgress != null) onProgress(mapped, info, remoteDir);
                        return;
                    }
                    if (e.Data.StartsWith("[PULL] "))
                    {
                        double p;
                        if (TryParseOssPercent(e.Data, out p)) return; // Handled by [PULL_STAT]
                        if (e.Data.Length < 220 && onLog != null) onLog(e.Data);
                        return;
                    }
                    if (e.Data.Contains("正在清理个人数据中转包") && onProgress != null)
                        onProgress(98, "正在清理云端中转包…", remoteName);
                    if (onLog != null) onLog(e.Data);
                };
                ssh.ErrorDataReceived += (s, e) => { if (!string.IsNullOrEmpty(e.Data) && onLog != null) onLog("[SSH] " + e.Data); };
                ssh.Start();
                using (cancel.Register(() => { try { if (!ssh.HasExited) ssh.Kill(); } catch { } }))
                {
                    ssh.BeginOutputReadLine();
                    ssh.BeginErrorReadLine();
                    byte[] cfgBytes = Encoding.UTF8.GetBytes(jsonCfg);
                    ssh.StandardInput.BaseStream.Write(cfgBytes, 0, cfgBytes.Length);
                    ssh.StandardInput.BaseStream.Flush();
                    ssh.StandardInput.Close();
                    ssh.WaitForExit();
                    if (!okFlag)
                        throw new Exception(errMsg ?? ("云端内网拉取未完成（SSH 退出码 " + ssh.ExitCode + "）。"));
                }
            }

            stats.ElapsedSeconds = sw.Elapsed.TotalSeconds;
            if (onProgress != null) onProgress(100, "恒源云专属通道传输完成！", remoteDir);
            return stats;
        }
        finally
        {
            if (packedTemp && !string.IsNullOrEmpty(archivePath))
            {
                try { if (File.Exists(archivePath)) File.Delete(archivePath); } catch { }
            }
        }
    }

    // ---- Remote Python 3 pack + push script for downloads (credentials passed via stdin JSON) ----

    internal static readonly string RemotePushPy = string.Join("\n", new[]
    {
        "import json, os, pty, re, select, shutil, subprocess, sys, threading, time",
        "cfg = json.loads(sys.stdin.buffer.read().decode('utf-8-sig'))",
        "oss = '/usr/local/bin/oss' if os.path.exists('/usr/local/bin/oss') else (shutil.which('oss') or '')",
        "if not oss:",
        "    print('ERR:远端实例未找到 oss 工具', flush=True); sys.exit(2)",
        "rpath_raw = (cfg.get('remotePath') or '').strip()",
        "if not rpath_raw:",
        "    print('ERR:请填写远端文件或目录路径', flush=True); sys.exit(2)",
        "rpath = os.path.abspath(os.path.expanduser(rpath_raw))",
        "if rpath == '/' or not os.path.exists(rpath):",
        "    print('ERR:远端路径不存在或不允许下载根目录：' + rpath, flush=True); sys.exit(2)",
        "cfg_path = os.path.expanduser('~/.hycloud_ossutil_config')",
        "def saved_oss_user():",
        "    if not os.path.exists(cfg_path): return ''",
        "    try:",
        "        for ln in open(cfg_path, 'r', encoding='utf-8', errors='replace'):",
        "            m = re.match(r'^\\s*hyCloudUsername\\s*=(.*)$', ln)",
        "            if m: return m.group(1).strip()",
        "    except OSError: pass",
        "    return ''",
        "def clear_oss_identity():",
        "    if not os.path.exists(cfg_path): return",
        "    try:",
        "        raw = open(cfg_path, 'r', encoding='utf-8', errors='replace').read()",
        "        nl = '\\r\\n' if '\\r\\n' in raw else '\\n'",
        "        out = []",
        "        for ln in raw.splitlines():",
        "            if re.match(r'^\\s*hyCloudUsername\\s*=', ln): out.append('hyCloudUsername=')",
        "            elif re.match(r'^\\s*hyCloudToken\\s*=', ln): out.append('hyCloudToken=')",
        "            else: out.append(ln)",
        "        open(cfg_path, 'w', encoding='utf-8').write(nl.join(out) + (nl if raw.endswith('\\n') else ''))",
        "    except OSError: pass",
        "def logged_in():",
        "    r = subprocess.run([oss, 'ls', 'oss://'], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)",
        "    return r.returncode == 0",
        "want_user = (cfg.get('user') or '').strip()",
        "cur_user = saved_oss_user()",
        "switch_user = bool(want_user and cur_user and cur_user.lower() != want_user.lower())",
        "if switch_user or not logged_in():",
        "    clear_oss_identity()",
        "    print('[远端] 正在登录恒源云 OSS...', flush=True)",
        "    pid, fd = pty.fork()",
        "    if pid == 0:",
        "        os.execv(oss, [oss, 'login'])",
        "    out = b''",
        "    su = sp = False",
        "    t0 = time.time()",
        "    while time.time() - t0 < 25:",
        "        r, _, _ = select.select([fd], [], [], 0.3)",
        "        if r:",
        "            try:",
        "                d = os.read(fd, 4096)",
        "                if not d: break",
        "                out += d",
        "                if not su and b'Username' in out:",
        "                    os.write(fd, (cfg['user'] + '\\n').encode('utf-8')); su = True",
        "                elif su and not sp and b'Password' in out:",
        "                    os.write(fd, (cfg['pass'] + '\\n').encode('utf-8')); sp = True",
        "            except OSError:",
        "                break",
        "    try: os.close(fd)",
        "    except OSError: pass",
        "    try: os.waitpid(pid, 0)",
        "    except ChildProcessError: pass",
        "    if not logged_in():",
        "        clean = re.sub(r'\\x1b\\[[0-9;?]*[A-Za-z]', '', out.decode('utf-8', 'replace'))",
        "        m = re.search(r'Error:[^\\r\\n]+', clean)",
        "        print('ERR:' + (m.group(0) if m else '远端 OSS 登录失败'), flush=True); sys.exit(3)",
        "def run_oss_tracked(cmd, total_bytes, field_name, tag):",
        "    p = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, errors='replace')",
        "    stop = threading.Event()",
        "    def poll():",
        "        t_start = time.time()",
        "        samples = [(0.0, 0)]",
        "        while not stop.wait(0.5):",
        "            if p.poll() is not None: break",
        "            val = 0",
        "            try:",
        "                with open(f'/proc/{p.pid}/io', 'r') as f:",
        "                    for ln in f:",
        "                        if ln.startswith(field_name + ':'):",
        "                            val = int(ln.split(':', 1)[1].strip())",
        "                            break",
        "            except OSError: continue",
        "            done = min(total_bytes, val) if total_bytes > 0 else val",
        "            now = time.time() - t_start",
        "            samples.append((now, done))",
        "            while len(samples) > 2 and now - samples[0][0] > 3.0:",
        "                samples.pop(0)",
        "            dt = now - samples[0][0]",
        "            mbps = max(0.0, (done - samples[0][1]) / (1024.0 * 1024.0) / dt) if dt > 0.1 else 0.0",
        "            pct = min(99.5, done * 100.0 / total_bytes) if total_bytes > 0 else 0.0",
        "            eta = max(0.0, (total_bytes - done) / (1024.0 * 1024.0) / mbps) if (total_bytes > 0 and mbps > 0.05) else 0.0",
        "            print(f'[{tag}_STAT] {pct:.2f}|{done}|{total_bytes}|{mbps:.2f}|{eta:.1f}', flush=True)",
        "    th = threading.Thread(target=poll, daemon=True)",
        "    th.start()",
        "    for line in p.stdout:",
        "        line = line.strip()",
        "        if line: print(f'[{tag}] ' + line, flush=True)",
        "    p.wait()",
        "    stop.set()",
        "    th.join(timeout=1.5)",
        "    return p.returncode",
        "exts = ('.tar.gz','.tar.xz','.tar.bz2','.tar.bz','.tar.z','.tgz','.tar','.zip','.gzip','.gz','.xz','.bz2','.bz','.7z','.rar')",
        "is_arc = os.path.isfile(rpath) and rpath.lower().endswith(exts)",
        "packed = False",
        "tmp_tar = None",
        "try:",
        "    if is_arc:",
        "        src_file = rpath",
        "        cloud_name = os.path.basename(rpath)",
        "        print('[远端] 已是归档格式，直接内网推送：' + cloud_name, flush=True)",
        "    else:",
        "        stamp = time.strftime('%Y%m%d_%H%M%S')",
        "        cloud_name = f'desklink_dl_{stamp}.tar'",
        "        tmp_base = '/tmp'",
        "        if os.path.isdir('/hy-tmp') and os.access('/hy-tmp', os.W_OK):",
        "            try:",
        "                if shutil.disk_usage('/hy-tmp').free >= shutil.disk_usage('/tmp').free:",
        "                    tmp_base = '/hy-tmp/.desklink_tmp'",
        "            except OSError:",
        "                pass",
        "        os.makedirs(tmp_base, exist_ok=True)",
        "        tmp_tar = os.path.join(tmp_base, cloud_name)",
        "        parent = os.path.dirname(rpath)",
        "        base = os.path.basename(rpath)",
        "        print(f'[远端] 正在无压缩封装 {base} -> {cloud_name}...', flush=True)",
        "        tr = subprocess.run(['tar', '-cf', tmp_tar, '-C', parent, base], stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, errors='replace')",
        "        if tr.returncode != 0:",
        "            print('ERR:远端 tar 打包失败：' + (tr.stderr or '').strip()[:200], flush=True); sys.exit(4)",
        "        src_file = tmp_tar",
        "        packed = True",
        "    size = os.path.getsize(src_file)",
        "    subprocess.run([oss, 'mkdir', 'oss://desklink'], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)",
        "    cloud_url = 'oss://desklink/' + cloud_name",
        "    print(f'[远端] 正在内网推送 {cloud_name} -> {cloud_url}', flush=True)",
        "    rc = run_oss_tracked([oss, 'cp', src_file, cloud_url, '-f', '-u'], int(size), 'rchar', 'PUSH')",
        "    if rc != 0:",
        "        print(f'ERR:远端 OSS 推送失败（退出码 {rc}）', flush=True); sys.exit(5)",
        "    meta = {'cloudName': cloud_name, 'size': int(size), 'packedTemp': packed, 'remoteAbs': rpath}",
        "    print('HY_PUSH_META:' + json.dumps(meta, ensure_ascii=False), flush=True)",
        "    print('HY_PUSH_OK', flush=True)",
        "finally:",
        "    if packed and tmp_tar and os.path.exists(tmp_tar):",
        "        try: os.remove(tmp_tar)",
        "        except OSError: pass"
    });

    internal static HyCloudStats RunDownload(
        Machine m,
        HyCloudOptions opt,
        Action<double, string, string> onProgress,
        Action<string> onLog,
        CancellationToken cancel,
        Func<string, string> promptSshPassword)
    {
        string remotePath = (opt.RemotePath ?? "").Trim();
        if (string.IsNullOrWhiteSpace(remotePath))
            throw new Exception("请填写或浏览选择要下载的远端文件或目录路径。");
        string localDir = string.IsNullOrWhiteSpace(opt.LocalDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
            : opt.LocalDir.Trim();
        Directory.CreateDirectory(localDir);

        var sw = Stopwatch.StartNew();
        if (!Vault.Has(m.Id) && !m.Silent && promptSshPassword != null)
        {
            string entered = promptSshPassword(null);
            if (string.IsNullOrEmpty(entered)) throw new OperationCanceledException();
        }

        // Stage 1 (0% - 45%): Remote pack + internal push to oss://desklink/<cloudName>
        var payloadObj = new Dictionary<string, object>
        {
            { "user", opt.User ?? "" },
            { "pass", opt.Password ?? "" },
            { "remotePath", remotePath }
        };
        string jsonCfg = new JavaScriptSerializer().Serialize(payloadObj);
        string pyGz = Provision.GzipBase64(RemotePushPy);
        string remoteCmd = "python3 -c \"import base64,gzip;exec(gzip.decompress(base64.b64decode('" + pyGz + "')).decode())\"";
        bool useAskPass = Vault.Has(m.Id);
        var sshArgs = Provision.BuildSshBaseArgs(m, !useAskPass);
        sshArgs.AddRange(new[] { "-T", m.Host, remoteCmd });
        var sshSi = new ProcessStartInfo(Session.Ssh, string.Join(" ", sshArgs.Select(a => "\"" + a.Replace("\"", "\\\"") + "\"")))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
        };
        if (useAskPass) Vault.AttachAskPass(sshSi, m.Id);

        bool okFlag = false;
        string errMsg = null;
        string metaJson = null;
        if (onProgress != null) onProgress(2, "正在通知云端封装并内网推送至个人数据…", remotePath);
        using (var ssh = new Process { StartInfo = sshSi })
        {
            ssh.OutputDataReceived += (s, e) =>
            {
                if (e.Data == null) return;
                if (e.Data == "HY_PUSH_OK") { okFlag = true; return; }
                if (e.Data.StartsWith("HY_PUSH_META:")) { metaJson = e.Data.Substring("HY_PUSH_META:".Length).Trim(); return; }
                if (e.Data.StartsWith("ERR:")) { errMsg = e.Data.Substring(4).Trim(); return; }
                double spct, smbps, seta;
                long sdone, stot;
                if (TryParseIoStat(e.Data, "PUSH", out spct, out sdone, out stot, out smbps, out seta))
                {
                    double mapped = 5.0 + (spct / 100.0) * 40.0;
                    string info = "云端正在内网推送至个人数据…  " + smbps.ToString("0.0") + " MB/s" +
                        (stot > 0 ? ("  ·  " + Transfer.FormatSize(sdone) + " / " + Transfer.FormatSize(stot)) : "") +
                        (seta > 0 ? ("  ·  预计剩余 " + Transfer.FormatEta(seta)) : "");
                    if (onProgress != null) onProgress(mapped, info, remotePath);
                    return;
                }
                if (e.Data.StartsWith("[PUSH] "))
                {
                    double p;
                    if (TryParseOssPercent(e.Data, out p)) return; // Handled by [PUSH_STAT]
                    if (onLog != null) onLog(e.Data);
                    return;
                }
                if (e.Data.Contains("正在无压缩封装") && onProgress != null)
                    onProgress(3, "云端正在无压缩封装 .tar…", remotePath);
                if (onLog != null) onLog(e.Data);
            };
            ssh.ErrorDataReceived += (s, e) => { if (!string.IsNullOrEmpty(e.Data) && onLog != null) onLog("[SSH] " + e.Data); };
            ssh.Start();
            using (cancel.Register(() => { try { if (!ssh.HasExited) ssh.Kill(); } catch { } }))
            {
                ssh.BeginOutputReadLine();
                ssh.BeginErrorReadLine();
                byte[] cfgBytes = Encoding.UTF8.GetBytes(jsonCfg);
                ssh.StandardInput.BaseStream.Write(cfgBytes, 0, cfgBytes.Length);
                ssh.StandardInput.BaseStream.Flush();
                ssh.StandardInput.Close();
                ssh.WaitForExit();
                if (!okFlag || string.IsNullOrEmpty(metaJson))
                    throw new Exception(errMsg ?? ("云端封装推送未完成（SSH 退出码 " + ssh.ExitCode + "）。"));
            }
        }

        var meta = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(metaJson);
        string cloudName = meta["cloudName"].ToString();
        long arcBytes = Convert.ToInt64(meta["size"]);
        bool packedTemp = Convert.ToBoolean(meta["packedTemp"]);
        string cloudUrl = "oss://desklink/" + cloudName;
        string localArchive = Path.Combine(localDir, cloudName);
        var stats = new HyCloudStats { ArchiveName = cloudName, ArchiveBytes = arcBytes, PackedTemp = packedTemp };

        // Stage 2 (45% - 92%): Local hy_oss.exe download (WorkingDirectory = localDir so temp file stays on same drive)
        if (onProgress != null) onProgress(45, "云端已推送完成，正在准备本机高速下载…", cloudName);
        string ossExe = EnsureLocalOssExe(opt.CustomOssExe, onLog, cancel);
        string loginErr = EnsureLocalLogin(ossExe, opt.User, opt.Password, onLog, cancel);
        if (!string.IsNullOrEmpty(loginErr)) throw new Exception(loginErr);

        if (onLog != null) onLog("[下载] 正在从恒源云个人数据下载 " + cloudUrl + " -> " + localArchive + " …");
        int dlRc = RunTrackedOssTransfer(
            ossExe,
            "cp \"" + cloudUrl + "\" \"" + localArchive + "\" -f -u",
            localDir,
            arcBytes,
            true,
            45.0,
            92.0,
            "正在从恒源云个人数据下载…",
            cloudName,
            onProgress,
            onLog,
            cancel);
        if (dlRc != 0) throw new Exception("从恒源云个人数据下载失败（退出码 " + dlRc + "）。");
        if (onLog != null) onLog("[下载] 已下载至：" + localArchive);

        // Stage 3 (92% - 98%): Local auto-extract
        if (opt.AutoExtract)
        {
            if (CanExtractLocally(localArchive))
            {
                if (onLog != null) onLog("[解压] 正在本机解压还原目录：" + cloudName + " …");
                if (onProgress != null) onProgress(92, "正在本机解压还原目录…", cloudName);
                ExtractArchiveLocal(localArchive, localDir, (done, tot, cur) =>
                {
                    double frac = arcBytes > 0 ? Math.Min(1.0, (double)done / arcBytes) : 1.0;
                    if (onProgress != null) onProgress(92.0 + frac * 6.0, "正在本机解压…  " + Transfer.FormatSize(done), cur);
                }, cancel);
                try { if (File.Exists(localArchive)) File.Delete(localArchive); } catch { }
                if (onLog != null) onLog("[解压] 已解压还原目录并清理本机临时归档包。");
            }
            else
            {
                if (onLog != null) onLog("[提示] 该归档格式暂不支持内置自动解压，已保留原文件：" + localArchive);
            }
        }

        // Stage 4 (98% - 100%): Optional cloud relay cleanup
        if (opt.DeleteCloudRelay)
        {
            if (onLog != null) onLog("[清理] 正在清理恒源云个人数据中转包 " + cloudUrl + " …");
            if (onProgress != null) onProgress(98, "正在清理云端中转包…", cloudUrl);
            int rmRc = RunSimpleProcess(ossExe, "rm \"" + cloudUrl + "\" -f", line =>
            {
                if (line.Length < 220 && onLog != null) onLog("[OSS] " + line);
            }, cancel, 30000);
            if (rmRc != 0 && onLog != null) onLog("[警告] 清理云端中转包返回退出码 " + rmRc + "，可稍后手动清理。");
        }

        stats.ElapsedSeconds = sw.Elapsed.TotalSeconds;
        if (onProgress != null) onProgress(100, "恒源云专属通道下载完成！", localDir);
        return stats;
    }
}
