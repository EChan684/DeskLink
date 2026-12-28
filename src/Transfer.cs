using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

public sealed class TransferItem
{
    public string LocalPath;
    public string RelPath;
    public long Size;
    public long MtimeUnix;
}

public sealed class TransferProgress
{
    public int DoneFiles;
    public int TotalFiles;
    public int SkippedFiles;
    public int ResumedFiles;
    public long DoneBytes;
    public long TotalBytes;
    public double SpeedMBps;
    public string CurrentFile = "";
    public string Stage = "";
    public double EtaSeconds;
}

public sealed class TransferStats
{
    public int TotalFiles;
    public int SkippedFiles;
    public int ResumedFiles;
    public long TotalBytes;
    public long TransferredBytes;
    public long SkippedBytes;
    public double ElapsedSeconds;
    public double AvgMBps;
}

internal static class Transfer
{
    internal const int DefaultChunkSize = 4 * 1024 * 1024;
    internal const long FreeSpaceMargin = 256L * 1024 * 1024;

    internal static readonly string ReceiverScript = string.Join("\n", new[] {
        "#!/usr/bin/env python3",
        "import argparse, hashlib, json, os, shutil, socketserver, struct, sys, threading",
        "",
        "LOCK = threading.Lock()",
        "FILE_LOCKS = {}",
        "",
        "def get_lock(path):",
        "    with LOCK:",
        "        lk = FILE_LOCKS.get(path)",
        "        if lk is None:",
        "            lk = threading.Lock()",
        "            FILE_LOCKS[path] = lk",
        "        return lk",
        "",
        "def recvall(sock, n):",
        "    buf = bytearray(n)",
        "    view = memoryview(buf)",
        "    pos = 0",
        "    while pos < n:",
        "        got = sock.recv_into(view[pos:], n - pos)",
        "        if got <= 0:",
        "            return None",
        "        pos += got",
        "    return bytes(buf)",
        "",
        "def send_json(sock, obj):",
        "    data = json.dumps(obj, ensure_ascii=False).encode('utf-8')",
        "    sock.sendall(struct.pack('!I', len(data)) + data)",
        "",
        "def safe_path(root, rel):",
        "    rel = rel.replace('\\\\', '/')",
        "    if not rel or rel.startswith('/') or (len(rel) >= 2 and rel[1] == ':'):",
        "        raise ValueError('invalid relative path')",
        "    parts = [p for p in rel.split('/') if p not in ('', '.')]",
        "    if not parts or any(p == '..' for p in parts):",
        "        raise ValueError('path traversal rejected')",
        "    base = os.path.realpath(root)",
        "    target = os.path.realpath(os.path.join(base, *parts))",
        "    if os.path.commonpath([base, target]) != base or target == base:",
        "        raise ValueError('path escapes destination directory')",
        "    return target",
        "",
        "def read_done_chunks(chunks_path, total_chunks):",
        "    done = set()",
        "    if os.path.exists(chunks_path):",
        "        with open(chunks_path, 'r', encoding='utf-8') as f:",
        "            for line in f:",
        "                s = line.strip()",
        "                if s.isdigit():",
        "                    idx = int(s)",
        "                    if 0 <= idx < total_chunks:",
        "                        done.add(idx)",
        "    return sorted(done)",
        "",
        "def write_at(path, offset, data, lk):",
        "    flags = os.O_WRONLY | os.O_CREAT",
        "    if hasattr(os, 'O_BINARY'):",
        "        flags |= os.O_BINARY",
        "    if hasattr(os, 'pwrite'):",
        "        fd = os.open(path, flags, 0o644)",
        "        try:",
        "            pos = 0",
        "            total = len(data)",
        "            while pos < total:",
        "                pos += os.pwrite(fd, data[pos:], offset + pos)",
        "        finally:",
        "            os.close(fd)",
        "    else:",
        "        with lk:",
        "            fd = os.open(path, flags, 0o644)",
        "            try:",
        "                os.lseek(fd, offset, os.SEEK_SET)",
        "                view = memoryview(data)",
        "                pos = 0",
        "                total = len(data)",
        "                while pos < total:",
        "                    pos += os.write(fd, view[pos:])",
        "            finally:",
        "                os.close(fd)",
        "",
        "class Server(socketserver.ThreadingTCPServer):",
        "    allow_reuse_address = True",
        "    daemon_threads = True",
        "    def __init__(self, addr, token):",
        "        self.token = token.encode('ascii')",
        "        super().__init__(addr, Handler)",
        "",
        "class Handler(socketserver.BaseRequestHandler):",
        "    def handle(self):",
        "        sock = self.request",
        "        try:",
        "            sock.setsockopt(6, 1, 1)",
        "        except OSError:",
        "            pass",
        "        tok = recvall(sock, 32)",
        "        if tok != self.server.token:",
        "            return",
        "        while True:",
        "            hdr = recvall(sock, 4)",
        "            if hdr is None:",
        "                break",
        "            hlen = struct.unpack('!I', hdr)[0]",
        "            if hlen > 1048576:",
        "                send_json(sock, {'ok': False, 'error': 'header too large'})",
        "                break",
        "            raw = recvall(sock, hlen)",
        "            if raw is None:",
        "                break",
        "            try:",
        "                req = json.loads(raw.decode('utf-8'))",
        "                op = req.get('op')",
        "                if op == 'ping':",
        "                    send_json(sock, {'ok': True})",
        "                elif op == 'stat_dir':",
        "                    d = os.path.abspath(os.path.expanduser(req['dir']))",
        "                    os.makedirs(d, exist_ok=True)",
        "                    usage = shutil.disk_usage(d)",
        "                    send_json(sock, {'ok': True, 'path': d, 'free': int(usage.free), 'total': int(usage.total)})",
        "                elif op == 'init_file':",
        "                    root = os.path.abspath(os.path.expanduser(req['dir']))",
        "                    target = safe_path(root, req['rel'])",
        "                    size = int(req['size'])",
        "                    mtime = int(req['mtime'])",
        "                    chunk = int(req['chunk'])",
        "                    chunks = (size + chunk - 1) // chunk if size > 0 else 0",
        "                    os.makedirs(os.path.dirname(target), exist_ok=True)",
        "                    if os.path.isfile(target):",
        "                        st = os.stat(target)",
        "                        if st.st_size == size and abs(int(st.st_mtime) - mtime) <= 2:",
        "                            send_json(sock, {'ok': True, 'status': 'skip', 'done': []})",
        "                            continue",
        "                    part = target + '.rebot.part'",
        "                    meta = target + '.rebot.meta'",
        "                    ck = target + '.rebot.chunks'",
        "                    lk = get_lock(target)",
        "                    with lk:",
        "                        resumed = False",
        "                        done = []",
        "                        if os.path.isfile(part) and os.path.isfile(meta) and os.path.isfile(ck):",
        "                            try:",
        "                                mobj = json.load(open(meta, 'r', encoding='utf-8'))",
        "                                if int(mobj.get('size', -1)) == size and int(mobj.get('chunk', -1)) == chunk:",
        "                                    done = read_done_chunks(ck, chunks)",
        "                                    resumed = len(done) > 0",
        "                            except Exception:",
        "                                resumed = False",
        "                        if not resumed:",
        "                            with open(part, 'wb') as f:",
        "                                if size > 0:",
        "                                    f.truncate(size)",
        "                            with open(meta, 'w', encoding='utf-8') as f:",
        "                                json.dump({'size': size, 'mtime': mtime, 'chunk': chunk, 'chunks': chunks}, f)",
        "                            with open(ck, 'w', encoding='utf-8') as f:",
        "                                pass",
        "                            done = []",
        "                        elif os.path.getsize(part) != size:",
        "                            with open(part, 'r+b') as f:",
        "                                f.truncate(size)",
        "                    send_json(sock, {'ok': True, 'status': 'resume' if resumed else 'new', 'done': done})",
        "                elif op == 'put_chunk':",
        "                    root = os.path.abspath(os.path.expanduser(req['dir']))",
        "                    target = safe_path(root, req['rel'])",
        "                    offset = int(req['offset'])",
        "                    length = int(req['size'])",
        "                    idx = int(req['index'])",
        "                    expect = req['sha256']",
        "                    payload = recvall(sock, length)",
        "                    if payload is None:",
        "                        break",
        "                    actual = hashlib.sha256(payload).hexdigest()",
        "                    if actual != expect:",
        "                        send_json(sock, {'ok': False, 'error': 'sha256 mismatch'})",
        "                        continue",
        "                    part = target + '.rebot.part'",
        "                    ck = target + '.rebot.chunks'",
        "                    lk = get_lock(target)",
        "                    write_at(part, offset, payload, lk)",
        "                    with lk:",
        "                        with open(ck, 'a', encoding='utf-8') as f:",
        "                            f.write(f'{idx}\\n')",
        "                            f.flush()",
        "                    send_json(sock, {'ok': True})",
        "                elif op == 'finish_file':",
        "                    root = os.path.abspath(os.path.expanduser(req['dir']))",
        "                    target = safe_path(root, req['rel'])",
        "                    size = int(req['size'])",
        "                    mtime = int(req['mtime'])",
        "                    chunks = int(req['chunks'])",
        "                    part = target + '.rebot.part'",
        "                    meta = target + '.rebot.meta'",
        "                    ck = target + '.rebot.chunks'",
        "                    lk = get_lock(target)",
        "                    with lk:",
        "                        if chunks > 0:",
        "                            done = read_done_chunks(ck, chunks)",
        "                            if len(done) != chunks:",
        "                                send_json(sock, {'ok': False, 'error': f'missing chunks {len(done)}/{chunks}'})",
        "                                continue",
        "                        if not os.path.isfile(part) or os.path.getsize(part) != size:",
        "                            send_json(sock, {'ok': False, 'error': 'part size mismatch'})",
        "                            continue",
        "                        with open(part, 'r+b') as f:",
        "                            f.flush()",
        "                            try:",
        "                                os.fsync(f.fileno())",
        "                            except OSError:",
        "                                pass",
        "                        try:",
        "                            os.utime(part, (mtime, mtime))",
        "                        except OSError:",
        "                            pass",
        "                        os.replace(part, target)",
        "                        for extra in (meta, ck):",
        "                            try:",
        "                                if os.path.exists(extra):",
        "                                    os.remove(extra)",
        "                            except OSError:",
        "                                pass",
        "                    send_json(sock, {'ok': True})",
        "                elif op == 'list_tree':",
        "                    raw_p = (req.get('path') or '').strip()",
        "                    if not raw_p:",
        "                        send_json(sock, {'ok': False, 'error': 'empty path'})",
        "                        continue",
        "                    target = os.path.abspath(os.path.expanduser(raw_p))",
        "                    if target == '/' or not os.path.exists(target):",
        "                        send_json(sock, {'ok': False, 'error': 'path not found or root rejected: ' + target})",
        "                        continue",
        "                    if os.path.isfile(target):",
        "                        st = os.stat(target)",
        "                        send_json(sock, {'ok': True, 'base': os.path.dirname(target), 'is_dir': False, 'files': [{'rel': os.path.basename(target), 'size': int(st.st_size), 'mtime': int(st.st_mtime)}]})",
        "                    elif os.path.isdir(target):",
        "                        base = os.path.dirname(target)",
        "                        root_name = os.path.basename(target)",
        "                        files = []",
        "                        for dp, _, fns in os.walk(target):",
        "                            for fn in fns:",
        "                                if fn.endswith('.rebot.part') or fn.endswith('.rebot.meta') or fn.endswith('.rebot.chunks'):",
        "                                    continue",
        "                                full = os.path.join(dp, fn)",
        "                                if not os.path.isfile(full):",
        "                                    continue",
        "                                try:",
        "                                    st = os.stat(full)",
        "                                except OSError:",
        "                                    continue",
        "                                sub = os.path.relpath(full, target).replace('\\\\', '/')",
        "                                files.append({'rel': root_name + '/' + sub, 'size': int(st.st_size), 'mtime': int(st.st_mtime)})",
        "                        files.sort(key=lambda x: x['rel'])",
        "                        send_json(sock, {'ok': True, 'base': base, 'is_dir': True, 'files': files})",
        "                    else:",
        "                        send_json(sock, {'ok': False, 'error': 'unsupported path type'})",
        "                elif op == 'get_chunk':",
        "                    base = os.path.abspath(os.path.expanduser(req['base']))",
        "                    target = safe_path(base, req['rel'])",
        "                    offset = int(req['offset'])",
        "                    length = int(req['size'])",
        "                    with open(target, 'rb') as f:",
        "                        f.seek(offset)",
        "                        data = f.read(length)",
        "                    if len(data) != length:",
        "                        send_json(sock, {'ok': False, 'error': 'short read'})",
        "                        continue",
        "                    digest = hashlib.sha256(data).hexdigest()",
        "                    send_json(sock, {'ok': True, 'size': len(data), 'sha256': digest})",
        "                    if len(data) > 0:",
        "                        sock.sendall(data)",
        "                elif op == 'quit':",
        "                    send_json(sock, {'ok': True})",
        "                    threading.Thread(target=self.server.shutdown, daemon=True).start()",
        "                    break",
        "                else:",
        "                    send_json(sock, {'ok': False, 'error': 'unknown op'})",
        "            except Exception as ex:",
        "                try:",
        "                    send_json(sock, {'ok': False, 'error': str(ex)})",
        "                except Exception:",
        "                    break",
        "",
        "def main():",
        "    ap = argparse.ArgumentParser()",
        "    ap.add_argument('--port', type=int, default=0)",
        "    ap.add_argument('--token', required=True)",
        "    args = ap.parse_args()",
        "    if len(args.token) != 32:",
        "        sys.exit(2)",
        "    srv = Server(('127.0.0.1', args.port), args.token)",
        "    print(f'REBOT_RECV_READY:{srv.server_address[1]}', flush=True)",
        "    try:",
        "        srv.serve_forever()",
        "    finally:",
        "        srv.server_close()",
        "",
        "if __name__ == '__main__':",
        "    main()",
        ""
    });

