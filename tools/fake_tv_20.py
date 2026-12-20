"""伪电视 2.0：验证 AirBridge 2.3 / APK 2.0（不碰真电视）。

模拟内容：
  视频 5004：重排窗口 + NACK 重传请求 + 超时跳过要关键帧；带外 KA/BYE 计数；STAT 每秒回传。
  音频 5005：与电视端 AudioPlayer 2.0 同一套重组逻辑——纯 PCM 块（20ms = 4 个等长包，首包 Marker）：
             按 seq 相对块起点推算段号；4 段齐全入队，缺段算"补零块"；校验没有 Marker 位错误。
参数： python fake_tv_20.py <秒> <模式> [dbgfile]
  模式 clean = 只验协议与音频块完整性；abr = 第 7~12 秒注入未恢复丢包，观察自适应码率先降后升；
  模式 arq = 每 23 个视频包人为丢 1 个，检验 NACK 重传 + 重排恢复；clean/arq 下音频每 19 包丢 1。
"""
import json
import socket
import struct
import sys
import time
DBG_PATH = sys.argv[3] if len(sys.argv) > 3 else None
def DBG(m):
    if DBG_PATH:
        with open(DBG_PATH, "a") as f: f.write("%.3f %s\n" % (time.monotonic() - start, m))

DUR = float(sys.argv[1]) if len(sys.argv) > 1 else 16.0
MODE = sys.argv[2] if len(sys.argv) > 2 else "abr"
PC = ("127.0.0.1", 5006)
MTU = 1200
MAX_AHEAD = 448


def make_sock(port):
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    s.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 8 * 1024 * 1024)
    s.bind(("0.0.0.0", port))
    s.setblocking(False)
    return s


ctrl = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)


def send_ctrl(msg):
    try:
        ctrl.sendto(msg.encode("ascii"), PC)
    except Exception:
        pass


vsock = make_sock(5004)
asock = make_sock(5005)
start = time.monotonic()
end = start + DUR

# ---------------- video ----------------
v_expected = None
v_buf = {}
v_deadline = None
v_lost = 0
v_rec = 0
v_pkts = 0
v_bytes = 0
v_nacks = 0
v_last_nack = 0.0
v_last_key = 0.0
v_key_reqs = 0
v_seen = 0
v_drop_every = 23 if MODE == "arq" else 0
v_injected_drops = 0
v_ack_sent = False


def v_request_key(now):
    global v_last_key, v_key_reqs
    if now - v_last_key < 0.25:
        return
    v_last_key = now
    v_key_reqs += 1
    send_ctrl("AIRBRIDGE-TV KEYFRAME")


def v_process(data):
    global v_pkts, v_bytes
    v_pkts += 1
    v_bytes += len(data)


def v_drain():
    global v_expected, v_rec
    while v_expected in v_buf:
        d = v_buf.pop(v_expected)
        v_rec += 1
        v_process(d)
        v_expected = (v_expected + 1) & 0xFFFF


def v_nack(now):
    global v_last_nack, v_nacks
    if now - v_last_nack < 0.014 or not v_buf:
        return
    furthest = max((k - v_expected) & 0xFFFF for k in v_buf)
    miss = []
    for d in range(furthest):
        s = (v_expected + d) & 0xFFFF
        if s not in v_buf:
            miss.append(s)
            if len(miss) >= 24:
                break
    if not miss:
        return
    v_last_nack = now
    v_nacks += 1
    send_ctrl("AIRBRIDGE-TV NACK " + " ".join(str(x) for x in miss))


v_dropped_once = set()
v_ka = 0
v_bye = 0
v_ka_pv = 0            # APK 2.2：KA 里带 " pv=" 的条数（PC 2.5+）
v_ka_cap = 0           # 带 " cap=" 的条数
v_ka_shown = ""


