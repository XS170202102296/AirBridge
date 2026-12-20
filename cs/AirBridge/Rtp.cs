using System.Net;
using System.Net.Sockets;

namespace AirBridge;

/// <summary>
/// 控制消息的协议代号与能力位（2.5 起；与电视端 tv.airbridge.Proto 一一对应）。
/// 只追加、不改旧消息前缀：老版本 APK / 电脑端都是 startsWith 或 key=value 容错，多出的 " pv=2 cap=0x.." 会被忽略；
/// 收到没有 pv 的对端按 pv=1（2.4 及以前）处理，行为不变。协商不占握手 RTT。
/// </summary>
public static class Proto
{
    public const int V = 2;                              // 线协议基线：2 = 2.3+/APK 2.0+ 的 RTP 与控制格式
    public const int CapVideoNack = 1 << 0;              // 视频重排窗 + NACK 重传
    public const int CapKeyframe = 1 << 1;               // 收到 KEYFRAME 后立刻插 IDR
    public const int CapAudioPcm20 = 1 << 2;             // 音频 = 20 ms 纯 PCM 块均分 4 个等长包（PT 97/98/99）
    public const int CapStat = 1 << 3;                   // 每秒回 STAT / 解析 STAT
    public const int CapAudioPlc = 1 << 4;               // 电视端 5 ms 丢包隐藏（衰减 + 淡入）
    public const int CapAbr = 1 << 5;                    // 电脑端自适应码率
    public const int PcCaps = CapVideoNack | CapKeyframe | CapAudioPcm20 | CapStat | CapAbr;
    public const int TvCapsAll = CapVideoNack | CapKeyframe | CapAudioPcm20 | CapStat | CapAudioPlc;
}

/// <summary>
/// 把 ffmpeg 吐出的 Annex-B 字节流切成一个个 NAL 单元。
/// 必须是流式的：pipe 的读边界和 NAL 边界毫无关系，一个 NAL 可能横跨两次 Read。
/// </summary>
public sealed class NalSplitter
{
    byte[] _buf = new byte[1 << 16];
    int _len;

    // AUD 归并用：h264_mf 自带访问单元分隔符，我们又用 bsf 插了一个，
    // 不定长流里就会出现 AUD,AUD,IDR 这样的双分隔符。若原样转发，接收端会把它
    // 当成两个空帧，帧计数翻倍、时间戳步长翻倍、播放速度只有一半。
    // 规则：自上一个 AUD 起还没出现过任何 slice，就认为这个 AUD 是重复的，丢掉。
    bool _sawVcl;
    bool _anyAud;

    public List<byte[]> Feed(byte[] src, int count)
    {
        var result = new List<byte[]>(8);
        if (_len + count > _buf.Length)
        {
            int cap = _buf.Length;
            while (cap < _len + count) cap <<= 1;
            Array.Resize(ref _buf, cap);
        }
        Buffer.BlockCopy(src, 0, _buf, _len, count);
        _len += count;

        int pos = 0;
        while (true)
        {
            int sc = FindStartCode(pos);
            if (sc < 0) break;

            // 跳过 3 或 4 字节起始码（四字节时 sc 指向中间那两个 00 01，于是开头还剩一个 0）
            int start = sc + 3;
            while (start < _len && _buf[start] == 0) start++;

            int next = FindStartCode(start);
            if (next < 0) { pos = sc; break; }   // 尾部不完整，留着等下次

            int end = next;
            while (end > start && _buf[end - 1] == 0) end--;   // 去掉 trailing zero

            if (end > start)
            {
                int type = _buf[start] & 0x1F;
                bool skip = false;
                if (type == 9)
                {
                    if (_anyAud && !_sawVcl) skip = true;   // 重复的 AUD
                    else { _anyAud = true; _sawVcl = false; }
                }
                else if (type >= 1 && type <= 5) _sawVcl = true;

                if (!skip)
                {
                    var nal = new byte[end - start];
                    Buffer.BlockCopy(_buf, start, nal, 0, nal.Length);
                    result.Add(nal);
                }
            }
            pos = next;
        }

        if (pos > 0)
        {
            int remain = _len - pos;
            if (remain > 0) Buffer.BlockCopy(_buf, pos, _buf, 0, remain);
            _len = remain;
        }
        return result;
    }

