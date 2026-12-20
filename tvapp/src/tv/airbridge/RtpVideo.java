package tv.airbridge;

import android.util.Log;

import java.io.ByteArrayOutputStream;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetAddress;
import java.net.InetSocketAddress;

/**
 * 接收 AirBridge 电脑端推来的 RTP/H.264 流，还原成一个个完整的 NAL 单元。
 *
 * 只用 UDP 裸收，不做 RTSP 握手——省掉的那几百毫秒在这条链路上是实打实的。
 * 端口固定 5004，SPS/PPS 由发送端在每个 IDR 前重发。
 *
 * 1.8 起加入"轻量 ARQ"（针对 Wi-Fi 偶发丢包，1.7 以前丢一个包要花屏到下一个 2 秒 IDR）：
 *  1. 小重排窗口：包按 seq 乱序到达时先放进 256 槽环形缓冲，等缺口补齐再按序解码；
 *  2. NACK：发现缺口立刻向电脑端 5006 发 "AIRBRIDGE-TV NACK seq,seq..."，电脑端从最近 1024 个
 *     包的缓存里原样重发（局域网往返只要几毫秒）；
 *  3. 超时兜底：45ms 还没补齐（最多尝试 3 次）就跳过缺口，同时发 "AIRBRIDGE-TV KEYFRAME"
 *     让电脑端编码器当场插一个 IDR，画面几十毫秒内自愈，不再傻等下一个关键帧。
 * 正常无丢包时：包按序到达直接处理，不增加任何额外延迟。
 */
public class RtpVideo implements Runnable {

    static final String TAG = "AirBridgeRtp";
    public static final int PORT = 5004;
    public static final int CTRL_PORT = 5006;

    public interface Sink {
        /** 一个完整 NAL（不含起始码，首字节是 nal header）。ts 是 RTP 90kHz 时间戳。
         *  buf[off..off+len) 只在回调期间有效（零拷贝，2.1 起）；要留存必须自己拷贝。 */
        void onNal(byte[] buf, int off, int len, long ts);

        /** 连续一段时间没有任何视频包也没有保活心跳（电脑端已退出/断线）。 */
        void onIdle();

        /** 电脑端明确发来结束投屏（带外 BYE）。 */
        void onBye();

        /** 有数据 / 没数据 的状态切换。 */
        void onActiveChanged(boolean active);
    }

    static final int WIN = 512;              // 重排窗口槽数（2 的幂，约 650KB 固定内存）
    static final int WIN_MASK = WIN - 1;
    static final int MAX_AHEAD = 448;        // 超前超过这个数才认为是大跳变（要能吞下一整个 IDR 帧 + 短暂卡顿后的突发）
    static final long REORDER_NS = 45L * 1000000L;      // 等重传的最长时间
    static final long NACK_INTERVAL_NS = 14L * 1000000L; // 两次 NACK 的最小间隔
    static final long KEYFRAME_INTERVAL_NS = 250L * 1000000L;
    static final int NACK_MAX_SEQS = 24;
    static final long IDLE_NS = 3500L * 1000000L;    // 3.5 秒没有视频包也没有保活心跳 = 电脑端走了
    static final int PT_BYE = 101;                   // 带外 BYE（AIRBRIDGE-BYE，不占 seq）
    static final int PT_KA = 102;                    // 带外保活心跳（AIRBRIDGE-KA，不占 seq）

    final Sink sink;
    DatagramSocket sock;
    DatagramSocket ctrlSock;
    volatile boolean running = true;
    Thread thread;

    volatile InetAddress lastFrom;
    volatile boolean active;
    // 对端（电脑端）的协议代号与能力位：APK 2.2 起从 5004 上的带外 KA（"AIRBRIDGE-KA pv=2 cap=0x.."）里解析。
    // peerProto == 0 表示还没收到过带 pv 的 KA → 按 pv=1（2.4 及以前）处理，行为与 APK 2.1 相同。
    volatile int peerProto;
    volatile int peerCaps;
    volatile int lostTotal;
    volatile int recoveredTotal;
    volatile int nackTotal;
    volatile int keyframeTotal;
    volatile long bytesTotal;
    volatile long lastDataAt;