    internal static string ToBase64(string text)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n")));
    }

    internal static string FormatSize(long bytes)
    {
        double b = bytes;
        if (b >= 1024.0 * 1024 * 1024 * 1024) return (b / (1024.0 * 1024 * 1024 * 1024)).ToString("0.00") + " TB";
        if (b >= 1024.0 * 1024 * 1024) return (b / (1024.0 * 1024 * 1024)).ToString("0.00") + " GB";
        if (b >= 1024.0 * 1024) return (b / (1024.0 * 1024)).ToString("0.0") + " MB";
        if (b >= 1024.0) return (b / 1024.0).ToString("0.0") + " KB";
        return bytes + " B";
    }

    internal static string FormatEta(double seconds)
    {
        if (seconds <= 0 || double.IsInfinity(seconds) || double.IsNaN(seconds)) return "--";
        if (seconds < 60) return ((int)Math.Ceiling(seconds)) + " 秒";
        if (seconds < 3600) return ((int)(seconds / 60)) + " 分 " + ((int)(seconds % 60)) + " 秒";
        return ((int)(seconds / 3600)) + " 时 " + ((int)((seconds % 3600) / 60)) + " 分";
    }
}

internal sealed class TransferClient : IDisposable
{
    readonly TcpClient tcp;
    readonly NetworkStream stream;
    readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };

    public TransferClient(int port, string token)
    {
        tcp = new TcpClient { NoDelay = true, SendBufferSize = 1024 * 1024, ReceiveBufferSize = 256 * 1024, SendTimeout = 60000, ReceiveTimeout = 60000 };
        tcp.Connect("127.0.0.1", port);
        stream = tcp.GetStream();
        byte[] tok = Encoding.ASCII.GetBytes(token);
        stream.Write(tok, 0, tok.Length);
        stream.Flush();
    }

    byte[] ReadExact(int count)
    {
        byte[] buf = new byte[count];
        int pos = 0;
        while (pos < count)
        {
            int got = stream.Read(buf, pos, count - pos);
            if (got <= 0) throw new IOException("接收端连接已断开。");
            pos += got;
        }
        return buf;
    }

    Dictionary<string, object> Call(Dictionary<string, object> req, byte[] payload, int payloadLen)
    {
        byte[] body = Encoding.UTF8.GetBytes(json.Serialize(req));
        byte[] hdr = new byte[4];
        int n = body.Length;
        hdr[0] = (byte)((n >> 24) & 0xFF);
        hdr[1] = (byte)((n >> 16) & 0xFF);
        hdr[2] = (byte)((n >> 8) & 0xFF);
        hdr[3] = (byte)(n & 0xFF);
        stream.Write(hdr, 0, 4);
        stream.Write(body, 0, body.Length);
        if (payload != null && payloadLen > 0)
            stream.Write(payload, 0, payloadLen);
        stream.Flush();

        byte[] rhdr = ReadExact(4);
        int rlen = (rhdr[0] << 24) | (rhdr[1] << 16) | (rhdr[2] << 8) | rhdr[3];
        string rtext = Encoding.UTF8.GetString(ReadExact(rlen));
        return (Dictionary<string, object>)json.DeserializeObject(rtext);
    }

    Dictionary<string, object> CallWithBinaryResponse(Dictionary<string, object> req, out byte[] binary)
    {
        binary = null;
        byte[] body = Encoding.UTF8.GetBytes(json.Serialize(req));
        byte[] hdr = new byte[4];
        int n = body.Length;
        hdr[0] = (byte)((n >> 24) & 0xFF);
        hdr[1] = (byte)((n >> 16) & 0xFF);
        hdr[2] = (byte)((n >> 8) & 0xFF);
        hdr[3] = (byte)(n & 0xFF);
        stream.Write(hdr, 0, 4);
        stream.Write(body, 0, body.Length);
        stream.Flush();

        byte[] rhdr = ReadExact(4);
        int rlen = (rhdr[0] << 24) | (rhdr[1] << 16) | (rhdr[2] << 8) | rhdr[3];
        string rtext = Encoding.UTF8.GetString(ReadExact(rlen));
        var res = (Dictionary<string, object>)json.DeserializeObject(rtext);
        object okObj, sizeObj;
        if (res != null && res.TryGetValue("ok", out okObj) && okObj is bool && (bool)okObj && res.TryGetValue("size", out sizeObj) && sizeObj != null)
        {
            int bLen = Convert.ToInt32(sizeObj);
            binary = bLen > 0 ? ReadExact(bLen) : new byte[0];
        }
        return res;
    }

    public Dictionary<string, object> ListTree(string remotePath)
    {
        return Call(new Dictionary<string, object> { { "op", "list_tree" }, { "path", remotePath } }, null, 0);
    }

    public Dictionary<string, object> GetChunk(string baseDir, string rel, long offset, int length, out byte[] data, out string sha256)
    {
        sha256 = null;
        var res = CallWithBinaryResponse(new Dictionary<string, object> {
            { "op", "get_chunk" },
            { "base", baseDir },
            { "rel", rel },
            { "offset", offset },
            { "size", length }
        }, out data);
        object h;
        if (res != null && res.TryGetValue("sha256", out h) && h != null) sha256 = h.ToString();
        return res;
    }

    public Dictionary<string, object> StatDir(string remoteDir)
    {
        return Call(new Dictionary<string, object> { { "op", "stat_dir" }, { "dir", remoteDir } }, null, 0);
    }

    public Dictionary<string, object> InitFile(string remoteDir, TransferItem item, int chunkSize)
    {
        return Call(new Dictionary<string, object> {
            { "op", "init_file" },
            { "dir", remoteDir },
            { "rel", item.RelPath },
            { "size", item.Size },
            { "mtime", item.MtimeUnix },
            { "chunk", chunkSize }
        }, null, 0);
    }

    public Dictionary<string, object> PutChunk(string remoteDir, string rel, int index, long offset, int length, string sha256, byte[] buf)
    {
        return Call(new Dictionary<string, object> {
            { "op", "put_chunk" },
            { "dir", remoteDir },
            { "rel", rel },
            { "index", index },
            { "offset", offset },
            { "size", length },
            { "sha256", sha256 }
        }, buf, length);
    }

    public Dictionary<string, object> FinishFile(string remoteDir, TransferItem item, int totalChunks)
    {
        return Call(new Dictionary<string, object> {
            { "op", "finish_file" },
            { "dir", remoteDir },
            { "rel", item.RelPath },
            { "size", item.Size },
            { "mtime", item.MtimeUnix },
            { "chunks", totalChunks }
        }, null, 0);
    }

    public void Quit()
    {
        try { Call(new Dictionary<string, object> { { "op", "quit" } }, null, 0); } catch { }
    }

    public void Dispose()
    {
        try { stream.Dispose(); } catch { }
        try { tcp.Close(); } catch { }
    }
}

internal static class TransferEngine
{
    sealed class ChunkJob
    {
        public int FileIndex;
        public TransferItem Item;
        public int Index;
        public long Offset;
        public int Length;
    }

    static string Quote(string s)
    {
        if (s.Length > 0 && s.IndexOfAny(new[] { ' ', '\t', '\r', '\n', '"' }) < 0) return s;
        var b = new StringBuilder("\""); int slashes = 0;
        foreach (var c in s)
        {
            if (c == '\\') { slashes++; continue; }
            b.Append('\\', c == '"' ? 2 * slashes + 1 : slashes); slashes = 0; b.Append(c);
        }
        return b.Append('\\', 2 * slashes).Append('"').ToString();
    }

