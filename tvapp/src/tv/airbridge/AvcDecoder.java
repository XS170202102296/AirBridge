package tv.airbridge;

import android.media.MediaCodec;
import android.media.MediaFormat;
import android.util.Log;
import android.view.Surface;

import java.nio.ByteBuffer;
import java.util.Arrays;

/**
 * 把 RTP 收到的 NAL 直接喂给硬件解码器，渲染到 SurfaceView。
 *
 * 这台电视只有 0.96 GB 内存、四核 A7 级别的 SoC，所以四件事必须做对：
 *  1. 不排队。解码器最多排 2 帧，多余的丢——宁可掉帧也不能积压延迟。
 *  2. 丢帧必须“安全地丢”（2.1 起的残影修复）：H.264 的 P 帧参考上一帧，只要有一帧没喂进解码器，
 *     后面的 P 帧就全是“断参考”的——解码器拿着旧参考帧去还原，鼠标拖过的地方旧光标擦不掉，
 *     屏幕上就是“两个鼠标、一个是残影”。所以任何一帧喂不进去（队列满 / 取不到输入缓冲 / 出错）时，
 *     立刻进入 resync：后面的 P 帧一律不喂，同时让电脑端插一个 IDR，从 IDR 重新开始解码。
 *  3. 不产生垃圾。2.1 起 NAL 零拷贝进拼装缓冲（不再每帧 toByteArray + new byte[]），
 *     稳定运行期零分配，避免老 Dalvik GC 停顿导致解码线程停顿、进而丢帧。
 *  4. 时间戳用真实到达时刻（单调时钟），而不是 frameIdx × 16.6ms。
 */
public class AvcDecoder {

    static final String TAG = "AirBridgeAvc";

    /** 参考链断了需要电脑端立刻插一个 IDR 时回调（MainActivity 接到 RtpVideo 发 AIRBRIDGE-TV KEYFRAME）。 */
    public interface KeyFrameRequester {
        void requestKeyFrame();
    }
    volatile KeyFrameRequester requester;

    public void setKeyFrameRequester(KeyFrameRequester r) { requester = r; }

    volatile Surface surface;
    MediaCodec codec;
    ByteBuffer[] inBufs;

    volatile byte[] sps, pps;
    int width, height;
    volatile boolean running;
    Thread worker;

    // ---- 帧缓冲池：正在解码 1 + 排队 3 + 正在拼装 1 ----
    static final int SLOT_COUNT = 5;
    static final int QUEUE_MAX = 3;      // 解码线程偶尔慢 1–3 帧先排队（不断参考链），再慢才安全丢帧

    static final class Slot {
        byte[] data = new byte[96 * 1024];
        int len;
        boolean busy;      // true = 生产者正在写，或消费者正在用
    }

    final Slot[] slots = new Slot[SLOT_COUNT];
    {
        for (int i = 0; i < SLOT_COUNT; i++) slots[i] = new Slot();
    }

    Slot cur;                              // 正在拼装的一帧（RTP 线程）
    final Slot[] queue = new Slot[QUEUE_MAX];   // 已拼好、等解码线程取走（均受 synchronized(this) 保护）
    int qHead, qTail, qCount;

    /** true = 参考链已经断了：在下一个 IDR 到来之前绝不把 P 帧喂给解码器（否则旧光标会变成残影粘在画面上）。 */
    volatile boolean resync;
    volatile boolean needRebuild;          // SPS/PPS 变了：重建解码器
    volatile int resyncCount;              // 进入 resync 的累计次数（STAT 回传给电脑）
    long lastKeyReqMs;

    long frameIdx;
    volatile int decoded;
    volatile int dropped;
    volatile String lastError = "";
    volatile String shownFormat = "";

    public void setSurface(Surface s) {
        if (surface == s) return;
        surface = s;
        releaseCodec();          // Surface 换了，解码器必须重建
    }

    public void start() {
        running = true;
        worker = new Thread(new Runnable() {
            public void run() { loop(); }
        }, "avc-dec");
        worker.setDaemon(true);
        worker.start();
    }

    public void stop() {
        running = false;
        synchronized (this) { notifyAll(); }
        releaseCodec();
    }

    public int decoded() { return decoded; }
    public int dropped() { return dropped; }
    public int resyncs() { return resyncCount; }
    public String error() { return lastError; }
    public String format() { return shownFormat; }
    public int width() { return width; }
    public int height() { return height; }

