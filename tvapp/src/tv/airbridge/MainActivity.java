package tv.airbridge;

import android.app.Activity;
import android.content.Context;
import android.graphics.Color;
import android.media.AudioManager;
import android.media.MediaPlayer;
import android.net.wifi.WifiManager;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.provider.Settings;
import android.util.Log;
import android.view.Gravity;
import android.view.Surface;
import android.view.SurfaceHolder;
import android.view.SurfaceView;
import android.view.ViewGroup;
import android.view.WindowManager;
import android.widget.FrameLayout;
import android.widget.TextView;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.Inet4Address;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.MulticastSocket;
import java.net.NetworkInterface;
import java.net.ServerSocket;
import java.net.Socket;
import java.security.MessageDigest;
import java.util.Enumeration;
import java.util.HashMap;

/**
 * AirBridge TV —— 极简 DLNA 接收端（DMR），给安卓 4.4 老电视用。
 *
 * 只做两件事：响应 SSDP 搜索 + 响应 SOAP 控制，然后用系统 MediaPlayer 播放 http 流。
 * 不内置任何第三方库，纯 Java，装完内存占用个位数 MB。
 */
public class MainActivity extends Activity {

    static final String TAG = "AirBridgeTv";
    static final int PORT = 8199;
    String udn = "uuid:9a1c6d20-4c31-11ef-9c9a-0242ac130003";

    static final String SVC_AVT = "urn:schemas-upnp-org:service:AVTransport:1";
    static final String SVC_RCS = "urn:schemas-upnp-org:service:RenderingControl:1";

    final Handler ui = new Handler(Looper.getMainLooper());

    SurfaceView surfaceView;
    TextView overlay;
    Surface surface;
    MediaPlayer player;
    AudioManager audio;

    String ip = "0.0.0.0";
    String state = "NO_MEDIA_PRESENT";
    String currentUri = "";
    String lastError = "";
    int volume = 60;

    ServerSocket httpSock;
    MulticastSocket ssdpSock;
    Thread httpThread, ssdpThread;
    volatile boolean running = true;

    // 低延迟画面通道
    RtpVideo rtp;
    AvcDecoder avc;
    AudioPlayer audioRx;
    android.net.wifi.WifiManager.WifiLock wifiLock;
    volatile boolean mirroring;
    long mirrorHintUntil;
    boolean audioOldPc;      // 对端声明了 pv 但缺少 CAP_AUDIO_PCM20 → 停用电视端声音并提示升级电脑端