    // ---- 重排缓冲（只在接收线程里访问）----
    final byte[][] slotBuf = new byte[WIN][1500];
    final int[] slotLen = new int[WIN];
    final int[] slotSeq = new int[WIN];
    final boolean[] slotUsed = new boolean[WIN];
    int buffered;
    int expected = -1;             // 下一个要按序处理的 seq
    long gapDeadlineNs;            // != 0 表示正在等某个缺口
    long lastNackNs;
    long lastKeyframeNs;
    long lastAcceptNs;
    int staleStreak;
    boolean waitingKey;            // 缺口跳过/大跳变之后：参考帧已经断了，丢到下一个 IDR 为止，绝不把花屏（残影）喂给解码器

    /** 带可直读内部数组的 ByteArrayOutputStream：FU-A 拼完直接交给 AvcDecoder 拷贝，不再 toByteArray() 多分配一次。 */
    static final class FuBuf extends ByteArrayOutputStream {
        FuBuf(int n) { super(n); }
        byte[] raw() { return buf; }
    }
    final FuBuf fuBuf = new FuBuf(64 * 1024);
    int fuExpectedSeq = -1;
    int fuType;

    public RtpVideo(Sink sink) {
        this.sink = sink;
    }

    public void start() {
        running = true;
        thread = new Thread(this, "rtp-rx");
        thread.setDaemon(true);
        thread.start();
    }

    public void stop() {
        running = false;
        try { if (sock != null) sock.close(); } catch (Exception e) { }
        try { if (ctrlSock != null) ctrlSock.close(); } catch (Exception e) { }
        sock = null;
        ctrlSock = null;
    }

    public boolean isActive() { return active; }
    public int lost() { return lostTotal; }              // 重排超时后真正跳过的包数
    public int recovered() { return recoveredTotal; }    // 靠重传/重排按序补回来的包数
    public int nacks() { return nackTotal; }
    public int keyframes() { return keyframeTotal; }
    public long bytes() { return bytesTotal; }

    /** 最近一个数据包来自哪里（用来回执 / NACK / 状态回传）。 */
    public InetAddress remoteAddress() { return lastFrom; }

    /** 对端电脑端的协议代号（0 = 未声明 / 老电脑端）。 */
    public int peerProtocol() { return peerProto; }
    /** 对端电脑端声明的能力位（Proto.CAP_*；未声明时为 0）。 */
    public int peerCaps() { return peerCaps; }

    public long lastAnyAt;                // 最近一次收到任何东西（视频包 / 保活心跳）

    long idleMs() {
        return lastAnyAt == 0 ? Long.MAX_VALUE : System.currentTimeMillis() - lastAnyAt;
    }

    /** 给 MainActivity 回传 STAT 用：复用同一条控制 socket，不额外开线程/端口。 */
    public void sendControl(String msg) {
        InetAddress to = lastFrom;
        DatagramSocket cs = ctrlSock;
        if (to == null || cs == null) return;
        try {
            byte[] b = msg.getBytes("UTF-8");
            cs.send(new DatagramPacket(b, b.length, to, CTRL_PORT));
        } catch (Exception e) { }
    }

    /** 解码端参考链断了（丢帧/切换 Surface 等）：立刻要电脑端插一个 IDR。
     *  与缺口自愈共用 250ms 限频，避免解码器真跟不上时把关键帧请求打成风暴。 */
    public void requestKeyFrameNow() { requestKeyFrame(System.nanoTime()); }

    static boolean startsWith(byte[] b, int len, String s) {
        if (len < s.length()) return false;
        for (int i = 0; i < s.length(); i++) if ((b[i] & 0xFF) != s.charAt(i)) return false;
        return true;
    }

