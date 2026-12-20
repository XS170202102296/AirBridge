# 版本沿革

AirBridge 从「Windows 电脑 → 老安卓电视（Android 4.4.4，armv7 四核 A7 / 1 GB 内存）」的真机目标出发，逐版迭代而来。这里记录每个版本解决的真实问题和做法（含被证伪的假设，避免后来者重走）。

## 2.5 / APK 2.2 — 协议版本与能力协商、音频 5 ms 丢包隐藏、CI 与自动 Release

起因：外部代码评审指出三个真问题——控制包没有协议版本号与能力协商（兼容矩阵靠人工记）、控制面无防护（按决定只写文档，不改代码）、音频丢 1 个 5 ms 载荷包就会让整个 20 ms 块补零。核对代码后确认：实际实现丢包只缺该 5 ms 段（另 3 段照常播放），但"补零"仍是硬切，听感上有一声 click；README 旧表述「20 ms 块补零」也不准确。

### A. 协议版本号 + capability 协商（`pv` / `cap`）

- 不新增握手包、端口或线程：只在已有控制文本消息末尾追加空格分隔 token。
  - 电脑端 KA：`AIRBRIDGE-KA pv=2 cap=0x2f`（老 APK 只匹配前缀 `AIRBRIDGE-KA`，尾部忽略）。
  - 电视端上线：`AIRBRIDGE-TV OK pv=2 cap=0x1f`；`STAT` 尾部追加 ` pv=2 cap=0x1f`（老电脑端只认已有 `key=value`，多出来的 token 忽略）。
- 能力位：`1` 视频 NACK、`2` 关键帧请求、`4` 音频 PCM20、`8` STAT、`16` 音频 PLC、`32` ABR。`CAP_TV = 0x1f`，`CAP_PC = 0x2f`。
- 解析：`startsWith` 前缀容错 + 逐 token 解析（十六进制只认 `0x` + 合法数字、十进制最多 8 位、负数/非法返回 -1）；缺失按 `pv=1` 兼容，**不阻塞推流**。
- 电视端：收到 `pv>0` 但缺 `CAP_AUDIO_PCM20`（2.3 之前的旧音频协议）时停用电视端声音并提示；完全不带 `pv` 的老电脑端按 pv1 照常放行。电脑端日志在首次解析到对端协议时写一行 `tvproto pv=2 cap=0x1f`，`tvstat` 行尾带 `pv=`。
- 开销：带宽 +< 0.5 kbps（每 2 s 一个 KA、每秒一个 STAT 各多 ~20 字节），延迟 0，无新线程 / socket。

### B. 音频 5 ms 丢包隐藏（PLC，仅电视端）

- 每个 20 ms 块 = 4 个 5 ms 段（各 960 B）。某一省缺段时原实现直接补零（从有声硬切到静音再硬切回来）。
- 新增 `Plc.java`（纯 Java，无分配，复用 `AudioPlayer` 的输出缓冲）：
  - 块内 4 段全满：**逐字节原样输出，零改动**。
  - 有缺段：连续缺口成组，整段缺口共用一个从 1 线性衰减到 0 的 16.16 包络，源取紧邻的上一有效段（段 0 缺口用上一块末尾 5 ms `prevTail`；缺口 > 5 ms 时 5 ms 循环；首块无历史补零）；缺口后第一个有效段开头做 1 ms（48 帧）线性淡入。
  - 块以缺口结尾时给下一块置 `fadeNext`，下一块开头同样淡入。
- 不动 `primeMs` / jitter 缓冲 / 时序：不发包、不等待、不加延迟、不加带宽；丢包时计算量约 480 次乘加（5–20 µs），稳态零开销。
- 统计：电视端 `STAT` 增加 `ahole=<丢块数>`；电脑端 `tvstat` 日志与界面显示「音频丢块 N」。仍然**不做音频重传**——是否上"每块单次 NACK"等真机 `ahole` 数据再定，且必须真机 A/B，避免重蹈 1.8/1.9 FEC 颤音覆辙。

### C. 安全（只写文档，不改代码）

- 按决定不在代码里加加密 / 鉴权：明确写出无加密、控制面无鉴权、APK 下载无校验、`pv/cap` 非安全机制的后果，以及用户侧缓解（可信局域网、防火墙只放行专用网络、不要映射公网、访客 SSID 隔离）。见 README「安全与威胁模型」。

### D. 工程化（P1）

- `.github/workflows/ci.yml`：`test`（JVM 63 项）/ `build-windows`（MSVC + .NET 8）/ `build-apk`（Android SDK build-tools 34 + platform 34，支持用仓库 Secrets 正式签名，未配置回退调试签名）；推送 `v*` 标签时 `release` job 自动打包 zip + 单文件 + `SHA256SUMS.txt` 并用 `gh release create --generate-notes` 发布。
- README 修正措辞：自研的是 RTP / FU-A 封装、重传、重排、ABR、PLC 这层传输胶水，H.264 编解码由系统组件完成；补充自编译调试签名与官方 Release 签名不同、不能覆盖安装需先卸载的说明；音频边界一节改写为"只缺 5 ms 段 + 5 ms PLC + 不做重传"。
- 测试：新增 `PlcTest`（纯 Java：decayFill / fadeIn / concealBlock 各类缺口、跨块淡入、单声道；Proto 常量、tail/tvHello、tokenInt 边界、老 16 字节 KA），`tests/avctest/run.ps1` 依次跑 AvcDecoder（24 项）与 PlcTest（39 项），共 63 项。
- `tools/fake_tv_20.py` 同步输出带 `pv/cap` 的 OK/STAT 并统计 `out_of_band_keepalive_with_pv` / `_with_cap`。

