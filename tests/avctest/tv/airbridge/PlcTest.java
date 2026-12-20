package tv.airbridge;

import java.util.Arrays;

/**
 * 电脑 JVM 上验证 APK 2.2 的两块纯 Java 逻辑（不依赖 Android 类）：
 *  1) Plc：5 ms 丢包隐藏（衰减填充 / 1 ms 淡入 / 跨块淡入 / 全满块逐字节不变 / 首块无历史补零 / 连续缺口级联）；
 *  2) Proto：控制消息 " key=<dec|0xhex>" 解析与 pv/cap 常量。
 * 运行：tests\avctest\run.ps1
 */
public final class PlcTest {
    static int fails = 0;

    static void check(boolean ok, String name) {
        System.out.println((ok ? "  PASS  " : "  FAIL  ") + name);
        if (!ok) fails++;
    }

    static int s16(byte[] b, int off) { return (short) ((b[off] & 0xFF) | (b[off + 1] << 8)); }

    static void put16(byte[] b, int off, int v) {
        b[off] = (byte) v;
        b[off + 1] = (byte) (v >> 8);
    }

    /** 按帧填常数（每声道同值）。 */
    static byte[] fill(int bytes, int channels, int val) {
        byte[] b = new byte[bytes];
        int fb = channels * 2;
        for (int o = 0; o + fb <= bytes; o += fb)
            for (int c = 0; c < fb; c += 2) put16(b, o + c, val);
        return b;
    }

    static byte[] ascii(String s) throws Exception {
        return s.getBytes("US-ASCII");
    }

