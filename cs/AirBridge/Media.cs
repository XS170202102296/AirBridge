using System.Diagnostics;
using System.Text.Json;

namespace AirBridge;

public sealed class MediaInfo
{
    public double Duration;
    public string VCodec = "";
    public string ACodec = "";
    public int Width;
    public int Height;
    public bool AudioOnly;
    public bool Probed;
}

public sealed class Plan
{
    public string Action = "direct";   // direct | remux | transcode | relay
    public string Mime = "video/mp4";
    public List<string> Args = new();
    public string Note = "";
}

public static class Media
{
    static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        [".mp4"] = "video/mp4", [".m4v"] = "video/mp4", [".ts"] = "video/mp2t",
        [".mkv"] = "video/x-matroska", [".avi"] = "video/x-msvideo",
        [".mov"] = "video/quicktime", [".wmv"] = "video/x-ms-wmv",
        [".flv"] = "video/x-flv", [".webm"] = "video/webm",
        [".rmvb"] = "video/vnd.rn-realvideo", [".rm"] = "application/vnd.rn-realmedia",
        [".mpg"] = "video/mpeg", [".mpeg"] = "video/mpeg", [".3gp"] = "video/3gpp",
        [".mp3"] = "audio/mpeg", [".m4a"] = "audio/mp4", [".aac"] = "audio/aac",
        [".flac"] = "audio/flac", [".wav"] = "audio/wav", [".wma"] = "audio/x-ms-wma",
        [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".png"] = "image/png",
        [".gif"] = "image/gif", [".bmp"] = "image/bmp", [".webp"] = "image/webp",
    };

    public static readonly HashSet<string> VideoExt = new(StringComparer.OrdinalIgnoreCase)
    { ".mp4", ".m4v", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".ts", ".mpg",
      ".mpeg", ".webm", ".rmvb", ".rm", ".3gp" };

    public static readonly HashSet<string> AudioExt = new(StringComparer.OrdinalIgnoreCase)
    { ".mp3", ".m4a", ".aac", ".flac", ".wav", ".ogg", ".wma" };

    public static readonly HashSet<string> ImageExt = new(StringComparer.OrdinalIgnoreCase)
    { ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp" };

    static readonly HashSet<string> VideoOk = new(StringComparer.OrdinalIgnoreCase) { "h264" };
    static readonly HashSet<string> AudioOk = new(StringComparer.OrdinalIgnoreCase) { "aac", "mp3" };
    static readonly HashSet<string> ContainerOk = new(StringComparer.OrdinalIgnoreCase)
    { ".mp4", ".m4v", ".ts", ".mpg", ".mpeg" };

    public static string MimeOf(string path) =>
        Map.TryGetValue(Path.GetExtension(path), out var m) ? m : "application/octet-stream";

    public static string KindOf(string path)
    {
        var m = MimeOf(path);
        if (m.StartsWith("video")) return "video";
        if (m.StartsWith("audio")) return "audio";
        if (m.StartsWith("image")) return "image";
        return "video";
    }

    // ---------------------------------------------------------------- ffmpeg
    public static string Ffmpeg { get; private set; }
    public static string Ffprobe { get; private set; }
    public static string ApkPath { get; private set; }

    public static void Locate()
    {
        var bases = new List<string>
        {
            AppContext.BaseDirectory,
            Path.Combine(AppContext.BaseDirectory, "bin"),
            Directory.GetCurrentDirectory(),
            Path.Combine(Directory.GetCurrentDirectory(), "bin"),
        };

        // 开发时程序在 bin\Release\net8.0-*\win-x64 深处，往上找几级也能命中工程里的 bin
        var up = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 5 && up?.Parent != null; i++)
        {
            up = up.Parent;
            bases.Add(up.FullName);
            bases.Add(Path.Combine(up.FullName, "bin"));
        }
        foreach (var b in bases)
        {
            foreach (var rel in new[] { @"tv\AirBridgeTV.apk", @"dist\tv\AirBridgeTV.apk", "AirBridgeTV.apk" })
            {
                try
                {
                    var a = Path.Combine(b, rel);
                    if (ApkPath == null && File.Exists(a)) ApkPath = a;
                }
                catch { }
            }
            var f = Path.Combine(b, "ffmpeg.exe");
            if (File.Exists(f))
            {
                Ffmpeg = f;
                var p = Path.Combine(b, "ffprobe.exe");
                if (File.Exists(p)) Ffprobe = p;
                break;
            }
        }
        if (Ffmpeg != null) return;
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var f = Path.Combine(dir.Trim(), "ffmpeg.exe");
                if (File.Exists(f))
                {
                    Ffmpeg = f;
                    var p = Path.Combine(dir.Trim(), "ffprobe.exe");
                    if (File.Exists(p)) Ffprobe = p;
                    return;
                }
            }
            catch { }
        }
    }

    // ---------------------------------------------------------------- 探测
    public static MediaInfo Probe(string path)
    {
        var info = new MediaInfo();
        if (!string.IsNullOrEmpty(Ffprobe))
        {
            try
            {
                var psi = new ProcessStartInfo(Ffprobe)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                foreach (var a in new[] { "-v", "quiet", "-print_format", "json",
                                          "-show_format", "-show_streams", path })
                    psi.ArgumentList.Add(a);
                using var p = Process.Start(psi);
                var json = p.StandardOutput.ReadToEnd();
                p.WaitForExit(8000);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (root.TryGetProperty("format", out var fmt))
                {
                    if (fmt.TryGetProperty("duration", out var d) &&
                        double.TryParse(d.GetString(), out var dv)) info.Duration = dv;
                }
                if (root.TryGetProperty("streams", out var streams))
                {
                    foreach (var st in streams.EnumerateArray())
                    {
                        var type = st.TryGetProperty("codec_type", out var t) ? t.GetString() : "";
                        var codec = st.TryGetProperty("codec_name", out var c) ? c.GetString() : "";
                        if (type == "video")
                        {
                            info.VCodec = codec ?? "";
                            if (st.TryGetProperty("width", out var w)) info.Width = w.GetInt32();
                            if (st.TryGetProperty("height", out var h)) info.Height = h.GetInt32();
                        }
                        else if (type == "audio")
                        {
                            info.ACodec = codec ?? "";
                        }
                    }
                }
                info.AudioOnly = string.IsNullOrEmpty(info.VCodec);
                info.Probed = true;
                return info;
            }
            catch { }
        }

        // 只有 ffmpeg、没有 ffprobe 时，用 ffmpeg -i 的输出兜底（够判断容器/编码/分辨率）
        if (!string.IsNullOrEmpty(Ffmpeg))
        {
            try
            {
                var psi = new ProcessStartInfo(Ffmpeg)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                foreach (var a in new[] { "-hide_banner", "-i", path })
                    psi.ArgumentList.Add(a);
                using var p = Process.Start(psi);
                var err = p.StandardError.ReadToEnd();
                p.WaitForExit(8000);
                var info2 = ParseFfmpegInfo(err);
                if (info2.Probed) return info2;
            }
            catch { }
        }

        // 没有 ffprobe 时，做 MP4 头嗅探
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".mp4" or ".m4v" or ".mov")
        {
            try
            {
                using var fs = File.OpenRead(path);
                var buf = new byte[262144];
                int n = fs.Read(buf, 0, buf.Length);
                var text = System.Text.Encoding.ASCII.GetString(buf, 0, n);
                if (text.Contains("ftyp"))
                {
                    info.Probed = true;
                    info.VCodec = text.Contains("avc1") || text.Contains("avc3") ? "h264"
                        : (text.Contains("hvc1") || text.Contains("hev1") ? "hevc" : "");
                    info.ACodec = text.Contains("mp4a") || text.Contains("esds") ? "aac" : "";
                }
            }
            catch { }
        }
        return info;
    }

    // ---------------------------------------------------------------- 决策
    /// <summary>
    /// 扫 MP4 顶层 box，判断 moov 是否排在 mdat 之后。
    /// 安卓 4.4 的 MediaPlayer 遇到 moov 后置的 HTTP MP4，往往要把整个文件拉完才出画面。
    /// </summary>
    public static bool MoovAtEnd(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (fi.Length < 16) return false;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                                          FileShare.ReadWrite, 1, false);
            var head = new byte[16];
            long pos = 0, moovPos = -1, mdatPos = -1;
            int guard = 0;
            while (pos + 8 <= fi.Length && guard++ < 256)
            {
                fs.Seek(pos, SeekOrigin.Begin);
                if (fs.Read(head, 0, 8) < 8) break;
                long size = ((long)head[0] << 24) | ((long)head[1] << 16)
                          | ((long)head[2] << 8) | head[3];
                var type = System.Text.Encoding.ASCII.GetString(head, 4, 4);
                int hdr = 8;
                if (size == 1)
                {
                    if (fs.Read(head, 8, 8) < 8) break;
                    size = 0;
                    for (int i = 8; i < 16; i++) size = (size << 8) | head[i];
                    hdr = 16;
                }
                else if (size == 0) size = fi.Length - pos;
                if (size < hdr || pos + size > fi.Length + 1) break;

                if (type == "moov") { moovPos = pos; if (mdatPos >= 0) break; }
                else if (type == "mdat") { mdatPos = pos; if (moovPos >= 0) break; }
                pos += size;
            }
            return moovPos > mdatPos && mdatPos >= 0;
        }
        catch { return false; }
    }

    static MediaInfo ParseFfmpegInfo(string err)
    {
        var info = new MediaInfo();
        if (string.IsNullOrEmpty(err)) return info;

        var mDur = System.Text.RegularExpressions.Regex.Match(err, @"Duration:\s*(\d+):(\d+):(\d+)\.(\d+)");
        if (mDur.Success)
        {
            int h = int.Parse(mDur.Groups[1].Value);
            int mi = int.Parse(mDur.Groups[2].Value);
            int s = int.Parse(mDur.Groups[3].Value);
            info.Duration = h * 3600 + mi * 60 + s;
            info.Probed = true;
        }

        var mV = System.Text.RegularExpressions.Regex.Match(err,
            @"Stream #\d+:\d+.*?Video:\s*([a-z0-9_]+).*?(\d{2,5})x(\d{2,5})");
        if (mV.Success)
        {
            info.VCodec = mV.Groups[1].Value.ToLowerInvariant();
            info.Width = int.Parse(mV.Groups[2].Value);
            info.Height = int.Parse(mV.Groups[3].Value);
            info.Probed = true;
        }

        var mA = System.Text.RegularExpressions.Regex.Match(err,
            @"Stream #\d+:\d+.*?Audio:\s*([a-z0-9_]+)");
        if (mA.Success)
        {
            info.ACodec = mA.Groups[1].Value.ToLowerInvariant();
            info.Probed = true;
        }

        if (string.IsNullOrEmpty(info.VCodec) && info.Probed) info.AudioOnly = true;
        return info;
    }

    static List<string> Base(string src, params string[] extra)
    {
        var l = new List<string> { Ffmpeg, "-hide_banner", "-loglevel", "error", "-nostdin", "-i", src };
        l.AddRange(extra);
        return l;
    }

    public static Plan PlanLocal(string path, MediaInfo info, string quality)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();

        if (info.AudioOnly || AudioExt.Contains(ext))
        {
            string mime = info.ACodec == "aac" ? "audio/mp4" : "audio/mpeg";
            return new Plan { Action = "direct", Mime = mime, Note = "音频直出" };
        }

        bool vOk = string.IsNullOrEmpty(info.VCodec) || VideoOk.Contains(info.VCodec);
        bool aOk = string.IsNullOrEmpty(info.ACodec) || AudioOk.Contains(info.ACodec);
        bool cOk = ContainerOk.Contains(ext);
        bool sizeOk = Math.Max(info.Width, info.Height) <= 1920;

        if (vOk && aOk && cOk && sizeOk)
        {
            // moov 在尾部的 MP4：老电视会一直拖到文件结束才出画面，先重排成秒开版
            if (ext is ".mp4" or ".m4v" or ".mov"
                && !string.IsNullOrEmpty(Ffmpeg) && MoovAtEnd(path))
            {
                return new Plan
                {
                    Action = "remux", Mime = "video/mp4",
                    Args = Base(path, "-map", "0:v:0", "-map", "0:a:0?",
                        "-c", "copy",
                        "-movflags", "frag_keyframe+empty_moov+default_base_moof",
                        "-f", "mp4", "pipe:1"),
                    Note = "moov 在尾部，重排为秒开 MP4（不重编码）",
                };
            }
            return new Plan
            {
                Action = "direct",
                Mime = ext is ".mp4" or ".m4v" ? "video/mp4" : "video/mp2t",
                Note = "原样直出（电视直接解码）",
            };
        }

        if (string.IsNullOrEmpty(Ffmpeg))
            return new Plan { Action = "direct", Mime = "video/mp4", Note = "缺 ffmpeg，可能播不了" };

        if (vOk && sizeOk)
        {
            if (aOk)
            {
                return new Plan
                {
                    Action = "remux", Mime = "video/mp4",
                    Args = Base(path, "-map", "0:v:0", "-map", "0:a:0?",
                        "-c", "copy",
                        "-movflags", "frag_keyframe+empty_moov+default_base_moof",
                        "-f", "mp4", "pipe:1"),
                    Note = "仅换封装为 MP4（不重编码）",
                };
            }
            return new Plan
            {
                Action = "remux", Mime = "video/mp4",
                Args = Base(path, "-map", "0:v:0", "-map", "0:a:0?",
                    "-c:v", "copy", "-c:a", "aac", "-b:a", "128k", "-ac", "2",
                    "-movflags", "frag_keyframe+empty_moov+default_base_moof",
                    "-f", "mp4", "pipe:1"),
                Note = "换封装 + 音轨转 AAC（视频不重编码）",
            };
        }

        int h = Math.Max(info.Height > 0 ? info.Height : 720, 360);
        int target = quality switch
        {
            "low" => Math.Min(h, 480),
            "high" => Math.Min(h, 1080),
            _ => Math.Min(h, 720),
        };
        int crf = quality switch { "low" => 28, "high" => 23, _ => 26 };

        return new Plan
        {
            Action = "transcode", Mime = "video/mp2t",
            Args = Base(path, "-map", "0:v:0", "-map", "0:a:0?",
                "-c:v", "libx264", "-preset", "ultrafast", "-tune", "zerolatency",
                "-profile:v", "baseline", "-level", "3.1",
                "-crf", crf.ToString(), "-maxrate", "2500k", "-bufsize", "5000k",
                "-vf", $"scale=-2:{target}:flags=fast_bilinear",
                "-g", "48", "-keyint_min", "48", "-sc_threshold", "0",
                "-c:a", "aac", "-b:a", "128k", "-ac", "2", "-ar", "44100",
                "-f", "mpegts", "pipe:1"),
            Note = $"转码到 H.264 {target}p（CPU 占用较高）",
        };
    }

    public static Plan PlanHls(string url)
    {
        if (string.IsNullOrEmpty(Ffmpeg))
            return new Plan { Action = "direct", Mime = "application/vnd.apple.mpegurl",
                              Note = "缺 ffmpeg，只能把 m3u8 交给电视" };
        return new Plan
        {
            Action = "relay", Mime = "video/mp2t",
            Args = Base(url, "-map", "0:v:0", "-map", "0:a:0?",
                "-c", "copy", "-f", "mpegts", "pipe:1"),
            Note = "HLS 中继为 MPEG-TS（不重编码）",
        };
    }

    public static Plan PlanRemote(string url)
    {
        var low = url.Split('?')[0].ToLowerInvariant();
        if (low.EndsWith(".mp4") || low.EndsWith(".m4v"))
            return new Plan { Mime = "video/mp4", Note = "远程 MP4 直链" };
        if (low.EndsWith(".mp3") || low.EndsWith(".m4a") || low.EndsWith(".aac"))
            return new Plan { Mime = "audio/mpeg", Note = "远程音频直链" };
        if (low.EndsWith(".jpg") || low.EndsWith(".jpeg") || low.EndsWith(".png")
            || low.EndsWith(".gif") || low.EndsWith(".webp"))
            return new Plan { Mime = "image/jpeg", Note = "远程图片直链" };
        if (low.EndsWith(".m3u8") || low.EndsWith(".m3u"))
            return new Plan { Mime = "application/vnd.apple.mpegurl", Note = "m3u8 直链" };
        return new Plan { Mime = "video/mp4", Note = "按 MP4 处理" };
    }
}
