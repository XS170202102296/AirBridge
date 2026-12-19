using System.Diagnostics;
using System.Net;

namespace AirBridge;

/// <summary>
/// 系统声音回传。原生模块用 WASAPI loopback 抓"正在播放的声音"（不是麦克风），
/// 转成 16 bit 立体声 PCM，按小块带 QPC 时间戳吐到 stdout；这里读出来打成 RTP 走 5005。
///
/// 时间戳对齐思路：视频的时间戳是"这一帧到达发送端的时刻"，音频是"这段声音被采集的时刻"，
/// 两者差着编码队列 + 编码耗时的量。所以音频时间戳统一加一个 lead（= 队列帧数/帧率 + 编码耗时），
/// 到电视端两路时间戳就是同一根时间轴上的量，按时间戳排期播放即可同步，
/// 也就不用给不同画质档位各写一套固定延迟。
/// </summary>
public sealed class AudioMirror : IDisposable
{
    public const int Port = 5005;
    public const int PtPcm = 97;
    public const int PtConfig = 98;   // 8 字节：u32 采样率 / u16 声道 / u16 位深
    public const int PtSilence = 99;  // 4 字节：u32 帧数

    readonly string _exe;
    readonly DateTime _clockStart;
    readonly Func<double> _leadMs;

    Process _proc;
    Thread _thread;
    RtpSender _rtp;
    volatile bool _run;

    public int SampleRate { get; private set; } = 48000;
    public int Channels { get; private set; } = 2;
    public long Packets => _rtp?.Packets ?? 0;
    public long Bytes => _rtp?.PayloadBytes ?? 0;
    public long DropPackets => _rtp?.DropPackets ?? 0;
    public long PcmChunks { get; private set; }
    public long SilentChunks { get; private set; }
    public long Frames { get; private set; }
    public string Error { get; private set; } = "";
    public bool Running => _run && _proc != null && !_proc.HasExited;

    DateTime _startAt = DateTime.UtcNow;
    DateTime _lastStat = DateTime.UtcNow;
    long _lastChunks, _lastFrames;
    public double Kbps => Bytes * 8.0 / Math.Max(0.5, (DateTime.UtcNow - _startAt).TotalSeconds) / 1000.0;

    public AudioMirror(string nativeExe, DateTime clockStart, Func<double> leadMs)
    {
        _exe = nativeExe;
        _clockStart = clockStart;
        _leadMs = leadMs;
    }

    public void Start(IPAddress dst)
    {
        if (_exe == null || !System.IO.File.Exists(_exe)) { Error = "找不到原生模块"; return; }

        // QPC 与墙上时钟的对应关系：只在启动时取一次，之后纯算术，不再读系统时间。
        long qpcBase = Stopwatch.GetTimestamp();
        DateTime utcBase = DateTime.UtcNow;
        double freq = Stopwatch.Frequency;

        _rtp = new RtpSender(dst, Port, 50, PtPcm, 0x41424345);   // "ABCE"
        _startAt = DateTime.UtcNow;
        var psi = new ProcessStartInfo(_exe, "--audio --seconds 0 --chunk-ms 20 --prio high")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = System.IO.Path.GetDirectoryName(_exe) ?? ".",
        };

        try
        {
            _proc = Process.Start(psi);
            if (_proc == null) { Error = "音频进程没起来"; return; }
            ChildJob.Attach(_proc);
        }
        catch (Exception e) { Error = e.Message; return; }

        _proc.ErrorDataReceived += (_, ev) =>
        {
            var line = ev.Data;
            if (string.IsNullOrEmpty(line)) return;
            Log.W("[audio] " + line);
            int i = line.IndexOf("Hz ch=", StringComparison.Ordinal);
            if (i > 0 && line.StartsWith("[native] AUDIO READY", StringComparison.Ordinal))
            {
                int sp = line.LastIndexOf(' ', i);
                if (sp > 0 && int.TryParse(line.Substring(sp + 1, i - sp - 1), out int rate) && rate >= 8000)
                    SampleRate = rate;
            }
        };
        _proc.BeginErrorReadLine();