    static long ToUnix(DateTime utc)
    {
        return (long)(utc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
    }

    static bool IsOk(Dictionary<string, object> res)
    {
        object v;
        return res != null && res.TryGetValue("ok", out v) && v is bool && (bool)v;
    }

    static string GetError(Dictionary<string, object> res)
    {
        object v;
        return (res != null && res.TryGetValue("error", out v) && v != null) ? v.ToString() : "未知错误";
    }

    static long GetLong(Dictionary<string, object> res, string key)
    {
        object v;
        if (res != null && res.TryGetValue(key, out v) && v != null) return Convert.ToInt64(v);
        return 0;
    }

    static string BytesToHex(byte[] data)
    {
        var sb = new StringBuilder(data.Length * 2);
        for (int i = 0; i < data.Length; i++) sb.Append(data[i].ToString("x2"));
        return sb.ToString();
    }

    internal static string SafeLocalPath(string localRoot, string rel)
    {
        if (string.IsNullOrWhiteSpace(rel)) throw new Exception("无效的相对路径。");
        string norm = rel.Replace('\\', '/');
        if (norm.StartsWith("/") || (norm.Length >= 2 && norm[1] == ':'))
            throw new Exception("拒绝绝对路径：" + rel);
        var parts = norm.Split('/').Where(p => p != "" && p != ".").ToArray();
        if (parts.Length == 0 || parts.Any(p => p == ".."))
            throw new Exception("拒绝越界路径：" + rel);
        string baseDir = Path.GetFullPath(localRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string combined = Path.GetFullPath(Path.Combine(baseDir, Path.Combine(parts)));
        string baseWithSep = baseDir + Path.DirectorySeparatorChar;
        if (!combined.StartsWith(baseWithSep, StringComparison.OrdinalIgnoreCase))
            throw new Exception("路径超出目标目录：" + rel);
        return combined;
    }

    static HashSet<int> ReadDoneChunksLocal(string chunksPath, int totalChunks)
    {
        var done = new HashSet<int>();
        if (!File.Exists(chunksPath)) return done;
        foreach (string line in File.ReadAllLines(chunksPath))
        {
            int idx;
            if (int.TryParse(line.Trim(), out idx) && idx >= 0 && idx < totalChunks)
                done.Add(idx);
        }
        return done;
    }

    static readonly object LocalFileLocksGuard = new object();
    static readonly Dictionary<string, object> LocalFileLocks = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
    static object GetLocalFileLock(string path)
    {
        lock (LocalFileLocksGuard)
        {
            object lk;
            if (!LocalFileLocks.TryGetValue(path, out lk))
            {
                lk = new object();
                LocalFileLocks[path] = lk;
            }
            return lk;
        }
    }

    static long GetLocalFreeBytes(string dir)
    {
        try
        {
            string root = Path.GetPathRoot(Path.GetFullPath(dir));
            if (!string.IsNullOrEmpty(root))
                return new DriveInfo(root).AvailableFreeSpace;
        }
        catch { }
        return -1;
    }

    internal static List<TransferItem> CollectItems(IEnumerable<string> paths)
    {
        var items = new List<TransferItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (File.Exists(raw))
            {
                var fi = new FileInfo(raw);
                string rel = fi.Name;
                if (seen.Add(rel))
                    items.Add(new TransferItem { LocalPath = fi.FullName, RelPath = rel, Size = fi.Length, MtimeUnix = ToUnix(fi.LastWriteTimeUtc) });
            }
            else if (Directory.Exists(raw))
            {
                var di = new DirectoryInfo(raw);
                string rootName = di.Name;
                int prefixLen = di.FullName.TrimEnd('\\', '/').Length;
                foreach (string file in Directory.EnumerateFiles(di.FullName, "*", SearchOption.AllDirectories))
                {
                    var fi = new FileInfo(file);
                    string sub = fi.FullName.Substring(prefixLen).TrimStart('\\', '/').Replace('\\', '/');
                    string rel = rootName + "/" + sub;
                    if (seen.Add(rel))
                        items.Add(new TransferItem { LocalPath = fi.FullName, RelPath = rel, Size = fi.Length, MtimeUnix = ToUnix(fi.LastWriteTimeUtc) });
                }
            }
        }
        return items;
    }

    internal static TransferStats RunDirect(
        IList<int> localPorts,
        string token,
        List<TransferItem> items,
        string remoteDir,
        int chunkSize,
        Action<TransferProgress> onProgress,
        Action<string> onLog,
        CancellationToken cancel)
    {
        if (items.Count == 0) throw new Exception("请先选择要传输的文件或文件夹。");
        var sw = Stopwatch.StartNew();
        var stats = new TransferStats { TotalFiles = items.Count, TotalBytes = items.Sum(x => x.Size) };
        int workerCount = Math.Max(1, localPorts.Count);
        if (stats.TotalBytes < 8L * 1024 * 1024) workerCount = 1;

        var queue = new ConcurrentQueue<ChunkJob>();
        var remaining = new int[items.Count];
        var totalChunks = new int[items.Count];
        long needBytes = 0;
        long initialDoneBytes = 0;
        int doneFiles = 0;

        using (var ctrl = new TransferClient(localPorts[0], token))
        {
            var statRes = ctrl.StatDir(remoteDir);
            if (!IsOk(statRes)) throw new Exception("无法访问远端目录：" + GetError(statRes));
            long freeBytes = GetLong(statRes, "free");
            string absDir = statRes["path"].ToString();
            onLog("远端目标目录：" + absDir + "（可用空间 " + Transfer.FormatSize(freeBytes) + "）");

            for (int i = 0; i < items.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                var item = items[i];
                var initRes = ctrl.InitFile(remoteDir, item, chunkSize);
                if (!IsOk(initRes)) throw new Exception("初始化文件失败 (" + item.RelPath + ")：" + GetError(initRes));
                string status = initRes["status"].ToString();
                int chunks = item.Size > 0 ? (int)((item.Size + chunkSize - 1) / chunkSize) : 0;
                totalChunks[i] = chunks;

                if (status == "skip")
                {
                    stats.SkippedFiles++;
                    stats.SkippedBytes += item.Size;
                    initialDoneBytes += item.Size;
                    doneFiles++;
                    onLog("[跳过] 已存在且一致：" + item.RelPath);
                    continue;
                }

                var doneSet = new HashSet<int>();
                object doneObj;
                if (initRes.TryGetValue("done", out doneObj) && doneObj is object[])
                {
                    foreach (object o in (object[])doneObj) doneSet.Add(Convert.ToInt32(o));
                }
                else if (initRes.TryGetValue("done", out doneObj) && doneObj is System.Collections.ArrayList)
                {
                    foreach (object o in (System.Collections.ArrayList)doneObj) doneSet.Add(Convert.ToInt32(o));
                }

                if (status == "resume" && doneSet.Count > 0)
                {
                    stats.ResumedFiles++;
                    onLog("[续传] " + item.RelPath + "（已完成 " + doneSet.Count + "/" + chunks + " 块）");
                }

                if (chunks == 0)
                {
                    var fRes = ctrl.FinishFile(remoteDir, item, 0);
                    if (!IsOk(fRes)) throw new Exception("完成空文件失败 (" + item.RelPath + ")：" + GetError(fRes));
                    doneFiles++;
                    continue;
                }

                int pending = 0;
                for (int c = 0; c < chunks; c++)
                {
                    long off = (long)c * chunkSize;
                    int len = (int)Math.Min(chunkSize, item.Size - off);
                    if (doneSet.Contains(c))
                    {
                        initialDoneBytes += len;
                        continue;
                    }
                    needBytes += len;
                    pending++;
                    queue.Enqueue(new ChunkJob { FileIndex = i, Item = item, Index = c, Offset = off, Length = len });
                }
                remaining[i] = pending;
                if (pending == 0)
                {
                    var fRes = ctrl.FinishFile(remoteDir, item, chunks);
                    if (!IsOk(fRes)) throw new Exception("校验完成文件失败 (" + item.RelPath + ")：" + GetError(fRes));
                    doneFiles++;
                }
            }

            if (needBytes > 0 && freeBytes > 0 && freeBytes < needBytes + Transfer.FreeSpaceMargin)
            {
                throw new Exception("远端磁盘剩余空间不足：需要 " + Transfer.FormatSize(needBytes) + "（含 256 MB 预留），可用 " + Transfer.FormatSize(freeBytes) + "。");
            }

            long uploadedBytes = 0;
            string currentFile = "";
            var transferClock = Stopwatch.StartNew();
            Action<string> emit = stage =>
            {
                if (onProgress == null) return;
                long up = Interlocked.Read(ref uploadedBytes);
                double sec = Math.Max(0.05, transferClock.Elapsed.TotalSeconds);
                double mbps = (up / (1024.0 * 1024.0)) / sec;
                long doneTotal = initialDoneBytes + up;
                long remBytes = Math.Max(0, stats.TotalBytes - doneTotal);
                double eta = mbps > 0.01 ? (remBytes / (1024.0 * 1024.0)) / mbps : 0;
                onProgress(new TransferProgress {
                    DoneFiles = Volatile.Read(ref doneFiles),
                    TotalFiles = stats.TotalFiles,
                    SkippedFiles = stats.SkippedFiles,
                    ResumedFiles = stats.ResumedFiles,
                    DoneBytes = doneTotal,
                    TotalBytes = stats.TotalBytes,
                    SpeedMBps = mbps,
                    CurrentFile = Volatile.Read(ref currentFile),
                    Stage = stage,
                    EtaSeconds = eta
                });
            };

            if (needBytes > 0)
            {
                emit("正在多通道并发传输…");
                var workerTasks = new List<Task>();
                int actualWorkers = Math.Min(workerCount, queue.Count);
                for (int w = 0; w < actualWorkers; w++)
                {
                    int wPort = localPorts[w % localPorts.Count];
                    workerTasks.Add(Task.Run(() =>
                    {
                        using (var client = new TransferClient(wPort, token))
                        using (var sha = SHA256.Create())
                        {
                            byte[] buf = new byte[chunkSize];
                            ChunkJob job;
                            while (queue.TryDequeue(out job))
                            {
                                cancel.ThrowIfCancellationRequested();
                                Volatile.Write(ref currentFile, job.Item.RelPath);
                                using (var fs = new FileStream(job.Item.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                                {
                                    fs.Position = job.Offset;
                                    int pos = 0;
                                    while (pos < job.Length)
                                    {
                                        int got = fs.Read(buf, pos, job.Length - pos);
                                        if (got <= 0) throw new IOException("读取本地文件失败：" + job.Item.LocalPath);
                                        pos += got;
                                    }
                                }
                                string digest = BytesToHex(sha.ComputeHash(buf, 0, job.Length));
                                Exception lastErr = null;
                                bool sent = false;
                                for (int attempt = 1; attempt <= 3; attempt++)
                                {
                                    cancel.ThrowIfCancellationRequested();
                                    try
                                    {
                                        var putRes = client.PutChunk(remoteDir, job.Item.RelPath, job.Index, job.Offset, job.Length, digest, buf);
                                        if (IsOk(putRes)) { sent = true; break; }
                                        lastErr = new Exception(GetError(putRes));
                                    }
                                    catch (Exception ex)
                                    {
                                        lastErr = ex;
                                        Thread.Sleep(200 * attempt);
                                    }
                                }
                                if (!sent) throw new Exception("分片上传失败 (" + job.Item.RelPath + " #" + job.Index + ")：" + (lastErr != null ? lastErr.Message : "未知错误"));

                                Interlocked.Add(ref uploadedBytes, job.Length);
                                if (Interlocked.Decrement(ref remaining[job.FileIndex]) == 0)
                                {
                                    var finRes = client.FinishFile(remoteDir, job.Item, totalChunks[job.FileIndex]);
                                    if (!IsOk(finRes)) throw new Exception("校验并落盘失败 (" + job.Item.RelPath + ")：" + GetError(finRes));
                                    Interlocked.Increment(ref doneFiles);
                                    onLog("[完成] " + job.Item.RelPath + "（" + Transfer.FormatSize(job.Item.Size) + "）");
                                }
                                emit("正在传输…");
                            }
                        }
                    }, cancel));
                }
                try
                {
                    Task.WaitAll(workerTasks.ToArray());
                }
                catch (AggregateException ae)
                {
                    throw ae.Flatten().InnerExceptions[0];
                }
            }

            stats.TransferredBytes = uploadedBytes;
            stats.ElapsedSeconds = Math.Max(0.01, sw.Elapsed.TotalSeconds);
            stats.AvgMBps = (uploadedBytes / (1024.0 * 1024.0)) / stats.ElapsedSeconds;
            emit("传输完成");
            ctrl.Quit();
        }
        return stats;
    }

    internal static TransferStats RunDownloadDirect(
        IList<int> localPorts,
        string token,
        string remotePath,
        string localDir,
        int chunkSize,
        Action<TransferProgress> onProgress,
        Action<string> onLog,
        CancellationToken cancel)
    {
        if (string.IsNullOrWhiteSpace(remotePath)) throw new Exception("请填写或选择远端文件或目录路径。");
        if (string.IsNullOrWhiteSpace(localDir)) throw new Exception("请选择本机保存目录。");
        Directory.CreateDirectory(localDir);

        var sw = Stopwatch.StartNew();
        var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var items = new List<TransferItem>();
        string baseDir;

        using (var ctrl = new TransferClient(localPorts[0], token))
        {
            var listRes = ctrl.ListTree(remotePath);
            if (!IsOk(listRes)) throw new Exception("读取远端文件列表失败：" + GetError(listRes));
            baseDir = listRes["base"].ToString();
            object filesObj = listRes["files"];
            var rawFiles = filesObj is object[] ? (IEnumerable<object>)(object[])filesObj : (filesObj as System.Collections.ArrayList ?? new System.Collections.ArrayList()).Cast<object>();
            foreach (object fo in rawFiles)
            {
                var fd = fo as Dictionary<string, object>;
                if (fd == null) continue;
                string rel = fd["rel"].ToString();
                string localTarget = SafeLocalPath(localDir, rel);
                items.Add(new TransferItem
                {
                    LocalPath = localTarget,
                    RelPath = rel,
                    Size = Convert.ToInt64(fd["size"]),
                    MtimeUnix = Convert.ToInt64(fd["mtime"])
                });
            }
            if (items.Count == 0)
            {
                ctrl.Quit();
                throw new Exception("远端目录为空或没有可下载的文件。");
            }

            var stats = new TransferStats { TotalFiles = items.Count, TotalBytes = items.Sum(x => x.Size) };
            int workerCount = Math.Max(1, localPorts.Count);
            if (stats.TotalBytes < 8L * 1024 * 1024) workerCount = 1;

            long freeBytes = GetLocalFreeBytes(localDir);
            onLog("本机保存目录：" + Path.GetFullPath(localDir) + (freeBytes > 0 ? "（可用空间 " + Transfer.FormatSize(freeBytes) + "）" : ""));
            onLog("远端源路径：" + remotePath + "（共 " + items.Count + " 个文件，总计 " + Transfer.FormatSize(stats.TotalBytes) + "）");

            var queue = new ConcurrentQueue<ChunkJob>();
            var remaining = new int[items.Count];
            var totalChunks = new int[items.Count];
            long needBytes = 0;
            long initialDoneBytes = 0;
            int doneFiles = 0;
            var jsonSer = new JavaScriptSerializer();

            for (int i = 0; i < items.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                var item = items[i];
                string target = item.LocalPath;
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                int chunks = item.Size > 0 ? (int)((item.Size + chunkSize - 1) / chunkSize) : 0;
                totalChunks[i] = chunks;

                if (File.Exists(target))
                {
                    var fi = new FileInfo(target);
                    long localMtime = ToUnix(fi.LastWriteTimeUtc);
                    if (fi.Length == item.Size && Math.Abs(localMtime - item.MtimeUnix) <= 2)
                    {
                        stats.SkippedFiles++;
                        stats.SkippedBytes += item.Size;
                        initialDoneBytes += item.Size;
                        doneFiles++;
                        onLog("[跳过] 本机已存在且一致：" + item.RelPath);
                        continue;
                    }
                }

                string part = target + ".rebot.part";
                string meta = target + ".rebot.meta";
                string ck = target + ".rebot.chunks";
                bool resumed = false;
                var doneSet = new HashSet<int>();
                object lk = GetLocalFileLock(target);
                lock (lk)
                {
                    if (File.Exists(part) && File.Exists(meta) && File.Exists(ck))
                    {
                        try
                        {
                            var mobj = (Dictionary<string, object>)jsonSer.DeserializeObject(File.ReadAllText(meta, Encoding.UTF8));
                            if (Convert.ToInt64(mobj["size"]) == item.Size && Convert.ToInt32(mobj["chunk"]) == chunkSize)
                            {
                                doneSet = ReadDoneChunksLocal(ck, chunks);
                                resumed = doneSet.Count > 0;
                            }
                        }
                        catch { resumed = false; }
                    }
                    if (!resumed)
                    {
                        using (var fs = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
                            if (item.Size > 0) fs.SetLength(item.Size);
                        File.WriteAllText(meta, jsonSer.Serialize(new Dictionary<string, object> { { "size", item.Size }, { "mtime", item.MtimeUnix }, { "chunk", chunkSize }, { "chunks", chunks } }), Encoding.UTF8);
                        File.WriteAllText(ck, "", Encoding.UTF8);
                        doneSet.Clear();
                    }
                    else if (new FileInfo(part).Length != item.Size)
                    {
                        using (var fs = new FileStream(part, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                            fs.SetLength(item.Size);
                    }
                }

                if (resumed)
                {
                    stats.ResumedFiles++;
                    onLog("[续传] " + item.RelPath + "（已完成 " + doneSet.Count + "/" + chunks + " 块）");
                }

                Action<TransferItem> finalizeFile = finItem =>
                {
                    string fPart = finItem.LocalPath + ".rebot.part";
                    string fMeta = finItem.LocalPath + ".rebot.meta";
                    string fCk = finItem.LocalPath + ".rebot.chunks";
                    object fLk = GetLocalFileLock(finItem.LocalPath);
                    lock (fLk)
                    {
                        try { if (finItem.MtimeUnix > 0) File.SetLastWriteTimeUtc(fPart, epoch.AddSeconds(finItem.MtimeUnix)); } catch { }
                        if (File.Exists(finItem.LocalPath)) File.Delete(finItem.LocalPath);
                        File.Move(fPart, finItem.LocalPath);
                        try { if (finItem.MtimeUnix > 0) File.SetLastWriteTimeUtc(finItem.LocalPath, epoch.AddSeconds(finItem.MtimeUnix)); } catch { }
                        try { if (File.Exists(fMeta)) File.Delete(fMeta); } catch { }
                        try { if (File.Exists(fCk)) File.Delete(fCk); } catch { }
                    }
                };

                if (chunks == 0)
                {
                    finalizeFile(item);
                    doneFiles++;
                    continue;
                }

                int pending = 0;
                for (int c = 0; c < chunks; c++)
                {
                    long off = (long)c * chunkSize;
                    int len = (int)Math.Min(chunkSize, item.Size - off);
                    if (doneSet.Contains(c))
                    {
                        initialDoneBytes += len;
                        continue;
                    }
                    needBytes += len;
                    pending++;
                    queue.Enqueue(new ChunkJob { FileIndex = i, Item = item, Index = c, Offset = off, Length = len });
                }
                remaining[i] = pending;
                if (pending == 0)
                {
                    finalizeFile(item);
                    doneFiles++;
                }
            }

            if (needBytes > 0 && freeBytes > 0 && freeBytes < needBytes + Transfer.FreeSpaceMargin)
            {
                ctrl.Quit();
                throw new Exception("本机磁盘剩余空间不足：需要 " + Transfer.FormatSize(needBytes) + "（含 256 MB 预留），可用 " + Transfer.FormatSize(freeBytes) + "。");
            }

            long downloadedBytes = 0;
            string currentFile = "";
            var transferClock = Stopwatch.StartNew();
            Action<string> emit = stage =>
            {
                if (onProgress == null) return;
                long dl = Interlocked.Read(ref downloadedBytes);
                double sec = Math.Max(0.05, transferClock.Elapsed.TotalSeconds);
                double mbps = (dl / (1024.0 * 1024.0)) / sec;
                long doneTotal = initialDoneBytes + dl;
                long remBytes = Math.Max(0, stats.TotalBytes - doneTotal);
                double eta = mbps > 0.01 ? (remBytes / (1024.0 * 1024.0)) / mbps : 0;
                onProgress(new TransferProgress {
                    DoneFiles = Volatile.Read(ref doneFiles),
                    TotalFiles = stats.TotalFiles,
                    SkippedFiles = stats.SkippedFiles,
                    ResumedFiles = stats.ResumedFiles,
                    DoneBytes = doneTotal,
                    TotalBytes = stats.TotalBytes,
                    SpeedMBps = mbps,
                    CurrentFile = Volatile.Read(ref currentFile),
                    Stage = stage,
                    EtaSeconds = eta
                });
            };

            if (needBytes > 0)
            {
                emit("正在多通道并发下载…");
                var workerTasks = new List<Task>();
                int actualWorkers = Math.Min(workerCount, queue.Count);
                for (int w = 0; w < actualWorkers; w++)
                {
                    int wPort = localPorts[w % localPorts.Count];
                    workerTasks.Add(Task.Run(() =>
                    {
                        using (var client = new TransferClient(wPort, token))
                        using (var sha = SHA256.Create())
                        {
                            ChunkJob job;
                            while (queue.TryDequeue(out job))
                            {
                                cancel.ThrowIfCancellationRequested();
                                Volatile.Write(ref currentFile, job.Item.RelPath);
                                byte[] data = null;
                                bool gotOk = false;
                                Exception lastErr = null;
                                for (int attempt = 1; attempt <= 3; attempt++)
                                {
                                    cancel.ThrowIfCancellationRequested();
                                    try
                                    {
                                        string expectHash;
                                        var gRes = client.GetChunk(baseDir, job.Item.RelPath, job.Offset, job.Length, out data, out expectHash);
                                        if (IsOk(gRes) && data != null && data.Length == job.Length)
                                        {
                                            string actualHash = BytesToHex(sha.ComputeHash(data));
                                            if (string.Equals(actualHash, expectHash, StringComparison.OrdinalIgnoreCase))
                                            {
                                                gotOk = true;
                                                break;
                                            }
                                            lastErr = new Exception("SHA256 校验不一致");
                                        }
                                        else
                                        {
                                            lastErr = new Exception(GetError(gRes));
                                        }
                                    }
                                    catch (Exception ex)
                                    {
                                        lastErr = ex;
                                        Thread.Sleep(200 * attempt);
                                    }
                                }
                                if (!gotOk)
                                    throw new Exception("分片下载失败 (" + job.Item.RelPath + " #" + job.Index + ")：" + (lastErr != null ? lastErr.Message : "未知错误"));

                                string part = job.Item.LocalPath + ".rebot.part";
                                string ck = job.Item.LocalPath + ".rebot.chunks";
                                object lk = GetLocalFileLock(job.Item.LocalPath);
                                lock (lk)
                                {
                                    using (var fs = new FileStream(part, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                                    {
                                        fs.Position = job.Offset;
                                        fs.Write(data, 0, data.Length);
                                    }
                                    File.AppendAllText(ck, job.Index + "\n", Encoding.UTF8);
                                }
                                Interlocked.Add(ref downloadedBytes, job.Length);
                                if (Interlocked.Decrement(ref remaining[job.FileIndex]) == 0)
                                {
                                    string meta = job.Item.LocalPath + ".rebot.meta";
                                    lock (lk)
                                    {
                                        try { if (job.Item.MtimeUnix > 0) File.SetLastWriteTimeUtc(part, epoch.AddSeconds(job.Item.MtimeUnix)); } catch { }
                                        if (File.Exists(job.Item.LocalPath)) File.Delete(job.Item.LocalPath);
                                        File.Move(part, job.Item.LocalPath);
                                        try { if (job.Item.MtimeUnix > 0) File.SetLastWriteTimeUtc(job.Item.LocalPath, epoch.AddSeconds(job.Item.MtimeUnix)); } catch { }
                                        try { if (File.Exists(meta)) File.Delete(meta); } catch { }
                                        try { if (File.Exists(ck)) File.Delete(ck); } catch { }
                                    }
                                    Interlocked.Increment(ref doneFiles);
                                    onLog("[完成] " + job.Item.RelPath + "（" + Transfer.FormatSize(job.Item.Size) + "）");
                                }
                                emit("正在下载…");
                            }
                        }
                    }, cancel));
                }
                try { Task.WaitAll(workerTasks.ToArray()); }
                catch (AggregateException ae) { throw ae.Flatten().InnerExceptions[0]; }
            }

            stats.TransferredBytes = downloadedBytes;
            stats.ElapsedSeconds = Math.Max(0.01, sw.Elapsed.TotalSeconds);
            stats.AvgMBps = (downloadedBytes / (1024.0 * 1024.0)) / stats.ElapsedSeconds;
            emit("下载完成");
            ctrl.Quit();
            return stats;
        }
    }

    static int RunSilentCmd(Machine m, string remoteCmd, bool useAskPass, out string stdout, out string stderr, CancellationToken cancel)
    {
        var args = Provision.BuildSshBaseArgs(m, !useAskPass);
        args.Add("-T");
        args.Add(m.Host);
        args.Add(remoteCmd);
        var si = new ProcessStartInfo(Session.Ssh, string.Join(" ", args.Select(Quote)))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
        };
        if (useAskPass && Vault.Has(m.Id)) Vault.AttachAskPass(si, m.Id);
        using (var p = Process.Start(si))
        using (cancel.Register(() => { try { if (!p.HasExited) p.Kill(); } catch { } }))
        {
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            p.WaitForExit();
            stdout = outTask.Result;
            stderr = errTask.Result;
            return p.ExitCode;
        }
    }

    internal static TransferStats RunOverSsh(
        Machine m,
        List<TransferItem> items,
        string remoteDir,
        int channels,
        Action<TransferProgress> onProgress,
        Action<string> onLog,
        CancellationToken cancel)
    {
        return RunOverSsh(m, items, remoteDir, channels, onProgress, onLog, cancel, null);
    }

    internal static TransferStats RunOverSsh(
        Machine m,
        List<TransferItem> items,
        string remoteDir,
        int channels,
        Action<TransferProgress> onProgress,
        Action<string> onLog,
        CancellationToken cancel,
        Func<string, string> promptPassword)
    {
        if (m.Mode == Route.Windows) throw new Exception("Windows RDP 机器暂不支持通过 SSH 传输文件。");
        if (items.Count == 0) throw new Exception("请先选择要传输的文件或文件夹。");
        m.Validate(true);
        channels = Math.Max(1, Math.Min(4, channels));
        long totalBytes = items.Sum(x => x.Size);
        if (totalBytes < 8L * 1024 * 1024) channels = 1;
        return RunWithSshTunnels(m, channels, onLog, cancel, promptPassword, (ports, tok) =>
            RunDirect(ports, tok, items, remoteDir, Transfer.DefaultChunkSize, onProgress, onLog, cancel));
    }

    internal static TransferStats RunDownloadOverSsh(
        Machine m,
        string remotePath,
        string localDir,
        int channels,
        Action<TransferProgress> onProgress,
        Action<string> onLog,
        CancellationToken cancel,
        Func<string, string> promptPassword)
    {
        if (m.Mode == Route.Windows) throw new Exception("Windows RDP 机器暂不支持通过 SSH 下载文件。");
        if (string.IsNullOrWhiteSpace(remotePath)) throw new Exception("请填写或选择要下载的远端文件或目录路径。");
        m.Validate(true);
        channels = Math.Max(1, Math.Min(4, channels));
        return RunWithSshTunnels(m, channels, onLog, cancel, promptPassword, (ports, tok) =>
            RunDownloadDirect(ports, tok, remotePath, localDir, Transfer.DefaultChunkSize, onProgress, onLog, cancel));
    }

    static TransferStats RunWithSshTunnels(
        Machine m,
        int channels,
        Action<string> onLog,
        CancellationToken cancel,
        Func<string, string> promptPassword,
        Func<IList<int>, string, TransferStats> work)
    {
        string token = Guid.NewGuid().ToString("N");
        string recvGz = Provision.GzipBase64(Transfer.ReceiverScript);
        string ensureRecvCmd =
            "command -v python3 >/dev/null 2>&1 || { echo REBOT_NO_PY3; exit 1; }; " +
            "mkdir -p \"$HOME/.config/rebot-remote-desktop\"; " +
            "printf '%s' '" + recvGz + "' | base64 -d | gzip -dc > \"$HOME/.config/rebot-remote-desktop/recv.py\"; " +
            "chmod 700 \"$HOME/.config/rebot-remote-desktop/recv.py\"; " +
            "echo REBOT_PY_OK";

        onLog("正在连接远端并检查传输服务…");
        string chkOut = "", chkErr = "";
        int chkRc = RunSilentCmd(m, ensureRecvCmd, false, out chkOut, out chkErr, cancel);
        bool silentOk = (chkRc == 0 && chkOut.Contains("REBOT_PY_OK"));
        bool useAskPass = false;
        if (!silentOk && !chkOut.Contains("REBOT_NO_PY3"))
        {
            if (!Vault.Has(m.Id) && promptPassword != null)
            {
                string entered = promptPassword(null);
                if (string.IsNullOrEmpty(entered)) throw new OperationCanceledException();
            }
            if (Vault.Has(m.Id))
            {
                chkRc = RunSilentCmd(m, ensureRecvCmd, true, out chkOut, out chkErr, cancel);
                silentOk = (chkRc == 0 && chkOut.Contains("REBOT_PY_OK"));
                if (silentOk) useAskPass = true;
            }
        }
        if (!silentOk && chkOut.Contains("REBOT_NO_PY3"))
            throw new Exception("远端主机未安装 python3，无法启动传输服务。");

        if (silentOk)
        {
            var ctrlArgs = Provision.BuildSshBaseArgs(m, !useAskPass);
            ctrlArgs.AddRange(new[] { "-T", "-o", "Compression=no", m.Host, "python3 \"$HOME/.config/rebot-remote-desktop/recv.py\" --port 0 --token " + token });
            var ctrlSi = new ProcessStartInfo(Session.Ssh, string.Join(" ", ctrlArgs.Select(Quote)))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
            };
            if (useAskPass) Vault.AttachAskPass(ctrlSi, m.Id);
            var tunnels = new List<Process>();
            var localPorts = new List<int>();
            using (var ctrl = new Process { StartInfo = ctrlSi })
            {
                int remotePort = 0;
                var ready = new ManualResetEventSlim(false);
                var errs = new StringBuilder();
                ctrl.OutputDataReceived += (s, e) =>
                {
                    if (e.Data != null && e.Data.StartsWith("REBOT_RECV_READY:"))
                    {
                        int p;
                        if (int.TryParse(e.Data.Substring("REBOT_RECV_READY:".Length).Trim(), out p))
                        {
                            remotePort = p;
                            ready.Set();
                        }
                    }
                };
                ctrl.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (errs) errs.AppendLine(e.Data); };
                ctrl.Start();
                ctrl.BeginOutputReadLine();
                ctrl.BeginErrorReadLine();
                try
                {
                    if (!ready.Wait(15000, cancel) || remotePort <= 0)
                        throw new Exception("启动远端传输服务失败：" + errs.ToString().Trim());

                    onLog("远端传输服务已就绪（回环端口 " + remotePort + "），正在建立 " + channels + " 条 SSH 并发通道…");
                    for (int i = 0; i < channels; i++)
                    {
                        int lp = Session.FreePort();
                        var tArgs = Provision.BuildSshBaseArgs(m, !useAskPass);
                        tArgs.AddRange(new[] { "-N", "-o", "Compression=no", "-o", "ExitOnForwardFailure=yes", "-L", "127.0.0.1:" + lp + ":127.0.0.1:" + remotePort, m.Host });
                        var tSi = new ProcessStartInfo(Session.Ssh, string.Join(" ", tArgs.Select(Quote)))
                        {
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
                        };
                        if (useAskPass) Vault.AttachAskPass(tSi, m.Id);
                        var tp = Process.Start(tSi);
                        tunnels.Add(tp);
                        localPorts.Add(lp);
                    }
                    var waitSw = Stopwatch.StartNew();
                    for (int i = 0; i < tunnels.Count; i++)
                    {
                        while (!Session.Owns(tunnels[i].Id, localPorts[i]))
                        {
                            cancel.ThrowIfCancellationRequested();
                            if (tunnels[i].HasExited || waitSw.Elapsed.TotalSeconds > 15)
                                throw new Exception("建立 SSH 传输隧道失败，请检查网络连接。");
                            Thread.Sleep(80);
                        }
                    }
                    return work(localPorts, token);
                }
                finally
                {
                    foreach (var tp in tunnels) { try { if (!tp.HasExited) tp.Kill(); tp.WaitForExit(1500); tp.Dispose(); } catch { } }
                    try { if (!ctrl.HasExited) ctrl.Kill(); ctrl.WaitForExit(1500); } catch { }
                }
            }
        }
        else
        {
            int rport = 40000 + new Random().Next(15000);
            int lport = Session.FreePort();
            string remoteCmd = ensureRecvCmd + " && exec python3 \"$HOME/.config/rebot-remote-desktop/recv.py\" --port " + rport + " --token " + token;
            var args = Provision.BuildSshBaseArgs(m, false);
            args.AddRange(new[] { "-T", "-o", "Compression=no", "-o", "ExitOnForwardFailure=yes", "-L", "127.0.0.1:" + lport + ":127.0.0.1:" + rport, m.Host });
            var si = new ProcessStartInfo(Session.Ssh, string.Join(" ", args.Select(Quote)) + " " + Quote(remoteCmd))
            {
                UseShellExecute = false,
                CreateNoWindow = false,
                WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
            };
            onLog("请在弹出的 SSH 终端窗口中输入密码完成验证…");
            using (var ssh = Process.Start(si))
            {
                try
                {
                    var waitSw = Stopwatch.StartNew();
                    bool connected = false;
                    while (waitSw.Elapsed.TotalSeconds < 120)
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (ssh.HasExited) throw new Exception("SSH 登录窗口已退出，无法开始传输。");
                        if (Session.Owns(ssh.Id, lport))
                        {
                            try
                            {
                                using (var probe = new TransferClient(lport, token))
                                {
                                    connected = true;
                                    break;
                                }
                            }
                            catch { }
                        }
                        Thread.Sleep(250);
                    }
                    if (!connected) throw new Exception("等待 SSH 登录及传输服务启动超时。");
                    onLog("SSH 验证成功，开始传输（单通道交互模式）…");
                    return work(new[] { lport }, token);
                }
                finally
                {
                    try { if (!ssh.HasExited) ssh.Kill(); ssh.WaitForExit(1500); } catch { }
                }
            }
        }
    }

    internal sealed class RemoteEntry
    {
        public string Name;
        public bool IsDir;
        public long Size;
        public string Display { get { return (IsDir ? "[目录] " : "       ") + Name; } }
        public string SizeText { get { return IsDir ? "文件夹" : Transfer.FormatSize(Size); } }
    }

    internal static List<RemoteEntry> ListRemoteEntries(Machine m, string dirPath, out string resolvedDir, CancellationToken cancel, Func<string, string> promptPassword)
    {
        if (!Vault.Has(m.Id) && !m.Silent && promptPassword != null)
        {
            string entered = promptPassword(null);
            if (string.IsNullOrEmpty(entered)) throw new OperationCanceledException();
        }
        bool useAskPass = Vault.Has(m.Id);
        string target = string.IsNullOrWhiteSpace(dirPath) ? "~" : dirPath.Trim();
        string py = string.Join("\n", new[] {
            "import json, os, sys",
            "d = os.path.abspath(os.path.expanduser(sys.argv[1]))",
            "if not os.path.isdir(d):",
            "    print(json.dumps({'ok': False, 'error': '目录不存在: ' + d})); sys.exit(0)",
            "items = []",
            "try:",
            "    with os.scandir(d) as it:",
            "        for e in it:",
            "            try:",
            "                isd = e.is_dir(follow_symlinks=True)",
            "                sz = 0 if isd else e.stat(follow_symlinks=True).st_size",
            "                items.append({'name': e.name, 'is_dir': isd, 'size': int(sz)})",
            "            except OSError: pass",
            "except OSError as ex:",
            "    print(json.dumps({'ok': False, 'error': str(ex)})); sys.exit(0)",
            "items.sort(key=lambda x: (not x['is_dir'], x['name'].lower()))",
            "print(json.dumps({'ok': True, 'cwd': d, 'items': items}, ensure_ascii=False))"
        });
        string pyGz = Provision.GzipBase64(py);
        string targetB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(target));
        string remoteCmd = "python3 -c \"import base64,gzip,sys;sys.argv=['x',base64.b64decode('" + targetB64 + "').decode('utf-8')];exec(gzip.decompress(base64.b64decode('" + pyGz + "')).decode())\"";
        string stdout, stderr;
        int rc = RunSilentCmd(m, remoteCmd, useAskPass, out stdout, out stderr, cancel);
        if (rc != 0 || string.IsNullOrWhiteSpace(stdout))
            throw new Exception("无法读取远端目录：" + (string.IsNullOrWhiteSpace(stderr) ? ("SSH 退出码 " + rc) : stderr.Trim()));
        var ser = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
        var res = (Dictionary<string, object>)ser.DeserializeObject(stdout.Trim().Split('\n').Last().Trim());
        if (!IsOk(res)) throw new Exception(GetError(res));
        resolvedDir = res["cwd"].ToString();
        var list = new List<RemoteEntry>();
        object itemsObj = res["items"];
        var raw = itemsObj is object[] ? (IEnumerable<object>)(object[])itemsObj : (itemsObj as System.Collections.ArrayList ?? new System.Collections.ArrayList()).Cast<object>();
        foreach (object o in raw)
        {
            var d = o as Dictionary<string, object>;
            if (d == null) continue;
            list.Add(new RemoteEntry
            {
                Name = d["name"].ToString(),
                IsDir = Convert.ToBoolean(d["is_dir"]),
                Size = Convert.ToInt64(d["size"])
            });
        }
        return list;
    }
}

internal sealed class RemoteBrowserDialog : Window
{
    readonly Machine machine;
    readonly TextBox pathBox;
    readonly ListBox listBox;
    readonly TextBlock statusText;
    readonly Func<string, string> promptPassword;
    string currentDir;
    public string SelectedRemotePath { get; private set; }

    public RemoteBrowserDialog(Window owner, Machine m, string initialDir, Func<string, string> onPromptPassword)
    {
        machine = m;
        promptPassword = onPromptPassword;
        currentDir = string.IsNullOrWhiteSpace(initialDir) ? (HyCloud.IsHyCloudHost(m.Host) ? "/hy-tmp" : "~") : initialDir.Trim();
        Title = "浏览远端文件 / 目录 · " + m.Name;
        Brand.ApplyToWindow(this);
        Owner = owner;
        Width = 560;
        Height = 460;
        WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xF9, 0xFB));
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        FontSize = 14;

        var root = new DockPanel { Margin = new Thickness(16) };
        var topBar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(topBar, Dock.Top);
        var upBtn = new Button { Content = "上级", Height = 32, Padding = new Thickness(10, 0, 10, 0), Margin = new Thickness(0, 0, 8, 0), Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(0xD2, 0xDA, 0xE5)), BorderThickness = new Thickness(1) };
        var goBtn = new Button { Content = "跳转", Height = 32, Padding = new Thickness(10, 0, 10, 0), Margin = new Thickness(8, 0, 0, 0), Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(0xD2, 0xDA, 0xE5)), BorderThickness = new Thickness(1) };
        DockPanel.SetDock(upBtn, Dock.Left);
        DockPanel.SetDock(goBtn, Dock.Right);
        pathBox = new TextBox { Text = currentDir, Height = 32, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 0, 8, 0), BorderBrush = new SolidColorBrush(Color.FromRgb(0xD2, 0xDA, 0xE5)), BorderThickness = new Thickness(1) };
        topBar.Children.Add(upBtn);
        topBar.Children.Add(goBtn);
        topBar.Children.Add(pathBox);
        root.Children.Add(topBar);

        var bottom = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(bottom, Dock.Bottom);
        var btnPanel = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(btnPanel, Dock.Right);
        var cancelBtn = new Button { Content = "取消", Height = 34, Padding = new Thickness(14, 0, 14, 0), Margin = new Thickness(0, 0, 8, 0), Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(0xD2, 0xDA, 0xE5)), BorderThickness = new Thickness(1) };
        var useDirBtn = new Button { Content = "选择当前目录", Height = 34, Padding = new Thickness(14, 0, 14, 0), Margin = new Thickness(0, 0, 8, 0), Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(0xD2, 0xDA, 0xE5)), BorderThickness = new Thickness(1) };
        var okBtn = new Button { Content = "选定此项", Height = 34, Padding = new Thickness(16, 0, 16, 0), Background = new SolidColorBrush(Color.FromRgb(0x06, 0x69, 0xD8)), Foreground = Brushes.White, BorderThickness = new Thickness(0), FontWeight = FontWeights.SemiBold };
        btnPanel.Children.Add(cancelBtn);
        btnPanel.Children.Add(useDirBtn);
        btnPanel.Children.Add(okBtn);
        statusText = new TextBlock { Text = "正在加载远端目录…", FontSize = 12.5, Foreground = new SolidColorBrush(Color.FromRgb(0x5C, 0x6A, 0x7E)), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        bottom.Children.Add(btnPanel);
        bottom.Children.Add(statusText);
        root.Children.Add(bottom);

        listBox = new ListBox { Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(0xDC, 0xE2, 0xEC)), BorderThickness = new Thickness(1) };
        var tpl = new DataTemplate(typeof(TransferEngine.RemoteEntry));
        var row = new FrameworkElementFactory(typeof(DockPanel));
        row.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 3, 4, 3));
        var szTxt = new FrameworkElementFactory(typeof(TextBlock));
        szTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("SizeText"));
        szTxt.SetValue(DockPanel.DockProperty, Dock.Right);
        szTxt.SetValue(TextBlock.ForegroundProperty, new SolidColorBrush(Color.FromRgb(0x6C, 0x7A, 0x8F)));
        szTxt.SetValue(TextBlock.FontSizeProperty, 12.5);
        szTxt.SetValue(FrameworkElement.MarginProperty, new Thickness(10, 0, 0, 0));
        var nmTxt = new FrameworkElementFactory(typeof(TextBlock));
        nmTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Display"));
        nmTxt.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        row.AppendChild(szTxt);
        row.AppendChild(nmTxt);
        tpl.VisualTree = row;
        listBox.ItemTemplate = tpl;
        root.Children.Add(listBox);

        Content = root;

        upBtn.Click += delegate
        {
            string p = currentDir.TrimEnd('/');
            int slash = p.LastIndexOf('/');
            string parent = slash <= 0 ? "/" : p.Substring(0, slash);
            LoadDir(parent);
        };
        goBtn.Click += delegate { LoadDir(pathBox.Text.Trim()); };
        pathBox.KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) LoadDir(pathBox.Text.Trim()); };
        listBox.MouseDoubleClick += delegate
        {
            var sel = listBox.SelectedItem as TransferEngine.RemoteEntry;
            if (sel == null) return;
            string full = JoinPosix(currentDir, sel.Name);
            if (sel.IsDir) LoadDir(full);
            else { SelectedRemotePath = full; DialogResult = true; }
        };
        useDirBtn.Click += delegate { SelectedRemotePath = currentDir; DialogResult = true; };
        okBtn.Click += delegate
        {
            var sel = listBox.SelectedItem as TransferEngine.RemoteEntry;
            if (sel != null) SelectedRemotePath = JoinPosix(currentDir, sel.Name);
            else SelectedRemotePath = currentDir;
            DialogResult = true;
        };
        cancelBtn.Click += delegate { DialogResult = false; };
        Loaded += delegate { LoadDir(currentDir); };
    }

    static string JoinPosix(string dir, string name)
    {
        return (dir.TrimEnd('/') == "" ? "" : dir.TrimEnd('/')) + "/" + name;
    }

    void LoadDir(string dir)
    {
        statusText.Text = "正在读取 " + dir + " …";
        listBox.IsEnabled = false;
        Task.Run(() =>
        {
            try
            {
                string resolved;
                var items = TransferEngine.ListRemoteEntries(machine, dir, out resolved, CancellationToken.None, promptPassword);
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    currentDir = resolved;
                    pathBox.Text = resolved;
                    listBox.ItemsSource = items;
                    listBox.IsEnabled = true;
                    statusText.Text = "共 " + items.Count + " 项（双击文件夹进入，或点击「选择当前目录」）";
                }));
            }
            catch (Exception ex)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    listBox.IsEnabled = true;
                    statusText.Text = "读取失败：" + ex.Message;
                }));
            }
        });
    }
}

