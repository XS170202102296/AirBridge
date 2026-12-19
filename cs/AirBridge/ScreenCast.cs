using System.Diagnostics;

namespace AirBridge;

/// <summary>
/// 屏幕镜像。核心判断：老安卓电视真正的瓶颈是解码和网络抖动，不是"推流协议"，
/// 所以走电视自带 DLNA 播放器能吃的 MPEG-TS 直播流，电脑端只负责抓屏 + 编码。
///
/// 抓屏用 ddagrab（Desktop Duplication，GPU 侧拷贝），编码优先 h264_mf（Media Foundation，
/// 走 Intel Quick Sync 等硬件编码器）。实测在这台 Surface Pro 上：
///   gdigrab + libx264 = 5 fps，gdigrab + h264_mf = 5 fps，
///   ddagrab + libx264 = 8 fps，ddagrab + h264_mf = 23 fps。
/// 因此 ddagrab + 硬件编码是唯一能在这类低压 U 上跑顺的组合。
/// </summary>
public static class ScreenCast
{
    public static bool HwOk;     // h264_mf 可用
    public static bool DdaOk;    // ddagrab 可用
    static bool _probed;

    public static void Probe()
    {
        if (_probed) return;
        _probed = true;
        if (string.IsNullOrEmpty(Media.Ffmpeg)) return;
        DdaOk = TryRun(new[] { "-f", "lavfi", "-i", "ddagrab=0", "-t", "0.3", "-f", "null", "-" }, 2500);
        HwOk = TryRun(new[] { "-f", "lavfi", "-i", "testsrc=size=320x240:rate=5", "-t", "0.4",
                              "-c:v", "h264_mf", "-b:v", "600k", "-f", "null", "-" }, 2500);
        Log.W($"probe ddagrab={DdaOk} h264_mf={HwOk}");
    }

