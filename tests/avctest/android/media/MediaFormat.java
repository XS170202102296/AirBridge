package android.media;

import java.nio.ByteBuffer;
import java.util.HashMap;
import java.util.Map;

public final class MediaFormat {
    public static final String KEY_WIDTH = "width";
    public static final String KEY_HEIGHT = "height";
    public static final String KEY_MAX_INPUT_SIZE = "max-input-size";
    private final Map<String, Object> m = new HashMap<String, Object>();

    public static MediaFormat createVideoFormat(String mime, int w, int h) {
        MediaFormat f = new MediaFormat();
        f.setInteger(KEY_WIDTH, w);
        f.setInteger(KEY_HEIGHT, h);
        return f;
    }
    public void setByteBuffer(String k, ByteBuffer v) { m.put(k, v); }
    public void setInteger(String k, int v) { m.put(k, v); }
    public int getInteger(String k) { Object v = m.get(k); return v instanceof Integer ? (Integer) v : 0; }
}