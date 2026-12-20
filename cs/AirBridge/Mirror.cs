using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace AirBridge;

/// <summary>
/// 低延迟屏幕镜像：采集/编码 → 裸 H.264 → 自研 RTP → 电视上的 AirBridge TV 应用硬解渲染。
///
/// 采集有两条后端：
///   native —— 自研 AirBridge.Native.exe：WGC 事件驱动抓屏 + D3D11 显卡缩放转 NV12 + Media Foundation H.264。
///             画面不动时 WGC 根本不回调，空闲占用接近 0；缩放/色彩转换在 GPU 上做，CPU 只读回 NV12。
///   ffmpeg —— 兼容退路：ddagrab 抓屏 + h264_mf 编码，机器上没带原生模块时才用。
///
/// 为什么不用 DLNA/MPEG-TS：那条路的延迟由电视播放器自己的缓冲决定（实测 2~4 秒），
/// 我们控制不了。这条路的延迟只有"编码 1~2 帧 + 网络 &lt;5ms + 解码 1~2 帧"。
///
/// 为什么必须带自动重启：WGC/DD 遇到锁屏、分辨率变化、显卡驱动重置都会中断，
/// 子进程拿到错误就直接退出。不重启的话用户看到的就是画面永久卡住。
/// 重启期间电视保持最后一帧，观感是"顿一下"。
/// </summary>
public sealed class MirrorEngine : IDisposable
{
    public const int VideoPort = 5004;
    public const string SdpName = "airbridge.sdp";

    Process _proc;
    CancellationTokenSource _cts;
    RtpSender _rtp;
    Thread _pump;
    bool _hw, _dda;
    string _quality = "hp";
    public bool TestSource { get; set; }

    /// <summary>优先使用自研原生模块。找不到时自动退回 ffmpeg。</summary>
    public bool UseNative { get; set; } = true;

    /// <summary>测试用：只允许原生后端，失败就报错，不静默退回 ffmpeg。</summary>
    public bool StrictNative { get; set; }

    /// <summary>当前真正在跑的后端：native / ffmpeg。</summary>
    public string Backend { get; private set; } = "";