    int FindStartCode(int from)
    {
        for (int i = from; i + 2 < _len; i++)
            if (_buf[i] == 0 && _buf[i + 1] == 0 && _buf[i + 2] == 1) return i;
        return -1;
    }
}

/// <summary>
/// 极简 RTP 打包器（RFC 6184），PT=96，只为局域网单播服务。
/// 不用 ffmpeg 的 -f rtp，因为它无法保证每个 IDR 前重发 SPS/PPS ——
/// 而丢一个包就黑屏到下一个关键帧，这是老电视上最常见的"卡住不动"。
/// </summary>
public sealed class RtpSender : IDisposable
{
    readonly UdpClient _udp = new();
    readonly IPEndPoint _dst;
    readonly int _fps;
    readonly int _pt;
    readonly uint _ssrc;
    const int MTU = 1200;
    const int HistorySize = 1024;             // 约 3–4 秒的视频包，够重传用
    const int HistoryMask = HistorySize - 1;
    readonly object _txLock = new object();
    readonly byte[][] _hist = new byte[HistorySize][];
    readonly int[] _histSeq = new int[HistorySize];
    readonly long[] _histAt = new long[HistorySize];
    ushort _seq;
    uint _ts;

    public int Packets { get; private set; }
    public long PayloadBytes { get; private set; }
    public long DropPackets { get; private set; }
    public long Retransmitted { get; private set; }
    public long RetransmitRequested { get; private set; }
    public const int PtFec = 100;             // 音频奇偶校验包（PCM 块内单包丢失可无损恢复）

    /// <summary>视频默认 PT=96 / SSRC "ABCD"；音频用 97 / "ABCE"，端口也不同，互不干扰。</summary>
    public RtpSender(IPAddress dst, int port, int fps, int pt = 96, uint ssrc = 0x41424344)
    {
        _dst = new IPEndPoint(dst, port);
        _fps = Math.Max(1, fps);
        _pt = pt;
        _ssrc = ssrc;
        try { _udp.Client.SendBufferSize = 1 << 20; } catch { }
    }

    /// <summary>按真实采集时刻推进时间戳（90000Hz）。事件驱动采集下帧间隔不均匀，
    /// 用固定 fps 累加会让电视端的音画/播放节奏漂移，干脆用墙上时钟。</summary>
    public void SetTimestamp(TimeSpan sinceStart)
    {
        long ticks = (long)(sinceStart.TotalSeconds * 90000.0);
        _ts = unchecked((uint)ticks);
    }

    /// <summary>进入下一帧：时间戳前进一个帧间隔（没有真实时钟时的退路）。</summary>
    public void NextFrame() => _ts += (uint)(90000 / _fps);

    public void SendNal(byte[] nal)
    {
        if (nal == null || nal.Length == 0) return;

        if (nal.Length <= MTU) { Send(nal); return; }

        // FU-A 分片
        byte indicator = (byte)((nal[0] & 0xE0) | 28);
        int type = nal[0] & 0x1F;
        int off = 1;
        while (off < nal.Length)
        {
            int n = Math.Min(MTU, nal.Length - off);
            bool last = off + n >= nal.Length;
            var frag = new byte[2 + n];
            frag[0] = indicator;
            frag[1] = (byte)((off == 1 ? 0x80 : 0) | (last ? 0x40 : 0) | type);
            Buffer.BlockCopy(nal, off, frag, 2, n);
            Send(frag);
            off += n;
        }
    }

    void Send(byte[] payload) => SendWith(payload, payload.Length, _pt);