public sealed class TransferDialog : Window
{
    readonly Machine machine;
    readonly Action<string> saveUploadDir;
    readonly Action<string> saveDownloadDir;
    readonly List<string> selectedPaths = new List<string>();
    readonly TextBlock titleText, summaryText, statsText, fileText, hyOssText, subtitleText;
    readonly TextBox dirBox, localDirBox, remoteSrcBox, logBox, hyUserBox, hyDirBox, hyLocalDirBox;
    readonly PasswordBox hyPassBox;
    readonly ComboBox channelBox;
    readonly CheckBox hyExtractBox, hyCleanCloudBox;
    readonly StackPanel localSrcPanel, remoteSrcPanel;
    readonly DockPanel sshUpDirRow, sshDlDirRow, hyDirRow, hyDlDirRow;
    readonly Border dstCard, hyCard;
    readonly Button tabSshBtn, tabHyBtn, dirUpBtn, dirDownBtn, hyBrowseBtn, remoteBrowseBtn, localBrowseBtn, hyLocalBrowseBtn;
    readonly ProgressBar bar;
    readonly Button startBtn, cancelBtn, closeBtn, pickFileBtn, pickDirBtn, clearBtn;
    string hyCustomOssExe = "";
    bool hyMode;
    bool downloadMode;
    bool hyCleanOnUpload = false;
    bool hyCleanOnDownload = true;
    bool syncingDirs;
    CancellationTokenSource cts;
    bool running;