def v_on_packet(data, now):
    global v_expected, v_deadline, v_lost, v_seen, v_injected_drops, v_ka, v_bye, v_ka_pv, v_ka_cap, v_ka_shown
    if len(data) >= 12 and data[:2] == b"AI":
        # 带外小包：不是 RTP（首字节 'A'），不占 seq、不进重排缓冲。
        if data.startswith(b"AIRBRIDGE-BYE"):
            v_bye += 1
            DBG("BYE #%d" % v_bye)
        elif data.startswith(b"AIRBRIDGE-KA"):
            v_ka += 1
            if b" pv=" in data:
                v_ka_pv += 1
                if not v_ka_shown:
                    v_ka_shown = data.decode("ascii", "replace")
            if b" cap=" in data:
                v_ka_cap += 1
        return
    if len(data) < 13:
        return
    seq = struct.unpack(">H", data[2:4])[0]
    if v_expected is None:
        v_expected = seq
    # 模拟无线丢包：每 v_drop_every 个"下一个期望的"新包在网络上丢掉一次（重传的不再丢）
    if v_drop_every and seq == v_expected:
        v_seen += 1
        if v_seen % v_drop_every == 0 and seq not in v_dropped_once:
            v_dropped_once.add(seq)
            v_injected_drops += 1
            return
    diff = (seq - v_expected) & 0xFFFF
    if diff == 0:
        v_process(data)
        v_expected = (seq + 1) & 0xFFFF
        v_drain()
        if not v_buf:
            v_deadline = None
        return
    if diff <= MAX_AHEAD:
        v_buf[seq] = data
        if v_deadline is None:
            v_deadline = now + 0.045
        v_nack(now)
        return
    if diff > 32768:
        return
    DBG("SKIP diff=%d expected=%d seq=%d buf=%d" % (diff, v_expected, seq, len(v_buf)))
    v_lost += diff
    v_buf.clear()
    v_process(data)
    v_expected = (seq + 1) & 0xFFFF
    v_drain()
    v_request_key(now)


def v_tick(now):
    global v_expected, v_lost, v_deadline
    if v_deadline is not None and now >= v_deadline:
        ahead = [((k - v_expected) & 0xFFFF) for k in v_buf]
        if ahead:
            far = min(ahead)
            v_lost += far
            v_expected = (v_expected + far) & 0xFFFF
            v_deadline = None
            v_drain()
            v_request_key(now)
        else:
            v_deadline = None


# ---------------- audio（2.3 / APK 2.0：纯 PCM 块 = 4 个等长包，首包 Marker） ----------------
a_start = None
a_mask = 0
a_block_bytes = 3840
a_part_bytes = 960
a_blocks = 0
a_full = 0
a_hole = 0
a_parts = 0
a_dup = 0
a_marker_bad = 0
a_payload_ok = 0
a_injected_drops = 0
a_seen = 0
a_bytes = 0
a_silence = 0
a_last_ns = 0.0
a_pt_other = 0
a_len_bad = 0
a_drop_every = 19 if MODE in ("clean", "arq") else 0


def a_emit():
    global a_mask, a_blocks, a_full, a_hole
    if a_mask == 0:
        return
    a_blocks += 1
    if a_mask == 15:
        a_full += 1
    else:
        a_hole += 1
    a_mask = 0


def a_finish_timeout(now):
    global a_start
    if a_mask != 0 and a_last_ns and now - a_last_ns > 0.060:
        a_emit()
        if a_start is not None:
            a_start = (a_start + 4) & 0xFFFF


def a_on_pcm(seq, payload, marker, now):
    global a_start, a_mask, a_seen, a_injected_drops, a_parts, a_dup, a_marker_bad, a_payload_ok, a_last_ns, a_len_bad
    a_seen += 1
    if a_drop_every and a_seen % a_drop_every == 0:
        a_injected_drops += 1
        return
    if a_start is None:
        a_start = seq
    d = (seq - a_start) & 0xFFFF
    if d >= 32768:
        a_dup += 1
        return
    if d >= 4:
        a_emit()
        blocks = d // 4
        a_start = (a_start + blocks * 4) & 0xFFFF
        d -= blocks * 4
    part = d
    if (part == 0) != marker:
        a_marker_bad += 1
        if a_marker_bad <= 10: DBG("MARK seq=%d part=%d mark=%s d=%d start=%s" % (seq, part, marker, d, a_start))
    if len(payload) != a_part_bytes:
        a_len_bad += 1
    if any(payload):
        a_payload_ok += 1
    a_parts += 1
    a_mask |= (1 << part)
    a_last_ns = now
    if a_mask == 15:
        a_emit()
        a_start = (a_start + 4) & 0xFFFF