    public bool Running { get; private set; }
    public string Dest { get; private set; } = "";
    public string Quality => _quality;
    public int Fps { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int BitrateKbps { get; private set; }
    public long FramesTotal => _frames;
    public string Error { get; private set; } = "";
    public int Restarts => _restarts;
    public int Packets => _rtp?.Packets ?? 0;
    public long PayloadBytes => _rtp?.PayloadBytes ?? 0;
    public DateTime LastFrameAt { get; private set; }

    /// <summary>同时把系统声音投过去（WASAPI loopback → RTP 5005）。</summary>
    public bool Audio { get; set; } = true;
    public AudioMirror AudioTx { get; private set; }
    public long AudioPackets => AudioTx?.Packets ?? 0;
    public long AudioBytes => AudioTx?.Bytes ?? 0;
    public long AudioDrop => AudioTx?.DropPackets ?? 0;
    public int AudioRate => AudioTx?.SampleRate ?? 0;
    public double AudioKbps => AudioTx?.Kbps ?? 0;

    /// <summary>音频时间戳要领先采集时刻多少毫秒，才能和"到达即显示"的视频对上。
    /// 视频在管道里要排 队列帧数/帧率 再加上编码耗时，所以这个量随画质档位自己变。</summary>
    double AudioLead() => 15.0 + EncoderPending * 1000.0 / Math.Max(1, Fps) + EncodeMs;

    // 原生后端每秒上报的编码统计（用来在界面上说清楚"为什么只有 40fps"）
    public double EncodeMs { get; private set; }
    public int EncoderPending { get; private set; }
    public int SourceFps { get; private set; }

    long _frames;
    long _bytes;
    DateTime _statAt = DateTime.UtcNow;
    DateTime _clockStart = DateTime.UtcNow;
    long _statFrames, _statBytes;
    int _fpsNow, _kbpsNow;
    int _restarts;
    string _lastErr = "";
    byte[] _sps, _pps;

    public int FpsNow => _fpsNow;
    public int KbpsNow => _kbpsNow;

    /// <summary>电视端是否回了执。UDP 是单向的，没有这个就只能看到"发出去了"，
    /// 分不清"电视在放"还是"电视上根本没装应用"。</summary>
    public bool Confirmed { get; private set; }
    public string ConfirmedFrom { get; private set; } = "";
    UdpClient _ack;
    public const int AckPort = 5006;

    // ---------------------------------------------------------------- 电视端回传（5006）
    // APK 1.8 起，电视每秒回一条 STAT；丢包时发 NACK 要求重传；自愈失败时发 KEYFRAME。
    // 老 APK（1.7）只发一条 OK，这些字段保持默认值，所有新逻辑都能平滑退化。
    readonly object _ctrlLock = new object();
    long _lastKeyFrameReqAt = long.MinValue / 2;
    public int TvUnrecovered { get; private set; }   // 重排超时后真正跳过的视频包（累计）
    public int TvRecovered { get; private set; }     // 靠重传/重排补回来的视频包（累计）
    public int TvDropped { get; private set; }       // 电视解码端丢帧（累计）
    public int TvDecoded { get; private set; }       // 电视解码端已显示帧（累计）
    public int TvVideoSync { get; private set; }     // 电视端解码器“参考链断了→等 IDR 重新同步”的次数（APK 2.1+ 的 vsync）
    public int TvAudioRecovered { get; private set; }// 音频奇偶校验恢复的包（累计）
    public int TvAudioPads { get; private set; }
    public int TvAudioResync { get; private set; }
    public int TvAudioBufMs { get; private set; }
    public int TvAudioHoles { get; private set; }    // 电视端音频缺段块数（APK 2.2+ 的 ahole，判断音频是否真丢包）
    public int TvProtocol { get; private set; }      // 电视端声明的协议代号（0 = 未声明，按 pv1 兼容）
    public int TvCaps { get; private set; }          // 电视端声明的能力位（Proto.Cap*）
    public int TvRssi { get; private set; }
    public DateTime TvStatAt { get; private set; }
    public bool HasTvStats => TvStatAt != default;
    public long KeyframeRequests { get; private set; }
    public long Retransmits => _rtp?.Retransmitted ?? 0;
    public long RetransmitRequested => _rtp?.RetransmitRequested ?? 0;

    // ---------------------------------------------------------------- 自适应码率（ABR，仅原生后端）
    // 输入是电视端每秒回传的"真正没救回来的丢包数"。无丢包连续 3 秒 → 码率 +8%（最高基础×1.35），
    // 一旦出现丢包 → 立刻降到 65%–88%（最低基础×0.5）。码率通过原生模块 stdin 动态改，
    // 编码器不重启、不断流；电视端是 1.7 老 APK 时没有 STAT，码率保持基础值不变。
    int _abrBaseKbps, _abrTargetKbps, _abrLastLoss, _abrHold;
    bool _abrInit;
    DateTime _abrLastStatAt;
    public int TargetKbps => _abrTargetKbps > 0 ? _abrTargetKbps : BitrateKbps;

    /// <summary>最近一次异常中断的原因（用于界面提示，不至于黑屏没线索）。</summary>
    public string LastError => _lastErr;

    // ---------------------------------------------------------------- 原生模块定位

    static string _nativeExe;
    static bool _nativeProbed;

    /// <summary>AirBridge.Native.exe 的位置。找不到返回 null，调用方退回 ffmpeg。</summary>
    public static string NativeExe
    {
        get
        {
            if (_nativeProbed) return _nativeExe;
            _nativeProbed = true;
            var bases = new[]
            {
                AppContext.BaseDirectory,
                Path.Combine(AppContext.BaseDirectory, "bin"),
            };
            foreach (var b in bases)
            {
                try
                {
                    var p = Path.Combine(b, "AirBridge.Native.exe");
                    if (File.Exists(p)) { _nativeExe = p; break; }
                }
                catch { }
            }
            Log.W("native module = " + (_nativeExe ?? "not found"));
            return _nativeExe;
        }
    }

    /// <summary>原生模块的版本描述（文件版本，没有就返回文件名+大小）。</summary>
    public static string NativeInfo()
    {
        var p = NativeExe;
        if (p == null) return "未找到";
        try
        {
            var f = new FileInfo(p);
            return $"{f.Length / 1024} KB · {f.LastWriteTime:MM-dd HH:mm}";
        }
        catch { return "存在"; }
    }

    // ---------------------------------------------------------------- SDP

    public string Sdp()
    {
        string sps = _sps != null ? Convert.ToBase64String(_sps) : "";
        string pps = _pps != null ? Convert.ToBase64String(_pps) : "";
        return string.Join("\r\n", new[]
        {
            "v=0",
            "o=- 0 0 IN IP4 0.0.0.0",
            "s=AirBridge Screen Mirror",
            $"c=IN IP4 {(string.IsNullOrEmpty(Dest) ? "0.0.0.0" : Dest)}",
            "t=0 0",
            "a=tool:AirBridge",
            "a=type:broadcast",
            $"m=video {VideoPort} RTP/AVP 96",
            "a=rtpmap:96 H264/90000",
            $"a=fmtp:96 packetization-mode=1;profile-level-id={ProfileLevelId()};sprop-parameter-sets={sps},{pps}",
            "a=control:trackID=0",
            ""
        });
    }

    string ProfileLevelId()
    {
        if (_sps == null || _sps.Length < 4) return "42C01F";
        return Convert.ToHexString(_sps, 1, 3);
    }

    // ---------------------------------------------------------------- 生命周期

    public async Task<bool> StartAsync(string host, string quality, bool hw, bool dda)
    {
        Stop();
        Error = ""; _lastErr = "";
        LastFrameAt = default;

        if (!IPAddress.TryParse(host, out var ip))
        {
            Error = "目标 IP 无效：" + host;
            return false;
        }

        var (w, h, fps, kbps) = ScreenCast.Profile(quality);
        Width = w; Height = h; Fps = fps; BitrateKbps = kbps;
        _quality = quality;
        _hw = hw; _dda = dda;
        _sps = _pps = null;
        _frames = _bytes = 0;
        _statFrames = _statBytes = 0;
        _statAt = DateTime.UtcNow;
        _clockStart = DateTime.UtcNow;
        _fpsNow = _kbpsNow = 0;
        _restarts = 0;
        EncodeMs = 0; EncoderPending = 0; SourceFps = 0;

        _rtp = new RtpSender(ip, VideoPort, fps);
        Dest = host;
        TvUnrecovered = TvRecovered = TvDropped = TvDecoded = TvVideoSync = 0;
        TvAudioRecovered = TvAudioPads = TvAudioResync = TvAudioBufMs = TvRssi = 0;
        TvAudioHoles = TvProtocol = TvCaps = 0;
        TvStatAt = default;
        KeyframeRequests = 0;
        _lastKeyFrameReqAt = long.MinValue / 2;
        _abrBaseKbps = kbps; _abrTargetKbps = kbps; _abrLastLoss = 0; _abrHold = 0; _abrInit = false;
        _cts = new CancellationTokenSource();
        StartAckListener(_cts.Token);

        var first = await LaunchAsync();
        if (first == null)
        {
            Error = Explain(_lastErr) ?? ("采集没有输出。" + _lastErr);
            Log.W("mirror(rtp) no first chunk: " + Error);
            Cleanup();
            return false;
        }

        Running = true;
        _pump = new Thread(() => PumpLoop(first))
        {
            IsBackground = true,
            Name = "airbridge-rtp",
        };
        _pump.Start();

        // 保活心跳：每 500ms 一个带外小包（不占 seq），电视端据此区分"电脑在投、只是画面静止"和"电脑走了"。
        // 没有它，WGC 在完全静止的桌面上可能很久不产帧，电视端就不敢用超时判断断流。
        var hbToken = _cts.Token;
        _ = Task.Run(async () =>
        {
            while (!hbToken.IsCancellationRequested)
            {
                try { _rtp?.SendKeepAlive(); } catch { }
                try { await Task.Delay(500, hbToken); } catch { break; }
            }
        });

        if (Audio)
        {
            AudioMirror am = null;
            try
            {
                am = new AudioMirror(NativeExe, _clockStart, AudioLead);
                am.Start(ip);
                AudioTx = am;
            }
            catch (Exception e2)
            {
                Log.W("audio start failed: " + e2.Message);
                am?.Dispose();
            }
        }

        Log.W($"mirror(rtp) ok backend={Backend} {w}x{h}@{fps} {kbps}k → {host}:{VideoPort} audio={(Audio ? "on" : "off")}");
        return true;
    }

    void StartAckListener(CancellationToken token)
    {
        try
        {
            _ack = new UdpClient();
            _ack.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _ack.Client.Bind(new IPEndPoint(IPAddress.Any, AckPort));
        }
        catch (Exception e)
        {
            Log.W("ack bind fail " + e.Message);
            try { _ack?.Dispose(); } catch { }
            _ack = null;
            return;
        }

        Task.Run(() =>
        {
            var ep = new IPEndPoint(IPAddress.Any, 0);
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var data = _ack.Receive(ref ep);
                    if (data == null || data.Length == 0) continue;
                    var s = System.Text.Encoding.ASCII.GetString(data);
                    if (!s.StartsWith("AIRBRIDGE-TV")) continue;
                    if (!Confirmed) Log.W("mirror ack from " + ep.Address);
                    Confirmed = true;
                    ConfirmedFrom = ep.Address.ToString();
                    if (s.StartsWith("AIRBRIDGE-TV STAT", StringComparison.Ordinal))
                        ParseTvStat(s);
                    else if (s.StartsWith("AIRBRIDGE-TV OK", StringComparison.Ordinal))
                        ParseTvProto(s);      // 2.5 起 OK 尾部带 " pv=2 cap=0x.."；老 APK 不带 → 保持默认值
                    else if (s.StartsWith("AIRBRIDGE-TV NACK", StringComparison.Ordinal))
                        HandleNack(s);
                    else if (s.StartsWith("AIRBRIDGE-TV KEYFRAME", StringComparison.Ordinal))
                        RequestKeyFrame();
                }
                catch { /* 关闭时必然抛，忽略 */ }
            }
        });
    }

    static int Kv(string s, string key, int fallback)
    {
        int i = s.IndexOf(key + "=", StringComparison.Ordinal);
        if (i < 0) return fallback;
        i += key.Length + 1;
        // 2.5 起支持 0x 十六进制（cap=0x1f）；十进制路径与旧版一致。
        if (i + 1 < s.Length && s[i] == '0' && (s[i + 1] == 'x' || s[i + 1] == 'X'))
        {
            int h = i + 2, hj = h;
            while (hj < s.Length && Uri.IsHexDigit(s[hj])) hj++;
            return hj > h && int.TryParse(s.AsSpan(h, hj - h), System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out var hv) ? hv : fallback;
        }
        int j = i;
        if (j < s.Length && s[j] == '-') j++;
        while (j < s.Length && char.IsDigit(s[j])) j++;
        return j > i && int.TryParse(s.Substring(i, j - i), out var v) ? v : fallback;
    }

    /// <summary>解析电视端 OK / STAT 里的 "pv=" 与 "cap="（能力协商，只追加不破坏旧解析）。</summary>
    void ParseTvProto(string s)
    {
        int pv = Kv(s, "pv", -1);
        int cap = Kv(s, "cap", -1);
        if (pv >= 0 && pv != TvProtocol)
        {
            TvProtocol = pv;
            if (cap >= 0) TvCaps = cap;
            Log.W($"tvproto pv={pv} cap=0x{(cap >= 0 ? cap : TvCaps):x}");
        }
        else if (cap >= 0)
        {
            TvCaps = cap;
        }
    }

    int _tvLogLoss = -1, _tvLogDrop = -1, _tvLogSync = -1, _tvLogAhole = -1;
    DateTime _tvLogAt = DateTime.MinValue;

    void ParseTvStat(string s)
    {
        int loss = Kv(s, "vloss", -1), rec = Kv(s, "vrec", -1), drop = Kv(s, "vdrop", -1), dec = Kv(s, "vdec", -1);
        int vsync = Kv(s, "vsync", -1);
        if (loss >= 0) TvUnrecovered = loss;
        if (rec >= 0) TvRecovered = rec;
        if (drop >= 0) TvDropped = drop;
        if (dec >= 0) TvDecoded = dec;
        if (vsync >= 0) TvVideoSync = vsync;
        int ab = Kv(s, "abuf", -1); if (ab >= 0) TvAudioBufMs = ab;
        int ar = Kv(s, "arec", -1); if (ar >= 0) TvAudioRecovered = ar;
        int ap = Kv(s, "apad", -1); if (ap >= 0) TvAudioPads = ap;
        int asr = Kv(s, "ares", -1); if (asr >= 0) TvAudioResync = asr;
        int ah = Kv(s, "ahole", -1); if (ah >= 0) TvAudioHoles = ah;
        int rs = Kv(s, "rssi", -999); if (rs > -999) TvRssi = rs;
        ParseTvProto(s);
        TvStatAt = DateTime.UtcNow;
        if (loss >= 0) RunAbr(loss, TvStatAt);
        // 诊断：电视端丢包/解码丢帧/重新同步/音频丢块次数变化时才记一行（最多 1 行/秒），
        // 真机复测后看 %TEMP%\AirBridge.log 的 tvstat 就能区分“网络丢包”还是“电视解码跟不上”，
        // 以及音频到底有没有丢包（ahole，APK 2.2+；老 APK 为 -1）。
        if ((loss != _tvLogLoss || drop != _tvLogDrop || vsync != _tvLogSync || ah != _tvLogAhole) &&
            (TvStatAt - _tvLogAt).TotalMilliseconds >= 900)
        {
            _tvLogLoss = loss; _tvLogDrop = drop; _tvLogSync = vsync; _tvLogAhole = ah; _tvLogAt = TvStatAt;
            Log.W($"tvstat vloss={loss} vrec={rec} vdrop={drop} vdec={dec} vsync={vsync} abuf={ab} ares={asr} ahole={ah} pv={TvProtocol}");
        }
    }

    void RunAbr(int loss, DateTime now)
    {
        if (Backend != "native" || BitrateKbps <= 0) return;
        if (_abrBaseKbps <= 0) _abrBaseKbps = BitrateKbps;
        if (_abrTargetKbps <= 0) _abrTargetKbps = _abrBaseKbps;
        if (!_abrInit) { _abrInit = true; _abrLastLoss = loss; _abrLastStatAt = now; return; }
        double dt = (now - _abrLastStatAt).TotalSeconds;
        if (dt < 0.5) return;
        int dLoss = Math.Max(0, loss - _abrLastLoss);
        _abrLastLoss = loss;
        _abrLastStatAt = now;
        int floor = Math.Max(800, _abrBaseKbps / 2);
        int ceiling = Math.Max(_abrBaseKbps, Math.Min(6000, _abrBaseKbps * 135 / 100));
        double pps = Math.Max(40.0, _abrTargetKbps * 1000.0 / 8.0 / 1200.0);
        double rate = dLoss / (pps * dt);
        int target = _abrTargetKbps;
        if (dLoss >= 2 && rate > 0.004)
        {
            double cut = rate > 0.03 ? 0.65 : (rate > 0.012 ? 0.8 : 0.88);
            target = (int)Math.Max(floor, _abrTargetKbps * cut);
            _abrHold = 0;
        }
        else
        {
            _abrHold++;
            if (_abrHold >= 3 && _abrTargetKbps < ceiling)
            {
                target = (int)Math.Min(ceiling, _abrTargetKbps + Math.Max(100, _abrTargetKbps * 8 / 100));
                _abrHold = 0;
            }
        }
        if (target != _abrTargetKbps)
        {
            _abrTargetKbps = target;
            SendNativeCtrl("bitrate " + (target * 1000));
            Log.W($"abr target {target}kbps (dLoss={dLoss} dt={dt:0.0}s rate={rate * 100.0:0.00}%)");
        }
    }

    void HandleNack(string s)
    {
        if (_rtp == null) return;
        int sp = s.IndexOf(' ');
        if (sp < 0) return;
        var parts = s.Substring(sp + 1).Trim().Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries);
        var seqs = new List<int>(parts.Length);
        foreach (var p in parts)
        {
            if (int.TryParse(p, out int v) && v >= 0 && v <= 65535) seqs.Add(v);
            if (seqs.Count >= 64) break;
        }
        if (seqs.Count == 0) return;
        int sent = _rtp.Resend(seqs);
        if (sent < seqs.Count) RequestKeyFrame();   // 有的包已经太旧补不了：直接要一个关键帧
    }

    /// <summary>让原生编码器立刻插一个 IDR（电视端丢包自愈失败时用），250ms 内最多一次。</summary>
    public void RequestKeyFrame()
    {
        long now = Environment.TickCount64;
        if (now - _lastKeyFrameReqAt < 250) return;
        _lastKeyFrameReqAt = now;
        KeyframeRequests++;
        SendNativeCtrl("keyframe");
    }

    void SendNativeCtrl(string line)
    {
        lock (_ctrlLock)
        {
            try
            {
                var p = _proc;
                if (p == null || p.HasExited) return;
                p.StandardInput.WriteLine(line);
                p.StandardInput.Flush();
            }
            catch { }
        }
    }

    /// <summary>启动采集进程并等第一段真实数据。只判断进程活着会被"抓屏授权失败"骗过去。</summary>
    async Task<byte[]> LaunchAsync()
    {
        if (UseNative && !TestSource)
        {
            var exe = NativeExe;
            if (exe != null)
            {
                var c = await LaunchNativeAsync(exe);
                if (c != null) { Backend = "native"; return c; }
                if (StrictNative)
                {
                    _lastErr = "原生采集失败：" + _lastErr;
                    return null;
                }
                Log.W("native failed, falling back to ffmpeg: " + _lastErr);
            }
            else if (StrictNative)
            {
                _lastErr = "找不到 AirBridge.Native.exe";
                return null;
            }
        }

        var r = await LaunchFfmpegAsync();
        if (r != null) Backend = "ffmpeg";
        return r;
    }

    string NativeArgs()
    {
        // 多帧模式（关闭 AVLowLatencyMode）让编码器同时处理 2–3 帧，吞吐高，代价是队列里
        // 固定积压 2–3 帧（540p60 约 42 ms）。实测 720p 单帧串行编码要 45 ms，一旦关掉
        // 多帧帧率就从 30+ 掉到 19，所以 40 fps 以上仍走多帧；30fps 档队列本来就浅，用低延迟。
        // --speed 60 是关键：微软 H.264 MFT 默认按"质量优先"调度，720p 只有 20 fps 左右；
        // 调到速度优先后同一码率下能到 35–45 fps（实测，见 README 的性能章节）。
        bool multi = Fps >= 40;
        // 线程数交给 MFT 自己决定。以前按分辨率写死 2/4，实测反而是最大的性能杀手：
        // 540p60 交给 MFT 是 59.8–60.7 fps、编码 4.1 ms；写死 2 线程只有 32–36 fps、14–16 ms。
        // 720p45 同样是 45.6–45.8 fps / 6.4 ms 对 29.7 fps / 16.2 ms。
        int threads = 0;
        string a = $"--width {Width} --height {Height} --fps {Fps} --bitrate {BitrateKbps * 1000} " +
                   $"--threads {threads} --speed 60";
        return multi ? a + " --multi-frame" : a;
    }

    async Task<byte[]> LaunchNativeAsync(string exe)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardInput = true,     // 控制通道：bitrate / keyframe
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in NativeArgs().Split(' ', StringSplitOptions.RemoveEmptyEntries))
            psi.ArgumentList.Add(a);

        var err = new System.Text.StringBuilder();
        try
        {
            _proc = new Process { StartInfo = psi };
            _proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                OnNativeLine(e.Data);
                lock (err)
                {
                    err.AppendLine(e.Data);
                    if (err.Length > 4000) err.Remove(0, err.Length - 4000);
                }
            };
            _proc.Start();
            ChildJob.Attach(_proc);
            _proc.BeginErrorReadLine();
        }
        catch (Exception e)
        {
            _lastErr = "无法启动原生模块：" + e.Message;
            return null;
        }

        Log.W($"mirror(native) start {exe} {NativeArgs()}");
        var chunk = await ScreenCast.FirstChunkAsync(_proc, 8000);
        if (chunk == null)
        {
            lock (err)
            {
                var s = err.ToString().Trim();
                if (s.Length > 0) _lastErr = Shorten(s, 220);
            }
            if (_proc.HasExited) _lastErr = $"原生模块退出码 {_proc.ExitCode}。{_lastErr}";
            Log.W("mirror(native) launch failed: " + _lastErr);
            KillProc();
            return null;
        }
        return chunk;
    }

    /// <summary>解析原生模块 stderr 的 READY / stat 行，顺手记日志。</summary>
    void OnNativeLine(string line)
    {
        if (line.Contains("stat captured="))
        {
            // stat captured=58 input=58 output=57 pending=0 skipped=0 convert_ms=0.4 encode_ms=6.2
            int o = Field(line, "output="), p = Field(line, "pending=");
            int em = FieldMs(line, "encode_ms=");
            if (o >= 0) SourceFps = o;
            if (p >= 0) EncoderPending = p;
            if (em >= 0) EncodeMs = em / 10.0;
        }
        Log.W("native| " + line);
    }

    static int Field(string s, string key)
    {
        int i = s.IndexOf(key, StringComparison.Ordinal);
        if (i < 0) return -1;
        i += key.Length;
        int j = i;
        while (j < s.Length && char.IsDigit(s[j])) j++;
        return j > i && int.TryParse(s[i..j], out var v) ? v : -1;
    }

    static int FieldMs(string s, string key)
    {
        int i = s.IndexOf(key, StringComparison.Ordinal);
        if (i < 0) return -1;
        i += key.Length;
        int j = i;
        while (j < s.Length && (char.IsDigit(s[j]) || s[j] == '.')) j++;
        return j > i && double.TryParse(s[i..j], System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var v)
            ? (int)Math.Round(v * 10) : -1;
    }

    async Task<byte[]> LaunchFfmpegAsync()
    {
        var args = ScreenCast.ArgsRaw(Width, Height, Fps, BitrateKbps, _hw, _dda, TestSource);
        Log.W("mirror(ffmpeg) start " + string.Join(' ', args));

        var psi = new ProcessStartInfo(args[0])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        for (int i = 1; i < args.Count; i++) psi.ArgumentList.Add(args[i]);

        var err = new System.Text.StringBuilder();
        try
        {
            _proc = new Process { StartInfo = psi };
            _proc.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (err) err.AppendLine(e.Data); };
            _proc.Start();
            ChildJob.Attach(_proc);
            _proc.BeginErrorReadLine();
        }
        catch (Exception e)
        {
            _lastErr = "无法启动 ffmpeg：" + e.Message;
            return null;
        }

        var chunk = await ScreenCast.FirstChunkAsync(_proc, 6000);
        if (chunk == null)
        {
            lock (err)
            {
                var s = err.ToString().Trim();
                if (s.Length > 0) _lastErr = Shorten(s, 220);
            }
            Log.W("mirror(ffmpeg) launch failed: " + _lastErr);
            KillProc();
            return null;
        }
        return chunk;
    }

    static string Shorten(string s, int n)
    {
        s = s.Replace("\r", "").Replace("\n", " | ");
        return s.Length <= n ? s : s.Substring(0, n) + "…";
    }

    /// <summary>把底层报错翻译成能指导操作的说明。</summary>
    static string Explain(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        string s = raw.ToLowerInvariant();
        if (s.Contains("887a0026") || s.Contains("access denied") || s.Contains("access is denied")
            || s.Contains("operation not permitted") || s.Contains("failed to capture image"))
        {
            return "抓屏被系统拒绝：桌面当前不可捕获。常见原因是锁屏、远程桌面会话、" +
                   "或者显示器输出已关闭（合盖 / 关机了外接屏）。解锁并点亮屏幕后再点投屏即可。";
        }
        if (s.Contains("no such filter") || s.Contains("unknown encoder"))
            return "当前 ffmpeg 缺少 ddagrab 或 h264_mf，请换用 dist\\bin\\ffmpeg.exe。";
        if (s.Contains("0x80004005") || s.Contains("startup failed"))
            return "原生模块初始化失败（显卡/驱动不支持 WGC 或 H.264 编码器）。换「兼容」通道或检查显卡驱动。";
        return null;
    }

    void PumpLoop(byte[] first)
    {
        var splitter = new NalSplitter();
        var buf = new byte[1 << 16];

        while (!_cts.IsCancellationRequested)
        {
            try
            {
                if (first != null) { Consume(splitter, first); first = null; }
                while (!_cts.IsCancellationRequested)
                {
                    int n = _proc.StandardOutput.BaseStream.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    var c = new byte[n];
                    Array.Copy(buf, c, n);
                    Consume(splitter, c);
                }
            }
            catch (Exception e) { if (!_cts.IsCancellationRequested) _lastErr = e.Message; }

            if (_cts.IsCancellationRequested) break;

            // 流意外中断（几乎都是桌面复制/WGC 掉线）：自动重来
            KillProc();
            _restarts++;
            Log.W($"mirror(rtp) stream dropped, restart #{_restarts}, last={_lastErr}");

            bool ok = false;
            for (int k = 0; k < 4 && !_cts.IsCancellationRequested; k++)
            {
                Thread.Sleep(300 + k * 500);
                var c = LaunchAsync().GetAwaiter().GetResult();
                if (c != null) { first = c; ok = true; break; }
            }
            if (!ok)
            {
                if (!_cts.IsCancellationRequested)
                {
                    Error = "采集反复失败，已停止。" + _lastErr;
                    Running = false;
                    Log.W("mirror(rtp) give up: " + Error);
                }
                break;
            }
            splitter = new NalSplitter();   // 新流从头开始，残留半截 NAL 必须丢掉
            Log.W("mirror(rtp) restarted ok");
        }
    }

    // ---------------------------------------------------------------- 打包

    void Consume(NalSplitter splitter, byte[] chunk)
    {
        foreach (var nal in splitter.Feed(chunk, chunk.Length))
        {
            switch (nal[0] & 0x1F)
            {
                case 9:            // AUD：一帧的开始
                    // 事件驱动采集帧间隔不均，时间戳按真实到达时刻推进
                    _rtp.SetTimestamp(DateTime.UtcNow - _clockStart);
                    _rtp.SendNal(nal);
                    _frames++;
                    LastFrameAt = DateTime.UtcNow;
                    break;

                case 7: _sps = nal; break;    // SPS：缓存
                case 8: _pps = nal; break;    // PPS：缓存

                case 5:            // IDR：前面补参数集，这样丢包后最多等一个帧间隔就能自愈
                    if (_sps != null) _rtp.SendNal(_sps);
                    if (_pps != null) _rtp.SendNal(_pps);
                    _rtp.SendNal(nal);
                    break;

                default: _rtp.SendNal(nal); break;
            }
            _bytes += nal.Length;
        }
        Tick();
    }

    void Tick()
    {
        var now = DateTime.UtcNow;
        var ms = (now - _statAt).TotalMilliseconds;
        if (ms < 900) return;
        _fpsNow = (int)Math.Round((_frames - _statFrames) * 1000.0 / ms);
        _kbpsNow = (int)Math.Round((_bytes - _statBytes) * 8.0 / ms);
        _statFrames = _frames;
        _statBytes = _bytes;
        _statAt = now;
    }

    void KillProc()
    {
        try
        {
            if (_proc != null && !_proc.HasExited) { _proc.Kill(true); _proc.WaitForExit(1000); }
        }
        catch { }
        try { _proc?.Dispose(); } catch { }
        _proc = null;
    }

    void Cleanup()
    {
        Running = false;
        try { _cts?.Cancel(); } catch { }
        try { _ack?.Dispose(); } catch { }
        _ack = null;
        try { _rtp?.Dispose(); } catch { }
        _rtp = null;
        try { AudioTx?.Dispose(); } catch { }
        AudioTx = null;
        KillProc();
        _cts = null;
        _pump = null;
        _fpsNow = _kbpsNow = 0;
        Confirmed = false;
        ConfirmedFrom = "";
    }

    public void Stop()
    {
        // 先告诉电视"结束了"（3 份带外 BYE，不占视频 seq）：电视收到立刻退出镜像并关掉接收端应用，
        // 不再停在最后一帧。进程被强杀/断网时电视靠 3.5 秒收不到心跳/视频/保活来自动退出。
        try { if (_cts != null) _rtp?.SendBye(); } catch { }
        if (_cts != null) { try { _cts.Cancel(); } catch { } }
        Cleanup();
    }

    public void Dispose() => Stop();
}
