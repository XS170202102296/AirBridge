# AirBridge

[![CI](https://github.com/XS170202102296/AirBridge/actions/workflows/ci.yml/badge.svg)](https://github.com/XS170202102296/AirBridge/actions/workflows/ci.yml)

**给「Windows 电脑 → 老安卓电视」用的低延迟屏幕镜像工具**：把电脑画面和系统声音一起投到电视上，局域网延迟约 0.1–0.3 秒。
为低配电脑（Surface Pro 一代级：i5-3317U / HD 4000）和老旧 Android 4.4 电视（armv7 四核 A7、1 GB 内存）设计：电脑端原生捕获编码进程只占 1–3% CPU，电视端只做「收包 → 硬解 → 显示」。

> 措辞说明：本项目的「自研」指 **RTP / H.264 FU-A 打包、NACK 重传、重排窗、ABR 码率自适应、5 ms 丢包隐藏（PLC）** 这层传输与控制胶水；H.264 编解码本身由操作系统组件完成（Windows Media Foundation 硬编 / Android MediaCodec 硬解），仓库不含任何编解码器实现，也不含第三方二进制。

> 许可：GPL-3.0（见 [LICENSE](LICENSE)）。仓库只含自研源码与测试脚本，**不含任何第三方二进制**（JDK、Android SDK、ffmpeg 等均需自备）。

## 下载预编译版本

不想自己编译的话，直接到 [**Releases**](https://github.com/XS170202102296/AirBridge/releases) 下载（推送 `v*` 标签后由 GitHub Actions 自动构建发布，并附 `SHA256SUMS.txt`）：

| 文件 | 说明 |
|---|---|
| `AirBridge-2.5.0-win-x64.zip` | 推荐：解压即用，含电脑端 exe、原生捕获编码模块、电视端 APK 与本说明 |
| `AirBridge.exe` | 电脑端主程序（需 .NET 8 Desktop Runtime x64） |
| `AirBridge.Native.exe` | 原生捕获 / H.264 编码模块，放到 `bin\` 目录（压缩包里已含） |
| `AirBridgeTV.apk` | 电视端（Android 4.4.4 及以上）。能否覆盖安装取决于签名是否与已装版本一致，见下文「电视端签名」 |
| `SHA256SUMS.txt` | 上述文件的 SHA-256 校验值 |

## 特性

- **画面**：Windows.Graphics.Capture 事件驱动抓屏（画面不动就不回调，静态桌面 CPU 接近 0）→ D3D11 视频处理器（缩放 + BGRA→NV12）→ Media Foundation H.264 硬编（Baseline、无 B 帧）→ 自研传输层（H.264 FU-A 封装、NACK 重传、512 槽重排窗、缺口跳过、按需强制关键帧、自适应码率）→ 电视端 MediaCodec 硬解到 SurfaceView。
- **声音**：WASAPI loopback 采集**系统正在播放的声音**（不是麦克风）→ 48 kHz 立体声 16 bit PCM，20 ms 一块 → 独立 UDP 端口 → 电视端 AudioTrack 直写；零解码、零重采样。音频块时间戳 = 采集时刻 + 视频管线延迟（lead），两路落在同一时间轴上，音画同步。APK 2.2 起，网络丢包造成 5 ms 缺段时用**丢包隐藏（PLC）**补齐：用上一段音频线性衰减回声 + 1 ms 淡入，不发重传、不等待、不增加带宽和延迟。
- **稳定与抗丢包**：电视端每秒回传 `STAT`（丢包/恢复/丢帧/解码/缓冲/`ahole` 音频丢块），电脑端按丢包自适应升降码率；UDP 侧 NACK 重传 1:1 原样重发；带外保活/退出小包（画面静止不误退，停止投屏电视自动退出）；电视端解码器**参考链保护**（任何丢帧都作废后续 P 帧、等下一个 IDR 再解，杜绝拖动鼠标时的残影）。
- **控制协议版本与能力协商**：`AIRBRIDGE-TV OK`、`AIRBRIDGE-TV STAT`、`AIRBRIDGE-KA` 末尾追加 `pv=<协议版本> cap=<能力位图>`（仅加在现有控制包尾部，**不新增握手 RTT、端口或线程**，老版本按前缀匹配自动忽略）。电脑端 2.5 声明 `pv=2 cap=0x2f`，电视端 APK 2.2 声明 `pv=2 cap=0x1f`。详见下文。
- **兼容通道**：DLNA / MPEG-TS（电视自带播放器，2–4 秒延迟，用于放文件/链接）。
- **桌面端**：.NET 8 WinForms，深色主题全自绘；「01 连接电视 / 02 开始镜像」两步卡片；四档画质；设置写入 `preferences.ini`（画质、通道、音量、声音开关、窗口位置、上次选的电视）。
- **电视端**：单个 APK（约 35 KB，minSdk 19），无第三方依赖；状态叠加层显示 丢帧 / 重同步 / 补音 / 丢块 计数。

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
RTP 5005（每块 4 个 960 B 等长包，同块共用时间戳，首包 Marker）──→ 电视端 AudioPlayer（AudioTrack；
                                                                   缺 5 ms 段时 PLC 衰减回声 + 1 ms 淡入）
```

## 端口与协议

| 用途 | 传输 | 端口 | 说明 |
|---|---|---|---|
| 视频 RTP | UDP | 5004 | PT 96，H.264 FU-A（MTU 1200）。带外小包 `AIRBRIDGE-KA pv=2 cap=0x2f` / `AIRBRIDGE-BYE`（非 RTP，首字节 `'A'`）也发往此端口，不占 seq |
| 音频 RTP | UDP | 5005 | PT 97，PCM 20 ms 块 = 4 × 960 B 载荷包（RTP 包 972 B），同一块 4 包共用时间戳、首包 Marker=1；PT 98 格式包（10 B）/ PT 99 静音包（4 B）走旁路不占 seq |
| 控制 / 回执 | UDP | 5006（电脑端收） | 电视端 `AIRBRIDGE-TV OK pv=2 cap=0x1f`、`AIRBRIDGE-TV STAT ... pv=2 cap=0x1f`（每秒）、`NACK ...`、`KEYFRAME ...` |
| APK 下载 | HTTP/TCP | 18923 | 电视浏览器打开 `http://<电脑IP>:18923/apk` |
| DLNA 发现 | SSDP/UDP | 1900 | M-SEARCH |

视频码率：流畅档 2.5 Mbps；ABR 可在 50%–135%（≤6000 kbps）之间自动调整。
音频码率：1.555 Mbps（200 包/s）。

### 协议版本与能力协商（`pv` / `cap`）

每条控制消息末尾追加空格分隔的 `pv=<十进制> cap=<十进制或 0x 十六进制>`；解析按前缀匹配 + 逐 token 容错，缺失或非法即按老版本处理：

| 消息 | 2.5 / APK 2.2 实际文本 | 老端行为 |
|---|---|---|
| 电脑端保活（5004） | `AIRBRIDGE-KA pv=2 cap=0x2f` | 老 APK 只判前缀 `AIRBRIDGE-KA`，尾部忽略 |
| 电视端上线（5006） | `AIRBRIDGE-TV OK pv=2 cap=0x1f` | 老电脑端只判前缀 `AIRBRIDGE-TV OK`，尾部忽略 |
| 电视端统计（5006） | `AIRBRIDGE-TV STAT ... ares=0 ahole=0 pv=2 cap=0x1f` | 老电脑端只取 `key=值` token，`pv` / `cap` / `ahole` 不存在也不影响 |

能力位：`1` 视频 NACK、`2` 关键帧请求、`4` 音频 PCM 20 ms 块、`8` STAT 统计、`16` 音频 5 ms PLC、`32` ABR 自适应码率。
电视端 `CAP_TV = 0x1f`（1+2+4+8+16），电脑端 `CAP_PC = 0x2f`（再多 32）。

- **兼容优先**：只在已有控制包里带版本号，不新增握手往返、不新开端口/线程，因此不增加延迟，带宽开销 < 0.5 kbps。
- **老端配对**：2.5 与 2.4 / 2.3 及 APK 2.0 / 2.1 互相兼容（对方没有 `pv` 时按 `pv=1` 处理）。APK 2.2 若发现电脑端声明了 `pv` 但 `cap` 缺少 `CAP_AUDIO_PCM20`（bit 4，即 2.3 以前的旧音频协议），会停用电视端声音并提示「电脑端版本过旧（需 2.3 以上），已停用电视端声音」；完全不带 `pv` 的老电脑端仍按 pv1 兼容放行。
- **已知局限**：`pv` / `cap` 只解决"对端能干什么"的兼容判断，**不是安全机制**（可被伪造，见「安全与威胁模型」）。

## 仓库结构

```
cs/AirBridge/        Windows 主程序（C# / .NET 8 WinForms）：界面、RTP 打包与重传、音频采集客户端、ABR、DLNA 兼容通道、APK 下载服务
native/              原生采集/编码模块（C++ / MSVC / D3D11 / Media Foundation），静态链接 CRT，无 VC 运行库依赖
tvapp/               电视端 APK（Java，minSdk 19）：RtpVideo（重排/NACK）、AvcDecoder（硬解 + 参考链保护）、AudioPlayer、MainActivity
tests/avctest/       电视端逻辑的 JVM 桩测试（桩 MediaCodec 记录被喂进解码器的帧）：AvcDecoder 参考链 24 项 + PLC/协议 39 项，共 63 项
tools/fake_tv_20.py  协议级“伪电视”：本机回环验证视频 RTP/NACK/重排、音频 PCM 拼块、带外包（含 pv/cap 与 ahole 计数）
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
- **电视端签名**（自编译前必读）：
  - 不给 `-Keystore` 时，脚本自动生成一个**调试签名**（`androiddebugkey`，存在 `-WorkDir` 里，可安装测试）。正式发布请用 `-Keystore <path> -StorePass <密码> [-KeyAlias airbridge] [-KeyPass <密码>]`（或环境变量 `AIRBRIDGE_KEYSTORE` / `AIRBRIDGE_STOREPASS`）。keystore 与密码不要提交进仓库（`.gitignore` 已排除 `*.jks` / `*.keystore`）。
  - **本地自编译的 APK（默认调试签名）与 Releases 里的官方 APK（正式签名）签名不同，不能覆盖安装**：Android 只允许同一签名的包升级。先在电视上卸载旧版（设置 → 应用 → AirBridge TV → 卸载，或 `adb uninstall tv.airbridge`），再装新包；若反过来从自编译版切回官方版，同样要先卸载。卸载只清电视端状态，不影响电脑端。
  - 本地重新执行 `tvapp\build.ps1` 若复用同一 `-WorkDir`，调试 keystore 会被复用、签名一致，可以互相覆盖；换 `-WorkDir` 或清掉目录后再构建会生成新密钥，签名随之改变。

### GitHub Actions（CI 与自动 Release）

`.github/workflows/ci.yml` 在 push / PR 时运行 3 个 job，全部在 GitHub 托管的 `windows-latest` 上执行（自带 VS 2022 生成工具与 MSVC v143）：

| job | 内容 |
|---|---|
| `test` | 装 Temurin JDK 17，跑 `pwsh -File tests/avctest/run.ps1`（AvcDecoder + PLC/Proto 共 63 项） |
| `build-windows` | 装 .NET 8，跑 `native/build.ps1` + `dotnet publish`，产出 `AirBridge.exe` 与 `AirBridge.Native.exe` |
| `build-apk` | `android-actions/setup-android@v3` 装 `build-tools;34.0.0` 与 `platforms;android-34`，跑 `tvapp/build.ps1` 产出 `AirBridgeTV.apk`（中间目录在 `%RUNNER_TEMP%\abtv-build`，纯 ASCII） |
| `release`（仅 `v*` 标签） | 前三个 job 全过后，打包 `AirBridge-<版本>-win-x64.zip`，连同 `AirBridge.exe`、`AirBridge.Native.exe`、`AirBridgeTV.apk`、`SHA256SUMS.txt` 用 `gh release create --generate-notes` 发布 |

- **APK 签名与 Secrets**：仓库 Settings → Secrets and variables → Actions 配置 `ANDROID_KEYSTORE_BASE64`（keystore 文件 base64）、`ANDROID_KEYSTORE_PASSWORD`、`ANDROID_KEY_ALIAS`（可选）、`ANDROID_KEY_PASSWORD`（可选，缺省同 store 密码）后，CI 构建的 Release APK 用这把正式 keystore 签名；**不配置时自动回退为调试签名**（日志里有 warning）。注意 GitHub 托管 runner 每次重新生成调试密钥，所以连续两次未配置 Secret 的构建签名也彼此不同，均需先卸载再装。
- **发版流程**：`git tag v2.5.0 && git push origin v2.5.0` → Actions 自动测试、构建、发 Release；无需手工上传资产。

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
# 电视端逻辑 JVM 测试（不需要真电视 / Android SDK；AvcDecoder 24 项 + PLC/Proto 39 项，共 63 项应全部 PASS）
pwsh -File tests\avctest\run.ps1 -Jdk "<JDK目录>"

# 协议级“伪电视”本机回环回归：
#   终端 A：python tools\fake_tv_20.py 12 clean     （clean=只验协议；arq=视频每 23 包丢 1，验 NACK 重传）
#   终端 B：dist\AirBridge.exe --rtp 127.0.0.1 --secs 12 --quality flow --capture native
```

`fake_tv_20.py` 结束时会输出 JSON 统计（视频包数、NACK/重传恢复、注入丢包、音频块 full/hole/parts、`out_of_band_keepalive_with_pv` / `_with_cap` 与 `keepalive_sample` 等）；`--rtp 127.0.0.1` 自检模式的标准输出每秒一行状态（帧数、fps、码率、单帧编码耗时、`pending`、`tvloss`、`retx` 等）。电脑端日志（`%TEMP%\AirBridge.log`）在协商成功时会多出 `tvproto pv=2 cap=0x1f` 一行，`tvstat` 行尾部带 `ahole=` 与 `pv=`。上述测试已接入 GitHub Actions 的 `test` job（伪电视回环需交互桌面抓屏，只在本地跑）。

## 实测参考

机器：Surface Pro 一代（i5-3317U，2 核 4 线程，4 GB，Intel HD 4000，Win10 19044，1920×1080），持续动画桌面。

| 指标 | 结果 |
|---|---|
| 流畅档 540p60 输出 | 56–60 fps，单帧编码 3.6–4.9 ms |
| 伪电视 clean 12 s（2.4） | 1704 帧、平均 54.9 fps、单帧编码 3.7–4.0 ms、原生进程 CPU ≈1.5%（4 线程折算）、编码队列 `pending=4` |
| 伪电视 arq 22 s（视频每 23 包丢 1） | 注入丢 30 包 → NACK 30 → 重传恢复 29/30、跳缺口 0、帧率 57–60 fps |
| ABR 实测 | 注入丢包 5 轮：2500 → 2000 → 1600 → 1250 kbps；停注入后逐秒回升到 1700 kbps |
| 对比旧 ffmpeg ddagrab 链路 | 旧：754 帧 / 23 CPU 秒 / 峰值 271 MB → 新链路更高帧率、内存约 1/2–1/3 |
| 伪电视 clean 10 s（2.5） | 625 帧、平均 58.6 fps、单帧编码 3.5–3.7 ms、CPU 1.34 s（3.1% of 4 threads）；带外 KA 16/16 带 `pv=2 cap=0x2f`；日志确认 `tvproto pv=2 cap=0x1f`、`tvstat ... ahole=0 pv=2` |
| 电视端 JVM 测试 | AvcDecoder 4 组 24 项 + PLC/Proto 39 项，共 63 项 ALL PASS（正常流 / 输入满 / 慢解码排队溢出 / SPS 变化重建 / 5 ms 缺段隐藏 / token 解析边界） |

电视端真机（Android 4.4.4，armv7）已验证 540p60 通道收包、硬解、回执与音频播放正常（2.5 的 `pv/cap` 与 5 ms PLC 为协议兼容性改动，默认路径与全满音频块逐字节不变）。

## 版本对应

| 电脑端 | 电视端 APK | 关键变化 |
|---|---|---|
| 2.5 | 2.2 | 控制包追加 `pv=2 cap=0x..` 协议版本号与能力位（零握手开销）；音频 5 ms 丢包隐藏（线性衰减回声 + 1 ms 淡入）；`STAT` 增加 `ahole=` 丢块统计；电脑端 `tvproto` / `tvstat` 日志与界面「音频丢块 N」；CI 自动测试 + 三套构建 + tag 自动发 Release；安全边界写清在 README（代码不加防护） |
| 2.4 | 2.1 | 电视端解码器参考链保护（修复丢帧残影）+ 零拷贝 NAL；电脑端加 `tvstat` 诊断日志 |
| 2.3 | 2.0 | 音频改回纯 PCM 20 ms 块方案（移除 XOR/FEC/硬件时间戳/补静音）；2.3 起与旧版音频协议不兼容 |
| 2.2 | 1.9 | NV12 纹理池、`waitingKey`、带外保活/退出包 |
| 2.1 | 1.8 | NACK 重传 + 重排窗 + 关键帧请求 + ABR |

- 协议兼容：2.5 与 2.4 / 2.3 电脑端、APK 2.0 / 2.1 / 2.2 之间可配对（新端发出的 `pv` / `cap` / `ahole` 对老端而言只是被忽略的尾部 token；老端没有 `pv` 时按 `pv=1` 兼容）。旧电脑端看不到 `vsync` / `ahole` 统计；APK 2.1 配 2.1/2.2 老电脑端时重同步后恢复依赖电脑端对 `KEYFRAME` 的支持。APK 2.1 及更老版本没有 PLC，丢包时仍是缺段补零。
- 完整历史见 [docs/CHANGELOG.md](docs/CHANGELOG.md)。

## 已知边界

- 仅支持 Windows 10 1809+（WGC 要求）x64；电视端需要 Android 4.4+（API 19）且支持 H.264 硬解（MediaCodec）。未在 Android 5+ 电视上专门测试（按 API 19 写法理论上向上兼容）。
- **局域网明文传输、控制面零防护**：RTP/UDP 不带加密与鉴权，只发往用户指定的电视 IP；请只在可信局域网使用。完整威胁说明见下一节。
- 720p 在低配机上到不了稳定 60 fps：瓶颈是 CPU 侧 H.264 编码，不是抓屏或网络；1080p 只有 9–18 fps。
- 多帧模式编码队列 4 帧在 60 fps 下约多 67 ms 延迟；要最跟手选「低延迟」档（代价是帧率降到 18–26）。
- 若电视硬解持续跟不上高帧率：APK 2.1 起以「丢帧 → 等下一个 IDR（约 80–150 ms）」的偶发短暂停顿体现，不会再出现残影；此时在电脑端切「流畅」档即可。
- 部分机器上 Media Foundation 编码器的 D3D11 输入不受支持（返回 `0x80004001`），实际走 CPU 读回 NV12 路径；不同硬件/驱动表现可能不同。
- DLNA 兼容通道/回退抓屏依赖同目录下的 `ffmpeg.exe`（不随仓库分发）；缺失时仅影响兼容通道。
- 音频 48 kHz 立体声 16 bit PCM，1.555 Mbps（不做压缩：用带宽换 CPU，避免老电视端解码/重采样的开销）。网络丢一个 5 ms 载荷包时**只缺该 5 ms 段**（20 ms 块内 4 个 5 ms 段相互独立）：
  - APK 2.2 起启用 **5 ms 丢包隐藏（PLC）**：缺口用紧邻的上一段有效音频循环作源、在缺口长度内从 1 线性衰减到 0 的回声填充，缺口后的第一个有效段开头做 1 ms 淡入；块内 4 段全满时**逐字节原样播放、零改动**；块首缺口用上一块末尾 5 ms，无历史则补零。
  - PLC 只在电视端做纯计算（丢包时约 480 次乘加，5–20 µs），**不发包、不等待、不加延迟、不加带宽**；也不改 `primeMs` / jitter 缓冲。
  - 丢块数经 `STAT` 的 `ahole=` 回传：电脑端日志 `tvstat ... ahole=N`，界面显示「音频丢块 N」。
  - 目前音频仍**不做重传 / NACK**。历史上 1.8/1.9 的 FEC / XOR / 等待窗方案在真机导致过颤音与断断续续，2.3 已移除；是否需要"每块单次 NACK"要等 `ahole` 真机数据表明有丢包后再评估，且必须真机 A/B 验证。

## 安全与威胁模型

**设计前提：只用于可信局域网**（自家路由器、同一网段、没有不可信设备）。项目面向 2013–2014 年的低配电脑与老安卓电视，"谁能连上这个 Wi-Fi 谁就能发 UDP 包"是已接受的边界；**代码里不做加密、鉴权、重放防护**，换来的 CPU / 延迟 / 实现复杂度预算全部留给画面与音频性能。想用这个项目请先接受下面的后果：

| 风险 | 现实后果 |
|---|---|
| 无加密（明文 RTP） | 同网段任何设备都能看到电脑画面（UDP 5004）和系统声音（UDP 5005）；不要在投屏时处理敏感内容（密码、私人消息、财务信息） |
| 控制面无鉴权 | 同网段任何设备都能伪造 `AIRBRIDGE-BYE` 让电视端立刻退出投屏；伪造 `AIRBRIDGE-KA` / 脏 RTP 包迫使电视解码器反复重同步或花屏；伪造 `AIRBRIDGE-TV OK` / `STAT` 干扰电脑端 ABR 状态；伪造 `NACK` 触发缓存内的 1:1 重传放大（受历史缓存窗口限制），伪造 `KEYFRAME` 触发额外 IDR 编码开销 |
| APK 下载无保护 | TCP 18923 的 `/apk` 无鉴权、无 TLS、无校验，同网段任意设备可下载 APK；ARP 欺骗下可能拿到被替换的文件。只从自己信任的电脑地址下载，并核对 Release 的 `SHA256SUMS.txt` |
| 签名 | 见「电视端签名」：自编译的调试签名 APK 与官方 Release 签名不同，覆盖安装前需卸载旧版；能物理接触电视的人本来就能装任意应用，不在威胁模型内 |
| `pv` / `cap` 不是安全机制 | 它只是兼容性协商（对端能力位），明文可伪造；不要把它当作信任依据 |

**用户可以自己做的缓解**（不需要改代码）：

- 防火墙只放行「专用网络」的 UDP 5004 / 5005 / 5006 与 TCP 18923，**不要**把任何端口映射/转发到公网；不用时退出 AirBridge。
- 把老电视放到单独的访客 SSID / VLAN（或路由器里限制只有电脑能访问电视），减少同网段的其他设备。
- 公共场所 Wi-Fi（酒店、咖啡馆、公司访客网）不要使用投屏；公共场景改用电视自带 DLNA + 本地文件。
- 电视端装在系统里长期在线不等于必须一直开；只投屏时打开 APK，投完退出。

**将来若要加固，优先级从低到高**：控制包加防误触校验（非安全）→ 共享密钥 HMAC 签名控制包（只保护控制面，开销很小）→ 控制面 + 媒体面协商会话密钥加密（会明显吃老 ARMv7 CPU，不推荐在这代硬件上做）。

## 许可证

本项目以 **GNU General Public License v3.0** 发布，全文见 [LICENSE](LICENSE)。本软件不提供任何担保；H.264 编解码均由操作系统组件（Windows Media Foundation / Android MediaCodec）完成，仓库不包含任何编解码器实现或第三方二进制。