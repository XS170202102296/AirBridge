package tv.airbridge;

import android.media.MediaCodec;
import android.view.Surface;

/**
 * 在电脑 JVM 上验证 AvcDecoder 2.1 的“参考链保护（resync）”状态机（用桩 MediaCodec 记录被喂进解码器的帧）：
 *  1) 正常流：每帧都喂进解码器，不触发 resync；
 *  2) 输入队列满（dequeueInputBuffer=-1）：该帧丢弃、进入 resync、要一次 IDR，之后的 P 帧一律不喂，直到 IDR 才恢复；
 *  3) 解码线程太慢导致排队溢出：溢出的这一帧丢弃并 resync，已排队的帧一起作废，等 IDR 重新开始；
 *  4) SPS 变了：重建解码器 + 从 IDR 重新开始（旧逻辑会永久卡死）。
 * 运行：bench\avctest\run.ps1
 */
public final class AvcDecoderTest {
    static int fails = 0;

    static final byte[] SPS = hex("6742c02095a03c045fb840000003004000001e03682211a8");
    static final byte[] PPS = hex("68ce3c80");

    interface Cond { boolean ok(); }

    static byte[] hex(String s) {
        byte[] b = new byte[s.length() / 2];
        for (int i = 0; i < b.length; i++) b[i] = (byte) Integer.parseInt(s.substring(i * 2, i * 2 + 2), 16);
        return b;
    }

    static byte[] aud() { return new byte[] { 0x09, (byte) 0xF0 }; }
    static byte[] idr(int n) { byte[] b = new byte[n]; b[0] = 0x65; return b; }
    static byte[] p(int n) { byte[] b = new byte[n]; b[0] = 0x41; return b; }

    static void feed(AvcDecoder d, byte[] nal) { d.onNal(nal, 0, nal.length); }

    /** 带上偏移/前后垃圾字节喂入，顺带验证零拷贝接口的 (off, len) 路径。 */
    static void feedOff(AvcDecoder d, byte[] nal) {
        byte[] b = new byte[nal.length + 7];
        System.arraycopy(nal, 0, b, 3, nal.length);
        d.onNal(b, 3, nal.length);
    }

    static void check(boolean cond, String what) {
        System.out.println((cond ? "PASS  " : "FAIL  ") + what);
        if (!cond) fails++;
        System.out.flush();
    }

    static void settle(long ms) {
        try { Thread.sleep(ms); } catch (InterruptedException e) { }
    }

    static boolean waitFor(Cond c, long timeoutMs) {
        long deadline = System.currentTimeMillis() + timeoutMs;
        while (System.currentTimeMillis() < deadline) {
            if (c.ok()) return true;
            settle(5);
        }
        return c.ok();
    }

    /** 取访问单元里第一个 VCL NAL 的类型（5=IDR，1=P 片）。 */
    static int kind(byte[] f) {
        for (int i = 0; i + 4 < f.length; i++) {
            if (f[i] == 0 && f[i + 1] == 0 && f[i + 2] == 0 && f[i + 3] == 1) {
                int t = f[i + 4] & 0x1F;
                if (t == 1 || t == 5) return t;
                i += 3;
            }
        }
        return 0;
    }