    static string DefaultLocalDownloadDir(Machine m)
    {
        if (m != null && !string.IsNullOrWhiteSpace(m.DownloadDir)) return m.DownloadDir.Trim();
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    public TransferDialog(Window owner, Machine m, Action<string> onSaveDir, Action<string> onSaveDownloadDir = null)
    {
        machine = m;
        saveUploadDir = onSaveDir;
        saveDownloadDir = onSaveDownloadDir;
        Title = "传输文件 / 数据集 · " + m.Name + " - " + Brand.Name;
        Brand.ApplyToWindow(this);
        Owner = owner;
        Width = 620;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xF9, 0xFB));
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        FontSize = 15;
        Foreground = new SolidColorBrush(Color.FromRgb(0x19, 0x21, 0x2F));
        AllowDrop = true;

        var root = new StackPanel { Margin = new Thickness(24, 18, 24, 18) };
        titleText = new TextBlock { Text = "传输文件 / 数据集 · " + m.Name, FontSize = 20, FontWeight = FontWeights.SemiBold };
        root.Children.Add(titleText);
        subtitleText = new TextBlock { Text = m.Address + "  ·  多通道分片 · 断点续传 · SHA256 块校验 · 不重复压缩视频", FontSize = 13, Foreground = new SolidColorBrush(Color.FromRgb(0x53, 0x63, 0x7A)), Margin = new Thickness(0, 3, 0, 10) };
        root.Children.Add(subtitleText);