**验证（2.5 本地构建）**：JVM 63 项 ALL PASS；伪电视 clean 10 s：625 帧 / 58.6 fps / enc 3.5–3.7 ms、CPU 3.1%，KA 16/16 带 `pv=2 cap=0x2f`，日志 `tvproto pv=2 cap=0x1f`、`tvstat ... ahole=0 pv=2`。尚未做 2.5 真机长时间测试（默认路径与音频全满块不变）。

## 2.4 / APK 2.1 — 拖动鼠标残影的根因与解码器参考链保护

真机反馈（2.3 / APK 2.0，音频已正常）：拖鼠标电视卡顿时出现两个鼠标，一个是残影。

**排查**：

- 2.2 的假设「NV12 纹理被多帧编码器覆盖」在真机日志上不成立：`MFT D3D11 input: 0x80004001`，实际走 `nv12-readback`（单线程 CPU 读回），抓屏/转换/读回串行，不存在纹理交错；2.2 加 8 块纹理池后残影仍复现。
- 网络侧无异常：52–53 fps、`pending=4`、`retransmitted=119 / requested=119`，强制关键帧 83 / 71 ms 内出 IDR；重排窗/跳缺口/等关键帧逻辑逐行审查未发现漏放 P 帧。
- **真因在电视端 `AvcDecoder` 的丢帧方式**：`submit()` 覆盖未取走的待解帧、`dequeueInputBuffer(2000)` 超时丢帧、`acquire()` 无空闲槽丢帧（还会让同一帧后半个 NAL 半截入队）——这些丢弃发生在喂进 MediaCodec **之前**，后面的 P 帧照喂，解码器参考帧停在丢帧之前，编码器的 skip/残差落到错误参考上，旧鼠标位置留在解码器 DPB 里直到下一个 IDR（GOP 2 s）才消失。
- 加剧因素：每帧 3–4 次堆分配（`fuBuf.toByteArray()` 60 fps 下 0.6–2.4 MB/s、单 NAL `new byte[len-hdr]`、二次拷贝、KA 包 `new String` + `Charset.forName`）→ 老 Dalvik GC 停顿 → 解码/RTP 线程同时停顿 → 覆盖/溢出丢帧。
- 顺带发现死锁：SPS/PPS 变化置 `needReconfig` 后 `writeNal` 直接 return，`cur` 永不为非空 → 永不恢复。

**APK 2.1**：

- 参考链保护 resync：任何丢帧/排队溢出/参数集变化/解码出错 → 作废当前帧与排队帧，丢弃所有非 IDR 的 NAL，向电脑端发 `KEYFRAME`（150 ms 限频），拿到 IDR 才恢复。
- 排队从 1 帧 pending 改为 5 槽（解码中 1 + 排队 3 + 拼装 1），队满整体作废（不半截丢帧）。
- `dequeueInputBuffer(4000)`，失败走 resync；输出侧仍允许丢已解码旧帧（不影响参考帧），去掉废弃的 `getOutputBuffers` 路径。
- 零拷贝：`Sink.onNal(buf,off,len,ts)`，单 NAL 不再 `new byte`，FU-A 复用 `FuBuf.raw()`，KA/BYE 改字节比较。
- 参数集变化：释放旧解码器 → 丢非 IDR → 拿 IDR 后按新参数重建。
- STAT 追加 `vsync=<重同步次数>`；电视状态行显示「重同步 N」。

**PC 2.4**：解析 `vsync`；日志在 `vloss/vdrop/vsync` 变化时输出 `tvstat ...` 一行；界面详情加「画面重新同步 N」。音频与协议未变。

**验证**：JVM 桩测试 4 组 24 项全过；伪电视 clean 12 s（54.9 fps、enc 3.7–4.0 ms、关键帧 83 ms 内出 IDR）、arq 22 s（丢 30 包、重传恢复 29/30、跳缺口 0、57–60 fps）。

## 2.3 / APK 2.0 — 音频改回稳健的“正常方案”

1.8/1.9 自造的音频机制导致真机「断断续续、声音很奇怪」：水位估算（墙钟/`getTimestamp` 不可靠）跌破阈值就往正在播的声音里补静音；XOR 校验包/分片环在丢包时块边界错位。