    public static void main(String[] args) {
        final AvcDecoder d = new AvcDecoder();
        d.setSurface(new Surface());
        final int[] req = { 0 };
        d.setKeyFrameRequester(new AvcDecoder.KeyFrameRequester() {
            public void requestKeyFrame() { req[0]++; }
        });
        d.start();
        settle(300);   // 等解码线程启动 + JIT 预热（测试机上线程首次唤醒可能很慢）

        // ---------- 1) 正常流：SPS PPS + IDR + 5 个 P 帧（逐帧等解码线程消化，模拟 60fps 但不受测试机调度抖动影响） ----------
        feed(d, aud()); feedOff(d, SPS); feedOff(d, PPS); feedOff(d, idr(4000));
        boolean allGood = true;
        for (int i = 0; i < 5; i++) {
            feed(d, aud()); feed(d, p(600));          // 提交上一帧 + 拼好本帧
            final int want = i + 1;
            allGood &= waitFor(new Cond() { public boolean ok() { return MediaCodec.supplied.size() >= want; } }, 3000);
        }
        feed(d, aud());                               // 结束第 6 帧
        allGood &= waitFor(new Cond() { public boolean ok() { return MediaCodec.supplied.size() >= 6; } }, 3000);
        settle(80);
        check(allGood && MediaCodec.supplied.size() == 6, "1) 正常流 6 帧全部进解码器 (got " + MediaCodec.supplied.size() + ")");
        if (MediaCodec.supplied.size() >= 6) {
            check(kind(MediaCodec.supplied.get(0)) == 5 && kind(MediaCodec.supplied.get(5)) == 1,
                  "1) 帧类型 IDR,P,P,P,P,P");
        }
        check(d.resyncCount == 0 && req[0] == 0, "1) 无 resync / 无关键帧请求 (resync=" + d.resyncCount + " req=" + req[0] + ")");

        // ---------- 2) 输入队列满一次：安全丢帧 + 等 IDR ----------
        MediaCodec.inputFull = true;
        feed(d, p(700));                              // 完成当前帧 [AUD, P]
        feed(d, aud());                               // 提交 → worker 取输入缓冲失败 → resync
        boolean hit = waitFor(new Cond() { public boolean ok() { return d.resyncCount >= 1; } }, 3000);
        settle(60);
        check(hit && d.resyncCount == 1, "2) 输入满 → 进入 resync (count=" + d.resyncCount + ")");
        check(req[0] == 1, "2) 请求了一次关键帧 (req=" + req[0] + ")");
        check(d.dropped >= 1, "2) 丢帧计数 +1 (dropped=" + d.dropped + ")");

        // resync 期间来多少 P 帧都不能进解码器
        final int fedBefore2 = MediaCodec.supplied.size();
        feed(d, p(700)); feed(d, aud()); feed(d, p(700)); feed(d, aud()); feed(d, p(700)); feed(d, aud());
        settle(200);
        check(MediaCodec.supplied.size() == fedBefore2, "2) resync 期间 P 帧全部丢弃 (fed " + fedBefore2 + "→" + MediaCodec.supplied.size() + ")");
        check(d.resyncCount == 1, "2) 期间不重复进入 resync (count=" + d.resyncCount + ")");

        // IDR 到了 → 恢复；注意 RtpVideo 在等关键帧期间会把 AUD 丢掉，这里模拟“只有 IDR 片”的到达方式
        MediaCodec.inputFull = false;
        feed(d, idr(4200));
        feed(d, aud());                               // 提交 IDR 帧并开始下一帧
        feed(d, p(600));
        feed(d, aud());
        waitFor(new Cond() { public boolean ok() { return MediaCodec.supplied.size() >= fedBefore2 + 2; } }, 3000);
        settle(60);
        check(MediaCodec.supplied.size() == fedBefore2 + 2, "2) IDR 后恢复：IDR + 下一 P 帧 (fed +" + (MediaCodec.supplied.size() - fedBefore2) + ")");
        if (MediaCodec.supplied.size() >= fedBefore2 + 2) {
            check(kind(MediaCodec.supplied.get(fedBefore2)) == 5, "2) 恢复后的第一帧是 IDR");
            check(kind(MediaCodec.supplied.get(fedBefore2 + 1)) == 1, "2) 随后 P 帧正常放行");
        }
        check(d.resyncCount == 1, "2) 恢复后不再 resync (count=" + d.resyncCount + ")");

        // ---------- 3) 解码线程太慢：排队溢出 → 安全丢帧 + 等 IDR ----------
        MediaCodec.inputDelayMs = 60;                 // 模拟老电视解码每帧 60ms（跟不上 60fps）
        final int fedBefore3 = MediaCodec.supplied.size();
        feed(d, p(600));                              // 完成当前帧
        feed(d, aud());                               // 提交 → worker 卡在 dequeueInputBuffer 60ms
        settle(8);
        for (int i = 0; i < 4; i++) { feed(d, p(600)); feed(d, aud()); }   // 第 1 帧在解码、第 2–4 在排队、第 5 溢出
        boolean ov = waitFor(new Cond() { public boolean ok() { return d.resyncCount >= 2; } }, 3000);
        settle(250);                                  // 让已在解码的那一帧走完
        check(ov && d.resyncCount == 2, "3) 排队溢出 → 进入 resync (count=" + d.resyncCount + ")");
        check(req[0] == 2, "3) 又请求了一次关键帧 (req=" + req[0] + ")");
        check(MediaCodec.supplied.size() == fedBefore3 + 1,
              "3) 只有已在解码的那 1 帧进了解码器，队列里的 3 帧作废 (fed +" + (MediaCodec.supplied.size() - fedBefore3) + ")");
        MediaCodec.inputDelayMs = 0;
        // 防误放行：慢解码器恢复后、IDR 之前来的 P 帧仍不能进
        feed(d, p(600)); feed(d, aud());
        settle(200);
        check(MediaCodec.supplied.size() == fedBefore3 + 1, "3) 溢出后 IDR 之前的 P 帧仍被丢弃");
        feed(d, idr(4200)); feed(d, aud()); feed(d, p(600)); feed(d, aud());
        waitFor(new Cond() { public boolean ok() { return MediaCodec.supplied.size() >= fedBefore3 + 3; } }, 3000);
        settle(60);
        check(MediaCodec.supplied.size() == fedBefore3 + 3, "3) IDR 后恢复 (fed +" + (MediaCodec.supplied.size() - fedBefore3) + ")");
        if (MediaCodec.supplied.size() >= fedBefore3 + 3) {
            check(kind(MediaCodec.supplied.get(fedBefore3 + 1)) == 5, "3) 恢复首帧是 IDR");
        }

        // ---------- 4) SPS 变了：重建解码器并从 IDR 重新开始 ----------
        final int createdBefore = MediaCodec.created;
        final int releasedBefore = MediaCodec.released;
        final int fedBefore4 = MediaCodec.supplied.size();
        byte[] sps2 = SPS.clone();
        sps2[sps2.length - 1] ^= 0x01;                // 内容变了（模拟分辨率/profile 改变）
        feed(d, sps2);                                // 参数集变化 → needRebuild + resync
        feed(d, PPS);
        feed(d, p(600)); feed(d, aud());              // 旧流残余 P 帧：不能喂
        settle(150);
        check(MediaCodec.supplied.size() == fedBefore4, "4) 参数集变化后、新 IDR 前的 P 帧被丢弃");
        feed(d, idr(4200)); feed(d, aud()); feed(d, p(600)); feed(d, aud());
        waitFor(new Cond() { public boolean ok() { return MediaCodec.supplied.size() >= fedBefore4 + 2; } }, 3000);
        settle(60);
        check(MediaCodec.created == createdBefore + 1, "4) 解码器已重建 (created " + createdBefore + "→" + MediaCodec.created + ")");
        check(MediaCodec.released == releasedBefore + 1, "4) 旧解码器已释放 (released " + releasedBefore + "→" + MediaCodec.released + ")");
        check(MediaCodec.supplied.size() == fedBefore4 + 2, "4) 重建后 IDR + P 帧正常 (fed +" + (MediaCodec.supplied.size() - fedBefore4) + ")");
        if (MediaCodec.supplied.size() >= fedBefore4 + 2) {
            check(kind(MediaCodec.supplied.get(fedBefore4)) == 5, "4) 重建后第一帧是 IDR");
        }
        check(d.resyncCount == 3, "4) resync 计数 = 3 (got " + d.resyncCount + ")");

        d.stop();
        System.out.println(fails == 0 ? "ALL PASS" : ("FAILURES: " + fails));
        Runtime.getRuntime().halt(fails == 0 ? 0 : 1);
    }
}