    @Override
    public void run() {
        DatagramSocket s = null;
        try {
            s = new DatagramSocket(null);
            s.setReuseAddress(true);
            s.bind(new InetSocketAddress(PORT));
            s.setReceiveBufferSize(512 * 1024);
            s.setSoTimeout(50);
            sock = s;
            try {
                ctrlSock = new DatagramSocket();
            } catch (Exception ce) {
                ctrlSock = null;
                Log.w(TAG, "ctrl socket failed: " + ce);
            }
            Log.i(TAG, "listening udp/" + PORT);
        } catch (Exception e) {
            Log.e(TAG, "bind failed: " + e);
            return;
        }

        byte[] buf = new byte[2048];
        DatagramPacket p = new DatagramPacket(buf, buf.length);
        int curTimeout = 50;

        while (running) {
            long now = System.nanoTime();
            if (gapDeadlineNs != 0 && now >= gapDeadlineNs) skipGap(now);

            int want = 50;
            if (gapDeadlineNs != 0) {
                long remMs = (gapDeadlineNs - System.nanoTime()) / 1000000L;
                want = (int) Math.max(1, Math.min(10, remMs));
                if (want < 1) want = 1;
            }
            if (want != curTimeout) {
                try { s.setSoTimeout(want); curTimeout = want; } catch (Exception e) { }
            }

            try {
                p.setLength(buf.length);
                s.receive(p);
            } catch (java.net.SocketTimeoutException te) {
                // 电脑端在投时每帧都发视频包，静止桌面也有每 500ms 一次的保活心跳（AIRBRIDGE-KA），
                // 所以 3.5 秒什么都没收到 = 电脑端已经停止/退出/断网，交给 MainActivity 退出镜像。
                if (active && lastAnyAt != 0 && System.nanoTime() - lastAnyAt > IDLE_NS) {
                    active = false;
                    try { sink.onActiveChanged(false); } catch (Exception e) { }
                    try { sink.onIdle(); } catch (Exception e) { }
                }
                continue;
            } catch (Exception e) {
                if (!running) break;
                try { Thread.sleep(120); } catch (InterruptedException ie) { }
                continue;
            }

            int len = p.getLength();
            if (len < 13) continue;

            // 带外小包：首字节不是 0x80（不是 RTP v2），老版本 APK 会当成无效包忽略。
            // 新 APK 在这里先认：BYE = 立刻退镜像并退出应用；KA = 只刷新"电脑还在"的时间。
            int b0 = buf[0] & 0xFF;
            if (b0 == 'A' && len >= 16) {
                if (startsWith(buf, len, "AIRBRIDGE-BYE")) {
                    try { sink.onBye(); } catch (Exception e) { }
                    continue;
                }
                if (startsWith(buf, len, "AIRBRIDGE-KA")) {
                    // 2.5 起 KA 尾部带 " pv=2 cap=0x.."：老电脑端不带 → 保持 peerProto=0（按 pv1 兼容）；
                    // tokenInt 无堆分配，每 500ms 解析一次，开销可忽略。
                    int pv = Proto.tokenInt(buf, len, "pv");
                    int cap = Proto.tokenInt(buf, len, "cap");
                    if (pv >= 0) peerProto = pv;
                    if (cap >= 0) peerCaps = cap;
                    lastFrom = p.getAddress();
                    lastAnyAt = System.nanoTime();
                    lastDataAt = System.currentTimeMillis();
                    if (!active) {
                        active = true;
                        try { sink.onActiveChanged(true); } catch (Exception e) { }
                    }
                    continue;
                }
            }

            lastFrom = p.getAddress();
            if (!active) {
                active = true;
                lastDataAt = System.currentTimeMillis();
                lastAnyAt = System.nanoTime();
                try { sink.onActiveChanged(true); } catch (Exception e) { }
            }
            lastDataAt = System.currentTimeMillis();
            lastAnyAt = System.nanoTime();
            bytesTotal += len;

            try { onPacket(buf, len, System.nanoTime()); } catch (Exception e) { Log.w(TAG, "parse: " + e); }
        }

        try { s.close(); } catch (Exception e) { }
        try { if (ctrlSock != null) ctrlSock.close(); } catch (Exception e) { }
    }

    static int headerLen(byte[] b, int len) {
        if (len < 13) return -1;
        int b0 = b[0] & 0xFF;
        if ((b0 >> 6) != 2) return -1;              // 只认 RTP v2
        int cc = b0 & 0x0F;
        boolean hasExt = (b[1] & 0x10) != 0;
        int hdr = 12 + cc * 4;
        if (hasExt) {
            if (hdr + 4 > len) return -1;
            int extLen = ((b[hdr + 2] & 0xFF) << 8) | (b[hdr + 3] & 0xFF);
            hdr += 4 + extLen * 4;
        }
        if (hdr >= len) return -1;
        return hdr;
    }

    static int seqOf(byte[] b) { return ((b[2] & 0xFF) << 8) | (b[3] & 0xFF); }