    static bool TryRun(string[] args, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo(Media.Ffmpeg)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-nostdin" }) psi.ArgumentList.Add(a);
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p == null) return false;
            p.StandardError.ReadToEnd();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return false; }
            return p.ExitCode == 0;
        }
        catch (Exception e) { Log.W("probe err " + e.Message); return false; }
    }

    /// <summary>进程启动后是否还活着（用来判断这组编码参数能不能跑）。</summary>
    public static async Task<bool> AliveAsync(Process p, int ms)
    {
        try
        {
            var t = Task.Delay(ms);
            while (!t.IsCompleted)
            {
                if (p.HasExited) return false;
                await Task.Delay(60);
            }
            return !p.HasExited;
        }
        catch { return false; }
    }

    /// <summary>等第一段 TS 数据。读到才算真的在工作——只判断“进程还活着”会被 DDA 授权失败骗过去。</summary>
    public static async Task<byte[]> FirstChunkAsync(Process p, int timeoutMs)
    {
        try
        {
            var buf = new byte[16384];
            var read = p.StandardOutput.BaseStream.ReadAsync(buf, 0, buf.Length);
            var done = await Task.WhenAny(read, Task.Delay(timeoutMs));
            if (done != read) return null;
            int n = await read;
            if (n <= 0) return null;
            var r = new byte[n];
            Array.Copy(buf, r, n);
            return r;
        }
        catch { return null; }
    }

    /// <summary>按画质档位给出采集参数。
    /// 帧率只是"最多要这么多"：实时采集下 CPU 跟不上会自然掉帧，掉帧不累积延迟，
    /// 所以把目标定高、让机器自己决定实际帧率，比钉死一个数字更跟手。
    /// 实测本机 720p60 在静态/轻动态场景能跑满，全屏视频约 45–55，游戏约 30–40。</summary>
    public static (int W, int H, int Fps, int Kbps) Profile(string quality)
    {
        return quality switch
        {
            "low" => (960, 540, 30, 1800),      // 省资源（老档位）
            "hp" => (1280, 720, 45, 4500),      // 清晰：720p 高帧率
            "ll" => (1280, 720, 30, 3000),      // 低延迟：编码队列几乎不积压
            "high" => (1920, 1080, 30, 5000),   // 实验：本机只能跑到 15 fps 左右
            "30" => (1280, 720, 30, 3000),      // 老档位名，保持兼容
            _ => (960, 540, 60, 2500),          // 流畅（默认）：这台机器上 fps/CPU 最划算
        };
    }

    /// <summary>给界面用的一句话档位说明。</summary>
    public static string ProfileText(string quality)
    {
        var (w, h, fps, kbps) = Profile(quality);
        return $"{w}×{h} · {fps}fps · {kbps / 1000.0:0.#} Mbps";
    }

    /// <summary>编码器参数（两条输出路线共用）。</summary>
    public static List<string> Encoder(int fps, int kbps, bool hw)
    {
        if (hw)
        {
            // h264_mf 在这台机器上走的是微软的软件 MFT（-hw_encoding 1 会 format negotiation failed），
            // 但它比 libx264 快得多。display_remoting/ld_vbr 实测更慢，用默认参数最快。
            return new List<string>
            {
                "-c:v", "h264_mf", "-b:v", $"{kbps}k", "-g", fps.ToString(),
            };
        }
        return new List<string>
        {
            "-c:v", "libx264", "-preset", "ultrafast", "-tune", "zerolatency",
            "-profile:v", "baseline", "-level", "3.1", "-pix_fmt", "yuv420p",
            "-b:v", $"{kbps}k", "-maxrate", $"{kbps}k", "-bufsize", $"{kbps}k",
            "-g", fps.ToString(), "-keyint_min", fps.ToString(), "-sc_threshold", "0",
            "-x264-params", "sync-lookahead=0:rc-lookahead=0:sliced-threads=0",
        };
    }

    /// <summary>裸 H.264 输出（RTP 通道用）。注意：不能有音频，也不能有容器头。
    /// testSource=true 时用合成画面，不碰桌面——锁屏/安全桌面下任何抓屏都会失败，
    /// 这个开关让链路自检不被环境影响。</summary>
    public static List<string> ArgsRaw(int w, int h, int fps, int kbps, bool hw, bool dda, bool testSource = false)
    {
        var l = new List<string> { Media.Ffmpeg, "-hide_banner", "-loglevel", "error", "-nostdin" };

        if (testSource)
        {
            // -re 让合成源按实时节奏产出，否则 ffmpeg 会以几百 fps 空转，测不出真实码率
            l.AddRange(new[] { "-re", "-f", "lavfi", "-i", $"testsrc2=size={w}x{h}:rate={fps}" });
        }
        else if (dda)
        {
            // dup_frames 保持默认（1）。实测设 0 并不能省 CPU：DXGI 桌面复制是轮询式的，
            // 画面不动也要每 16 ms 抓一次、下载一次、比对一次，只是不把重复帧吐出来。
            // 结果是帧率掉到 13fps、滚动变卡，而 CPU 仍然是 130%。想要静止时真正零开销，
            // 必须换成事件驱动的捕获（Windows.Graphics.Capture），那是另一套管线的事。
            l.AddRange(new[] { "-f", "lavfi", "-i", $"ddagrab=0:framerate={fps}:draw_mouse=1" });
            l.AddRange(new[] { "-vf", $"hwdownload,format=bgra,scale={w}:{h}" });
        }
        else
        {
            l.AddRange(new[] { "-f", "gdigrab", "-framerate", fps.ToString(),
                               "-draw_mouse", "1", "-i", "desktop" });
            l.AddRange(new[] { "-vf", $"scale={w}:{h}" });
        }

        l.AddRange(Encoder(fps, kbps, hw && !testSource));
        // 必须强制插入 AUD：h264_mf 自带，libx264 默认不带。没有访问单元分隔符，
        // 接收端就无法判定一帧到哪里结束，RTP 分帧和硬解都会出错。
        l.AddRange(new[] { "-bsf:v", "h264_metadata=aud=insert",
                           "-flush_packets", "1", "-f", "h264", "pipe:1" });
        return l;
    }

    public static List<string> Args(int w, int h, int fps, int kbps, bool hw, bool dda)
    {
        var l = new List<string> { Media.Ffmpeg, "-hide_banner", "-loglevel", "error", "-nostdin" };

        if (dda)
        {
            l.AddRange(new[] { "-f", "lavfi", "-i", $"ddagrab=0:framerate={fps}:draw_mouse=1" });
            l.AddRange(new[] { "-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo" });
            l.AddRange(new[] { "-vf", $"hwdownload,format=bgra,scale={w}:{h}" });
        }
        else
        {
            l.AddRange(new[] { "-f", "gdigrab", "-framerate", fps.ToString(),
                               "-draw_mouse", "1", "-i", "desktop" });
            l.AddRange(new[] { "-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo" });
            l.AddRange(new[] { "-vf", $"scale={w}:{h}" });
        }

        if (hw)
        {
            l.AddRange(new[] { "-c:v", "h264_mf", "-b:v", $"{kbps}k", "-g", fps.ToString() });
        }
        else
        {
            // 没有硬件编码器时退到软件编码：baseline + zerolatency，牺牲画质换帧率
            l.AddRange(new[] { "-c:v", "libx264", "-preset", "ultrafast", "-tune", "zerolatency",
                "-profile:v", "baseline", "-level", "3.1", "-pix_fmt", "yuv420p",
                "-b:v", $"{kbps}k", "-maxrate", $"{kbps}k", "-bufsize", $"{kbps * 2}k",
                "-g", fps.ToString(), "-keyint_min", fps.ToString(), "-sc_threshold", "0" });
        }

        // 静音音轨是为了兼容：不少老播放器遇到纯视频 TS 会一直等音频、反复暂停
        l.AddRange(new[] { "-c:a", "aac", "-b:a", "96k", "-ac", "2",
            "-mpegts_flags", "+resend_headers", "-flush_packets", "1",
            "-muxdelay", "0", "-muxpreload", "0",
            "-f", "mpegts", "pipe:1" });
        return l;
    }
}
