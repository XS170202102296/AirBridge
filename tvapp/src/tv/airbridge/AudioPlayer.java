package tv.airbridge;

import android.media.AudioFormat;
import android.media.AudioManager;
import android.media.AudioTrack;
import android.util.Log;

import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetSocketAddress;
import java.util.ArrayDeque;
import java.util.Arrays;

/**
 * 接收电脑端 5005 端口推来的 PCM（RTP/PT 97），用 AudioTrack 边收边放。
 *
 * 2.0（对应电脑端 2.3）把播放方式改回"正常方案"——去掉 1.8/1.9 里两种会制造断音的机制：
 *
 *  1) 不再按"墙上时钟估算水位 → 低于 60ms 就补一段静音拉到 121ms"。
 *     旧逻辑在电视 CPU 忙（视频硬解抢核）导致播放线程晚醒、或 Wi-Fi 抖动 60–120ms 时会误判
 *     "缓冲见底"，往正在播放的声音里硬插 60–120ms 静音，听感就是不断断一下再断一下。
 *     现在：启动时一次性预灌 lead 静音作为缓冲垫，之后来一块写一块（阻塞写，AudioTrack 缓冲
 *     自己调节节奏）；真的断流了就让 AudioTrack 自然放空——没有数据就是静音，数据来了接着放，
 *     绝不额外插静音、绝不因为"估算"而丢块。只在积压真的超过 (lead+350ms) 时才丢块防延迟膨胀。
 *  2) 不再用 XOR 校验包（PT=100）。校验方案要求攒齐同一块的分片再等校验包，校验包一丢就靠
 *     25ms 超时把分片"按现有顺序"拼接，块边界和块长度都可能错位；而且音频总带宽 2.04 Mbps
 *     比纯 PCM 高 33%。现在电脑端发纯 PCM：20ms 一块（3840B）拆成 4 个 960B 等长包，同一时间戳、
 *     首包带 Marker 位。这里按 seq 相对块起点推算每个包属于哪一块的第几段：
 *     收齐 4 段立刻入队；缺哪段就那一段补零（5ms），其余照常；旧包/重复包直接忽略；
 *     没有校验包、没有超时拼接、没有块错位。
 *
 * 音画同步仍用原来的办法：电脑端给每块 PCM 打的是"采集起点 + 视频管道排队延迟(lead)"的时间戳，
 * 电视端启动时先灌 (lead + 35ms 出画延迟) 的静音再开播，把声音整体推迟到画面之后。
 */
public class AudioPlayer implements Runnable {

    static final String TAG = "AirBridgeAudio";
    public static final int PORT = 5005;

    static final int PT_PCM = 97;
    static final int PT_CONFIG = 98;
    static final int PT_SILENCE = 99;

    /** 预灌静音的兜底值；电脑端连上后会发 lead，按 lead + 出画延迟重算。 */
    static final int LEAD_MS = 120;
    int primeMs = LEAD_MS;
    int cfgLead;

    final Object trackLock = new Object();

    final ArrayDeque<byte[]> queue = new ArrayDeque<byte[]>();
    int queuedBytes;
    final Object lock = new Object();

    DatagramSocket sock;
    Thread rx, tx;
    volatile boolean running = true;

    AudioTrack track;
    int rate = 48000;
    int channels = 2;
    int blockBytes;                 // 一块 PCM 的字节数（20ms）
    int partBytes;                  // 每块拆 4 个包，每包字节数（48k 立体声 = 960）
    byte[] curBuf = new byte[0];    // 正在收的这一块
    int curStart = -1;              // 正在收的块的起始 seq
    int curMask;                    // 4 位：哪几段已经收到
    byte[] prevTail = new byte[0];  // APK 2.2：上一块最后 5 ms，PLC 的衰减源
    boolean fadeNext;               // APK 2.2：上一块以缺口结尾 → 本块开头 1 ms 淡入
    long curLastPcmNs;
    volatile long writtenFrames;    // 已写入 AudioTrack 的帧数
    volatile long anchorNs;         // 预灌静音写完的时刻，用来估算"已播多少"

    volatile int packets, silencePackets, resyncs;
    volatile long bytes;
    String error = "";
    volatile boolean started;

    // 统计（保持 MainActivity 的 STAT 字段可用）
    volatile int recovered;         // 2.0 起不再做校验恢复，恒为 0
    volatile int pads;              // 2.0 起不再补音，恒为 0
    volatile int fullBlocks;        // 4 段齐全的块数
    volatile int holeBlocks;        // 缺段补零的块数

    public void start() {
        running = true;
        rx = new Thread(this, "audio-rx");
        rx.setDaemon(true);
        rx.start();
        tx = new Thread(new Runnable() {
            public void run() { playLoop(); }
        }, "audio-out");
        tx.setDaemon(true);
        tx.start();
    }

