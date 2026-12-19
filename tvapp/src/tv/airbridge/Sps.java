package tv.airbridge;

import java.io.ByteArrayOutputStream;

/**
 * H.264 SPS 解析：只为了拿到显示宽高。
 *
 * 单独成类、不引用任何 Android API，是为了能在电脑上用普通 JVM 验证算法——
 * 这里错一位，电视上就是黑屏或者花屏，而在真机上根本没法调试。
 */
public final class Sps {

    private Sps() { }

    /** 返回 {width, height}，解析失败返回 null。 */
    public static int[] parse(byte[] nal) {
        try {
            if (nal == null || nal.length < 5) return null;
            byte[] d = unescape(nal, 1, nal.length - 1);
            BitReader r = new BitReader(d);

            int profile = r.u(8);
            r.u(8);                                   // constraint flags
            r.u(8);                                   // level_idc
            r.ue();                                   // seq_parameter_set_id

            if (profile == 100 || profile == 110 || profile == 122 || profile == 244
                    || profile == 44 || profile == 83 || profile == 86
                    || profile == 118 || profile == 128 || profile == 138
                    || profile == 139 || profile == 134) {
                int chroma = r.ue();
                if (chroma == 3) r.u(1);
                r.ue();                               // bit_depth_luma_minus8
                r.ue();                               // bit_depth_chroma_minus8
                r.u(1);                               // qpprime_y_zero_transform_bypass
                if (r.u(1) == 1) {
                    int n = chroma == 3 ? 12 : 8;
                    for (int i = 0; i < n; i++) {
                        if (r.u(1) == 1) skipScaling(r, i < 6 ? 16 : 64);
                    }
                }
            }

            r.ue();                                   // log2_max_frame_num_minus4
            int poc = r.ue();
            if (poc == 0) {
                r.ue();
            } else if (poc == 1) {
                r.u(1);
                r.se();
                r.se();
                int n = r.ue();
                for (int i = 0; i < n; i++) r.se();
            }

            r.ue();                                   // max_num_ref_frames
            r.u(1);                                   // gaps_in_frame_num_allowed
            int wMbs = r.ue() + 1;
            int hMbs = r.ue() + 1;
            int frameOnly = r.u(1);
            if (frameOnly == 0) r.u(1);
            r.u(1);                                   // direct_8x8_inference

            int cl = 0, cr = 0, ct = 0, cb = 0;
            if (r.u(1) == 1) {
                cl = r.ue();
                cr = r.ue();
                ct = r.ue();
                cb = r.ue();
            }

            int w = wMbs * 16 - (cl + cr) * 2;
            int h = (2 - frameOnly) * hMbs * 16 - (ct + cb) * 2;
            if (w <= 0 || h <= 0 || w > 8192 || h > 8192) return null;
            return new int[]{w, h};
        } catch (Exception e) {
            return null;
        }
    }

    static void skipScaling(BitReader r, int size) {
        int last = 8, next = 8;
        for (int i = 0; i < size; i++) {
            if (next != 0) next = (last + r.se() + 256) % 256;
            if (next != 0) last = next;
        }
    }

    /** 去掉防竞争字节：0x00 0x00 0x03 → 0x00 0x00。 */
    static byte[] unescape(byte[] src, int off, int n) {
        ByteArrayOutputStream o = new ByteArrayOutputStream(n);
        int zeros = 0;
        for (int i = 0; i < n; i++) {
            int b = src[off + i] & 0xFF;
            if (zeros >= 2 && b == 3) { zeros = 0; continue; }
            o.write(b);
            if (b == 0) zeros++; else zeros = 0;
        }
        return o.toByteArray();
    }

    static final class BitReader {
        final byte[] d;
        int pos, bit;

        BitReader(byte[] d) { this.d = d; }

        int u(int n) {
            int v = 0;
            for (int i = 0; i < n; i++) {
                if (pos >= d.length) throw new RuntimeException("eof");
                int b = (d[pos] >> (7 - bit)) & 1;
                v = (v << 1) | b;
                if (++bit == 8) { bit = 0; pos++; }
            }
            return v;
        }

        int ue() {
            int z = 0;
            while (u(1) == 0) {
                z++;
                if (z > 32) throw new RuntimeException("ue overflow");
            }
            if (z == 0) return 0;
            return (1 << z) - 1 + u(z);
        }

        int se() {
            int k = ue();
            return (k & 1) == 1 ? (k + 1) / 2 : -(k / 2);
        }
    }
}