    /// <summary>
    /// PCM 整块发送（2.3 起的"正常方案"，替代 2.1/2.2 的 XOR 校验包方案）：
    /// 一个 20 ms 的 PCM 块均分成 4 个等长包（48 kHz 立体声 → 960 B × 4，没有 240 B 的小尾巴），
    /// 同一块共用 RTP 时间戳（块的采集起点 + lead），第一包置 Marker 位。
    /// 不带校验包：音频带宽 1.54 Mbps（XOR 方案 2.04 Mbps，省 25%），200 包/秒。
    /// 电视端按 "seq 相对块起点推算位置" 重组，丢哪个包就那 5 ms 补零、其余不受影响，
    /// 不需要等校验包、也不存在整块延迟或校验包丢失后的乱序拼接问题。
    /// </summary>
    public void SendPcmBlock(byte[] payload, int length, int partBytes)
    {
        if (length <= 0) return;
        if (partBytes < 64) partBytes = MTU;
        int off = 0;
        bool first = true;
        while (off < length)
        {
            int n = Math.Min(partBytes, length - off);
            var slice = new byte[n];
            Buffer.BlockCopy(payload, off, slice, 0, n);
            SendWith(slice, n, _pt, first);
            off += n;
            first = false;
        }
    }

    /// <summary>按电视端 NACK 请求重发最近发过的包（原 seq、原时间戳，不做任何改动）。</summary>
    public int Resend(IReadOnlyList<int> seqs)
    {
        if (seqs == null || seqs.Count == 0) return 0;
        int sent = 0;
        long now = Environment.TickCount64;
        lock (_txLock)
        {
            for (int i = 0; i < seqs.Count && i < 96; i++)
            {
                int s = seqs[i] & 0xFFFF;
                int idx = s & HistoryMask;
                var pkt = _hist[idx];
                if (pkt == null || _histSeq[idx] != s) continue;        // 已被覆盖或从未发过
                if (now - _histAt[idx] > 2000) continue;                 // 太旧，重发也赶不上
                try { _udp.Send(pkt, pkt.Length, _dst); Retransmitted++; sent++; }
                catch { }
            }
            RetransmitRequested += seqs.Count;
        }
        return sent;
    }

    // ---- 带外小包（不占 seq、不进历史、不影响视频流）----
    // 故意不用 RTP 头（首字节是 'A'，不是 0x80 开头）：老版本 APK 只认 RTP v2，收到会静默忽略，
    // 不会把 "BYE" 当成 NAL 塞进解码器。新 APK（1.9+）在 RtpVideo 收包循环里直接识别这两个魔术串：
    //   AIRBRIDGE-KA  = 保活心跳（每 500ms 一次）：电脑还开着但画面静止时电视也能分清"没人投"和"电脑还在"
    //   AIRBRIDGE-BYE = 停止投屏：电视立刻退出镜像并关闭接收端应用；发 3 份防单包丢失
    static readonly byte[] MagicKa = BuildMagic("AIRBRIDGE-KA", 16);
    static readonly byte[] MagicBye = BuildMagic("AIRBRIDGE-BYE", 20);

    // 2.5 起 KA 尾部带 " pv=2 cap=0x2f"（协议代号 + 电脑端能力位）。
    // 老 APK（1.9–2.1）只检查首字节 'A'、长度 >= 16 与 startsWith("AIRBRIDGE-KA")，多出的字节会被忽略；
    // 新 APK 用 Proto.tokenInt 无堆分配地读出 pv/cap。BYE 保持 20 字节前缀不变。
    static readonly byte[] MagicKaV2 = System.Text.Encoding.ASCII.GetBytes(
        $"AIRBRIDGE-KA pv={Proto.V} cap=0x{Proto.PcCaps:x}");

    static byte[] BuildMagic(string text, int size)
    {
        var b = new byte[size];
        System.Text.Encoding.ASCII.GetBytes(text, 0, Math.Min(text.Length, size), b, 0);
        return b;
    }

    void SendMagic(byte[] b)
    {
        lock (_txLock)
        {
            try { _udp.Send(b, b.Length, _dst); } catch { }
        }
    }

