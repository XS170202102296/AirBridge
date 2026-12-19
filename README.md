# AirBridge

**给「Windows 电脑 → 老安卓电视」用的低延迟屏幕镜像工具**：把电脑画面和系统声音一起投到电视上，局域网延迟约 0.1–0.3 秒。
为低配电脑（Surface Pro 一代级：i5-3317U / HD 4000）和老旧 Android 4.4 电视（armv7 四核 A7、1 GB 内存）设计：电脑端原生捕获编码进程只占 1–3% CPU，电视端只做「收包 → 硬解 → 显示」。

> 许可：GPL-3.0（见 [LICENSE](LICENSE)）。仓库只含自研源码与测试脚本，**不含任何第三方二进制**（JDK、Android SDK、ffmpeg 等均需自备）。

## 下载预编译版本

不想自己编译的话，直接到 [**Releases**](https://github.com/XS170202102296/AirBridge/releases) 下载：

| 文件 | 说明 |
|---|---|
| `AirBridge-2.4-win-x64.zip` | 推荐：解压即用，含电脑端 exe、原生捕获编码模块、电视端 APK 与本说明 |
| `AirBridge.exe` | 电脑端主程序（需 .NET 8 Desktop Runtime x64） |
| `AirBridge.Native.exe` | 原生捕获 / H.264 编码模块，放到 `bin\` 目录（压缩包里已含） |
| `AirBridgeTV.apk` | 电视端（Android 4.4.4 及以上），可直接覆盖升级 |

## 特性

- **画面**：Windows.Graphics.Capture 事件驱动抓屏（画面不动就不回调，静态桌面 CPU 接近 0）→ D3D11 视频处理器（缩放 + BGRA→NV12）→ Media Foundation H.264 硬编（Baseline、无 B 帧）→ 自研 RTP（H.264 FU-A，NACK 重传、512 槽重排窗、缺口跳过、按需强制关键帧、自适应码率）→ 电视端 MediaCodec 硬解到 SurfaceView。
- **声音**：WASAPI loopback 采集**系统正在播放的声音**（不是麦克风）→ 48 kHz 立体声 16 bit PCM，20 ms 一块 → 独立 UDP 端口 → 电视端 AudioTrack 直写；零解码、零重采样。音频块时间戳 = 采集时刻 + 视频管线延迟（lead），两路落在同一时间轴上，音画同步。
- **稳定与抗丢包**：电视端每秒回传 `STAT`（丢包/恢复/丢帧/解码/缓冲），电脑端按丢包自适应升降码率；UDP 侧 NACK 重传 1:1 原样重发；带外保活/退出小包（画面静止不误退，停止投屏电视自动退出）；电视端解码器**参考链保护**（任何丢帧都作废后续 P 帧、等下一个 IDR 再解，杜绝拖动鼠标时的残影）。
- **兼容通道**：DLNA / MPEG-TS（电视自带播放器，2–4 秒延迟，用于放文件/链接）。
- **桌面端**：.NET 8 WinForms，深色主题全自绘；「01 连接电视 / 02 开始镜像」两步卡片；四档画质；设置写入 `preferences.ini`（画质、通道、音量、声音开关、窗口位置、上次选的电视）。
- **电视端**：单个 APK（约 33 KB，minSdk 19），无第三方依赖；状态叠加层显示 丢帧 / 重同步 / 补音 计数。

## 数据流

```
Windows.Graphics.Capture（事件驱动，BGRA 纹理留在 GPU）
        ↓
ID3D11VideoProcessor（显卡缩放 + 色彩空间转换 BGRA→NV12）
        ↓
NV12 纹理池（多帧编码器同时排队 4 帧也不会互相覆盖）
        ↓
Media Foundation H.264 编码器（多帧模式，GOP≈2 s，无 B 帧）
        ↓
裸 Annex-B（每帧带 AUD，IDR 前带 SPS/PPS）
        ↓ stdout → 主程序 NalSplitter / RtpSender（FU-A，MTU 1200，NACK 历史缓存）
UDP 5004 ───────────────────────────────────────────────→ 电视端 RtpVideo
                                                          （重排窗 / NACK / 跳缺口 / 等关键帧）
                                                              ↓
                                                          AvcDecoder（MediaCodec 硬解，参考链保护）
                                                              ↓
                                                          SurfaceView

WASAPI loopback（系统声音）
        ↓ 48 kHz / 16 bit / 立体声，20 ms 一块（3840 B）
RTP 5005（每块 4 个 960 B 等长包，同块共用时间戳，首包 Marker）──→ 电视端 AudioPlayer（AudioTrack）
```

## 端口与协议

| 用途 | 传输 | 端口 | 说明 |
|---|---|---|---|
| 视频 RTP | UDP | 5004 | PT 96，H.264 FU-A（MTU 1200）。带外小包 `AIRBRIDGE-KA` / `AIRBRIDGE-BYE`（非 RTP，首字节 `'A'`）也发往此端口，不占 seq |
| 音频 RTP | UDP | 5005 | PT 97，PCM 20 ms 块 = 4 × 960 B 载荷包（RTP 包 972 B），同一块 4 包共用时间戳、首包 Marker=1；PT 98 格式包（10 B）/ PT 99 静音包（4 B）走旁路不占 seq |
| 控制 / 回执 | UDP | 5006（电脑端收） | `AIRBRIDGE-TV OK`、`AIRBRIDGE-TV STAT ...`（每秒）、`NACK ...`、`KEYFRAME ...` |
| APK 下载 | HTTP/TCP | 18923 | 电视浏览器打开 `http://<电脑IP>:18923/apk` |
| DLNA 发现 | SSDP/UDP | 1900 | M-SEARCH |

视频码率：流畅档 2.5 Mbps；ABR 可在 50%–135%（≤6000 kbps）之间自动调整。
音频码率：1.555 Mbps（200 包/s）。

## 仓库结构

```
cs/AirBridge/        Windows 主程序（C# / .NET 8 WinForms）：界面、RTP 打包与重传、音频采集客户端、ABR、DLNA 兼容通道、APK 下载服务
native/              原生采集/编码模块（C++ / MSVC / D3D11 / Media Foundation），静态链接 CRT，无 VC 运行库依赖
tvapp/               电视端 APK（Java，minSdk 19）：RtpVideo（重排/NACK）、AvcDecoder（硬解 + 参考链保护）、AudioPlayer、MainActivity
tests/avctest/       电视端解码器状态机的 JVM 桩测试（桩 MediaCodec 记录被喂进解码器的帧；24 项检查）
tools/fake_tv_20.py  协议级“伪电视”：本机回环验证视频 RTP/NACK/重排、音频 PCM 拼块、带外包
docs/CHANGELOG.md    版本沿革与真机问题复盘
```

## 画质档位

| 档位 | 分辨率 · 帧率 | 视频码率 | 编码队列 | 说明 |
|---|---|---|---|---|
| 流畅（默认） | 960×540 @ 60 | 2.5 Mbps | 4 帧 | 最顺滑，低配机默认 |
| 清晰 | 1280×720 @ 45 | 4.5 Mbps | 4 帧 | 文字更清楚，吃 CPU |
| 低延迟 | 1280×720 @ 30 | 3 Mbps | 0–1 帧（切片模式） | 最跟手，帧率较低 |
| 实验 | 1920×1080 @ 30 | 5 Mbps | 4–5 帧 | 仅新机器可试 |

自适应码率（ABR）：电视回传的 `vloss` 每秒丢包 ≥ 2 且丢包率 > 0.4% 时按 0.88 / 0.8 / 0.65 逐级降码率（下限 50%），连续 3 秒零丢包后 +8% 回升（上限 135%、≤ 6000 kbps）。GOP = 2 × 帧率（2 秒一个 IDR）。

## 构建

### 环境要求

- Windows 10 1809+ / 11 x64
- **.NET 8 SDK**：编译电脑端。运行电脑端需要 .NET 8 Desktop Runtime（或自行加 `--self-contained true` 发布成独立包）
- **Visual Studio 2022 Build Tools**：勾选“使用 C++ 的桌面开发”（含 MSVC v143 与 Windows 10/11 SDK），编译原生模块
- **JDK 17+**：编译电视端（javac / d8 / jarsigner / keytool）
- **Android SDK**：`build-tools`（需要 `aapt2.exe` 与 `lib\r8.jar` 或 `lib\d8.jar`）以及任一 `platforms\android-*`（`android.jar`）
- 可选：`ffmpeg.exe`（放在 `dist\bin\`）供 DLNA 兼容通道/回退抓屏使用，不属于本仓库

### 命令（在仓库根目录执行）

```powershell
# 1) 原生采集/编码模块 → dist\bin\AirBridge.Native.exe
pwsh -File native\build.ps1

# 2) Windows 主程序 → dist\AirBridge.exe
dotnet publish cs\AirBridge\AirBridge.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o dist

# 3) 电视端 APK → dist\tv\AirBridgeTV.apk
pwsh -File tvapp\build.ps1 -Jdk "C:\Program Files\Java\jdk-17" -AndroidSdk "$env:LOCALAPPDATA\Android\Sdk"
```

说明：

- `native\build.ps1`：自动通过 vswhere 找 Visual Studio；找不到时可用 `-VsPath "<安装目录>"` 指定。
- `tvapp\build.ps1`：`-Jdk` / `-AndroidSdk` 参数也可用环境变量 `JAVA_HOME` / `ANDROID_HOME` 代替。中间文件放在纯 ASCII 目录（默认 `C:\Users\Public\abtv-build`，`-WorkDir` 可改）——aapt2 处理不了含中文的路径，会静默生成空壳 APK。
- 电视端签名：不给 `-Keystore` 时自动生成调试签名（`androiddebugkey`，可安装测试）。正式发布请用 `-Keystore <path> -StorePass <密码> [-KeyAlias airbridge] [-KeyPass <密码>]`（或环境变量 `AIRBRIDGE_KEYSTORE` / `AIRBRIDGE_STOREPASS`）。**换签名后旧包不能覆盖安装，需先卸载**；keystore 与密码不要提交进仓库（`.gitignore` 已排除 `*.jks` / `*.keystore`）。

产物布局（主程序按此相对路径找原生模块和 APK）：

```
dist/
  AirBridge.exe
  bin/AirBridge.Native.exe
  tv/AirBridgeTV.apk
```

## 安装与使用

1. 电视和电脑接同一个路由器（同一网段）。
2. 电脑运行 `dist\AirBridge.exe`。首次运行 Windows 防火墙会询问，请允许“专用网络”；或手动放行 `AirBridge.exe` 的 UDP 5004 / 5005 / 5006 与 TCP 18923。
3. 电视安装 **AirBridge TV**：电视浏览器打开 `http://<电脑IP>:18923/apk` 下载安装（装不上就用 U 盘或当贝市场等远程推送）。打开后屏幕显示电视 IP 和「等待投屏」。
4. 电脑端「01 连接电视」点「刷新设备」或「输入 IP」→「02 开始镜像」选画质 →「开始镜像」。重新开始投屏前如改了画质，软件会自动重启采集管线。
5. 停止投屏会发 `AIRBRIDGE-BYE`，电视端立即退出镜像并返回桌面；电脑异常退出时，电视端 3.5 秒收不到视频包/心跳也会自动退出。

## 测试（不需要真电视）

```powershell
# 电视端解码器参考链保护状态机（JVM 桩测试，24 项应全部 PASS）
pwsh -File tests\avctest\run.ps1 -Jdk "<JDK目录>"

# 协议级“伪电视”本机回环回归：
#   终端 A：python tools\fake_tv_20.py 12 clean     （clean=只验协议；arq=视频每 23 包丢 1，验 NACK 重传）
#   终端 B：dist\AirBridge.exe --rtp 127.0.0.1 --secs 12 --quality flow --capture native
```

`fake_tv_20.py` 结束时会输出 JSON 统计（视频包数、NACK/重传恢复、注入丢包、音频块 full/hole/parts、KA/BYE 计数等）；`--rtp 127.0.0.1` 自检模式的标准输出每秒一行状态（帧数、fps、码率、单帧编码耗时、`pending`、`tvloss`、`retx` 等）。

## 实测参考

机器：Surface Pro 一代（i5-3317U，2 核 4 线程，4 GB，Intel HD 4000，Win10 19044，1920×1080），持续动画桌面。

| 指标 | 结果 |
|---|---|
| 流畅档 540p60 输出 | 56–60 fps，单帧编码 3.6–4.9 ms |
| 伪电视 clean 12 s（2.4） | 1704 帧、平均 54.9 fps、单帧编码 3.7–4.0 ms、原生进程 CPU ≈1.5%（4 线程折算）、编码队列 `pending=4` |
| 伪电视 arq 22 s（视频每 23 包丢 1） | 注入丢 30 包 → NACK 30 → 重传恢复 29/30、跳缺口 0、帧率 57–60 fps |
| ABR 实测 | 注入丢包 5 轮：2500 → 2000 → 1600 → 1250 kbps；停注入后逐秒回升到 1700 kbps |
| 对比旧 ffmpeg ddagrab 链路 | 旧：754 帧 / 23 CPU 秒 / 峰值 271 MB → 新链路更高帧率、内存约 1/2–1/3 |
| 电视端 JVM 桩测试 | 4 组 24 项 ALL PASS（正常流 / 输入满 / 慢解码排队溢出 / SPS 变化重建） |

电视端真机（Android 4.4.4，armv7）已验证 540p60 通道收包、硬解、回执与音频播放正常。

## 版本对应

| 电脑端 | 电视端 APK | 关键变化 |
|---|---|---|
| 2.4 | 2.1 | 电视端解码器参考链保护（修复丢帧残影）+ 零拷贝 NAL；电脑端加 `tvstat` 诊断日志 |
| 2.3 | 2.0 | 音频改回纯 PCM 20 ms 块方案（移除 XOR/FEC/硬件时间戳/补静音）；2.3 起与旧版音频协议不兼容 |
| 2.2 | 1.9 | NV12 纹理池、`waitingKey`、带外保活/退出包 |
| 2.1 | 1.8 | NACK 重传 + 重排窗 + 关键帧请求 + ABR |

- 协议兼容：2.4 与 2.3 完全兼容；APK 2.0 与 2.1 可配 2.3 / 2.4 电脑端（旧电脑端看不到 `vsync` 统计）。APK 2.1 配更老的电脑端（2.1/2.2）也可用，只是重同步后恢复依赖电脑端对 `KEYFRAME` 的支持。
- 完整历史见 [docs/CHANGELOG.md](docs/CHANGELOG.md)。

## 已知边界

- 仅支持 Windows 10 1809+（WGC 要求）x64；电视端需要 Android 4.4+（API 19）且支持 H.264 硬解（MediaCodec）。未在 Android 5+ 电视上专门测试（按 API 19 写法理论上向上兼容）。
- **局域网明文传输**：RTP/UDP 不带加密与鉴权，只发往用户指定的电视 IP；请只在可信局域网使用。
- 720p 在低配机上到不了稳定 60 fps：瓶颈是 CPU 侧 H.264 编码，不是抓屏或网络；1080p 只有 9–18 fps。
- 多帧模式编码队列 4 帧在 60 fps 下约多 67 ms 延迟；要最跟手选「低延迟」档（代价是帧率降到 18–26）。
- 若电视硬解持续跟不上高帧率：APK 2.1 会以「丢帧 → 等下一个 IDR（约 80–150 ms）」的偶发短暂停顿体现，不会再出现残影；此时在电脑端切「流畅」档即可。
- 部分机器上 Media Foundation 编码器的 D3D11 输入不受支持（返回 `0x80004001`），实际走 CPU 读回 NV12 路径；不同硬件/驱动表现可能不同。
- DLNA 兼容通道/回退抓屏依赖同目录下的 `ffmpeg.exe`（不随仓库分发）；缺失时仅影响兼容通道。
- 音频 48 kHz 立体声 16 bit PCM，1.555 Mbps；本机回环下无线丢一个 5 ms 载荷包会让该 20 ms 块补零（轻微 click），目前音频不做重传。

## 许可证

本项目以 **GNU General Public License v3.0** 发布，全文见 [LICENSE](LICENSE)。本软件不提供任何担保；H.264 编解码均由操作系统组件（Windows Media Foundation / Android MediaCodec）完成，仓库不包含任何编解码器实现或第三方二进制。