    public void stop() {
        running = false;
        try { if (sock != null) sock.close(); } catch (Exception e) { }
        sock = null;
        synchronized (lock) { queue.clear(); queuedBytes = 0; lock.notifyAll(); }
        try { if (track != null) { track.pause(); track.flush(); track.release(); } } catch (Exception e) { }
        track = null;
    }

    public boolean isStarted() { return started; }
    public int packets() { return packets; }
    public int resyncs() { return resyncs; }
    public int pads() { return pads; }
    public int recovered() { return recovered; }
    public int holes() { return holeBlocks; }     // 缺段块数（STAT 的 ahole=，供电脑端 tvstat 诊断）
    public String error() { return error; }

    public String format() {
        return rate + "Hz " + (channels == 1 ? "单声道" : "立体声");
    }

    // ---------------------------------------------------------------- 收包

    public void run() {
        android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_URGENT_AUDIO);
        DatagramSocket s = null;
        try {
            s = new DatagramSocket(null);
            s.setReuseAddress(true);
            s.setReceiveBufferSize(256 * 1024);     // 先设缓冲再 bind，避免 bind 之后被系统重置
            s.bind(new InetSocketAddress(PORT));
            s.setSoTimeout(200);
            sock = s;
            Log.i(TAG, "listening udp/" + PORT);
        } catch (Exception e) {
            error = "音频端口占用 " + e.getMessage();
            Log.e(TAG, "bind failed " + e);
            return;
        }

        byte[] buf = new byte[2048];
        DatagramPacket p = new DatagramPacket(buf, buf.length);