    static long tsOf(byte[] b) {
        return ((long) (b[4] & 0xFF) << 24) | ((b[5] & 0xFF) << 16)
                | ((b[6] & 0xFF) << 8) | (b[7] & 0xFF);
    }

    void onPacket(byte[] buf, int len, long now) {
        int hdr = headerLen(buf, len);
        if (hdr < 0) return;
        int seq = seqOf(buf);
        long ts = tsOf(buf);

        if (expected < 0) {
            expected = seq;
            lastAcceptNs = now;
        }
        int diff = (seq - expected) & 0xFFFF;

        if (diff == 0) {
            staleStreak = 0;
            processPacket(buf, len, hdr, seq, ts);
            expected = (seq + 1) & 0xFFFF;
            lastAcceptNs = now;
            if (buffered > 0) drainBuffered(now);
            return;
        }

        if (diff <= MAX_AHEAD) {
            // 超前：说明 expected 附近有缺口。先放进重排窗口，立刻 NACK，等它补齐。
            storePacket(seq, buf, len);
            if (gapDeadlineNs == 0) gapDeadlineNs = now + REORDER_NS;
            requestMissing(now);
            return;
        }

        if (diff > 32768) {
            // 迟到/重复包。若已经断流一会儿（或连续收到一批"旧"包），说明电脑端重启了发送端、seq 从头计数。
            staleStreak++;
            if (now - lastAcceptNs > 1000000000L || (staleStreak >= 10 && now - lastAcceptNs > 300000000L)) {
                resetOrder(seq);
                staleStreak = 0;
                processPacket(buf, len, hdr, seq, ts);
                expected = (seq + 1) & 0xFFFF;
                lastAcceptNs = now;
                if (buffered > 0) drainBuffered(now);
            }
            return;
        }

        // 超前太多（大于窗口）：中间已经没法逐个补了。不把残缺的 P 帧喂给解码器（缺宏块的帧
// 会一直"粘"在参考帧上，表现就是拖动鼠标时屏幕上留着一个旧鼠标残影），而是直接等下一个 IDR。
        staleStreak = 0;
        lostTotal += diff;
        clearBuffered();
        fuAbort();
        waitingKey = true;
        expected = (seq + 1) & 0xFFFF;
        lastAcceptNs = now;
        requestKeyFrame(now);
    }

    void storePacket(int seq, byte[] b, int len) {
        int idx = seq & WIN_MASK;
        if (slotUsed[idx] && slotSeq[idx] == seq) return;      // 重复
        byte[] dst = slotBuf[idx];
        if (dst.length < len) { dst = new byte[len + 128]; slotBuf[idx] = dst; }
        System.arraycopy(b, 0, dst, 0, len);
        slotLen[idx] = len;
        slotSeq[idx] = seq;
        slotUsed[idx] = true;
        buffered++;
    }

    void drainBuffered(long now) {
        while (true) {
            int idx = expected & WIN_MASK;
            if (!slotUsed[idx] || slotSeq[idx] != expected) break;
            int len = slotLen[idx];
            byte[] b = slotBuf[idx];
            slotUsed[idx] = false;
            buffered--;
            int hdr = headerLen(b, len);
            int seq = expected;
            expected = (seq + 1) & 0xFFFF;
            recoveredTotal++;
            lastAcceptNs = now;
            if (hdr > 0) processPacket(b, len, hdr, seq, tsOf(b));
        }
        if (buffered == 0) {
            gapDeadlineNs = 0;
        } else {
            if (gapDeadlineNs == 0) gapDeadlineNs = now + REORDER_NS;
            requestMissing(now);
        }
    }

    /** 等不到重传了：跳到重排窗口里下一个已有的包，跳过中间缺的，并要电脑端立刻插一个关键帧。 */
    void skipGap(long now) {
        int target = -1;
        for (int d = 1; d <= MAX_AHEAD; d++) {
            int s2 = (expected + d) & 0xFFFF;
            int idx = s2 & WIN_MASK;
            if (slotUsed[idx] && slotSeq[idx] == s2) { target = d; break; }
        }
        if (target < 0) {
            // 后面没有缓存的包可跳：继续等（下一次新包到来会重新计时）
            gapDeadlineNs = 0;
            return;
        }
        lostTotal += target;
        fuAbort();
        waitingKey = true;            // 这一帧已经缺包，后面到 IDR 之前的 P 帧一律不喂解码器（防残影）
        expected = (expected + target) & 0xFFFF;
        gapDeadlineNs = 0;
        requestKeyFrame(now);
        if (buffered > 0) drainBuffered(now);
    }