    /** 参考链断了：清空拼装/排队的帧，标记 resync，并让电脑端插 IDR。可从任意线程/持锁状态调用。 */
    void breakChain(String why) {
        resync = true;
        resyncCount++;
        synchronized (this) {
            if (cur != null) { cur.busy = false; cur = null; }
            while (qCount > 0) {
                queue[qHead].busy = false;
                queue[qHead] = null;
                qHead = (qHead + 1) % QUEUE_MAX;
                qCount--;
            }
        }
        Log.i(TAG, "resync (" + why + ") #" + resyncCount);
        requestKeyFrame();
    }

    void requestKeyFrame() {
        KeyFrameRequester r = requester;
        if (r == null) return;
        long now = System.currentTimeMillis();
        if (now - lastKeyReqMs < 150) return;
        lastKeyReqMs = now;
        try { r.requestKeyFrame(); } catch (Exception e) { }
    }

    /** 来自接收线程：一个完整 NAL（不含起始码，首字节是 nal header）。
     *  buf[off..off+len) 只在调用期间有效，需要留存必须自己拷贝。 */
    public void onNal(byte[] buf, int off, int len) {
        if (buf == null || off < 0 || len <= 0 || off + len > buf.length) return;
        int t = buf[off] & 0x1F;

        if (t == 7) {
            // SPS 变了说明编码参数变了（分辨率、profile、VUI……），老解码器已经不匹配，必须重建。
            // 发送端每个 IDR 前都会重发同样的 SPS，内容一致时不会走到这里。
            if (sps != null && !eq(sps, buf, off, len)) markRebuild();
            sps = Arrays.copyOfRange(buf, off, off + len);
            return;
        }
        if (t == 8) {
            if (pps != null && !eq(pps, buf, off, len)) markRebuild();
            pps = Arrays.copyOfRange(buf, off, off + len);
            return;
        }

        if (resync) {
            // 等 IDR：旧帧的 AUD / P 片 / SEI 全部丢弃；只有 IDR 片的 NAL 才恢复解码。
            if (t != 5) return;
            resync = false;
            synchronized (this) {
                if (cur != null) { cur.busy = false; cur = null; }
            }
            writeNal(buf, off, len);
            return;
        }

        if (t == 9) submit();        // AUD：上一帧到此为止
        writeNal(buf, off, len);
    }

    static boolean eq(byte[] a, byte[] buf, int off, int len) {
        if (a == null || a.length != len) return false;
        for (int i = 0; i < len; i++) if (a[i] != buf[off + i]) return false;
        return true;
    }

    void markRebuild() {
        needRebuild = true;
        breakChain("params");
    }

    /** 投屏结束时清空（流断了）。 */
    public void reset() {
        synchronized (this) {
            if (cur != null) { cur.busy = false; cur = null; }
            while (qCount > 0) {
                queue[qHead].busy = false;
                queue[qHead] = null;
                qHead = (qHead + 1) % QUEUE_MAX;
                qCount--;
            }
        }
        resync = false;
    }

    Slot acquire(int need) {
        for (Slot s : slots) {
            if (!s.busy) {
                if (s.data.length < need) s.data = new byte[need];
                s.busy = true;
                s.len = 0;
                return s;
            }
        }
        return null;
    }

    synchronized void writeNal(byte[] buf, int off, int len) {
        int need = (cur == null ? 0 : cur.len) + 4 + len;
        if (cur == null) {
            cur = acquire(need);
            if (cur == null) {          // 连一块空闲缓冲都没有：这一帧丢了 → 断参考链，走 resync
                dropped++;
                breakChain("slots");
                return;
            }
        } else if (cur.data.length < need) {
            if (need > 1024 * 1024) {
                dropped++;
                breakChain("huge");
                return;
            }
            byte[] bigger = new byte[need + (need >> 1)];
            System.arraycopy(cur.data, 0, bigger, 0, cur.len);
            cur.data = bigger;
        }
        byte[] d = cur.data;
        int p = cur.len;
        d[p] = 0; d[p + 1] = 0; d[p + 2] = 0; d[p + 3] = 1;
        System.arraycopy(buf, off, d, p + 4, len);
        cur.len = p + 4 + len;
    }

    synchronized void submit() {
        if (cur == null || cur.len == 0) return;
        if (resync) { cur.busy = false; cur = null; return; }
        if (qCount >= QUEUE_MAX) {
            // 解码线程已经落后 2 帧以上：这一帧喂不进去。绝不能接着喂后面的 P 帧（会出残影），
            // 丢掉它并进入 resync，等电脑端插的 IDR 到了再继续。
            dropped++;
            breakChain("behind");
            return;
        }
        queue[qTail] = cur;
        qTail = (qTail + 1) % QUEUE_MAX;
        qCount++;
        cur = null;
        notifyAll();
    }