        _run = true;
        _thread = new Thread(() => Loop(qpcBase, utcBase, freq))
        {
            IsBackground = true,
            Name = "audio-tx",
            Priority = ThreadPriority.AboveNormal,
        };
        _thread.Start();
        Log.W("audio start -> " + dst + ":" + Port);
    }

    void Loop(long qpcBase, DateTime utcBase, double freq)
    {
        var stdout = _proc.StandardOutput.BaseStream;
        var hdr = new byte[12];
        var payload = new byte[4096];
        int sinceConfig = 0;
        // 2.3 的"正常方案"：WASAPI 每 10ms 吐一块（1920B），把相邻两块攒成 20ms（3840B）再发；
        // 每块均分成 4 个 960B 的普通 RTP 包（同一时间戳、首包带 Marker 位），不再追加 XOR 校验包。
        // 1.54 Mbps / 200 包每秒（2.2 是 2.04 Mbps / 250 包每秒）。丢一个包只丢 5ms，电视端补零，
        // 不会触发整块重同步，也不存在校验包丢失后分片被 25ms 超时拆得七零八落的问题。
        var pcmAcc = new byte[8192];
        int accLen = 0;
        int accTarget = SampleRate / 50 * 2 * Math.Max(1, Channels);   // 20ms 的字节数（48k 立体声 = 3840）
        int partBytes = accTarget / 4;                                // 每块固定 4 个等长包（960）
        TimeSpan blockSpan = TimeSpan.FromMilliseconds(1000.0 * accTarget / (SampleRate * 2 * Math.Max(1, Channels)));
        TimeSpan blockTs = TimeSpan.Zero;                             // 整块的时间戳 = 第一段采集时刻 + lead

        // 不满 20ms 的尾巴也必须补零凑满一整块再发：保证音频流里每一块都严格是 4 个等长包，
        // 这样 seq 永远按 4 对齐。WASAPI 偶发不规则帧数（比如声卡抖动后一次吐 500 帧而不是 480）
        // 会让攒块时多出半块——旧写法直接把多出来的字节塞进下一块，块尺寸变成 5 包，seq 从此错位，
        // 电视端按 seq 推算的段号全乱（实测约 10 秒后每块都错位，听感就是变调/断续）。
        void FlushTail()
        {
            if (accLen <= 0) return;
            if (accLen < accTarget) Array.Clear(pcmAcc, accLen, accTarget - accLen);
            _rtp.SetTimestamp(blockTs);
            _rtp.SendPcmBlock(pcmAcc, accTarget, partBytes);
            accLen = 0;
        }

        try
        {
            while (_run)
            {
                if (!ReadFull(stdout, hdr, 12)) break;
                int type = hdr[0];
                int len = hdr[2] | (hdr[3] << 8);
                long qpc = BitConverter.ToInt64(hdr, 4);
                if (len < 0 || len > payload.Length) { Error = "音频包长度异常 " + len; break; }
                if (len > 0 && !ReadFull(stdout, payload, len)) break;

                double capMs = (qpc - qpcBase) * 1000.0 / freq;
                DateTime capUtc = utcBase.AddMilliseconds(capMs);
                double lead = Math.Clamp(_leadMs(), 15, 180);
                TimeSpan pktTs = TimeSpan.FromMilliseconds((capUtc - _clockStart).TotalMilliseconds + lead);

                _rtp.SetTimestamp(pktTs);

                switch (type)
                {
                    case 1:   // 格式（附带当前 lead，电视端据此决定预缓冲，画质档位换了也能对上）
                        FlushTail();
                        if (len >= 8)
                        {
                            SampleRate = BitConverter.ToInt32(payload, 0);
                            Channels = BitConverter.ToUInt16(payload, 4);
                            accTarget = Math.Max(320, SampleRate / 50 * 2 * Math.Max(1, Channels));
                            partBytes = accTarget / 4;
                            blockSpan = TimeSpan.FromMilliseconds(1000.0 * accTarget / (SampleRate * 2 * Math.Max(1, Channels)));
                            if (accTarget > pcmAcc.Length) pcmAcc = new byte[accTarget + 64];
                            _rtp.SendAs(ConfigPacket(), 10, PtConfig);
                            for (int i = 0; i < 2; i++) _rtp.SendAs(ConfigPacket(), 10, PtConfig);
                            sinceConfig = 0;
                        }
                        break;

                    case 2:   // PCM
                        if (len > 0)
                        {
                            // 立体声 16 bit：4 字节一帧
                            Frames += len / (Math.Max(1, Channels) * 2);
                            PcmChunks++;
                            if (accLen == 0) blockTs = pktTs;
                            int srcOff = 0;
                            while (srcOff < len)
                            {
                                int take = Math.Min(accTarget - accLen, len - srcOff);
                                Buffer.BlockCopy(payload, srcOff, pcmAcc, accLen, take);
                                accLen += take;
                                srcOff += take;
                                if (accLen == accTarget)
                                {
                                    _rtp.SetTimestamp(blockTs);
                                    _rtp.SendPcmBlock(pcmAcc, accTarget, partBytes);   // 恒定整块、恒定 4 包
                                    accLen = 0;
                                    blockTs += blockSpan;
                                }
                            }
                        }
                        break;

                    case 3:   // 静音：只发帧数，电视端补零，省带宽也保住播放时钟
                        FlushTail();
                        if (len >= 4)
                        {
                            var s = new byte[4];
                            Buffer.BlockCopy(payload, 0, s, 0, 4);
                            _rtp.SendAs(s, 4, PtSilence);
                            Frames += BitConverter.ToUInt32(payload, 0);
                            SilentChunks++;
                        }
                        break;
                }

                if (++sinceConfig >= 100)   // 每 2 秒补一次格式，电视中途接入也能出声
                {
                    _rtp.SendAs(ConfigPacket(), 10, PtConfig);
                    sinceConfig = 0;
                }

                if ((DateTime.UtcNow - _lastStat).TotalSeconds >= 2)
                {
                    double sec = (DateTime.UtcNow - _lastStat).TotalSeconds;
                    Log.W($"audio tx {PcmChunks - _lastChunks} chunks/{sec:0.0}s frames+= {Frames - _lastFrames} " +
                          $"pkts={Packets} drop={DropPackets} kbps={Kbps:0}");
                    _lastStat = DateTime.UtcNow;
                    _lastChunks = PcmChunks;
                    _lastFrames = Frames;
                }

                }
        }
        catch (Exception e)
        {
            if (_run) { Error = e.Message; Log.W("audio loop: " + e.Message); }
        }
        Log.W($"audio stop chunks={PcmChunks} silent={SilentChunks} frames={Frames} bytes={Bytes}");
    }

    /// <summary>10 字节：u32 采样率 / u16 声道 / u16 位深 / u16 lead(ms)。
    /// lead 让电视端知道视频管道现在排了多久，预缓冲照着它来，音画才不会随画质档位飘。</summary>
    byte[] ConfigPacket()
    {
        var cfg = new byte[10];
        BitConverter.GetBytes(SampleRate).CopyTo(cfg, 0);
        BitConverter.GetBytes((ushort)Channels).CopyTo(cfg, 4);
        BitConverter.GetBytes((ushort)16).CopyTo(cfg, 6);
        BitConverter.GetBytes((ushort)Math.Clamp(_leadMs(), 15, 180)).CopyTo(cfg, 8);
        return cfg;
    }

    static bool ReadFull(Stream s, byte[] buf, int count)    {
        int off = 0;
        while (off < count)
        {
            int n = s.Read(buf, off, count - off);
            if (n <= 0) return false;
            off += n;
        }
        return true;
    }

    public void Dispose()
    {
        _run = false;
        try { if (_proc != null && !_proc.HasExited) _proc.Kill(); } catch { }
        try { _thread?.Join(400); } catch { }
        try { _proc?.Dispose(); } catch { }
        _proc = null;
        _rtp?.Dispose();
    }
}