    void requestMissing(long now) {
        if (now - lastNackNs < NACK_INTERVAL_NS) return;
        if (ctrlSock == null || lastFrom == null) return;
        StringBuilder sb = new StringBuilder("AIRBRIDGE-TV NACK");
        int missing = 0;
        int furthest = -1;
        for (int d = 0; d <= MAX_AHEAD; d++) {
            int s2 = (expected + d) & 0xFFFF;
            int idx = s2 & WIN_MASK;
            boolean have = slotUsed[idx] && slotSeq[idx] == s2;
            if (have) furthest = d;
        }
        if (furthest <= 0) return;
        for (int d = 0; d < furthest; d++) {
            int s2 = (expected + d) & 0xFFFF;
            int idx = s2 & WIN_MASK;
            if (slotUsed[idx] && slotSeq[idx] == s2) continue;
            sb.append(' ').append(s2);
            if (++missing >= NACK_MAX_SEQS) break;
        }
        if (missing == 0) return;
        lastNackNs = now;
        nackTotal++;
        sendControl(sb.toString());
    }

    void requestKeyFrame(long now) {
        if (now - lastKeyframeNs < KEYFRAME_INTERVAL_NS) return;
        lastKeyframeNs = now;
        keyframeTotal++;
        sendControl("AIRBRIDGE-TV KEYFRAME");
    }

    void clearBuffered() {
        for (int i = 0; i < WIN; i++) slotUsed[i] = false;
        buffered = 0;
        gapDeadlineNs = 0;
    }

    void resetOrder(int seq) {
        clearBuffered();
        fuAbort();
        waitingKey = false;
        expected = seq;
    }

    void fuAbort() {
        if (fuBuf.size() > 0) fuBuf.reset();
        fuExpectedSeq = -1;
    }

    void processPacket(byte[] b, int len, int hdr, int seq, long ts) {
        int first = b[hdr] & 0xFF;
        int type = first & 0x1F;

        if (type == 28) {                            // FU-A 分片
            if (hdr + 1 >= len) return;
            int fuHeader = b[hdr + 1] & 0xFF;
            int nalType = fuHeader & 0x1F;
            boolean startBit = (fuHeader & 0x80) != 0;
            boolean endBit = (fuHeader & 0x40) != 0;

            if (waitingKey) {
                // 等 IDR：只有"IDR 的起始分片"才放行，其余（残缺 P 帧、IDR 半截分片）全丢
                if (nalType != 5 || !startBit) return;
                waitingKey = false;
            }

            if (startBit) {
                // 上一片没收完又来了新片头 → 丢掉残片
                fuBuf.reset();
                fuType = nalType;
                fuExpectedSeq = seq;
                fuBuf.write((first & 0xE0) | nalType);   // 重建 NAL header
            } else if (fuBuf.size() == 0) {
                return;                                  // 半截（缺口被跳过），等下一个起始片
            }

            fuBuf.write(b, hdr + 2, len - hdr - 2);

            if (endBit) {
                if (fuBuf.size() > 1) emit(fuBuf.raw(), 0, fuBuf.size(), ts);
                fuBuf.reset();
                fuExpectedSeq = -1;
            }
        } else if (type >= 1 && type <= 23) {        // 单个 NAL（含 AUD/SPS/PPS/slice）
            if (type == 5) {
                waitingKey = false;              // 新 IDR 到了：从这一帧起恢复正常解码
            } else if (type == 7 || type == 8 || type == 6) {
                // 参数集 / SEI 照常放行
            } else if (waitingKey) {
                return;                          // 缺口之后的残余 P 帧/AUD：丢掉，防止把花屏喂成参考帧
            }
            emit(b, hdr, len - hdr, ts);
        }
    }

    void emit(byte[] buf, int off, int len, long ts) {
        try { sink.onNal(buf, off, len, ts); } catch (Exception e) { Log.w(TAG, "sink: " + e); }
    }
}