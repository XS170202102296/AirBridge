package tv.airbridge;

import java.util.Arrays;

/**
 * 音频 5 ms 丢包隐藏（PLC），纯 PCM 16-bit 小端，无 Android 依赖。
 *
 * 背景：AudioPlayer 把 20 ms 一块拆 4 段（每段 5 ms / 960 B @ 48 kHz 立体声）重组；
 * 丢一个包只会缺那 5 ms 一段（其余 3 段照常写入），但缺的段在缓冲区里是 0——直接播就是
 * 5 ms 硬静音 + 两侧波形阶跃（click）。APK 2.2 起在入队前做本地修补：
 *   1) 缺口：把紧邻的最后一段有效 PCM（段 0 缺口则用上一块末尾 5 ms）按整段缺口长度
 *      做线性衰减回声（增益 1 → 0；缺口比 5 ms 长时源 5 ms 循环使用），不再硬补零；
 *   2) 缺口后的第一个有效段：开头做 1 ms 线性淡入，避免从衰减尾跳回原值；
 *   3) 没有历史（首块）时仍补零。
 * 只在缺段时改变样本；4 段齐全且无跨块缺口时输出与旧版逐字节相同。
 * 不等待重传、不发新包 → 延迟 / 带宽 0 增量（1.8/1.9 的等待窗方案在真机上导致过断音，不重蹈）。
 */
public final class Plc {
    /** 淡入长度（帧；48 kHz 下 1 ms）。 */
    public static final int FADE_FRAMES = 48;

    private Plc() { }

    /** 用 src[srcOff..] 的 5 ms PCM 乘线性衰减（约 1 → 0）写入 out[outOff..]，长度 len 字节。 */
    public static void decayFill(byte[] out, int outOff, int len, byte[] src, int srcOff, int channels) {
        int fb = channels * 2;
        if (fb <= 0 || len <= 0 || src == null) return;
        int frames = len / fb;
        if (frames <= 0) return;
        for (int f = 0; f < frames; f++) {
            int gain = ((frames - f) << 16) / frames;      // 16.16 定点：65536 → 65536/frames
            int so = srcOff + f * fb, oo = outOff + f * fb;
            for (int c = 0; c < fb; c += 2) {
                int v = (short) ((src[so + c] & 0xFF) | (src[so + c + 1] << 8));
                int y = (v * gain) >> 16;
                out[oo + c] = (byte) y;
                out[oo + c + 1] = (byte) (y >> 8);
            }
        }
    }

    /** 对 out[outOff..] 开头最多 fadeFrames 帧做线性淡入（1/n → 1），返回实际处理的帧数。 */
    public static int fadeIn(byte[] out, int outOff, int len, int channels, int fadeFrames) {
        int fb = channels * 2;
        if (fb <= 0 || len <= 0 || fadeFrames <= 0) return 0;
        int frames = len / fb;
        int n = Math.min(frames, fadeFrames);
        if (n <= 0) return 0;
        for (int f = 0; f < n; f++) {
            int gain = ((f + 1) << 16) / n;
            int oo = outOff + f * fb;
            for (int c = 0; c < fb; c += 2) {
                int v = (short) ((out[oo + c] & 0xFF) | (out[oo + c + 1] << 8));
                int y = (v * gain) >> 16;
                out[oo + c] = (byte) y;
                out[oo + c + 1] = (byte) (y >> 8);
            }
        }
        return n;
    }

    /**
     * 对一整块（4 段，每段 partBytes）做丢包隐藏。mask 位 i = 1 表示第 i 段有效。
     *
     * @param fadeInAtStart 上一块以缺口结尾（本块开头需要淡入）
     * @return 本块以缺口结尾 → 下一块开头需要淡入
     */
    public static boolean concealBlock(byte[] out, int blockBytes, int partBytes, int mask,
                                       int channels, byte[] prevTail, boolean fadeInAtStart) {
        int fb = channels * 2;
        boolean open = fadeInAtStart;
        int segs = (partBytes > 0 && fb > 0) ? (blockBytes + partBytes - 1) / partBytes : 0;
        for (int s = 0; s < 4 && s < segs; s++) {
            int off = s * partBytes;
            int len = Math.min(partBytes, blockBytes - off);
            if ((mask & (1 << s)) != 0) {
                if (open) {
                    fadeIn(out, off, len, channels, FADE_FRAMES);
                    open = false;
                }
                continue;
            }
            // 连续缺失段成组：整段缺口共用一个从 1 线性降到 0 的包络。
            int e = s;
            while (e + 1 < 4 && e + 1 < segs && (mask & (1 << (e + 1))) == 0) e++;
            int totalFrames = 0;
            for (int k = s; k <= e; k++) totalFrames += Math.min(partBytes, blockBytes - k * partBytes) / fb;

            byte[] src;
            int srcOff, srcAvail;
            if (s == 0) {
                src = prevTail;
                srcOff = 0;
                srcAvail = (src == null) ? 0 : Math.min(src.length, partBytes);
            } else {
                src = out;
                srcOff = off - partBytes;
                srcAvail = Math.min(partBytes, blockBytes - (s - 1) * partBytes);
            }
            int srcFrames = srcAvail / fb;

            if (totalFrames > 0) {
                int gi = 0;
                for (int k = s; k <= e; k++) {
                    int o = k * partBytes, l = Math.min(partBytes, blockBytes - o);
                    int frames = l / fb;
                    for (int f = 0; f < frames; f++, gi++) {
                        int gain = ((totalFrames - gi) << 16) / totalFrames;
                        int oo = o + f * fb;
                        int sf = (srcFrames > 0) ? (gi % srcFrames) : 0;
                        int so = srcOff + sf * fb;
                        if (srcFrames <= 0) {
                            for (int c = 0; c < fb; c++) out[oo + c] = 0;
                        } else {
                            for (int c = 0; c < fb; c += 2) {
                                int v = (short) ((src[so + c] & 0xFF) | (src[so + c + 1] << 8));
                                int y = (v * gain) >> 16;
                                out[oo + c] = (byte) y;
                                out[oo + c + 1] = (byte) (y >> 8);
                            }
                        }
                    }
                }
            }
            open = true;
            s = e;
        }
        return open;
    }
}