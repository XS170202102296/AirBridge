package android.media;

import java.nio.ByteBuffer;
import java.util.ArrayList;
import java.util.List;

/** JVM 测试桩：只记录“哪些访问单元被真正喂进了解码器”，用来验证 AvcDecoder 的参考链保护逻辑。 */
public final class MediaCodec {
    public static final int INFO_TRY_AGAIN_LATER = -1;
    public static final int INFO_OUTPUT_FORMAT_CHANGED = -2;
    public static final int INFO_OUTPUT_BUFFERS_CHANGED = -3;

    // ---- 测试桩控制项 ----
    public static volatile boolean inputFull = false;
    public static volatile int inputDelayMs = 0;
    public static int created = 0, released = 0;
    public static final List<byte[]> supplied = new ArrayList<byte[]>();

    private final ByteBuffer[] in = new ByteBuffer[4];

    private MediaCodec() {
        for (int i = 0; i < in.length; i++) in[i] = ByteBuffer.allocate(1024 * 1024);
    }

    public static MediaCodec createDecoderByType(String type) {
        if (!"video/avc".equals(type)) throw new IllegalArgumentException(type);
        created++;
        return new MediaCodec();
    }

    public void configure(MediaFormat format, Object surface, Object crypto, int flags) { }
    public void start() { }
    public ByteBuffer[] getInputBuffers() { return in; }

    public int dequeueInputBuffer(long timeoutUs) {
        if (inputDelayMs > 0) {
            try { Thread.sleep(inputDelayMs); } catch (InterruptedException e) { }
        }
        return inputFull ? -1 : 0;
    }

    public void queueInputBuffer(int index, int offset, int size, long presentationTimeUs, int flags) {
        byte[] b = new byte[size];
        in[index].position(offset);
        in[index].get(b, 0, size);
        supplied.add(b);
    }

    public int dequeueOutputBuffer(BufferInfo info, long timeoutUs) { return INFO_TRY_AGAIN_LATER; }
    public MediaFormat getOutputFormat() { return MediaFormat.createVideoFormat("video/avc", 960, 540); }
    public void releaseOutputBuffer(int index, boolean render) { }
    public void stop() { }
    public void release() { released++; }

    public static final class BufferInfo {
        public int offset;
        public int size;
        public long presentationTimeUs;
        public int flags;
    }
}