def a_parse(data, now):
    global a_bytes, a_block_bytes, a_part_bytes, a_start, a_silence, a_pt_other
    if len(data) < 13:
        return
    if (data[0] & 0xC0) != 0x80:
        return
    pt = data[1] & 0x7F
    mark = (data[1] & 0x80) != 0
    seq = struct.unpack(">H", data[2:4])[0]
    payload = data[12:]
    a_bytes += len(data)
    if pt == 98:
        if len(payload) >= 8:
            rate, ch = struct.unpack("<IH", payload[0:6])
            if 8000 <= rate <= 48000 and ch in (1, 2):
                a_block_bytes = rate // 50 * 2 * ch
                a_part_bytes = (a_block_bytes + 3) // 4
        return
    if pt == 99:
        a_silence += 1
        a_emit()
        if a_start is not None:
            a_start = (a_start + 4) & 0xFFFF
        return
    if pt == 97:
        a_on_pcm(seq, payload, mark, now)
    else:
        a_pt_other += 1


# ---------------- main loop ----------------
inject_loss = 0
last_stat = 0.0
last_tick = 0.0
keyframe_sent_at = None

while True:
    now = time.monotonic()
    if now >= end:
        break
    elapsed = now - start
    for sock, kind in ((vsock, "v"), (asock, "a")):
        while True:
            try:
                data, src = sock.recvfrom(4096)
            except BlockingIOError:
                break
            except OSError:
                break
            if kind == "v":
                if not v_ack_sent:
                    v_ack_sent = True
                    # 与 APK 2.2 一致：OK/STAT 尾部带 " pv=2 cap=0x1f"（NACK|KEYFRAME|AUDIO_PCM20|STAT|PLC）
                    send_ctrl("AIRBRIDGE-TV OK pv=2 cap=0x1f")
                v_on_packet(data, now)
            else:
                a_parse(data, now)
    v_tick(now)
    a_finish_timeout(now)

    if now - last_tick >= 0.25:        # 每 250ms 记一次心跳，别让调试写盘拖慢伪电视
        last_tick = now
        DBG("tick v=%d a=%d blocks=%d full=%d hole=%d buf=%d" % (v_pkts, a_bytes, a_blocks, a_full, a_hole, len(v_buf)))
    if MODE in ("clean", "abr") and keyframe_sent_at is None and elapsed >= 3.0 and v_pkts > 0:
        keyframe_sent_at = now
        v_request_key(now)

    if now - last_stat >= 1.0:
        last_stat = now
        if MODE == "abr" and 7.0 <= elapsed < 12.0:
            inject_loss += 6
        send_ctrl("AIRBRIDGE-TV STAT vloss=%d vrec=%d vdrop=0 vdec=%d abuf=118 arec=0 apad=0 ares=0 ahole=%d rssi=-52 pv=2 cap=0x1f"
                  % (v_lost + inject_loss, v_rec, v_pkts, a_hole))
    time.sleep(0.002)

res = {
    "mode": MODE,
    "video_packets_processed": v_pkts,
    "video_bytes": v_bytes,
    "video_nack_sent": v_nacks,
    "video_recovered_from_reorder": v_rec,
    "video_skipped_lost": v_lost,
    "video_injected_drops": v_injected_drops,
    "video_keyframe_requests": v_key_reqs,
    "audio_block_bytes": a_block_bytes,
    "audio_part_bytes": a_part_bytes,
    "audio_blocks": a_blocks,
    "audio_full_blocks": a_full,
    "audio_hole_blocks": a_hole,
    "audio_parts_received": a_parts,
    "audio_nonzero_parts": a_payload_ok,
    "audio_injected_drops": a_injected_drops,
    "audio_dup_or_old": a_dup,
    "audio_marker_errors": a_marker_bad,
    "audio_part_len_bad": a_len_bad,
    "audio_silence_markers": a_silence,
    "audio_other_pt": a_pt_other,
    "audio_bytes": a_bytes,
    "out_of_band_keepalive": v_ka,
    "out_of_band_keepalive_with_pv": v_ka_pv,
    "out_of_band_keepalive_with_cap": v_ka_cap,
    "keepalive_sample": v_ka_shown,
    "out_of_band_bye": v_bye,
}
print(json.dumps(res, ensure_ascii=False, indent=2))