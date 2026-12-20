package tv.airbridge;

/**
 * AirBridge 控制消息的协议代号与能力位（电脑端 2.5 / APK 2.2 起）。
 *
 * 设计原则：**只追加、不改旧前缀**——老版本解析器全是 startsWith / key=value 容错，
 * 多出来的 " pv=2 cap=0x.." 会被忽略；新版本收到没有 pv 的对端时按 pv=1（2.4 及以前）处理，
 * 行为与 2.4 完全一致。协商不占握手 RTT：电脑端在每 500 ms 的 KA 里带 pv/cap，
 * 电视端在 OK 与每秒 STAT 里带 pv/cap；两端收到对端能力前一律按现有行为推流，
 * 能力位只用来“解锁 / 关闭”可选功能。
 * 不 import 任何 Android 类，方便在 JVM 上单元测试。
 */
public final class Proto {
    /** 线协议基线：2 = 2.3+ / APK 2.0+ 的 RTP 与控制格式。 */
    public static final int V = 2;

    public static final int CAP_VIDEO_NACK = 1 << 0;   // 视频重排窗 + NACK 重传
    public static final int CAP_KEYFRAME   = 1 << 1;   // 收到 KEYFRAME 后立刻插 IDR
    public static final int CAP_AUDIO_PCM20 = 1 << 2;  // 音频 = 20 ms 纯 PCM 块均分 4 个等长包（PT 97/98/99）
    public static final int CAP_STAT       = 1 << 3;   // 每秒回 STAT，并解析 STAT
    public static final int CAP_AUDIO_PLC  = 1 << 4;   // 电视端做 5 ms 丢包隐藏（线性衰减 + 淡入）
    public static final int CAP_ABR        = 1 << 5;   // 电脑端自适应码率

    /** 电视端（APK 2.2）声明的能力位。 */
    public static final int CAP_TV = CAP_VIDEO_NACK | CAP_KEYFRAME | CAP_AUDIO_PCM20 | CAP_STAT | CAP_AUDIO_PLC;
    /** 电脑端（2.5）声明的能力位。 */
    public static final int CAP_PC = CAP_VIDEO_NACK | CAP_KEYFRAME | CAP_AUDIO_PCM20 | CAP_STAT | CAP_ABR;

    private Proto() { }

    /** " pv=2 cap=0x1f"：追加在 OK / STAT 末尾。 */
    public static String tail() {
        return " pv=" + V + " cap=0x" + Integer.toHexString(CAP_TV);
    }

    /** 电视端回执（进入镜像时发一次）。 */
    public static String tvHello() {
        return "AIRBRIDGE-TV OK" + tail();
    }

    /**
     * 从 ASCII 控制消息里取 " key=<十进制|0x十六进制>" 的整数值；没有或格式不对返回 -1。不分配对象。
     * 例：tokenInt("AIRBRIDGE-KA pv=2 cap=0x2f", ..., "cap") == 0x2f。
     */
    public static int tokenInt(byte[] b, int len, String key) {
        int klen = key.length();
        for (int i = 1; i + klen + 1 < len; i++) {
            if (b[i] != ' ') continue;
            int j = 0;
            while (j < klen && (b[i + 1 + j] & 0xFF) == key.charAt(j)) j++;
            if (j != klen || b[i + 1 + klen] != '=') continue;
            int p = i + 2 + klen;
            boolean hex = p + 1 < len && b[p] == '0' && (b[p + 1] == 'x' || b[p + 1] == 'X');
            if (hex) p += 2;
            int v = 0, digits = 0;
            while (p < len && b[p] != ' ') {
                int d = b[p] & 0xFF, dv;
                if (d >= '0' && d <= '9') dv = d - '0';
                else if (hex && d >= 'a' && d <= 'f') dv = d - 'a' + 10;
                else if (hex && d >= 'A' && d <= 'F') dv = d - 'A' + 10;
                else return -1;
                if (++digits > 8) return -1;
                v = hex ? (v << 4) + dv : v * 10 + dv;
                p++;
            }
            return digits > 0 ? v : -1;
        }
        return -1;
    }
}