    public void SendKeepAlive() => SendMagic(MagicKaV2);

    public void SendBye()
    {
        for (int i = 0; i < 3; i++) SendMagic(MagicBye);
    }

    /// <summary>带指定负载类型发送（98 = 音频格式，99 = 静音标记）。
    /// 关键：**不占用音频流的 seq**（复用当前 seq 值、不发历史）。2.3 起 PCM 块按"每 4 个连续 seq 一块"
    /// 组织，格式包每 2 秒发一次、静音包随时会插进来，如果它们也消耗 seq，块边界每隔 2 秒就被挤歪 1 格，
    /// 电视端按 seq 推算段号就会错位（实测表现为每 2 秒后 marker 与段号错开）。所以这两类包走旁路。</summary>
    public void SendAs(byte[] payload, int length, int pt)
    {
        var pkt = new byte[12 + length];
        lock (_txLock)
        {
            pkt[0] = 0x80;
            pkt[1] = (byte)pt;
            pkt[2] = (byte)(_seq >> 8);
            pkt[3] = (byte)_seq;
            pkt[4] = (byte)(_ts >> 24);
            pkt[5] = (byte)(_ts >> 16);
            pkt[6] = (byte)(_ts >> 8);
            pkt[7] = (byte)_ts;
            pkt[8] = (byte)(_ssrc >> 24); pkt[9] = (byte)(_ssrc >> 16);
            pkt[10] = (byte)(_ssrc >> 8); pkt[11] = (byte)_ssrc;
            Buffer.BlockCopy(payload, 0, pkt, 12, length);
            try { _udp.Send(pkt, pkt.Length, _dst); Packets++; PayloadBytes += length; }
            catch (System.Net.Sockets.SocketException)
            {
                try { System.Threading.Thread.Sleep(1); _udp.Send(pkt, pkt.Length, _dst); Packets++; PayloadBytes += length; }
                catch { DropPackets++; }
            }
            catch { DropPackets++; }
        }
    }

    void SendWith(byte[] payload, int length, int pt, bool marker = false)
    {
        var pkt = new byte[12 + length];
        lock (_txLock)
        {
            pkt[0] = 0x80;
            pkt[1] = (byte)(pt | (marker ? 0x80 : 0));
            pkt[2] = (byte)(_seq >> 8);
            pkt[3] = (byte)_seq;
            pkt[4] = (byte)(_ts >> 24);
            pkt[5] = (byte)(_ts >> 16);
            pkt[6] = (byte)(_ts >> 8);
            pkt[7] = (byte)_ts;
            pkt[8] = (byte)(_ssrc >> 24); pkt[9] = (byte)(_ssrc >> 16);
            pkt[10] = (byte)(_ssrc >> 8); pkt[11] = (byte)_ssrc;
            Buffer.BlockCopy(payload, 0, pkt, 12, length);
            int idx = _seq & HistoryMask;
            _hist[idx] = pkt; _histSeq[idx] = _seq; _histAt[idx] = Environment.TickCount64;
            try { _udp.Send(pkt, pkt.Length, _dst); Packets++; PayloadBytes += length; }
            catch (System.Net.Sockets.SocketException)
            {
                // 本机发送缓冲满（对端读得慢 / 网络拥塞）时重试一次。以前这里静默吞掉异常，
                // 电视端只表现为"莫名丢一帧"，既查不到原因也分不清是发送失败还是网络丢包。
                try { System.Threading.Thread.Sleep(1); _udp.Send(pkt, pkt.Length, _dst); Packets++; PayloadBytes += length; }
                catch { DropPackets++; }
            }
            catch { DropPackets++; }
            _seq++;
        }
    }

    public void Dispose()
    {
        if (DropPackets > 0)
            Log.W($"rtp dropped packets={DropPackets} sent={Packets} bytes={PayloadBytes}");
        if (Retransmitted > 0)
            Log.W($"rtp retransmitted={Retransmitted} requested={RetransmitRequested}");
        try { _udp.Dispose(); } catch { }
    }
}