        while (running) {
            try {
                p.setLength(buf.length);
                s.receive(p);
            } catch (java.net.SocketTimeoutException te) {
                flushCurIfStale();
                continue;
            } catch (Exception e) {
                if (!running) break;
                continue;
            }
            try { parse(buf, p.getLength()); } catch (Exception e) { Log.w(TAG, "parse " + e); }
            flushCurIfStale();
        }
        try { s.close(); } catch (Exception e) { }
    }

    void parse(byte[] b, int len) {
        if (len < 13) return;
        if ((b[0] & 0xFF) >> 6 != 2) return;

        int cc = b[0] & 0x0F;
        boolean hasExt = (b[1] & 0x10) != 0;
        int hdr = 12 + cc * 4;
        if (hasExt) {
            if (hdr + 4 > len) return;
            hdr += 4 + (((b[hdr + 2] & 0xFF) << 8 | (b[hdr + 3] & 0xFF)) * 4);
        }
        if (hdr >= len) return;

        int pt = b[1] & 0x7F;
        int seq = ((b[2] & 0xFF) << 8) | (b[3] & 0xFF);
        bytes += len;

        if (pt == PT_CONFIG) {
            // 注意：电脑端每 2 秒补发一次格式，不能在收到格式时动正在收的 PCM 块
            //（1.9 在这里 flush 分片环，格式包刚好落在块中间时会把一块拆成两半）。
            if (len - hdr >= 8) {
                int r = (b[hdr] & 0xFF) | ((b[hdr + 1] & 0xFF) << 8)
                        | ((b[hdr + 2] & 0xFF) << 16) | ((b[hdr + 3] & 0xFF) << 24);
                int ch = (b[hdr + 4] & 0xFF) | ((b[hdr + 5] & 0xFF) << 8);
                if (len - hdr >= 10) {
                    int lead = (b[hdr + 8] & 0xFF) | ((b[hdr + 9] & 0xFF) << 8);
                    if (lead > 0) {
                        cfgLead = lead;
                        // 声音按到达节奏写，要等"视频在电脑端排队的时间(lead) + 这台电视出画延迟"，
                        // 才能和画面同一刻出来（出画延迟按 35ms 估）。
                        primeMs = Math.max(60, Math.min(220, lead + 35));
                    }
                }
                if (r >= 8000 && r <= 48000 && (ch == 1 || ch == 2)) {
                    if (r != rate || ch != channels || track == null) {
                        rate = r;
                        channels = ch;
                        rebuild();
                    }
                }
            }
            return;
        }

        if (pt == PT_SILENCE) {
            finishPendingBlock();
            if (len - hdr >= 4) {
                int frames = (b[hdr] & 0xFF) | ((b[hdr + 1] & 0xFF) << 8)
                        | ((b[hdr + 2] & 0xFF) << 16) | ((b[hdr + 3] & 0xFF) << 24);
                silencePackets++;
                enqueueSilence(frames);
            }
            return;
        }

        if (pt == PT_PCM) {
            int n = len - hdr;
            if (n <= 0) return;
            packets++;
            handlePcm(seq, b, hdr, n);
        }
    }

    // ---------------------------------------------------------------- PCM 块重组（纯 seq 推算）

    static int seqDist(int seq, int from) { return (seq - from) & 0xFFFF; }

    /**
     * 电脑端发送规则：每块 4 个等长包，seq 连续；块内第 i 段位于块起点 + i；下一块起点 = 本块 + 4。
     * 所以只要知道当前块起点，任何到达的包都能算出它属于哪一块、哪一段：
     *   d = seq - curStart；
     *   d >= 32768  → 比当前块旧（已处理过）→ 丢弃；
     *   d >= 4      → 说明当前块已经收不齐或已结束：把当前块收尾入队，块起点按 4 的整数倍跳到新块；
     *   d % 4       → 段号。写入固定偏移，缺段保持 0。
     * 4 段齐全立即入队；缺段也要等下一块第一包到来或 60ms 超时才入队（缺的那 5ms 是 0）。
     */
    void handlePcm(int seq, byte[] b, int hdr, int n) {
        if (blockBytes <= 0 || partBytes <= 0) return;
        if (curStart < 0) curStart = seq;
        int d = seqDist(seq, curStart);
        if (d >= 32768) return;                          // 旧包/重复包（属于已经收完的块）
        if (d >= 4) {
            // 当前块没凑齐就等到了后面块的包：只把当前块（缺段补零）入队，不要动 curStart，
            // 然后按块号一次跳到新块（curStart += blocks*4）。注意不能先调 finishPendingBlock
            // （它会 +4）再按旧 d 加 blocks*4——那会多跳一整块，把下一块拆散。
            if (curMask != 0) emitCurBlock();
            int blocks = d / 4;
            curStart = (curStart + blocks * 4) & 0xFFFF;
            d -= blocks * 4;                             // 0..3
        }
        int off = d * partBytes;
        int lim = Math.min(n, blockBytes - off);
        if (lim > 0) System.arraycopy(b, hdr, curBuf, off, lim);
        curMask |= (1 << d);
        curLastPcmNs = System.nanoTime();
        if (curMask == 15) {
            emitCurBlock();
            curStart = (curStart + 4) & 0xFFFF;
        }
    }

    /** 当前块没凑齐就被打断了（60ms 超时 / 静音包 / 切换格式）：把已收到的段（缺段补零）入队，保留时间轴。 */
    void finishPendingBlock() {
        if (curMask == 0) return;
        emitCurBlock();
        curStart = (curStart + 4) & 0xFFFF;
    }

    void emitCurBlock() {
        if (blockBytes <= 0) { curMask = 0; return; }
        byte[] out = new byte[blockBytes];
        System.arraycopy(curBuf, 0, out, 0, blockBytes);
        if (curMask == 15) fullBlocks++; else holeBlocks++;
        // APK 2.2：5 ms 丢包隐藏 —— 缺段用紧邻前段线性衰减填、缺口后首个有效段开头 1 ms 淡入。
        // 4 段齐全且无跨块缺口时 concealBlock 不改任何字节（与旧版输出逐字节相同），
        // 只多 4 次位测试；只有真的丢包才走衰减计算（480 次乘加，微秒级）。不发包、不等待、不加延迟。
        fadeNext = Plc.concealBlock(out, blockBytes, partBytes, curMask, channels, prevTail, fadeNext);
        if (prevTail.length == partBytes && partBytes > 0 && blockBytes >= partBytes) {
            System.arraycopy(out, blockBytes - partBytes, prevTail, 0, partBytes);
        }
        curMask = 0;
        Arrays.fill(curBuf, (byte) 0);
        enqueue(out);
    }

    void flushCurIfStale() {
        if (curMask != 0 && curLastPcmNs != 0 && System.nanoTime() - curLastPcmNs >= 60000000L) {
            finishPendingBlock();
        }
    }

    void enqueue(byte[] d) {
        synchronized (lock) {
            // 上限 600ms：积压再多说明网络突发或播放卡了，丢最旧的，避免延迟越滚越大
            int cap = rate / 1000 * 4 * channels / 2 * 600;
            queue.addLast(d);
            queuedBytes += d.length;
            while (queuedBytes > cap && !queue.isEmpty()) {
                byte[] old = queue.removeFirst();
                queuedBytes -= old.length;
                resyncs++;
            }
            lock.notifyAll();
        }
    }

    void enqueueSilence(int frames) {
        int per = rate / 50;                 // 20ms 一块
        int left = frames;
        while (left > 0) {
            int n = Math.min(per, left);
            enqueue(new byte[n * 2 * channels]);
            left -= n;
        }
    }

    // ---------------------------------------------------------------- 播放

    void rebuild() {
        synchronized (trackLock) {
            closeTrackLocked();
            blockBytes = Math.max(rate / 50 * 2 * channels, 4);
            partBytes = (blockBytes + 3) / 4;
            curBuf = new byte[blockBytes];
            prevTail = new byte[partBytes];
            fadeNext = false;
            curMask = 0;
            curStart = -1;
            curLastPcmNs = 0;

            int chMask = channels == 1 ? AudioFormat.CHANNEL_OUT_MONO : AudioFormat.CHANNEL_OUT_STEREO;
            int min = AudioTrack.getMinBufferSize(rate, chMask, AudioFormat.ENCODING_PCM_16BIT);
            if (min <= 0) min = rate / 5 * 2 * channels;
            // 内部 400ms 缓冲：只是给突发数据留余量，正常只占用预灌的那 120ms，不会额外加延迟
            int buf = Math.max(min * 3, rate * 400 / 1000 * 2 * channels);
            try {
                track = new AudioTrack(AudioManager.STREAM_MUSIC, rate, chMask,
                        AudioFormat.ENCODING_PCM_16BIT, buf, AudioTrack.MODE_STREAM);
                track.play();
                writtenFrames = 0;
                anchorNs = 0;
                started = true;
                Log.i(TAG, "track " + rate + "Hz ch=" + channels + " buf=" + buf + " block=" + blockBytes + " part=" + partBytes);
            } catch (Exception e) {
                error = "AudioTrack 打不开 " + e.getMessage();
                Log.e(TAG, "track failed " + e);
                track = null;
                return;
            }

            // 预灌 lead 的静音：音频整体落在画面之后一点，抵消电脑端编码队列的延迟；
            // 同时这 100 多毫秒就是吸收 Wi-Fi / 解码抖动的缓冲垫，之后不再动态补音。
            int frames = rate * primeMs / 1000;
            int left = frames;
            try {
                while (left > 0) {
                    int n = Math.min(left, rate / 50);
                    track.write(new byte[n * 2 * channels], 0, n * 2 * channels);
                    left -= n;
                }
                writtenFrames = frames;
                anchorNs = System.nanoTime();
            } catch (Exception e) { }
        }
    }

    void closeTrack() {
        synchronized (trackLock) { closeTrackLocked(); }
    }

    void closeTrackLocked() {
        started = false;
        try { if (track != null) { track.pause(); track.flush(); track.release(); } } catch (Exception e) { }
        track = null;
        synchronized (lock) { queue.clear(); queuedBytes = 0; }
    }

    void playLoop() {
        android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_URGENT_AUDIO);
        while (running) {
            byte[] d;
            synchronized (lock) {
                while (running && queue.isEmpty()) {
                    try { lock.wait(200); } catch (InterruptedException e) { }
                }
                if (!running) return;
                d = queue.pollFirst();
                if (d != null) queuedBytes -= d.length;
            }
            if (d == null) continue;

            synchronized (trackLock) {
                AudioTrack t = track;
                if (t == null) continue;
                try {
                    if (anchorNs == 0) anchorNs = System.nanoTime();

                    // 只在积压明显超过缓冲垫 + 350ms 时丢块（时钟漂移/长时间突发才会发生）。
                    // 水位低时什么都不做：AudioTrack 放空了就自然静音，数据来了继续写，
                    // 绝不往声音里插静音（旧版断断续续的根源）。
                    int queued = queuedFrames();
                    if (queued > (primeMs + 350) * rate / 1000) {
                        resyncs++;
                        continue;
                    }

                    int off = 0;
                    while (off < d.length && running) {
                        int n = t.write(d, off, d.length - off);   // 阻塞写：缓冲满时由 AudioTrack 自己节流
                        if (n <= 0) break;
                        off += n;
                    }
                    if (off > 0) writtenFrames += off / (2 * channels);
                } catch (Exception e) {
                    error = "写入失败 " + e.getMessage();
                    try { Thread.sleep(50); } catch (InterruptedException ie) { }
                }
            }
        }
    }

    /** 已写入但还没播出去的帧数（纯墙上时钟估算，不再碰 AudioTrack.getTimestamp 等 4.4 上不可靠的接口）。 */
    int queuedFrames() {
        if (anchorNs == 0) return 0;
        long played = (System.nanoTime() - anchorNs) * (long) rate / 1000000000L;
        if (played > writtenFrames) played = writtenFrames;
        if (played < 0) played = 0;
        return (int) (writtenFrames - played);
    }

    public int bufferMs() {
        int ch = channels < 1 ? 1 : channels;
        return queuedFrames() * 1000 / (rate == 0 ? 48000 : rate);
    }
}