- 删除 XOR 校验包、FEC、硬件时间戳校时、水位补静音/丢块。
- 音频 = 48 kHz 立体声 16 bit PCM，20 ms 块（3840 B）严格等分 4 个 960 B 载荷包，同块共用 RTP 时间戳、**首包 Marker=1**；PT 98 格式包 / PT 99 静音包走旁路不占 seq。200 包/s、1.555 Mbps（1.9 为 2.04 Mbps / 约 250 包/s）。
- 电视端 `AudioPlayer` 整文件重写：按 seq 相对块起点推算段号（每段 960 B），4 段齐入队，缺段等到下一块首包或 60 ms 超时补零；启动一次性预灌 `lead+35 ms` 静音，之后来一块写一块，积压超过 `prime+350 ms` 才丢一块。
- 修掉 PC 端 WASAPI 不规则帧数让攒块溢出 3840 B 发成 5 包的问题（`while` 严格量化 + `FlushTail()`）。
- 修掉 TV 端拼装器 `d>=4` 分支多跳一整块的 bug。
- 伪电视 2.0 clean 12 s：687 块（完整 543 / 缺段 144 = 注入 144），Marker/长度/重复错位全 0，KA 23、BYE 3。

## 2.2 / APK 1.9 — 纹理池、等关键帧、自动退出

- 原生 NV12 纹理池 8 块（按编码器实际消化序号回收），消除多帧编码时转换器覆盖编码器在用纹理的假设。
- `RtpVideo` 新增 `waitingKey`：跳缺口/大跳变后只放行 SPS/PPS 与下一个 IDR。
- 带外小包 `AIRBRIDGE-BYE`（停止时 3 份）/ `AIRBRIDGE-KA`（每 500 ms，保活）：首字节 `'A'` 非 RTP，不占 seq，老 APK 忽略。电视端 3.5 s 无视频包也无心跳 → 自动退出镜像。
- 音频攒 20 ms 块 + XOR 校验包（2.3 已移除）。

## 2.1 / APK 1.8 — 链路深度优化

- 电视端 512 槽重排窗（448 包超前）+ NACK（14 ms 限频、一次 ≤24 个 seq）；电脑端 1024 包发送历史 1:1 原样重发。
- 缺 45 ms 补不上 → 跳到最近缓存包并回 `KEYFRAME`；电脑端 250 ms 限频写原生控制通道强制 IDR（设一次 → 等 6 帧 → 无则重试 → 120 帧放弃）。
- 自适应码率 ABR：电视每秒回 `STAT`，按 `vloss` 降/升码率；GOP = 2×帧率。
- 音频（当时）：10 ms 块拆 2 数据包 + 1 XOR 校验包（后续版本已替换）。

## 2.0 — 桌面端界面重做

- 顶部收成「01 连接电视」「02 开始镜像」两张步骤卡；诊断信息收进底部状态栏与「正在播放」卡片小字。
- 四张带规格的画质卡片（流畅 540p·60 / 清晰 720p·45 / 低延迟 720p·30 / 实验 1080p·30），选中后写明帧率与码率；通道按钮下方直接写延迟与推荐度。
- 播放列表新增「规格」列、总数/总时长、正在投放标记 ▶、悬停提示完整路径。
- 画质、通道、音量、声音开关、转码开关、窗口尺寸与位置写入 `preferences.ini`；记住上次选的电视。
- `Theme.cs` 全自绘控件（圆角卡片、扁平按钮、状态标签、滑条、画质卡片），最小窗口 1060×820。

## 1.6 / 1.7 — 声音一起投

- 自研音频链路：WASAPI loopback（系统正在播放的声音）→ 16 bit 立体声 48 kHz，20 ms/块，带 QPC 时间戳 → 原生 stdout → RTP PT 97（UDP 5005）→ 电视端 `AudioPlayer`（AudioTrack）。
- 音画同步：视频帧时间戳 = 到达发送端时刻；音频块时间戳 = 采集时刻 + lead（`15 + 编码队列帧数/帧率×1000 + 单帧编码毫秒`）；电视端开播前预灌 `lead + 35 ms` 静音。实测音频领先视频 85.8 ms（lead 估计 86 ms，残差 0.2 ms）。
- 不用 AAC：电视端 AAC 要么软解要么自封 ADTS；PCM 多花约 1.4 Mbps 换零解码、零重采样、零同步误差。
- 1.7 修正：不再用 `getPlaybackHeadPosition()` 算水位（老 ROM 不可靠），改墙钟推算；投屏期间持有 `WIFI_MODE_FULL_HIGH_PERF` WifiLock。
- 主程序子进程挂 Job Object，父进程被杀时原生采集进程一并退出。

## 1.5 及以前 — 采集编码管线

- 1.5：`CODECAPI_AVEncNumWorkerThreads` 交给 MFT 自决（写死 2/4 线程只有 32–36 fps，交回 MFT 后 59.8–60.7 fps）；原生进程默认 AboveNormal 优先级；`--prio normal|high` 可改。
- 1.4：Windows.Graphics.Capture 事件驱动抓屏 → D3D11 视频处理器（缩放 + BGRA→NV12）→ Media Foundation H.264 → 自研 RTP（FU-A，MTU 1200）→ 电视端 MediaCodec 硬解。取代 ffmpeg `ddagrab`（轮询式，静止桌面也每 16 ms 抓一次并下载 BGRA）与 DLNA/MPEG-TS 兼容通道（2–4 s 延迟，仍保留作放文件/链接用）。