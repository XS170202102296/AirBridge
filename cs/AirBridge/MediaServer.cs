using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AirBridge;

public sealed class MediaItem
{
    public string Token = "";
    public string FilePath;      // 直出文件
    public string Mime = "video/mp4";
    public string Kind = "video";
    public string Title = "";
    public Process Pipe;         // 转码管道
    public byte[] Prime;         // 启动时预读到的首段数据（先发出去，电视不用干等）
    public NetworkStream Live;   // 直播流当前连接（新连接会顶掉旧的，避免两个客户端抢同一路字节）
}

/// <summary>
/// 极简 HTTP 服务。故意不用 HttpListener：它需要 URL ACL 管理员权限，
/// 而裸 TcpListener 不需要。只实现电视需要的 GET/HEAD + Range。
/// </summary>
public sealed class MediaServer : IDisposable
{
    readonly TcpListener _listener;
    readonly CancellationTokenSource _cts = new();
    readonly ConcurrentDictionary<string, MediaItem> _items = new();
    long _bytes;
    int _requests;

    public int Port { get; }
    public long Bytes => Interlocked.Read(ref _bytes);
    public int Requests => Volatile.Read(ref _requests);

    public MediaServer(int port)
    {
        _listener = new TcpListener(IPAddress.Any, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoopAsync);
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        foreach (var it in _items.Values)
        {
            try { it.Pipe?.Kill(true); } catch { }
        }
    }

    async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { break; }
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    public MediaItem AddFile(string path)
    {
        var it = new MediaItem
        {
            Token = Guid.NewGuid().ToString("N")[..16],
            FilePath = path,
            Mime = Media.MimeOf(path),
            Kind = Media.KindOf(path),
            Title = Path.GetFileName(path),
        };
        _items[it.Token] = it;
        return it;
    }

    public MediaItem AddPipe(List<string> args, string mime, string kind, string title)
    {
        var psi = new ProcessStartInfo(args[0])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        for (int i = 1; i < args.Count; i++) psi.ArgumentList.Add(args[i]);

        var p = Process.Start(psi);
        if (p == null) throw new InvalidOperationException("无法启动 ffmpeg");
        _ = Task.Run(async () =>
        {
            try
            {
                var err = await p.StandardError.ReadToEndAsync();
                if (!string.IsNullOrWhiteSpace(err))
                    Log.W("ffmpeg: " + err.Trim().Replace("\r\n", " | "));
            }
            catch { }
        });

        var it = new MediaItem
        {
            Token = Guid.NewGuid().ToString("N")[..16],
            Mime = mime,
            Kind = kind,
            Title = title,
            Pipe = p,
        };
        _items[it.Token] = it;
        return it;
    }

    async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            client.NoDelay = true;
            using var stream = client.GetStream();
            try
            {
                var head = await ReadHeadAsync(stream);
                if (head == null) return;

                var lines = head.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                var first = lines[0].Split(' ');
                if (first.Length < 2) return;
                var method = first[0];
                var path = first[1].Split('?')[0];

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in lines.Skip(1))
                {
                    var i = line.IndexOf(':');
                    if (i > 0) headers[line[..i].Trim()] = line[(i + 1)..].Trim();
                }

                var seg = path.Trim('/').Split('/');

                // 电视端安装包：电视浏览器打开 http://电脑IP:端口/apk 直接下载
                if (path.Equals("/apk", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/tv.apk", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/apk/airbridgetv.apk", StringComparison.OrdinalIgnoreCase))
                {
                    var apk = Media.ApkPath;
                    if (apk == null || !File.Exists(apk))
                    {
                        await WriteStatusAsync(stream, 404, "Not Found");
                        return;
                    }
                    var apkItem = new MediaItem
                    {
                        FilePath = apk,
                        Mime = "application/vnd.android.package-archive",
                        Kind = "file",
                        Title = "AirBridgeTV.apk",
                    };
                    await ServeFileAsync(stream, apkItem, headers, method == "HEAD");
                    return;
                }

                if (seg.Length < 2 || seg[0] != "m" ||
                    !_items.TryGetValue(seg[1], out var item))
                {
                    await WriteStatusAsync(stream, 404, "Not Found");
                    return;
                }