    void loop() {
        while (running) {
            Slot s;
            int len;
            synchronized (this) {
                while (running && qCount == 0) {
                    try { wait(250); } catch (InterruptedException e) { }
                }
                if (!running) break;
                s = queue[qHead];
                queue[qHead] = null;
                qHead = (qHead + 1) % QUEUE_MAX;
                qCount--;
                len = s.len;
            }
            if (s != null) decode(s, len);
        }
    }

    void decode(Slot s, int len) {
        try {
            if (resync) return;                        // 排队期间链路已被判定断开：这一帧作废
            if (needRebuild) { needRebuild = false; releaseCodec(); }
            if (!ensureCodec()) {
                // 还没拿到 SPS/PPS 或 Surface 还没就绪：这一帧没喂进去，必须等 IDR 再开始（否则一上来就是断参考）
                dropped++;
                breakChain("nocodec");
                return;
            }

            int idx = codec.dequeueInputBuffer(4000);
            if (idx < 0) {                             // 输入队列满：这一帧喂不进去 → 安全丢帧 + 等 IDR
                dropped++;
                breakChain("busy");
                return;
            }
            ByteBuffer in = inBufs[idx];
            in.clear();
            in.put(s.data, 0, len);
            // 用真实到达时刻做 PTS：单调、不随帧率假设漂移
            codec.queueInputBuffer(idx, 0, len, System.nanoTime() / 1000L, 0);
            frameIdx++;
            drain();
        } catch (Exception e) {
            lastError = "decode: " + e;
            Log.w(TAG, lastError);
            releaseCodec();
            if (running) {
                dropped++;
                breakChain("err");
            }
        } finally {
            synchronized (this) { s.busy = false; }
        }
    }

    void drain() {
        int last = -1;
        while (true) {
            int idx;
            try { idx = codec.dequeueOutputBuffer(info, 0); }
            catch (Exception e) { break; }

            if (idx == MediaCodec.INFO_TRY_AGAIN_LATER) break;

            if (idx == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                try {
                    MediaFormat f = codec.getOutputFormat();
                    shownFormat = f.getInteger(MediaFormat.KEY_WIDTH) + "×" + f.getInteger(MediaFormat.KEY_HEIGHT);
                } catch (Exception e) { }
                continue;
            }
            if (idx < 0) break;                        // INFO_OUTPUT_BUFFERS_CHANGED 等：不需要取 outBufs

            // 输出队列里还有更新的帧：这一帧不显示了，直接扔掉。
            // 注意这里丢的是“已经解码完”的显示帧，不影响参考帧，也不会出残影。
            if (last >= 0) {
                try { codec.releaseOutputBuffer(last, false); } catch (Exception e) { }
                dropped++;
            }
            last = idx;
        }
        if (last >= 0) {
            try { codec.releaseOutputBuffer(last, true); decoded++; }
            catch (Exception e) { lastError = "release: " + e; }
        }
    }

    final MediaCodec.BufferInfo info = new MediaCodec.BufferInfo();

    boolean ensureCodec() {
        if (codec != null) return true;
        if (surface == null) return false;
        if (sps == null || pps == null) return false;

        int[] wh = Sps.parse(sps);
        if (wh == null || wh[0] <= 0 || wh[1] <= 0) { lastError = "SPS 解析失败"; return false; }
        width = wh[0];
        height = wh[1];

        try {
            codec = MediaCodec.createDecoderByType("video/avc");
            MediaFormat fmt = MediaFormat.createVideoFormat("video/avc", width, height);
            fmt.setByteBuffer("csd-0", ByteBuffer.wrap(withStartCode(sps)));
            fmt.setByteBuffer("csd-1", ByteBuffer.wrap(withStartCode(pps)));
            try { fmt.setInteger(MediaFormat.KEY_MAX_INPUT_SIZE, 512 * 1024); } catch (Exception e) { }
            codec.configure(fmt, surface, null, 0);
            codec.start();
            inBufs = codec.getInputBuffers();
            shownFormat = width + "×" + height;
            lastError = "";
            Log.i(TAG, "codec started " + width + "x" + height);
            return true;
        } catch (Exception e) {
            lastError = "初始化解码器失败(" + width + "×" + height + "): " + e;
            Log.e(TAG, lastError);
            releaseCodec();
            return false;
        }
    }

    static byte[] withStartCode(byte[] nal) {
        byte[] r = new byte[nal.length + 4];
        r[3] = 1;
        System.arraycopy(nal, 0, r, 4, nal.length);
        return r;
    }

    void releaseCodec() {
        if (codec == null) return;
        try { codec.stop(); } catch (Exception e) { }
        try { codec.release(); } catch (Exception e) { }
        codec = null;
        inBufs = null;
    }
}