        // Top segmented channel switcher (defaults to SSH direct transfer)
        var tabBar = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xE8, 0xEE, 0xF6)),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(3),
            Margin = new Thickness(0, 0, 0, 8)
        };
        var tabGrid = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1, Columns = 2 };
        tabSshBtn = MakeTabButton("SSH 多通道直传", false, 32);
        bool isHyHost = HyCloud.IsHyCloudHost(m.Host);
        tabHyBtn = MakeTabButton("恒源云专属通道", isHyHost, 32);
        tabGrid.Children.Add(tabSshBtn);
        tabGrid.Children.Add(tabHyBtn);
        tabBar.Child = tabGrid;
        root.Children.Add(tabBar);

        // Direction switcher (defaults to upload)
        var dirBar = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xEE, 0xF2, 0xF7)),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(3),
            Margin = new Thickness(0, 0, 0, 10)
        };
        var dirSwitchGrid = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1, Columns = 2 };
        dirUpBtn = MakeTabButton("上传到云端（本机 → 云端）", false, 28);
        dirDownBtn = MakeTabButton("下载到本机（云端 → 本机）", false, 28);
        dirSwitchGrid.Children.Add(dirUpBtn);
        dirSwitchGrid.Children.Add(dirDownBtn);
        dirBar.Child = dirSwitchGrid;
        root.Children.Add(dirBar);

        // Source card (upload = local files, download = remote path + browser)
        var srcCard = new Border { Background = Brushes.White, CornerRadius = new CornerRadius(12), BorderBrush = new SolidColorBrush(Color.FromRgb(0xE1, 0xE5, 0xEB)), BorderThickness = new Thickness(1), Padding = new Thickness(16, 11, 16, 11), Margin = new Thickness(0, 0, 0, 10) };
        var srcContainer = new StackPanel();

        localSrcPanel = new StackPanel();
        var srcBtns = new DockPanel();
        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(rightBtns, Dock.Right);
        pickFileBtn = MakeSecondary("选择文件");
        pickDirBtn = MakeSecondary("选择文件夹");
        pickDirBtn.Margin = new Thickness(8, 0, 0, 0);
        clearBtn = MakeSecondary("清空");
        clearBtn.Margin = new Thickness(8, 0, 0, 0);
        rightBtns.Children.Add(pickFileBtn);
        rightBtns.Children.Add(pickDirBtn);
        rightBtns.Children.Add(clearBtn);
        srcBtns.Children.Add(rightBtns);
        srcBtns.Children.Add(new TextBlock { Text = "本地数据源（支持拖放）", FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center });
        localSrcPanel.Children.Add(srcBtns);
        summaryText = new TextBlock { Text = "尚未选择文件或文件夹，可将文件/数据集文件夹直接拖入此窗口", FontSize = 13, Foreground = new SolidColorBrush(Color.FromRgb(0x5C, 0x6A, 0x7E)), Margin = new Thickness(0, 7, 0, 0), TextWrapping = TextWrapping.Wrap };
        localSrcPanel.Children.Add(summaryText);
        srcContainer.Children.Add(localSrcPanel);

        remoteSrcPanel = new StackPanel { Visibility = Visibility.Collapsed };
        var remSrcRow = new DockPanel();
        var remSrcLbl = new TextBlock { Text = "远端数据源", Width = 110, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(remSrcLbl, Dock.Left);
        remoteBrowseBtn = MakeSecondary("浏览远端…");
        remoteBrowseBtn.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(remoteBrowseBtn, Dock.Right);
        string defaultRemoteSrc = (!string.IsNullOrWhiteSpace(m.UploadDir)) ? m.UploadDir : (isHyHost ? HyCloud.DefaultRemoteDir : "~/transbox");
        remoteSrcBox = new TextBox { Text = defaultRemoteSrc, Height = 34, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 0, 8, 0), BorderBrush = new SolidColorBrush(Color.FromRgb(0xD2, 0xDA, 0xE5)), BorderThickness = new Thickness(1), ToolTip = "输入远端文件或目录路径，或点击右侧浏览远端" };
        remSrcRow.Children.Add(remSrcLbl);
        remSrcRow.Children.Add(remoteBrowseBtn);
        remSrcRow.Children.Add(remoteSrcBox);
        remoteSrcPanel.Children.Add(remSrcRow);
        remoteSrcPanel.Children.Add(new TextBlock { Text = "支持下载单个文件或整个文件夹（保留原目录结构与中文名）", FontSize = 12.5, Foreground = new SolidColorBrush(Color.FromRgb(0x5C, 0x6A, 0x7E)), Margin = new Thickness(0, 6, 0, 0) });
        srcContainer.Children.Add(remoteSrcPanel);

        srcCard.Child = srcContainer;
        root.Children.Add(srcCard);

        string initLocalDl = DefaultLocalDownloadDir(m);

        // SSH Destination card (default visible)
        dstCard = new Border { Background = Brushes.White, CornerRadius = new CornerRadius(12), BorderBrush = new SolidColorBrush(Color.FromRgb(0xE1, 0xE5, 0xEB)), BorderThickness = new Thickness(1), Padding = new Thickness(16, 10, 16, 10), Margin = new Thickness(0, 0, 0, 10) };
        var dstStack = new StackPanel();
        sshUpDirRow = new DockPanel { Margin = new Thickness(0, 2, 0, 8) };
        var dirLbl = new TextBlock { Text = "远端保存目录", Width = 120, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(dirLbl, Dock.Left);
        dirBox = new TextBox { Text = string.IsNullOrWhiteSpace(m.UploadDir) ? "~/transbox" : m.UploadDir, Height = 34, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 0, 8, 0), BorderBrush = new SolidColorBrush(Color.FromRgb(0xD2, 0xDA, 0xE5)), BorderThickness = new Thickness(1) };
        sshUpDirRow.Children.Add(dirLbl);
        sshUpDirRow.Children.Add(dirBox);
        dstStack.Children.Add(sshUpDirRow);

        sshDlDirRow = new DockPanel { Margin = new Thickness(0, 2, 0, 8), Visibility = Visibility.Collapsed };
        var localDirLbl = new TextBlock { Text = "本机保存目录", Width = 120, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(localDirLbl, Dock.Left);
        localBrowseBtn = MakeSecondary("浏览…");
        localBrowseBtn.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(localBrowseBtn, Dock.Right);
        localDirBox = new TextBox { Text = initLocalDl, Height = 34, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 0, 8, 0), BorderBrush = new SolidColorBrush(Color.FromRgb(0xD2, 0xDA, 0xE5)), BorderThickness = new Thickness(1) };
        sshDlDirRow.Children.Add(localDirLbl);
        sshDlDirRow.Children.Add(localBrowseBtn);
        sshDlDirRow.Children.Add(localDirBox);
        dstStack.Children.Add(sshDlDirRow);

        var chRow = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
        var chLbl = new TextBlock { Text = "并发通道数", Width = 120, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(chLbl, Dock.Left);
        channelBox = new ComboBox { Height = 34, ItemsSource = new[] { "3 通道并发（推荐）", "4 通道并发（高速内网）", "单通道" }, SelectedIndex = 0, VerticalContentAlignment = VerticalAlignment.Center };
        chRow.Children.Add(chLbl);
        chRow.Children.Add(channelBox);
        dstStack.Children.Add(chRow);
        dstCard.Child = dstStack;
        root.Children.Add(dstCard);

        // HyCloud OSS Dedicated Card (hidden by default)
        hyCard = new Border { Background = Brushes.White, CornerRadius = new CornerRadius(12), BorderBrush = new SolidColorBrush(Color.FromRgb(0xE1, 0xE5, 0xEB)), BorderThickness = new Thickness(1), Padding = new Thickness(16, 10, 16, 10), Margin = new Thickness(0, 0, 0, 10), Visibility = Visibility.Collapsed };
        var hyStack = new StackPanel();

        var hyCredRow = new Grid { Margin = new Thickness(0, 2, 0, 8) };
        hyCredRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        hyCredRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hyCredRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
        hyCredRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var hyUserLbl = new TextBlock { Text = "恒源云账号", VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(hyUserLbl, 0);
        hyUserBox = new TextBox { Text = Vault.Load(HyCloud.CredUserId) ?? "", Height = 34, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 0, 8, 0), BorderBrush = new SolidColorBrush(Color.FromRgb(0xD2, 0xDA, 0xE5)), BorderThickness = new Thickness(1), ToolTip = "恒源云注册手机号（仅本机 DPAPI 加密保存）" };
        Grid.SetColumn(hyUserBox, 1);
        var hyPassLbl = new TextBlock { Text = "密码", VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 8, 0) };
        Grid.SetColumn(hyPassLbl, 2);
        hyPassBox = new PasswordBox { Height = 34, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 0, 8, 0), BorderBrush = new SolidColorBrush(Color.FromRgb(0xD2, 0xDA, 0xE5)), BorderThickness = new Thickness(1), ToolTip = Vault.Has(HyCloud.CredPassId) ? "已本机加密保存，留空沿用已存密码" : "请输入恒源云登录密码（仅本机 DPAPI 加密保存）" };
        Grid.SetColumn(hyPassBox, 3);
        hyCredRow.Children.Add(hyUserLbl);
        hyCredRow.Children.Add(hyUserBox);
        hyCredRow.Children.Add(hyPassLbl);
        hyCredRow.Children.Add(hyPassBox);
        hyStack.Children.Add(hyCredRow);

        hyDirRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var hyDirLbl = new TextBlock { Text = "远端保存目录", Width = 110, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(hyDirLbl, Dock.Left);
        string defaultHyDir = (!string.IsNullOrWhiteSpace(m.UploadDir) && m.UploadDir.StartsWith("/hy-tmp", StringComparison.OrdinalIgnoreCase)) ? m.UploadDir : HyCloud.DefaultRemoteDir;
        hyDirBox = new TextBox { Text = defaultHyDir, Height = 34, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 0, 8, 0), BorderBrush = new SolidColorBrush(Color.FromRgb(0xD2, 0xDA, 0xE5)), BorderThickness = new Thickness(1) };
        hyDirRow.Children.Add(hyDirLbl);
        hyDirRow.Children.Add(hyDirBox);
        hyStack.Children.Add(hyDirRow);

        hyDlDirRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8), Visibility = Visibility.Collapsed };
        var hyDlLbl = new TextBlock { Text = "本机保存目录", Width = 110, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(hyDlLbl, Dock.Left);
        hyLocalBrowseBtn = MakeSecondary("浏览…");
        hyLocalBrowseBtn.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(hyLocalBrowseBtn, Dock.Right);
        hyLocalDirBox = new TextBox { Text = initLocalDl, Height = 34, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(8, 0, 8, 0), BorderBrush = new SolidColorBrush(Color.FromRgb(0xD2, 0xDA, 0xE5)), BorderThickness = new Thickness(1) };
        hyDlDirRow.Children.Add(hyDlLbl);
        hyDlDirRow.Children.Add(hyLocalBrowseBtn);
        hyDlDirRow.Children.Add(hyLocalDirBox);
        hyStack.Children.Add(hyDlDirRow);

        var hyOssRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var hyOssLbl = new TextBlock { Text = "本地 oss.exe", Width = 110, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(hyOssLbl, Dock.Left);
        hyBrowseBtn = MakeSecondary("浏览");
        hyBrowseBtn.Height = 30;
        hyBrowseBtn.Padding = new Thickness(10, 0, 10, 0);
        hyBrowseBtn.FontSize = 13;
        DockPanel.SetDock(hyBrowseBtn, Dock.Right);
        bool ossReady = File.Exists(HyCloud.DefaultOssExePath) && new FileInfo(HyCloud.DefaultOssExePath).Length > 1024 * 1024;
        hyOssText = new TextBlock
        {
            Text = ossReady ? "已就绪（" + HyCloud.DefaultOssExePath + "）" : "首次传输自动从恒源云官方下载（约 9.2 MB）",
            FontSize = 12.5,
            Foreground = new SolidColorBrush(ossReady ? Color.FromRgb(0x11, 0x7A, 0x45) : Color.FromRgb(0x53, 0x63, 0x7A)),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 8, 0)
        };
        hyOssRow.Children.Add(hyOssLbl);
        hyOssRow.Children.Add(hyBrowseBtn);
        hyOssRow.Children.Add(hyOssText);
        hyStack.Children.Add(hyOssRow);

        var hyOptRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 2) };
        hyExtractBox = new CheckBox { Content = "拉取后自动解压还原目录", IsChecked = true, FontSize = 13, Foreground = new SolidColorBrush(Color.FromRgb(0x27, 0x33, 0x47)), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 20, 0) };
        hyCleanCloudBox = new CheckBox { Content = "完成后清理个人数据中转包", IsChecked = false, FontSize = 13, Foreground = new SolidColorBrush(Color.FromRgb(0x27, 0x33, 0x47)), VerticalAlignment = VerticalAlignment.Center, ToolTip = "不勾选则保留在恒源云个人数据 oss://desklink，方便换机复用" };
        hyOptRow.Children.Add(hyExtractBox);
        hyOptRow.Children.Add(hyCleanCloudBox);
        hyStack.Children.Add(hyOptRow);

        hyCard.Child = hyStack;
        root.Children.Add(hyCard);

        // Progress card
        var progCard = new Border { Background = Brushes.White, CornerRadius = new CornerRadius(12), BorderBrush = new SolidColorBrush(Color.FromRgb(0xE1, 0xE5, 0xEB)), BorderThickness = new Thickness(1), Padding = new Thickness(16, 11, 16, 11), Margin = new Thickness(0, 0, 0, 10) };
        var progStack = new StackPanel();
        bar = new ProgressBar { Height = 10, Minimum = 0, Maximum = 100, Value = 0, Foreground = new SolidColorBrush(Color.FromRgb(0x06, 0x69, 0xD8)), Background = new SolidColorBrush(Color.FromRgb(0xDE, 0xE5, 0xF0)), BorderThickness = new Thickness(0) };
        progStack.Children.Add(bar);
        statsText = new TextBlock { Text = "就绪", FontSize = 13, FontWeight = FontWeights.Medium, Margin = new Thickness(0, 7, 0, 0) };
        progStack.Children.Add(statsText);
        fileText = new TextBlock { Text = "断点续传提示：取消或断网后保留临时分片，下次选相同目录自动续传。", FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(0x5C, 0x6A, 0x7E)), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 4, 0, 0) };
        progStack.Children.Add(fileText);
        progCard.Child = progStack;
        root.Children.Add(progCard);

        logBox = new TextBox
        {
            IsReadOnly = true,
            Height = 88,
            Margin = new Thickness(0, 0, 0, 12),
            Padding = new Thickness(10, 7, 10, 7),
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xDC, 0xE2, 0xEC)),
            BorderThickness = new Thickness(1),
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0x32, 0x43, 0x5B))
        };
        root.Children.Add(logBox);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        cancelBtn = MakeSecondary("暂停 / 取消");
        cancelBtn.Margin = new Thickness(0, 0, 10, 0);
        cancelBtn.Visibility = Visibility.Collapsed;
        closeBtn = MakeSecondary("关闭");
        closeBtn.Margin = new Thickness(0, 0, 10, 0);
        startBtn = new Button { Content = "开始上传", Height = 38, Padding = new Thickness(20, 0, 20, 0), Background = new SolidColorBrush(Color.FromRgb(0x06, 0x69, 0xD8)), Foreground = Brushes.White, BorderThickness = new Thickness(0), FontWeight = FontWeights.SemiBold, Cursor = System.Windows.Input.Cursors.Hand };
        footer.Children.Add(cancelBtn);
        footer.Children.Add(closeBtn);
        footer.Children.Add(startBtn);
        root.Children.Add(footer);

        Content = root;

        ApplyViewState();

        tabSshBtn.Click += delegate { if (!running) { hyMode = false; ApplyViewState(); } };
        tabHyBtn.Click += delegate { if (!running) { hyMode = true; ApplyViewState(); } };
        dirUpBtn.Click += delegate { if (!running && downloadMode) { SaveCleanPref(); downloadMode = false; ApplyViewState(); } };
        dirDownBtn.Click += delegate { if (!running && !downloadMode) { SaveCleanPref(); downloadMode = true; ApplyViewState(); } };
        hyCleanCloudBox.Click += delegate { SaveCleanPref(); };

        localDirBox.TextChanged += delegate
        {
            if (syncingDirs) return;
            syncingDirs = true;
            hyLocalDirBox.Text = localDirBox.Text;
            syncingDirs = false;
        };
        hyLocalDirBox.TextChanged += delegate
        {
            if (syncingDirs) return;
            syncingDirs = true;
            localDirBox.Text = hyLocalDirBox.Text;
            syncingDirs = false;
        };

        Action pickLocalDownloadDir = delegate
        {
            string cur = localDirBox.Text.Trim();
            using (var dlg = new System.Windows.Forms.FolderBrowserDialog { Description = "选择本机保存目录" })
            {
                if (Directory.Exists(cur)) dlg.SelectedPath = cur;
                if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                {
                    localDirBox.Text = dlg.SelectedPath;
                    if (saveDownloadDir != null) saveDownloadDir(dlg.SelectedPath);
                }
            }
        };
        localBrowseBtn.Click += delegate { pickLocalDownloadDir(); };
        hyLocalBrowseBtn.Click += delegate { pickLocalDownloadDir(); };

        remoteBrowseBtn.Click += delegate
        {
            if (running) return;
            var dlg = new RemoteBrowserDialog(this, machine, remoteSrcBox.Text.Trim(), note => Vault.PromptPassword(this, machine, note));
            if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.SelectedRemotePath))
                remoteSrcBox.Text = dlg.SelectedRemotePath;
        };

        hyBrowseBtn.Click += delegate
        {
            var dlg = new OpenFileDialog { Title = "选择恒源云 Windows oss.exe", CheckFileExists = true, Filter = "可执行文件 (*.exe)|*.exe|所有文件|*.*" };
            if (dlg.ShowDialog(this) == true)
            {
                hyCustomOssExe = dlg.FileName;
                hyOssText.Text = "已指定：" + hyCustomOssExe;
                hyOssText.Foreground = new SolidColorBrush(Color.FromRgb(0x11, 0x7A, 0x45));
            }
        };
        DragOver += (s, e) => { e.Effects = (!downloadMode && e.Data.GetDataPresent(DataFormats.FileDrop)) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
        Drop += (s, e) =>
        {
            if (running || downloadMode || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            var dropped = (string[])e.Data.GetData(DataFormats.FileDrop);
            AddPaths(dropped);
        };
        pickFileBtn.Click += delegate
        {
            var dlg = new OpenFileDialog { Title = "选择要传输的文件", Multiselect = true, CheckFileExists = true, Filter = "所有文件|*.*" };
            if (dlg.ShowDialog(this) == true) AddPaths(dlg.FileNames);
        };
        pickDirBtn.Click += delegate
        {
            using (var dlg = new System.Windows.Forms.FolderBrowserDialog { Description = "选择要传输的数据集文件夹" })
            {
                if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK) AddPaths(new[] { dlg.SelectedPath });
            }
        };
        clearBtn.Click += delegate { if (!running) { selectedPaths.Clear(); UpdateSummary(); } };
        cancelBtn.Click += delegate { if (running && cts != null) cts.Cancel(); };
        closeBtn.Click += delegate { Close(); };
        Closing += delegate { if (running && cts != null) cts.Cancel(); };
        startBtn.Click += delegate { BeginTransfer(); };
    }

    void SaveCleanPref()
    {
        if (downloadMode) hyCleanOnDownload = hyCleanCloudBox.IsChecked == true;
        else hyCleanOnUpload = hyCleanCloudBox.IsChecked == true;
    }

    static Button MakeTabButton(string text, bool showFastBadge, double height)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(new TextBlock { Text = text, FontSize = height <= 28 ? 12.5 : 13.5, VerticalAlignment = VerticalAlignment.Center });
        if (showFastBadge)
        {
            panel.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xE0, 0xF0, 0xFF)),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(5, 1, 5, 1),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = "高速内网", FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(0x06, 0x69, 0xD8)) }
            });
        }
        var btn = new Button
        {
            Content = panel,
            Height = height,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Cursor = System.Windows.Input.Cursors.Hand,
            Focusable = false
        };
        var tpl = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        tpl.VisualTree = bd;
        btn.Template = tpl;
        return btn;
    }

    void ApplyViewState()
    {
        dstCard.Visibility = hyMode ? Visibility.Collapsed : Visibility.Visible;
        hyCard.Visibility = hyMode ? Visibility.Visible : Visibility.Collapsed;

        localSrcPanel.Visibility = downloadMode ? Visibility.Collapsed : Visibility.Visible;
        remoteSrcPanel.Visibility = downloadMode ? Visibility.Visible : Visibility.Collapsed;

        sshUpDirRow.Visibility = downloadMode ? Visibility.Collapsed : Visibility.Visible;
        sshDlDirRow.Visibility = downloadMode ? Visibility.Visible : Visibility.Collapsed;

        hyDirRow.Visibility = downloadMode ? Visibility.Collapsed : Visibility.Visible;
        hyDlDirRow.Visibility = downloadMode ? Visibility.Visible : Visibility.Collapsed;

        tabSshBtn.Background = hyMode ? Brushes.Transparent : Brushes.White;
        tabSshBtn.Foreground = new SolidColorBrush(hyMode ? Color.FromRgb(0x4E, 0x5E, 0x73) : Color.FromRgb(0x0E, 0x24, 0x42));
        tabSshBtn.FontWeight = hyMode ? FontWeights.Normal : FontWeights.SemiBold;

        tabHyBtn.Background = hyMode ? Brushes.White : Brushes.Transparent;
        tabHyBtn.Foreground = new SolidColorBrush(hyMode ? Color.FromRgb(0x0E, 0x24, 0x42) : Color.FromRgb(0x4E, 0x5E, 0x73));
        tabHyBtn.FontWeight = hyMode ? FontWeights.SemiBold : FontWeights.Normal;

        dirUpBtn.Background = downloadMode ? Brushes.Transparent : Brushes.White;
        dirUpBtn.Foreground = new SolidColorBrush(downloadMode ? Color.FromRgb(0x4E, 0x5E, 0x73) : Color.FromRgb(0x06, 0x69, 0xD8));
        dirUpBtn.FontWeight = downloadMode ? FontWeights.Normal : FontWeights.SemiBold;

        dirDownBtn.Background = downloadMode ? Brushes.White : Brushes.Transparent;
        dirDownBtn.Foreground = new SolidColorBrush(downloadMode ? Color.FromRgb(0x06, 0x69, 0xD8) : Color.FromRgb(0x4E, 0x5E, 0x73));
        dirDownBtn.FontWeight = downloadMode ? FontWeights.SemiBold : FontWeights.Normal;

        titleText.Text = (downloadMode ? "下载文件 / 数据集 · " : "传输文件 / 数据集 · ") + machine.Name;
        startBtn.Content = downloadMode ? "开始下载" : "开始上传";
        hyExtractBox.Content = downloadMode ? "下载后自动解压还原目录" : "拉取后自动解压还原目录";
        hyCleanCloudBox.IsChecked = downloadMode ? hyCleanOnDownload : hyCleanOnUpload;

        if (hyMode)
        {
            subtitleText.Text = downloadMode
                ? (machine.Address + "  ·  云端无压缩封装 → 恒源云个人数据 → 本机高速下载并解压")
                : (machine.Address + "  ·  无压缩 .tar 封装 → 恒源云个人数据 → 云端内网高速拉取");
            if (!running)
                fileText.Text = downloadMode
                    ? "提示：云端打包并推送至个人数据（oss://desklink），本机高速下载后自动解压还原。"
                    : "提示：直接上传至恒源云个人数据（oss://desklink），再走机房内网高速拉取至 /hy-tmp。";
        }
        else
        {
            subtitleText.Text = machine.Address + "  ·  多通道分片 · 断点续传 · SHA256 块校验 · 不重复压缩视频";
            if (!running)
                fileText.Text = downloadMode
                    ? "断点续传提示：取消或断网后保留本机临时分片，下次选相同目录自动续传。"
                    : "断点续传提示：取消或断网后保留临时分片，下次选相同目录自动续传。";
        }
    }

    public void SwitchToHyCloudForPreview()
    {
        SwitchForPreview(true, false);
    }

    public void SwitchForPreview(bool toHyCloud, bool toDownload)
    {
        hyMode = toHyCloud;
        downloadMode = toDownload;
        ApplyViewState();
    }

    static Button MakeSecondary(string text)
    {
        return new Button { Content = text, Height = 34, Padding = new Thickness(12, 0, 12, 0), Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(0xD2, 0xDA, 0xE5)), BorderThickness = new Thickness(1), Cursor = System.Windows.Input.Cursors.Hand };
    }

    void AddPaths(IEnumerable<string> paths)
    {
        foreach (var p in paths)
            if (!selectedPaths.Contains(p, StringComparer.OrdinalIgnoreCase)) selectedPaths.Add(p);
        UpdateSummary();
    }

    void UpdateSummary()
    {
        if (selectedPaths.Count == 0)
        {
            summaryText.Text = "尚未选择文件或文件夹，可将文件/数据集文件夹直接拖入此窗口";
            return;
        }
        var items = TransferEngine.CollectItems(selectedPaths);
        long total = items.Sum(x => x.Size);
        summaryText.Text = "已选 " + items.Count + " 个文件，总计 " + Transfer.FormatSize(total) + "（来源 " + selectedPaths.Count + " 项）";
    }

    void SetBusy(bool yes)
    {
        running = yes;
        startBtn.IsEnabled = !yes;
        pickFileBtn.IsEnabled = !yes;
        pickDirBtn.IsEnabled = !yes;
        clearBtn.IsEnabled = !yes;
        remoteSrcBox.IsEnabled = !yes;
        remoteBrowseBtn.IsEnabled = !yes;
        dirBox.IsEnabled = !yes;
        localDirBox.IsEnabled = !yes;
        localBrowseBtn.IsEnabled = !yes;
        channelBox.IsEnabled = !yes;
        tabSshBtn.IsEnabled = !yes;
        tabHyBtn.IsEnabled = !yes;
        dirUpBtn.IsEnabled = !yes;
        dirDownBtn.IsEnabled = !yes;
        hyUserBox.IsEnabled = !yes;
        hyPassBox.IsEnabled = !yes;
        hyDirBox.IsEnabled = !yes;
        hyLocalDirBox.IsEnabled = !yes;
        hyLocalBrowseBtn.IsEnabled = !yes;
        hyBrowseBtn.IsEnabled = !yes;
        hyExtractBox.IsEnabled = !yes;
        hyCleanCloudBox.IsEnabled = !yes;
        cancelBtn.Visibility = yes ? Visibility.Visible : Visibility.Collapsed;
    }

    void AppendLog(string line)
    {
        logBox.AppendText(line + Environment.NewLine);
        logBox.ScrollToEnd();
    }

    void BeginTransfer()
    {
        if (downloadMode)
        {
            string remotePath = remoteSrcBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(remotePath))
            {
                MessageBox.Show(this, "请填写或点击「浏览远端…」选择要下载的远端文件或目录。", "下载文件", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            string localDir = localDirBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(localDir)) localDir = DefaultLocalDownloadDir(machine);
            if (saveDownloadDir != null) saveDownloadDir(localDir);

            if (hyMode) BeginHyCloudDownload(remotePath, localDir);
            else BeginSshDownload(remotePath, localDir);
            return;
        }

        var items = TransferEngine.CollectItems(selectedPaths);
        if (items.Count == 0)
        {
            MessageBox.Show(this, "请先选择或拖入要传输的文件或文件夹。", "传输文件", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (hyMode)
        {
            BeginHyCloudTransfer(items);
            return;
        }

        string remoteDir = dirBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(remoteDir)) remoteDir = "~/transbox";
        if (saveUploadDir != null) saveUploadDir(remoteDir);
        int channels = channelBox.SelectedIndex == 1 ? 4 : (channelBox.SelectedIndex == 2 ? 1 : 3);
        SetBusy(true);
        bar.Value = 0;
        logBox.Clear();
        cts = new CancellationTokenSource();
        var token = cts.Token;

        Task.Run(() =>
        {
            try
            {
                var st = TransferEngine.RunOverSsh(
                    machine,
                    items,
                    remoteDir,
                    channels,
                    p => Dispatcher.BeginInvoke(new Action(() =>
                    {
                        double pct = p.TotalBytes > 0 ? Math.Min(100, (p.DoneBytes * 100.0) / p.TotalBytes) : 100;
                        bar.Value = pct;
                        statsText.Text = pct.ToString("0.0") + "%  ·  " + p.SpeedMBps.ToString("0.0") + " MB/s  ·  " + Transfer.FormatSize(p.DoneBytes) + " / " + Transfer.FormatSize(p.TotalBytes) + "  ·  预计剩余 " + Transfer.FormatEta(p.EtaSeconds);
                        fileText.Text = p.Stage + (string.IsNullOrEmpty(p.CurrentFile) ? "" : "  " + p.CurrentFile) + "（" + p.DoneFiles + "/" + p.TotalFiles + " 个文件）";
                    })),
                    line => Dispatcher.BeginInvoke(new Action(() => AppendLog(line))),
                    token,
                    note => Vault.PromptPassword(this, machine, note));
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    bar.Value = 100;
                    statsText.Text = "完成：共 " + st.TotalFiles + " 个文件（跳过 " + st.SkippedFiles + "，续传 " + st.ResumedFiles + "），本次上传 " + Transfer.FormatSize(st.TransferredBytes) + "，平均 " + st.AvgMBps.ToString("0.0") + " MB/s";
                    fileText.Text = "全部文件已通过 SHA256 块校验并写入 " + remoteDir;
                    AppendLog("=== 传输全部完成！耗时 " + st.ElapsedSeconds.ToString("0.0") + " 秒 ===");
                    SetBusy(false);
                }));
            }
            catch (OperationCanceledException)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    statsText.Text = "已暂停/取消（已传分片已保留，下次自动续传）";
                    AppendLog("传输已取消，临时分片已保留。");
                    SetBusy(false);
                }));
            }
            catch (Exception ex)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    statsText.Text = "传输失败：" + ex.Message;
                    AppendLog("错误：" + ex.Message);
                    SetBusy(false);
                    MessageBox.Show(this, ex.Message, "传输文件", MessageBoxButton.OK, MessageBoxImage.Warning);
                }));
            }
        });
    }

    void BeginSshDownload(string remotePath, string localDir)
    {
        int channels = channelBox.SelectedIndex == 1 ? 4 : (channelBox.SelectedIndex == 2 ? 1 : 3);
        SetBusy(true);
        bar.Value = 0;
        logBox.Clear();
        cts = new CancellationTokenSource();
        var token = cts.Token;

        Task.Run(() =>
        {
            try
            {
                var st = TransferEngine.RunDownloadOverSsh(
                    machine,
                    remotePath,
                    localDir,
                    channels,
                    p => Dispatcher.BeginInvoke(new Action(() =>
                    {
                        double pct = p.TotalBytes > 0 ? Math.Min(100, (p.DoneBytes * 100.0) / p.TotalBytes) : 100;
                        bar.Value = pct;
                        statsText.Text = pct.ToString("0.0") + "%  ·  " + p.SpeedMBps.ToString("0.0") + " MB/s  ·  " + Transfer.FormatSize(p.DoneBytes) + " / " + Transfer.FormatSize(p.TotalBytes) + "  ·  预计剩余 " + Transfer.FormatEta(p.EtaSeconds);
                        fileText.Text = p.Stage + (string.IsNullOrEmpty(p.CurrentFile) ? "" : "  " + p.CurrentFile) + "（" + p.DoneFiles + "/" + p.TotalFiles + " 个文件）";
                    })),
                    line => Dispatcher.BeginInvoke(new Action(() => AppendLog(line))),
                    token,
                    note => Vault.PromptPassword(this, machine, note));
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    bar.Value = 100;
                    statsText.Text = "完成：共 " + st.TotalFiles + " 个文件（跳过 " + st.SkippedFiles + "，续传 " + st.ResumedFiles + "），本次下载 " + Transfer.FormatSize(st.TransferredBytes) + "，平均 " + st.AvgMBps.ToString("0.0") + " MB/s";
                    fileText.Text = "全部文件已通过 SHA256 块校验并保存至 " + localDir;
                    AppendLog("=== 下载全部完成！耗时 " + st.ElapsedSeconds.ToString("0.0") + " 秒 ===");
                    SetBusy(false);
                }));
            }
            catch (OperationCanceledException)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    statsText.Text = "已暂停/取消（已下载分片已保留，下次自动续传）";
                    AppendLog("下载已取消，临时分片已保留。");
                    SetBusy(false);
                }));
            }
            catch (Exception ex)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    statsText.Text = "下载失败：" + ex.Message;
                    AppendLog("错误：" + ex.Message);
                    SetBusy(false);
                    MessageBox.Show(this, ex.Message, "下载文件", MessageBoxButton.OK, MessageBoxImage.Warning);
                }));
            }
        });
    }

    void BeginHyCloudTransfer(List<TransferItem> items)
    {
        string user = hyUserBox.Text.Trim();
        string pass = hyPassBox.Password;
        if (string.IsNullOrEmpty(pass)) pass = Vault.Load(HyCloud.CredPassId) ?? "";
        string remoteDir = hyDirBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(remoteDir)) remoteDir = HyCloud.DefaultRemoteDir;

        if (!string.IsNullOrEmpty(user)) Vault.Save(HyCloud.CredUserId, user);
        if (!string.IsNullOrEmpty(hyPassBox.Password)) Vault.Save(HyCloud.CredPassId, hyPassBox.Password);
        if (saveUploadDir != null) saveUploadDir(remoteDir);

        var opt = new HyCloudOptions
        {
            User = user,
            Password = pass,
            RemoteDir = remoteDir,
            CustomOssExe = hyCustomOssExe,
            AutoExtract = hyExtractBox.IsChecked == true,
            DeleteCloudRelay = hyCleanCloudBox.IsChecked == true
        };

        SetBusy(true);
        bar.Value = 0;
        logBox.Clear();
        cts = new CancellationTokenSource();
        var token = cts.Token;

        Task.Run(() =>
        {
            try
            {
                var st = HyCloud.RunUpload(
                    machine,
                    items,
                    opt,
                    (pct, stage, detail) => Dispatcher.BeginInvoke(new Action(() =>
                    {
                        bar.Value = Math.Max(0, Math.Min(100, pct));
                        statsText.Text = pct.ToString("0.0") + "%  ·  " + stage;
                        if (!string.IsNullOrEmpty(detail)) fileText.Text = detail;
                    })),
                    line => Dispatcher.BeginInvoke(new Action(() => AppendLog(line))),
                    token,
                    note => Vault.PromptPassword(this, machine, note));
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    bar.Value = 100;
                    statsText.Text = "完成：经恒源云个人数据高速传输 " + Transfer.FormatSize(st.ArchiveBytes) + "，总耗时 " + st.ElapsedSeconds.ToString("0.0") + " 秒";
                    fileText.Text = "已写入 " + remoteDir + (opt.AutoExtract ? "（已自动解压）" : "");
                    AppendLog("=== 恒源云专属通道传输全部完成！ ===");
                    bool ossReady = File.Exists(HyCloud.DefaultOssExePath) && new FileInfo(HyCloud.DefaultOssExePath).Length > 1024 * 1024;
                    if (ossReady && string.IsNullOrWhiteSpace(hyCustomOssExe))
                    {
                        hyOssText.Text = "已就绪（" + HyCloud.DefaultOssExePath + "）";
                        hyOssText.Foreground = new SolidColorBrush(Color.FromRgb(0x11, 0x7A, 0x45));
                    }
                    SetBusy(false);
                }));
            }
            catch (OperationCanceledException)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    statsText.Text = "已取消";
                    AppendLog("恒源云通道传输已取消。");
                    SetBusy(false);
                }));
            }
            catch (Exception ex)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    statsText.Text = "传输失败：" + ex.Message;
                    AppendLog("错误：" + ex.Message);
                    SetBusy(false);
                    MessageBox.Show(this, ex.Message, "恒源云专属通道", MessageBoxButton.OK, MessageBoxImage.Warning);
                }));
            }
        });
    }

    void BeginHyCloudDownload(string remotePath, string localDir)
    {
        string user = hyUserBox.Text.Trim();
        string pass = hyPassBox.Password;
        if (string.IsNullOrEmpty(pass)) pass = Vault.Load(HyCloud.CredPassId) ?? "";

        if (!string.IsNullOrEmpty(user)) Vault.Save(HyCloud.CredUserId, user);
        if (!string.IsNullOrEmpty(hyPassBox.Password)) Vault.Save(HyCloud.CredPassId, hyPassBox.Password);

        var opt = new HyCloudOptions
        {
            User = user,
            Password = pass,
            RemotePath = remotePath,
            LocalDir = localDir,
            CustomOssExe = hyCustomOssExe,
            AutoExtract = hyExtractBox.IsChecked == true,
            DeleteCloudRelay = hyCleanCloudBox.IsChecked == true
        };

        SetBusy(true);
        bar.Value = 0;
        logBox.Clear();
        cts = new CancellationTokenSource();
        var token = cts.Token;

        Task.Run(() =>
        {
            try
            {
                var st = HyCloud.RunDownload(
                    machine,
                    opt,
                    (pct, stage, detail) => Dispatcher.BeginInvoke(new Action(() =>
                    {
                        bar.Value = Math.Max(0, Math.Min(100, pct));
                        statsText.Text = pct.ToString("0.0") + "%  ·  " + stage;
                        if (!string.IsNullOrEmpty(detail)) fileText.Text = detail;
                    })),
                    line => Dispatcher.BeginInvoke(new Action(() => AppendLog(line))),
                    token,
                    note => Vault.PromptPassword(this, machine, note));
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    bar.Value = 100;
                    statsText.Text = "完成：经恒源云个人数据高速下载 " + Transfer.FormatSize(st.ArchiveBytes) + "，总耗时 " + st.ElapsedSeconds.ToString("0.0") + " 秒";
                    fileText.Text = "已保存至 " + localDir + (opt.AutoExtract ? "（已自动解压）" : "");
                    AppendLog("=== 恒源云专属通道下载全部完成！ ===");
                    bool ossReady = File.Exists(HyCloud.DefaultOssExePath) && new FileInfo(HyCloud.DefaultOssExePath).Length > 1024 * 1024;
                    if (ossReady && string.IsNullOrWhiteSpace(hyCustomOssExe))
                    {
                        hyOssText.Text = "已就绪（" + HyCloud.DefaultOssExePath + "）";
                        hyOssText.Foreground = new SolidColorBrush(Color.FromRgb(0x11, 0x7A, 0x45));
                    }
                    SetBusy(false);
                }));
            }
            catch (OperationCanceledException)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    statsText.Text = "已取消";
                    AppendLog("恒源云通道下载已取消。");
                    SetBusy(false);
                }));
            }
            catch (Exception ex)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    statsText.Text = "下载失败：" + ex.Message;
                    AppendLog("错误：" + ex.Message);
                    SetBusy(false);
                    MessageBox.Show(this, ex.Message, "恒源云专属通道下载", MessageBoxButton.OK, MessageBoxImage.Warning);
                }));
            }
        });
    }

    public void SetPreviewState(string summary, double pct, string stats, string file, string log)
    {
        summaryText.Text = summary;
        bar.Value = pct;
        statsText.Text = stats;
        fileText.Text = file;
        logBox.Text = log;
    }
}