                if (item.Pipe != null) await ServePipeAsync(stream, item, method == "HEAD");
                else await ServeFileAsync(stream, item, headers, method == "HEAD");
            }
            catch (IOException) { }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex) { Debug.WriteLine(ex.Message); }
        }
    }

    static async Task<string> ReadHeadAsync(NetworkStream s)
    {
        var buf = new List<byte>(2048);
        var one = new byte[1];
        while (buf.Count < 16384)
        {
            int n;
            try { n = await s.ReadAsync(one.AsMemory(0, 1)); }
            catch { return null; }
            if (n <= 0) return null;
            buf.Add(one[0]);
            if (buf.Count >= 4 &&
                buf[^1] == 10 && buf[^2] == 13 && buf[^3] == 10 && buf[^4] == 13)
                break;
        }
        return Encoding.ASCII.GetString(buf.ToArray());
    }

    static async Task WriteStatusAsync(NetworkStream s, int code, string reason)
    {
        var text = $"HTTP/1.1 {code} {reason}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
        await s.WriteAsync(Encoding.ASCII.GetBytes(text));
    }

    static string Features(string mime) =>
        $"DLNA.ORG_OP=01;DLNA.ORG_CI=0;DLNA.ORG_FLAGS=01700000000000000000000000000000";

    async Task ServeFileAsync(NetworkStream s, MediaItem it,
                              Dictionary<string, string> headers, bool head)
    {
        var fi = new FileInfo(it.FilePath);
        long total = fi.Length;
        long start = 0, end = total - 1;
        bool partial = false;

        if (headers.TryGetValue("Range", out var range))
        {
            var m = System.Text.RegularExpressions.Regex.Match(range, @"bytes=(\d*)-(\d*)");
            if (m.Success)
            {
                if (m.Groups[1].Value.Length > 0)
                {
                    start = long.Parse(m.Groups[1].Value);
                    end = m.Groups[2].Value.Length > 0 ? long.Parse(m.Groups[2].Value) : total - 1;
                }
                else if (m.Groups[2].Value.Length > 0)
                {
                    start = Math.Max(0, total - long.Parse(m.Groups[2].Value));
                }
                start = Math.Clamp(start, 0, Math.Max(0, total - 1));
                end = Math.Clamp(end, 0, total - 1);
                partial = true;
            }
        }

        long length = Math.Max(0, end - start + 1);
        var sb = new StringBuilder();
        sb.Append(partial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
        sb.Append($"Content-Type: {it.Mime}\r\n");
        sb.Append($"Content-Length: {length}\r\n");
        if (partial) sb.Append($"Content-Range: bytes {start}-{end}/{total}\r\n");
        if (it.Kind == "file") sb.Append($"Content-Disposition: attachment; filename=\"{it.Title}\"\r\n");
        sb.Append($"Accept-Ranges: bytes\r\n");
        sb.Append($"contentFeatures.dlna.org: {Features(it.Mime)}\r\n");
        sb.Append($"transferMode.dlna.org: {(it.Kind == "image" ? "Interactive" : "Streaming")}\r\n");
        sb.Append("Connection: close\r\n\r\n");
        await s.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()));

        if (head) return;

        await using var fs = new FileStream(it.FilePath, FileMode.Open,
            FileAccess.Read, FileShare.ReadWrite, 128 * 1024, useAsync: true);
        fs.Seek(start, SeekOrigin.Begin);
        var buf = new byte[128 * 1024];
        long left = length;
        while (left > 0)
        {
            int want = (int)Math.Min(buf.Length, left);
            int n = await fs.ReadAsync(buf.AsMemory(0, want));
            if (n <= 0) break;
            await s.WriteAsync(buf.AsMemory(0, n));
            left -= n;
            Interlocked.Add(ref _bytes, n);
        }
        Interlocked.Increment(ref _requests);
    }

    async Task ServePipeAsync(NetworkStream s, MediaItem it, bool head)
    {
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 200 OK\r\n");
        sb.Append($"Content-Type: {it.Mime}\r\n");
        sb.Append($"contentFeatures.dlna.org: DLNA.ORG_OP=01;DLNA.ORG_CI=1;" +
                  "DLNA.ORG_FLAGS=01700000000000000000000000000000\r\n");
        sb.Append("transferMode.dlna.org: Streaming\r\n");
        sb.Append("Accept-Ranges: none\r\n");
        sb.Append("Connection: close\r\n\r\n");
        await s.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()));
        if (head) return;

        // 直播流只服务一个客户端；电视重连时把旧连接踢掉，否则两路读会互相截断字节
        var prev = it.Live;
        it.Live = s;
        if (prev != null) { try { prev.Close(); } catch { } }

        var stdout = it.Pipe.StandardOutput.BaseStream;

        if (it.Prime != null && it.Prime.Length > 0)
        {
            try { await s.WriteAsync(it.Prime); } catch { }
            it.Prime = null;
        }

        var buf = new byte[64 * 1024];
        while (true)
        {
            int n;
            try { n = await stdout.ReadAsync(buf); }
            catch { break; }
            if (n <= 0) break;
            await s.WriteAsync(buf.AsMemory(0, n));
            Interlocked.Add(ref _bytes, n);
        }
        if (ReferenceEquals(it.Live, s)) it.Live = null;
        Interlocked.Increment(ref _requests);
    }
}