    // ------------------------------------------------------------------ 生命周期
    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON
                | WindowManager.LayoutParams.FLAG_FULLSCREEN);
        audio = (AudioManager) getSystemService(Context.AUDIO_SERVICE);
        ip = fallbackIp(this);
        udn = buildUdn();
        volume = ambientVolume();

        buildUi();
        startMulticastLock();
        startHttp();
        startSsdp();
        startMirror();
        refresh();

        // 镜像过程中状态（丢帧、错误）要能刷新出来，又不能打扰观看。
        // 每秒一次：同时把电视端统计（丢包/恢复/音频水位/信号）回传给电脑，供界面显示和自适应码率使用。
        ui.postDelayed(new Runnable() {
            public void run() {
                if (!running) return;
                if (mirroring) {
                    refresh();
                    maybeSendStat();
                }
                ui.postDelayed(this, 1000);
            }
        }, 1000);
    }

    long lastStatSent;
    int statTick;

    /** 每秒给电脑回一条 AIRBRIDGE-TV STAT（APK 1.8+）；老电脑端会直接忽略。 */
    void maybeSendStat() {
        if (!mirroring || rtp == null) return;
        long now = System.currentTimeMillis();
        if (now - lastStatSent < 900) return;
        lastStatSent = now;
        StringBuilder sb = new StringBuilder(128);
        sb.append("AIRBRIDGE-TV STAT");
        sb.append(" vloss=").append(rtp.lost());
        sb.append(" vrec=").append(rtp.recovered());
        if (avc != null) {
            sb.append(" vdrop=").append(avc.dropped());
            sb.append(" vdec=").append(avc.decoded());
            sb.append(" vsync=").append(avc.resyncs());
        }
        if (audioRx != null) {
            sb.append(" abuf=").append(Math.max(0, audioRx.bufferMs()));
            sb.append(" arec=").append(audioRx.recovered());
            sb.append(" apad=").append(audioRx.pads());
            sb.append(" ares=").append(audioRx.resyncs());
            sb.append(" ahole=").append(audioRx.holes());   // 缺段块数（APK 2.2+）：电脑端 tvstat 用来判断音频是否真丢包
        }
        // 信号强度每 ~5 秒采一次就够（getConnectionInfo 在 4.4 上是一次 binder 调用，不必每秒问）
        if ((statTick++ % 5) == 0) {
            try {
                WifiManager wm = (WifiManager) getSystemService(Context.WIFI_SERVICE);
                int rssi = wm.getConnectionInfo().getRssi();
                if (rssi < 0 && rssi > -127) sb.append(" rssi=").append(rssi);
            } catch (Exception e) { }
        }
        sb.append(Proto.tail());   // " pv=2 cap=0x.."：老电脑端忽略多出的 token
        rtp.sendControl(sb.toString());
    }

    long lastBack;

    @Override
    public void onBackPressed() {
        long now = System.currentTimeMillis();
        if (now - lastBack < 2000) { super.onBackPressed(); return; }
        lastBack = now;
        ui.post(new Runnable() {
            public void run() {
                android.widget.Toast.makeText(MainActivity.this,
                        "再按一次「返回」退出；退出后电视就不再接收投屏", android.widget.Toast.LENGTH_LONG).show();
            }
        });
    }

    @Override
    protected void onDestroy() {
        running = false;
        try { if (rtp != null) rtp.stop(); } catch (Exception e) { }
        try { if (audioRx != null) audioRx.stop(); } catch (Exception e) { }
        try { if (wifiLock != null) { wifiLock.release(); wifiLock = null; } } catch (Exception e) { }
        try { if (avc != null) avc.stop(); } catch (Exception e) { }
        try { if (player != null) { player.release(); player = null; } } catch (Exception e) { }
        try { if (httpSock != null) httpSock.close(); } catch (Exception e) { }
        try { if (ssdpSock != null) ssdpSock.close(); } catch (Exception e) { }
        super.onDestroy();
    }

    void buildUi() {
        FrameLayout root = new FrameLayout(this);
        root.setBackgroundColor(Color.BLACK);

        surfaceView = new SurfaceView(this);
        root.addView(surfaceView, new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT));
        surfaceView.getHolder().addCallback(new SurfaceHolder.Callback() {
            public void surfaceCreated(SurfaceHolder h) {
                surface = h.getSurface();
                if (avc != null) avc.setSurface(surface);
                if (player != null) {
                    try { player.setSurface(surface); } catch (Exception e) { }
                }
            }
            public void surfaceChanged(SurfaceHolder h, int f, int w, int hh) { }
            public void surfaceDestroyed(SurfaceHolder h) {
                surface = null;
                if (avc != null) avc.setSurface(null);
            }
        });

        overlay = new TextView(this);
        overlay.setTextColor(Color.parseColor("#B9C4D2"));
        overlay.setTextSize(22f);
        overlay.setGravity(Gravity.LEFT | Gravity.TOP);
        overlay.setPadding(56, 40, 56, 40);
        root.addView(overlay, new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT));

        setContentView(root);
    }

    void refresh() {
        ui.post(new Runnable() {
            public void run() {
                if (overlay == null) return;
                StringBuilder sb = new StringBuilder();
                sb.append("AirBridge 接收端\n");
                sb.append("地址  http://").append(ip).append(':').append(PORT).append("/\n");
                if (mirroring) {
                    sb.append("画面  低延迟镜像已连接\n");
                    if (avc != null) {
                        sb.append("码流  ").append(avc.format());
                        int d = avc.dropped();
                        if (d > 0) sb.append("  丢帧 ").append(d);
                        int rs = avc.resyncs();
                        if (rs > 0) sb.append("  重同步 ").append(rs);
                        String err = avc.error();
                        if (err != null && err.length() > 0) sb.append("\n错误  ").append(err);
                        sb.append('\n');
                    }
                    if (rtp != null) {
                        sb.append("链路  丢包 ").append(rtp.lost());
                        if (rtp.recovered() > 0) sb.append("  恢复 ").append(rtp.recovered());
                        if (rtp.nacks() > 0) sb.append("  重传请求 ").append(rtp.nacks());
                        sb.append('\n');
                    }
                    // APK 2.2：对端（电脑端）声明了协议能力但缺少 PCM20 → 老音频协议，停掉声音免得放噪音。
                    // 对端没声明 pv（2.4 及以前的电脑端）时按 pv1 兼容，照常播放（与 APK 2.1 相同）。
                    boolean oldPcAudio = rtp != null && rtp.peerProtocol() > 0
                            && (rtp.peerCaps() & Proto.CAP_AUDIO_PCM20) == 0;
                    if (oldPcAudio) {
                        if (!audioOldPc) {
                            audioOldPc = true;
                            try { if (audioRx != null) audioRx.stop(); } catch (Exception e) { }
                            Log.w(TAG, "peer pv=" + rtp.peerProtocol() + " cap=0x"
                                    + Integer.toHexString(rtp.peerCaps()) + " lacks AUDIO_PCM20; audio off");
                        }
                        sb.append("声音  电脑端版本过旧（需 2.3 以上），已停用电视端声音\n");
                    } else if (audioRx != null && audioRx.isStarted()) {
                        sb.append("声音  ").append(audioRx.format());
                        sb.append("  缓冲 ").append(audioRx.bufferMs()).append("ms");
                        if (audioRx.resyncs() > 0) sb.append("  重同步 ").append(audioRx.resyncs());
                        if (audioRx.pads() > 0) sb.append("  补音 ").append(audioRx.pads());
                        if (audioRx.holes() > 0) sb.append("  丢块 ").append(audioRx.holes());
                        if (audioRx.recovered() > 0) sb.append("  修复 ").append(audioRx.recovered());
                        String ae = audioRx.error();
                        if (ae != null && ae.length() > 0) sb.append("\n错误  ").append(ae);
                        sb.append('\n');
                    }
                    sb.append("\n停止在电脑上点「停止画面」即可。");
                } else {
                    sb.append("状态  ").append(stateChinese()).append('\n');
                    if (currentUri != null && currentUri.length() > 0 && !"NO_MEDIA_PRESENT".equals(state)) {
                        sb.append("片源  ").append(shortUri(currentUri)).append('\n');
                    }
                    if (lastError.length() > 0) sb.append("错误  ").append(lastError).append('\n');
                    sb.append("\n在这台电脑上打开 AirBridge 投屏，选中「AirBridge TV」即可。");
                }
                overlay.setText(sb.toString());
                boolean full = "PLAYING".equals(state) || "PAUSED_PLAYBACK".equals(state)
                        || (mirroring && System.currentTimeMillis() > mirrorHintUntil);
                overlay.setAlpha(full ? 0f : 1f);
            }
        });
    }

    // ------------------------------------------------------------------ 低延迟画面
    void startMirror() {
        // 关掉 Wi-Fi 省电：Android 的省电模式会把小包攒到 DTIM 周期一起送，
        // 声音就变成"一坨一坨"的，表现为规律的卡顿/颤音。画面能忍，声音不能。
        if (wifiLock == null) {
            try {
                android.net.wifi.WifiManager wm =
                        (android.net.wifi.WifiManager) getSystemService(android.content.Context.WIFI_SERVICE);
                wifiLock = wm.createWifiLock(android.net.wifi.WifiManager.WIFI_MODE_FULL_HIGH_PERF, "airbridge:mirror");
                wifiLock.setReferenceCounted(false);
                wifiLock.acquire();
                Log.i(TAG, "wifi lock acquired");
            } catch (Exception e) {
                Log.w(TAG, "wifi lock failed " + e);
                wifiLock = null;
            }
        }
        if (avc == null) {
            avc = new AvcDecoder();
            if (surface != null) avc.setSurface(surface);
            // 2.1 起：解码器一旦有帧喂不进去（参考链要断），立即要电脑端插一个 IDR，
            // 避免后续 P 帧拿着旧参考帧解码把旧鼠标位置“粘”在画面上（残影）。
            avc.setKeyFrameRequester(new AvcDecoder.KeyFrameRequester() {
                public void requestKeyFrame() {
                    RtpVideo r = rtp;
                    if (r != null) r.requestKeyFrameNow();
                }
            });
            avc.start();
        }
        if (rtp != null) return;

        rtp = new RtpVideo(new RtpVideo.Sink() {
            public void onNal(byte[] buf, int off, int len, long ts) {
                AvcDecoder a = avc;
                if (a != null) a.onNal(buf, off, len);
            }

            public void onActiveChanged(final boolean active) {
                if (active) enterMirror();
            }

            public void onIdle() {
                // 电脑端在投时每帧都发包 + 每 500ms 一个保活心跳；3.5 秒什么都没有说明电脑端已经
                // 停止/退出/断网（1.9 起）。直接退出镜像并关掉接收端应用，不再停在最后一帧。
                onStreamEnded("idle");
            }

            public void onBye() {
                // 电脑端点了停止/关了程序，会发 3 个带外 BYE（AIRBRIDGE-BYE）：立刻退出
                onStreamEnded("bye");
            }
        });
        rtp.start();

        // 声音单独走 5005，和画面互不牵连：音频端口被占只会没声音，画面照旧。
        if (audioRx == null) {
            audioRx = new AudioPlayer();
            audioRx.start();
        }
    }

    void enterMirror() {
        if (!mirroring) {
            mirroring = true;
            mirrorHintUntil = System.currentTimeMillis() + 2500;
            // 抢占：DLNA 播放中的内容立刻让位
            try { if (player != null) player.reset(); } catch (Exception e) { }
            state = "MIRROR";

            // 回执：UDP 是单向的，电脑端不知道我们收没收到。
            // 这一句 "AIRBRIDGE-TV OK" 就是"电视已点亮"的确认，没有它
            // 电脑那边只能看到"发出去了"，无法区分"电视在放"和"电视没装应用"。
            // 1.8 起复用 RtpVideo 的控制 socket（NACK/STAT 也走它），不再每次新建线程和端口。
            // 2.2 起尾部带 " pv=2 cap=0x.."（协议代号 + 能力位）；老电脑端只做 startsWith("AIRBRIDGE-TV") 匹配，不受影响。
            audioOldPc = false;
            if (rtp != null) rtp.sendControl(Proto.tvHello());
        }
        if (avc != null && surface != null) avc.setSurface(surface);
        refresh();
    }

    volatile boolean streamExitPosted;

    /** 投屏结束（电脑端 BYE 或 3.5 秒无视频包无心跳）：离开镜像并退出接收端，电视回到桌面/上一个应用。 */
    void onStreamEnded(final String why) {
        if (streamExitPosted || !running) return;
        streamExitPosted = true;
        Log.i(TAG, "stream ended (" + why + "), finishing");
        ui.post(new Runnable() {
            public void run() {
                leaveMirror();
                finish();
            }
        });
    }

    void leaveMirror() {
        if (!mirroring) return;
        mirroring = false;
        if (avc != null) avc.reset();
        if ("MIRROR".equals(state)) state = "NO_MEDIA_PRESENT";
        refresh();
    }

    String stateChinese() {
        if ("MIRROR".equals(state)) return "画面镜像中";
        if ("PLAYING".equals(state)) return "播放中";
        if ("PAUSED_PLAYBACK".equals(state)) return "已暂停";
        if ("TRANSITIONING".equals(state)) return "缓冲中";
        if ("STOPPED".equals(state)) return "已停止";
        return "等待投屏";
    }

    static String shortUri(String u) {
        if (u == null) return "";
        int q = u.indexOf('?');
        if (q > 0) u = u.substring(0, q);
        int s = u.lastIndexOf('/');
        String name = s >= 0 ? u.substring(s + 1) : u;
        try { name = java.net.URLDecoder.decode(name, "UTF-8"); } catch (Exception e) { }
        return name.length() > 60 ? name.substring(0, 60) + "…" : name;
    }

    // ------------------------------------------------------------------ 播放
    void ensurePlayer() {
        if (player != null) return;
        player = new MediaPlayer();
        player.setAudioStreamType(AudioManager.STREAM_MUSIC);
        player.setOnPreparedListener(new MediaPlayer.OnPreparedListener() {
            public void onPrepared(MediaPlayer mp) {
                try {
                    mp.start();
                    state = "PLAYING";
                    lastError = "";
                } catch (Exception e) {
                    state = "STOPPED";
                    lastError = "start: " + e.getMessage();
                }
                refresh();
            }
        });
        player.setOnCompletionListener(new MediaPlayer.OnCompletionListener() {
            public void onCompletion(MediaPlayer mp) { state = "STOPPED"; refresh(); }
        });
        player.setOnErrorListener(new MediaPlayer.OnErrorListener() {
            public boolean onError(MediaPlayer mp, int what, int extra) {
                state = "STOPPED";
                lastError = "解码失败 what=" + what + " extra=" + extra;
                refresh();
                return true;
            }
        });
    }

    void doSetUri(final String uri) {
        leaveMirror();          // 投文件时让低延迟通道让位
        currentUri = uri;
        lastError = "";
        ensurePlayer();
        try {
            player.reset();
            player.setDataSource(uri);
            if (surface != null) player.setSurface(surface);
            state = "TRANSITIONING";
            refresh();
            player.prepareAsync();
        } catch (Exception e) {
            state = "STOPPED";
            lastError = "打开失败: " + e.getMessage();
            refresh();
        }
    }

    void doPlay() {
        if (player == null) {
            if (currentUri.length() > 0) doSetUri(currentUri);
            return;
        }
        if ("TRANSITIONING".equals(state)) return;
        try {
            if ("PAUSED_PLAYBACK".equals(state)) player.start();
            else if ("STOPPED".equals(state) || "NO_MEDIA_PRESENT".equals(state)) {
                if (currentUri.length() > 0) { doSetUri(currentUri); return; }
            }
            state = "PLAYING";
        } catch (Exception e) { lastError = "播放失败: " + e.getMessage(); }
        refresh();
    }

    void doPause() {
        try { if (player != null && player.isPlaying()) { player.pause(); state = "PAUSED_PLAYBACK"; } }
        catch (Exception e) { }
        refresh();
    }

    void doStop() {
        try { if (player != null) { player.stop(); state = "STOPPED"; } } catch (Exception e) { }
        refresh();
    }

    void doSeek(final int seconds) {
        try {
            if (player != null) player.seekTo(seconds * 1000);
        } catch (Exception e) { }
    }

    int posSeconds() {
        try { if (player != null) return player.getCurrentPosition() / 1000; } catch (Exception e) { }
        return 0;
    }

    int durSeconds() {
        try { if (player != null) return player.getDuration() / 1000; } catch (Exception e) { }
        return 0;
    }

    int ambientVolume() {
        try {
            int max = audio.getStreamMaxVolume(AudioManager.STREAM_MUSIC);
            int cur = audio.getStreamVolume(AudioManager.STREAM_MUSIC);
            return max > 0 ? (int) Math.round(cur * 100.0 / max) : 60;
        } catch (Exception e) { return 60; }
    }

    void setVolume100(int v) {
        try {
            int max = audio.getStreamMaxVolume(AudioManager.STREAM_MUSIC);
            int target = (int) Math.round(Math.max(0, Math.min(100, v)) * max / 100.0);
            audio.setStreamVolume(AudioManager.STREAM_MUSIC, target, 0);
            volume = v;
        } catch (Exception e) { }
    }

    // ------------------------------------------------------------------ HTTP
    void startHttp() {
        httpThread = new Thread(new Runnable() {
            public void run() {
                try {
                    httpSock = new ServerSocket();
                    httpSock.setReuseAddress(true);
                    httpSock.bind(new InetSocketAddress(PORT));
                } catch (Exception e) {
                    Log.e(TAG, "http bind fail: " + e);
                    lastError = "端口被占用";
                    return;
                }
                while (running) {
                    try {
                        final Socket s = httpSock.accept();
                        new Thread(new Runnable() {
                            public void run() { handle(s); }
                        }).start();
                    } catch (Exception e) {
                        if (!running) break;
                    }
                }
            }
        }, "http");
        httpThread.start();
    }

    void handle(Socket s) {
        try {
            s.setSoTimeout(15000);
            InputStream in = s.getInputStream();
            OutputStream out = s.getOutputStream();
            String first = readLine(in);
            if (first == null) { s.close(); return; }
            String[] parts = first.split(" ");
            String method = parts.length > 0 ? parts[0] : "GET";
            String path = parts.length > 1 ? parts[1] : "/";
            int q = path.indexOf('?');
            if (q > 0) path = path.substring(0, q);

            HashMap<String, String> h = new HashMap<String, String>();
            String line;
            while ((line = readLine(in)) != null && line.length() > 0) {
                int i = line.indexOf(':');
                if (i > 0) h.put(line.substring(0, i).trim().toLowerCase(), line.substring(i + 1).trim());
            }
            int len = 0;
            try { len = Integer.parseInt(h.containsKey("content-length") ? h.get("content-length") : "0"); }
            catch (Exception e) { }
            String body = "";
            if (len > 0) {
                byte[] buf = new byte[len];
                int got = 0;
                while (got < len) {
                    int n = in.read(buf, got, len - got);
                    if (n <= 0) break;
                    got += n;
                }
                body = new String(buf, 0, got, "UTF-8");
            }

            if ("POST".equals(method) || "SUBSCRIBE".equals(method)) {
                if ("SUBSCRIBE".equals(method)) { sendSubscribe(out); s.close(); return; }
            }

            if (path.equals("/dd.xml") || path.equals("/description.xml")) {
                reply(out, 200, "OK", "text/xml; charset=utf-8", description());
            } else if (path.equals("/scpd/avt.xml")) {
                reply(out, 200, "OK", "text/xml; charset=utf-8", scpdAvt());
            } else if (path.equals("/scpd/rcs.xml")) {
                reply(out, 200, "OK", "text/xml; charset=utf-8", scpdRcs());
            } else if (path.startsWith("/ctl/avt")) {
                final String action = actionOf(body);
                final String uri = tag(body, "CurrentURI");
                final String target = tag(body, "Target");
                final String seekUnit = tag(body, "Unit");
                ui.post(new Runnable() {
                    public void run() {
                        if ("SetAVTransportURI".equals(action) || "SetNextAVTransportURI".equals(action)) {
                            if (uri != null && uri.length() > 0) { doSetUri(uri); doPlay(); }
                        } else if ("Play".equals(action)) doPlay();
                        else if ("Pause".equals(action)) doPause();
                        else if ("Stop".equals(action)) doStop();
                        else if ("Seek".equals(action)) {
                            int sec = parseTime(target);
                            if ("TRACK_NR".equals(seekUnit)) sec = 0;
                            doSeek(sec);
                        }
                    }
                });
                reply(out, 200, "OK", "text/xml; charset=utf-8", avtResponse(action));
            } else if (path.startsWith("/ctl/rcs")) {
                final String action = actionOf(body);
                final String vol = tag(body, "DesiredVolume");
                if ("SetVolume".equals(action) && vol != null) {
                    ui.post(new Runnable() {
                        public void run() { setVolume100(Integer.parseInt(vol.trim())); }
                    });
                }
                if ("GetVolume".equals(action)) {
                    reply(out, 200, "OK", "text/xml; charset=utf-8",
                            rcsVolumeResponse(ambientVolume()));
                } else {
                    reply(out, 200, "OK", "text/xml; charset=utf-8", rcsResponse(action));
                }
            } else if (path.equals("/") || path.equals("/index.html")) {
                reply(out, 200, "OK", "text/html; charset=utf-8", webPage());
            } else {
                reply(out, 404, "Not Found", "text/plain; charset=utf-8", "not found");
            }
            s.close();
        } catch (Exception e) {
            try { s.close(); } catch (Exception e2) { }
        }
    }

    // ------------------------------------------------------------------ SOAP
    String avtResponse(String action) {
        StringBuilder sb = new StringBuilder();
        if ("GetTransportInfo".equals(action)) {
            sb.append("<CurrentTransportState>").append(state).append("</CurrentTransportState>")
              .append("<CurrentTransportStatus>OK</CurrentTransportStatus>")
              .append("<CurrentSpeed>1</CurrentSpeed>");
        } else if ("GetPositionInfo".equals(action)) {
            sb.append("<Track>1</Track>")
              .append("<TrackDuration>").append(hms(durSeconds())).append("</TrackDuration>")
              .append("<TrackMetaData></TrackMetaData>")
              .append("<TrackURI>").append(esc(currentUri)).append("</TrackURI>")
              .append("<RelTime>").append(hms(posSeconds())).append("</RelTime>")
              .append("<AbsTime>").append(hms(posSeconds())).append("</AbsTime>")
              .append("<RelCount>0</RelCount><AbsCount>0</AbsCount>");
        } else if ("GetMediaInfo".equals(action)) {
            sb.append("<NrTracks>1</NrTracks>")
              .append("<MediaDuration>").append(hms(durSeconds())).append("</MediaDuration>")
              .append("<CurrentURI>").append(esc(currentUri)).append("</CurrentURI>")
              .append("<CurrentURIMetaData></CurrentURIMetaData>")
              .append("<NextURI></NextURI><NextURIMetaData></NextURIMetaData>")
              .append("<PlayMedium>NETWORK</PlayMedium>")
              .append("<RecordMedium>NOT_IMPLEMENTED</RecordMedium>")
              .append("<WriteStatus>NOT_IMPLEMENTED</WriteStatus>");
        } else if ("GetTransportSettings".equals(action)) {
            sb.append("<PlayMode>NORMAL</PlayMode><RecQualityMode>NOT_IMPLEMENTED</RecQualityMode>");
        } else if ("GetDeviceCapabilities".equals(action)) {
            sb.append("<PlayMedia>NETWORK</PlayMedia><RecMedia>NOT_IMPLEMENTED</RecMedia>")
              .append("<RecQualityModes>NOT_IMPLEMENTED</RecQualityModes>");
        } else if ("GetCurrentTransportActions".equals(action)) {
            sb.append("<Actions>Play,Pause,Stop,Seek</Actions>");
        }
        return env(SVC_AVT, action, sb.toString());
    }

    String rcsVolumeResponse(int v) {
        return env(SVC_RCS, "GetVolume",
                "<CurrentVolume>" + v + "</CurrentVolume>");
    }

    String rcsResponse(String action) {
        String inner = "";
        if ("GetMute".equals(action)) inner = "<CurrentMute>0</CurrentMute>";
        else if ("ListPresets".equals(action)) inner = "<CurrentPresetNameList>FactoryDefaults</CurrentPresetNameList>";
        return env(SVC_RCS, action, inner);
    }

    static String env(String service, String action, String inner) {
        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n"
                + "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" "
                + "s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body>"
                + "<u:" + action + "Response xmlns:u=\"" + service + "\">"
                + inner
                + "</u:" + action + "Response></s:Body></s:Envelope>";
    }

    static String hms(int sec) {
        if (sec < 0) sec = 0;
        int h = sec / 3600, m = (sec % 3600) / 60, s = sec % 60;
        return (h < 10 ? "0" : "") + h + ":" + (m < 10 ? "0" : "") + m + ":" + (s < 10 ? "0" : "") + s;
    }

    static int parseTime(String t) {
        if (t == null) return 0;
        String[] p = t.trim().split(":");
        try {
            if (p.length == 3) return Integer.parseInt(p[0]) * 3600 + Integer.parseInt(p[1]) * 60 + Integer.parseInt(p[2]);
            if (p.length == 2) return Integer.parseInt(p[0]) * 60 + Integer.parseInt(p[1]);
            if (p.length == 1) return Integer.parseInt(p[0]);
        } catch (Exception e) { }
        return 0;
    }

    // ------------------------------------------------------------------ 设备描述
    String description() {
        return "<?xml version=\"1.0\"?>\r\n"
                + "<root xmlns=\"urn:schemas-upnp-org:device-1-0\">"
                + "<specVersion><major>1</major><minor>0</minor></specVersion>"
                + "<device>"
                + "<deviceType>urn:schemas-upnp-org:device:MediaRenderer:1</deviceType>"
                + "<friendlyName>AirBridge TV</friendlyName>"
                + "<manufacturer>AirBridge</manufacturer>"
                + "<manufacturerURL>http://airbridge.local/</manufacturerURL>"
                + "<modelDescription>轻量 DLNA 接收端</modelDescription>"
                + "<modelName>AirBridge Receiver</modelName>"
                + "<modelNumber>1.0</modelNumber>"
                + "<UDN>" + udn + "</UDN>"
                + "<serviceList>"
                + "<service><serviceType>" + SVC_AVT + "</serviceType>"
                + "<serviceId>urn:upnp-org:serviceId:AVTransport</serviceId>"
                + "<SCPDURL>/scpd/avt.xml</SCPDURL><controlURL>/ctl/avt</controlURL>"
                + "<eventSubURL>/evt/avt</eventSubURL></service>"
                + "<service><serviceType>" + SVC_RCS + "</serviceType>"
                + "<serviceId>urn:upnp-org:serviceId:RenderingControl</serviceId>"
                + "<SCPDURL>/scpd/rcs.xml</SCPDURL><controlURL>/ctl/rcs</controlURL>"
                + "<eventSubURL>/evt/rcs</eventSubURL></service>"
                + "</serviceList>"
                + "</device></root>";
    }

    String scpdAvt() {
        return "<?xml version=\"1.0\"?>\r\n"
                + "<scpd xmlns=\"urn:schemas-upnp-org:service-1-0\">"
                + "<specVersion><major>1</major><minor>0</minor></specVersion>"
                + "<actionList>"
                + action2("SetAVTransportURI", new String[]{"InstanceID", "CurrentURI", "CurrentURIMetaData"})
                + action2("SetNextAVTransportURI", new String[]{"InstanceID", "NextURI", "NextURIMetaData"})
                + action2("GetMediaInfo", new String[]{"InstanceID"})
                + action2("GetTransportInfo", new String[]{"InstanceID"})
                + action2("GetPositionInfo", new String[]{"InstanceID"})
                + action2("GetDeviceCapabilities", new String[]{"InstanceID"})
                + action2("GetTransportSettings", new String[]{"InstanceID"})
                + action2("Stop", new String[]{"InstanceID"})
                + action2("Play", new String[]{"InstanceID", "Speed"})
                + action2("Pause", new String[]{"InstanceID"})
                + action2("Seek", new String[]{"InstanceID", "Unit", "Target"})
                + action2("GetCurrentTransportActions", new String[]{"InstanceID"})
                + "</actionList>"
                + "<serviceStateTable>"
                + stateVar("TransportState", "string", false)
                + stateVar("TransportStatus", "string", false)
                + stateVar("CurrentTrackURI", "string", false)
                + stateVar("CurrentTrackDuration", "string", false)
                + stateVar("RelativeTimePosition", "string", false)
                + stateVar("AbsoluteTimePosition", "string", false)
                + stateVar("CurrentTransportActions", "string", false)
                + "</serviceStateTable></scpd>";
    }

    String scpdRcs() {
        return "<?xml version=\"1.0\"?>\r\n"
                + "<scpd xmlns=\"urn:schemas-upnp-org:service-1-0\">"
                + "<specVersion><major>1</major><minor>0</minor></specVersion>"
                + "<actionList>"
                + action2("GetVolume", new String[]{"InstanceID", "Channel"})
                + action2("SetVolume", new String[]{"InstanceID", "Channel", "DesiredVolume"})
                + action2("GetMute", new String[]{"InstanceID", "Channel"})
                + action2("SetMute", new String[]{"InstanceID", "Channel", "DesiredMute"})
                + action2("ListPresets", new String[]{"InstanceID"})
                + "</actionList>"
                + "<serviceStateTable>"
                + stateVar("Volume", "ui2", true)
                + stateVar("Mute", "boolean", true)
                + stateVar("PresetNameList", "string", false)
                + "</serviceStateTable></scpd>";
    }

    static String action2(String name, String[] args) {
        StringBuilder sb = new StringBuilder();
        sb.append("<action><name>").append(name).append("</name>")
          .append("<argumentList>");
        for (int i = 0; i < args.length; i++) {
            String dir = (i < 2 && ("InstanceID".equals(args[i]) || "CurrentURI".equals(args[i])
                    || "CurrentURIMetaData".equals(args[i]) || "Speed".equals(args[i])
                    || "Unit".equals(args[i]) || "Target".equals(args[i])
                    || "DesiredVolume".equals(args[i]) || "Channel".equals(args[i])
                    || "DesiredMute".equals(args[i]) || "NextURI".equals(args[i])
                    || "NextURIMetaData".equals(args[i]))) ? "in" : "out";
            sb.append("<argument><name>").append(args[i]).append("</name>")
              .append("<direction>").append(dir).append("</direction>")
              .append("<relatedStateVariable>")
              .append("InstanceID".equals(args[i]) ? "A_ARG_TYPE_InstanceID" : "A_ARG_TYPE_String")
              .append("</relatedStateVariable></argument>");
        }
        sb.append("</argumentList></action>");
        return sb.toString();
    }

    static String stateVar(String name, String type, boolean evented) {
        return "<stateVariable sendEvents=\"" + (evented ? "yes" : "no") + "\">"
                + "<name>" + name + "</name><dataType>" + type + "</dataType>"
                + "</stateVariable>";
    }

    String webPage() {
        return "<!doctype html><html><head><meta charset=\"utf-8\">"
                + "<title>AirBridge TV</title></head><body style=\"background:#111;color:#ccc;"
                + "font-family:sans-serif;padding:40px\"><h2 style=\"color:#fff\">AirBridge 接收端已运行</h2>"
                + "<p>设备名：AirBridge TV</p><p>地址：http://" + ip + ":" + PORT + "/</p>"
                + "<p>状态：" + stateChinese() + "</p>"
                + "<p>在电脑上用 AirBridge 投屏，设备列表里选「AirBridge TV」。</p></body></html>";
    }

    // ------------------------------------------------------------------ SSDP
    void startSsdp() {
        ssdpThread = new Thread(new Runnable() {
            public void run() {
                try {
                    try {
                        ssdpSock = new MulticastSocket(null);
                        ssdpSock.setReuseAddress(true);
                        ssdpSock.bind(new InetSocketAddress(1900));
                    } catch (Exception e1) {
                        ssdpSock = new MulticastSocket(1900);
                    }
                    InetAddress group = InetAddress.getByName("239.255.255.250");
                    ssdpSock.joinGroup(group);
                    ssdpSock.setSoTimeout(0);
                    notifyAlive(group);
                    byte[] buf = new byte[4096];
                    while (running) {
                        java.net.DatagramPacket p = new java.net.DatagramPacket(buf, buf.length);
                        ssdpSock.receive(p);
                        String msg = new String(p.getData(), 0, p.getLength(), "UTF-8");
                        if (!msg.toUpperCase().startsWith("M-SEARCH")) continue;
                        String st = headerOf(msg, "ST");
                        String mx = headerOf(msg, "MX");
                        if (st == null) continue;
                        if (mx != null) {
                            try { Thread.sleep(Math.min(800, (long) (Math.random() * Integer.parseInt(mx.trim()) * 1000))); }
                            catch (Exception e) { }
                        }
                        answer(p.getAddress(), p.getPort(), st);
                    }
                } catch (Exception e) {
                    Log.e(TAG, "ssdp: " + e);
                }
            }
        }, "ssdp");
        ssdpThread.start();
    }

    static String headerOf(String msg, String name) {
        String[] lines = msg.split("\r\n");
        for (int i = 0; i < lines.length; i++) {
            int c = lines[i].indexOf(':');
            if (c > 0 && lines[i].substring(0, c).trim().equalsIgnoreCase(name))
                return lines[i].substring(c + 1).trim();
        }
        return null;
    }

    void answer(InetAddress addr, int port, String st) {
        String devType = "urn:schemas-upnp-org:device:MediaRenderer:1";
        String avt = SVC_AVT;
        String rcs = SVC_RCS;
        if ("ssdp:all".equals(st)) {
            send(addr, port, "upnp:rootdevice", udn + "::upnp:rootdevice");
            send(addr, port, udn, udn);
            send(addr, port, devType, udn + "::" + devType);
            send(addr, port, avt, udn + "::" + avt);
            send(addr, port, rcs, udn + "::" + rcs);
        } else if ("upnp:rootdevice".equals(st)) {
            send(addr, port, "upnp:rootdevice", udn + "::upnp:rootdevice");
        } else if (st.startsWith("uuid:")) {
            send(addr, port, udn, udn);
        } else if (devType.equals(st) || avt.equals(st) || rcs.equals(st)) {
            send(addr, port, st, udn + "::" + st);
        }
    }

    void send(InetAddress addr, int port, String st, String usn) {
        String resp = "HTTP/1.1 200 OK\r\n"
                + "CACHE-CONTROL: max-age=1800\r\n"
                + "EXT:\r\n"
                + "LOCATION: http://" + ip + ":" + PORT + "/dd.xml\r\n"
                + "SERVER: Linux/3.0 UPnP/1.0 AirBridge/1.0\r\n"
                + "ST: " + st + "\r\n"
                + "USN: " + usn + "\r\n"
                + "BOOTID.UPNP.ORG: 1\r\n"
                + "CONFIGID.UPNP.ORG: 1\r\n"
                + "\r\n";
        try {
            byte[] b = resp.getBytes("UTF-8");
            java.net.DatagramPacket p = new java.net.DatagramPacket(b, b.length, addr, port);
            if (ssdpSock != null) ssdpSock.send(p);
        } catch (Exception e) { }
    }

    void notifyAlive(InetAddress group) {
        String devType = "urn:schemas-upnp-org:device:MediaRenderer:1";
        String[] nts = { "upnp:rootdevice", udn, devType, SVC_AVT, SVC_RCS };
        String[] usn = { udn + "::upnp:rootdevice", udn, udn + "::" + devType,
                udn + "::" + SVC_AVT, udn + "::" + SVC_RCS };
        for (int i = 0; i < nts.length; i++) {
            String msg = "NOTIFY * HTTP/1.1\r\n"
                    + "HOST: 239.255.255.250:1900\r\n"
                    + "CACHE-CONTROL: max-age=1800\r\n"
                    + "LOCATION: http://" + ip + ":" + PORT + "/dd.xml\r\n"
                    + "NT: " + nts[i] + "\r\n"
                    + "NTS: ssdp:alive\r\n"
                    + "SERVER: Linux/3.0 UPnP/1.0 AirBridge/1.0\r\n"
                    + "USN: " + usn[i] + "\r\n"
                    + "BOOTID.UPNP.ORG: 1\r\n\r\n";
            try {
                byte[] b = msg.getBytes("UTF-8");
                ssdpSock.send(new java.net.DatagramPacket(b, b.length, group, 1900));
            } catch (Exception e) { }
        }
    }

    // ------------------------------------------------------------------ 工具
    void startMulticastLock() {
        try {
            WifiManager wm = (WifiManager) getSystemService(Context.WIFI_SERVICE);
            WifiManager.MulticastLock lock = wm.createMulticastLock("airbridge-dmr");
            lock.setReferenceCounted(false);
            lock.acquire();
        } catch (Exception e) { }
    }

    static String localIp() {
        return fallbackIp(null);
    }

    /** 优先 WiFi 地址，其次 192.168 网段，避免电视上多网卡时挑到虚拟网卡。 */
    static String fallbackIp(Context ctx) {
        if (ctx != null) {
            try {
                WifiManager wm = (WifiManager) ctx.getSystemService(Context.WIFI_SERVICE);
                int raw = wm.getConnectionInfo().getIpAddress();
                if (raw != 0) {
                    String s = (raw & 0xff) + "." + ((raw >> 8) & 0xff) + "."
                            + ((raw >> 16) & 0xff) + "." + ((raw >> 24) & 0xff);
                    if (!s.startsWith("0.")) return s;
                }
            } catch (Exception e) { }
        }
        String best = null;
        try {
            Enumeration<NetworkInterface> ifs = NetworkInterface.getNetworkInterfaces();
            while (ifs != null && ifs.hasMoreElements()) {
                NetworkInterface ni = ifs.nextElement();
                if (!ni.isUp() || ni.isLoopback()) continue;
                Enumeration<InetAddress> as = ni.getInetAddresses();
                while (as.hasMoreElements()) {
                    InetAddress a = as.nextElement();
                    if (!(a instanceof Inet4Address) || a.isLoopbackAddress()
                            || a.isLinkLocalAddress()) continue;
                    String s = a.getHostAddress();
                    if (best == null) best = s;
                    if (s.startsWith("192.168.")) return s;
                }
            }
        } catch (Exception e) { }
        return best != null ? best : "0.0.0.0";
    }

    String buildUdn() {
        try {
            String aid = Settings.Secure.getString(getContentResolver(), Settings.Secure.ANDROID_ID);
            if (aid == null) aid = "airbridge";
            byte[] d = MessageDigest.getInstance("MD5").digest(("airbridge-" + aid).getBytes("UTF-8"));
            StringBuilder sb = new StringBuilder("uuid:");
            for (int i = 0; i < 16; i++) {
                if (i == 4 || i == 6 || i == 8 || i == 10) sb.append('-');
                sb.append(String.format("%02x", d[i]));
            }
            return sb.toString();
        } catch (Exception e) {
            return "uuid:9a1c6d20-4c31-11ef-9c9a-0242ac130003";
        }
    }

    static String readLine(InputStream in) throws IOException {
        ByteArrayOutputStream b = new ByteArrayOutputStream();
        int c;
        boolean any = false;
        while ((c = in.read()) != -1) {
            any = true;
            if (c == '\n') break;
            if (c != '\r') b.write(c);
        }
        if (!any) return null;
        return new String(b.toByteArray(), "UTF-8");
    }

    static void reply(OutputStream out, int code, String reason, String ctype, String body) throws IOException {
        byte[] b = body.getBytes("UTF-8");
        String head = "HTTP/1.1 " + code + " " + reason + "\r\n"
                + "Content-Type: " + ctype + "\r\n"
                + "Content-Length: " + b.length + "\r\n"
                + "Connection: close\r\n\r\n";
        out.write(head.getBytes("UTF-8"));
        out.write(b);
        out.flush();
    }

    static void sendSubscribe(OutputStream out) throws IOException {
        String head = "HTTP/1.1 200 OK\r\n"
                + "SID: uuid:sub-" + System.currentTimeMillis() + "\r\n"
                + "TIMEOUT: Second-1800\r\n"
                + "Content-Length: 0\r\n"
                + "Connection: close\r\n\r\n";
        out.write(head.getBytes("UTF-8"));
        out.flush();
    }

    static String actionOf(String body) {
        if (body == null) return "";
        int i = body.indexOf("<u:");
        if (i < 0) return "";
        int s = i + 3;
        int e = s;
        while (e < body.length() && (Character.isLetterOrDigit(body.charAt(e)) || body.charAt(e) == '_')) e++;
        return body.substring(s, e);
    }

    static String tag(String body, String name) {
        if (body == null) return null;
        int i = body.indexOf("<" + name);
        if (i < 0) return null;
        int gt = body.indexOf('>', i);
        if (gt < 0) return null;
        if (body.charAt(gt - 1) == '/') return "";
        int j = body.indexOf("</" + name, gt);
        if (j < 0) return null;
        return unesc(body.substring(gt + 1, j));
    }

    static String unesc(String s) {
        return s.replace("&lt;", "<").replace("&gt;", ">")
                .replace("&quot;", "\"").replace("&apos;", "'").replace("&amp;", "&");
    }

    static String esc(String s) {
        if (s == null) return "";
        return s.replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;");
    }
}