    public static void main(String[] args) throws Exception {
        final int BLOCK = 3840, PART = 960, CH = 2;   // 48 kHz 立体声 20 ms 块 = 4 × 960 B
        final int FRAMES = PART / (CH * 2);           // 240 帧 = 5 ms

        System.out.println("== Plc ==");

        // 1) decayFill：常数 10000 → 线性衰减，首尾符合预期、单调不增、双声道符号各自保留
        byte[] src = fill(PART, CH, 10000);
        put16(src, 2, 10000); put16(src, 0, 10000);
        for (int f = 0; f < FRAMES; f++) put16(src, f * 4 + 2, -10000);   // 右声道负值
        byte[] out = new byte[PART + 16];
        Plc.decayFill(out, 0, PART, src, 0, CH);
        boolean mono = true, sign = true;
        int prevL = Integer.MAX_VALUE, prevR = Integer.MAX_VALUE;
        for (int f = 0; f < FRAMES; f++) {
            int l = s16(out, f * 4), r = s16(out, f * 4 + 2);
            if (l > prevL || -r > prevR) mono = false;       // L 递减、|R| 递减（右声道是负值）
            if (l < 0 || r > 0) sign = false;
            prevL = l; prevR = -r;
        }
        check(Math.abs(s16(out, 0) - 10000) <= 2 && Math.abs(s16(out, 2) + 10000) <= 2, "decayFill 首帧 ≈ 原值（±2）");
        check(mono, "decayFill 逐帧单调衰减");
        check(sign, "decayFill 两声道符号各自保持");
        int tail = s16(out, (FRAMES - 1) * 4);
        check(tail > 0 && tail <= 60, "decayFill 末帧接近 0（实际 " + tail + "）");
        check(s16(out, FRAMES * 4) == 0 && s16(out, PART + 14) == 0, "decayFill 不越界写（段外保持 0）");

        // 2) fadeIn：常数 10000，48 帧（1 ms）内从 ~1/48 线性升到原值，之后不动
        byte[] fi = fill(PART, CH, 10000);
        int n = Plc.fadeIn(fi, 0, PART, CH, Plc.FADE_FRAMES);
        check(n == 48, "fadeIn 返回 48 帧");
        check(Math.abs(s16(fi, 0) - 10000 / 48) <= 2, "fadeIn 首帧 ≈ 原值/48（" + s16(fi, 0) + "）");
        boolean inc = true;
        for (int f = 1; f < 48; f++) if (s16(fi, f * 4) < s16(fi, (f - 1) * 4)) inc = false;
        check(inc, "fadeIn 逐帧单调不减");
        check(s16(fi, 47 * 4) == 10000 && s16(fi, 48 * 4) == 10000, "fadeIn 第 48 帧起恢复原值");

        // 3) concealBlock：4 段齐全且无跨块缺口 → 逐字节不变、返回 false
        byte[] full = new byte[BLOCK];
        for (int s = 0; s < 4; s++) System.arraycopy(fill(PART, CH, 4000 + s * 1000), 0, full, s * PART, PART);
        byte[] fullCopy = full.clone();
        boolean next = Plc.concealBlock(full, BLOCK, PART, 15, CH, new byte[PART], false);
        check(!next && Arrays.equals(full, fullCopy), "concealBlock 全满块零改动");

        // 4) 缺第 1 段（mask=1101）：段 1 用段 0 衰减填、段 2 开头淡入、段 0/3 原样
        byte[] b4 = fullCopy.clone();
        Arrays.fill(b4, PART, PART * 2, (byte) 0);
        next = Plc.concealBlock(b4, BLOCK, PART, 0b1101, CH, new byte[PART], false);
        check(!next, "缺中间段 → 块尾有效，不需要跨块淡入");
        check(Arrays.equals(Arrays.copyOfRange(b4, 0, PART), Arrays.copyOfRange(fullCopy, 0, PART)), "缺段时前一段不被改动");
        check(Math.abs(s16(b4, PART) - 4000) <= 2, "缺失段首帧 ≈ 前一段首帧（4000）");
        check(s16(b4, PART + (FRAMES - 1) * 4) > 0 && s16(b4, PART + (FRAMES - 1) * 4) < 60, "缺失段末帧衰减到近 0");
        int lastHole = s16(b4, PART + (FRAMES - 1) * 4);              // 段 1 末帧
        int firstAfter = s16(b4, PART * 2);                           // 段 2 首帧（淡入后）
        int orig = s16(fullCopy, PART * 2);                           // 4000（段 2 原始首帧）
        check(firstAfter < orig / 10 && Math.abs(firstAfter - lastHole) < 120,
                "缺口后首帧淡入（" + firstAfter + "，原 " + orig + "，缺口末 " + lastHole + "）");
        check(s16(b4, PART * 2 + 47 * 4) == orig && s16(b4, PART * 2 + 48 * 4) == orig, "淡入 1 ms 后恢复原值");
        check(Arrays.equals(Arrays.copyOfRange(b4, PART * 3, BLOCK), Arrays.copyOfRange(fullCopy, PART * 3, BLOCK)), "缺失段之后的其余有效段不变");

        // 5) 缺第 3 段（mask=0111）→ 返回 true；下一块开头淡入
        byte[] b5 = fullCopy.clone();
        Arrays.fill(b5, PART * 3, BLOCK, (byte) 0);
        next = Plc.concealBlock(b5, BLOCK, PART, 0b0111, CH, new byte[PART], false);
        check(next, "块尾缺口 → 返回 true（下一块需淡入）");
        check(Math.abs(s16(b5, PART * 3) - 6000) <= 2 && s16(b5, PART * 3 + (FRAMES - 1) * 4) < 60, "段 3 由段 2 衰减填充（6000 → 近 0）");
        byte[] b5next = fullCopy.clone();
        boolean next2 = Plc.concealBlock(b5next, BLOCK, PART, 15, CH, new byte[PART], true);
        check(!next2, "下一块淡入后清除 pending");
        check(Math.abs(s16(b5next, 0) - 4000 / 48) <= 2 && s16(b5next, 48 * 4) == 4000, "跨块淡入作用于块首 1 ms");

        // 6) 缺第 0 段（mask=1110）：用 prevTail 衰减；有历史/无历史（首块）两条路
        byte[] prev = fill(PART, CH, 6000);
        byte[] b6 = fullCopy.clone();
        Arrays.fill(b6, 0, PART, (byte) 0);
        Plc.concealBlock(b6, BLOCK, PART, 0b1110, CH, prev, false);
        check(Math.abs(s16(b6, 0) - 6000) <= 2 && s16(b6, (FRAMES - 1) * 4) < 40, "段 0 缺失用上一块末尾衰减");
        byte[] b6n = fullCopy.clone();
        Arrays.fill(b6n, 0, PART, (byte) 0);
        Plc.concealBlock(b6n, BLOCK, PART, 0b1110, CH, null, false);
        boolean zeros = true;
        for (int i = 0; i < PART; i++) if (b6n[i] != 0) zeros = false;
        check(zeros, "首块无历史 → 段 0 仍补零");
        check(s16(b6n, PART) < s16(fullCopy, PART) / 10, "首块无历史时段 1 仍做淡入");

        // 7) 连续缺两段（mask=1001）：段 1 用段 0 衰减、段 2 接着段 1 衰减（级联）
        byte[] b7 = fullCopy.clone();
        Arrays.fill(b7, PART, PART * 3, (byte) 0);
        Plc.concealBlock(b7, BLOCK, PART, 0b1001, CH, new byte[PART], false);
        boolean cascade = Math.abs(s16(b7, PART) - 4000) <= 2
                && s16(b7, PART + (FRAMES - 1) * 4) > s16(b7, PART * 2) - 2
                && Math.abs(s16(b7, PART * 2) - 2000) <= 6
                && s16(b7, PART * 2 + (FRAMES - 1) * 4) < 40
                && s16(b7, PART * 3) < s16(fullCopy, PART * 3) / 10;
        check(cascade, "连续两段缺失：整段缺口一个衰减包络（4000 → ~2000 → ~8），段 3 淡入");

        // 8) 单声道
        byte[] monoOut = new byte[PART / 2];
        Plc.decayFill(monoOut, 0, monoOut.length, fill(monoOut.length, 1, 8000), 0, 1);
        check(Math.abs(s16(monoOut, 0) - 8000) <= 2 && s16(monoOut, monoOut.length - 2) < 60, "单声道 decayFill");

        System.out.println("== Proto ==");
        check(Proto.CAP_TV == 0x1f && Proto.CAP_PC == 0x2f, "CAP_TV=0x1f CAP_PC=0x2f");
        check(Proto.tail().equals(" pv=2 cap=0x1f"), "tail() 文本");
        check(Proto.tvHello().startsWith("AIRBRIDGE-TV OK "), "tvHello 保留旧前缀 'AIRBRIDGE-TV OK'");

        byte[] ka = ascii("AIRBRIDGE-KA pv=2 cap=0x2f");
        check(Proto.tokenInt(ka, ka.length, "pv") == 2, "tokenInt pv=2");
        check(Proto.tokenInt(ka, ka.length, "cap") == 0x2f, "tokenInt cap=0x2f");
        check(Proto.tokenInt(ka, ka.length, "vloss") == -1, "tokenInt 缺字段 → -1");
        byte[] st = ascii("AIRBRIDGE-TV STAT vloss=3 ahole=12 rssi=-52 pv=2 cap=0X1F");
        check(Proto.tokenInt(st, st.length, "vloss") == 3, "tokenInt 十进制 3");
        check(Proto.tokenInt(st, st.length, "ahole") == 12, "tokenInt 十进制 12");
        check(Proto.tokenInt(st, st.length, "rssi") == -1, "tokenInt 负号 → -1（pv/cap 不解析负数）");
        check(Proto.tokenInt(st, st.length, "cap") == 0x1f, "tokenInt 大写 0X 十六进制");
        byte[] bad = ascii("AIRBRIDGE-KA cap=0xZZ");
        check(Proto.tokenInt(bad, bad.length, "cap") == -1, "tokenInt 非法十六进制 → -1");
        byte[] oldKa = new byte[16];
        byte[] oldText = ascii("AIRBRIDGE-KA");
        System.arraycopy(oldText, 0, oldKa, 0, oldText.length);
        check(Proto.tokenInt(oldKa, oldKa.length, "pv") == -1 && Proto.tokenInt(oldKa, oldKa.length, "cap") == -1,
                "老电脑端 16 字节 KA → 无 pv/cap（按 pv1 兼容）");
        byte[] noSpace = ascii("AIRBRIDGE-KA xpv=9 cap=0x1");
        check(Proto.tokenInt(noSpace, noSpace.length, "pv") == -1, "key 必须紧跟空格（xpv= 不误匹配）");

        System.out.println(fails == 0 ? "ALL PASS" : ("FAILURES: " + fails));
        Runtime.getRuntime().halt(fails == 0 ? 0 : 1);
    }
}