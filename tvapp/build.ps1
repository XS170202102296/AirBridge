# AirBridge TV APK 构建脚本（只依赖 JDK 17+ 与 Android SDK，不包含任何第三方二进制）
#
# 用法：
#   pwsh -File tvapp\build.ps1 -Jdk <JDK目录> -AndroidSdk <Android SDK 目录> `
#        [-Keystore <keystore路径> -StorePass <密码> [-KeyAlias airbridge] [-KeyPass <密码>]]
#   也可以用环境变量：JAVA_HOME / ANDROID_HOME(或 ANDROID_SDK_ROOT) /
#                    AIRBRIDGE_KEYSTORE / AIRBRIDGE_STOREPASS / AIRBRIDGE_KEY_ALIAS / AIRBRIDGE_KEYPASS
#
# 说明：
#   * aapt2 处理不了含中文/非 ASCII 的路径（会静默生成空壳 APK），所以中间文件放在
#     纯 ASCII 目录（默认 C:\Users\Public\abtv-build，可用 -WorkDir 改）。
#   * 不给 keystore 时自动生成一个“调试签名”（androiddebugkey，存在 WorkDir 里），
#     产物可以直接装到电视上测试；要发布请用自己的 keystore。
#   * 需要 Android SDK 里的：build-tools（aapt2.exe 与 lib\r8.jar 或 lib\d8.jar）、
#     platforms\android-*（android.jar，任一 >= 19 的版本即可）。
param(
    [string]$Jdk = "",
    [string]$AndroidSdk = "",
    [string]$WorkDir = "",
    [string]$Keystore = "",
    [string]$StorePass = "",
    [string]$KeyAlias = "",
    [string]$KeyPass = "",
    [int]$VersionCode = 11,
    [string]$VersionName = "2.1",
    [string]$Out = ""
)
$ErrorActionPreference = "Stop"

$proj = $PSScriptRoot
$repo = Split-Path -Parent $proj
if (-not $Out) { $Out = Join-Path $repo 'dist\tv\AirBridgeTV.apk' }

# ---------- 定位 JDK ----------
if (-not $Jdk) { $Jdk = $env:JAVA_HOME }
if (-not $Jdk) {
    $javacCmd = Get-Command javac.exe -ErrorAction SilentlyContinue
    if ($javacCmd) { $Jdk = Split-Path -Parent (Split-Path -Parent $javacCmd.Source) }
}
if (-not $Jdk -or -not (Test-Path (Join-Path $Jdk 'bin\javac.exe'))) {
    throw '找不到 JDK：请用 -Jdk 指定 JDK 17+ 的安装目录，或设置 JAVA_HOME'
}

# ---------- 定位 Android SDK ----------
if (-not $AndroidSdk) { $AndroidSdk = $env:ANDROID_HOME }
if (-not $AndroidSdk) { $AndroidSdk = $env:ANDROID_SDK_ROOT }
if (-not $AndroidSdk) {
    $guess = Join-Path $env:LOCALAPPDATA 'Android\Sdk'
    if (Test-Path $guess) { $AndroidSdk = $guess }
}
if (-not $AndroidSdk -or -not (Test-Path $AndroidSdk)) {
    throw '找不到 Android SDK：请用 -AndroidSdk 指定 SDK 根目录，或设置 ANDROID_HOME'
}
$aapt2 = Get-ChildItem (Join-Path $AndroidSdk 'build-tools') -Directory -ErrorAction SilentlyContinue |
    Where-Object { Test-Path (Join-Path $_.FullName 'aapt2.exe') } |
    Sort-Object { [version]($_.Name -replace '[^0-9.].*$', '') } -Descending |
    Select-Object -First 1
if (-not $aapt2) { throw "Android SDK 的 build-tools 里找不到 aapt2.exe：$AndroidSdk\build-tools" }
$aapt2 = Join-Path $aapt2.FullName 'aapt2.exe'
$r8 = @("$(Split-Path -Parent $aapt2)\lib\r8.jar", "$(Split-Path -Parent $aapt2)\lib\d8.jar") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $r8) { throw "build-tools 里找不到 lib\r8.jar 或 lib\d8.jar：$(Split-Path -Parent $aapt2)" }
$platform = Get-ChildItem (Join-Path $AndroidSdk 'platforms') -Directory -ErrorAction SilentlyContinue |
    Where-Object { Test-Path (Join-Path $_.FullName 'android.jar') } |
    Sort-Object Name -Descending |
    Select-Object -First 1
if (-not $platform) { throw "Android SDK 的 platforms 里找不到 android.jar：$AndroidSdk\platforms" }
$androidJar = Join-Path $platform.FullName 'android.jar'

# ---------- 纯 ASCII 中间目录 ----------
if (-not $WorkDir) { $WorkDir = Join-Path $env:PUBLIC 'abtv-build' }
if ($WorkDir -match '[^\x20-\x7E]') { throw "WorkDir 必须是纯 ASCII 路径（aapt2 的限制）：$WorkDir" }
$work = $WorkDir
Remove-Item "$work\src", "$work\classes", "$work\dexout", "$work\build" -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path "$work\src", "$work\classes", "$work\dexout", "$work\build" | Out-Null
Copy-Item "$proj\src\tv" "$work\src\" -Recurse -Force
Copy-Item "$proj\AndroidManifest.xml" "$work\" -Force

Write-Host "[1/5] javac  (JDK: $Jdk)"
$files = @(Get-ChildItem "$work\src" -Recurse -Filter *.java | ForEach-Object { $_.FullName })
Write-Host "      $($files.Count) 个源文件"
& "$Jdk\bin\javac.exe" -encoding UTF-8 -source 8 -target 8 -Xlint:-options `
    -classpath "$androidJar" -d "$work\classes" @files
if ($LASTEXITCODE -ne 0) { throw "javac 失败" }

Write-Host "[2/5] d8  ($r8)"
$classes = @(Get-ChildItem "$work\classes" -Recurse -Filter *.class | ForEach-Object { $_.FullName })
& "$Jdk\bin\java.exe" -cp "$r8" com.android.tools.r8.D8 --min-api 19 `
    --lib "$androidJar" --output "$work\dexout" @classes
if ($LASTEXITCODE -ne 0) { throw "d8 失败" }

Write-Host "[3/5] aapt2 link"
& $aapt2 link -o "$work\build\base.apk" --manifest "$work\AndroidManifest.xml" `
    -I "$androidJar" --min-sdk-version 19 --target-sdk-version 19 `
    --version-code $VersionCode --version-name $VersionName
if ($LASTEXITCODE -ne 0) { throw "aapt2 失败" }

Write-Host "[4/5] 打包 classes.dex"
Add-Type -AssemblyName System.IO.Compression.FileSystem | Out-Null
$zip = [System.IO.Compression.ZipFile]::Open("$work\build\base.apk", "Update")
$entry = $zip.CreateEntry("classes.dex", [System.IO.Compression.CompressionLevel]::Optimal)
$s = $entry.Open()
$bytes = [System.IO.File]::ReadAllBytes("$work\dexout\classes.dex")
$s.Write($bytes, 0, $bytes.Length)
$s.Close()
$zip.Dispose()

Write-Host "[5/5] 签名"
$apkPath = "$work\build\AirBridgeTV.apk"
Copy-Item "$work\build\base.apk" $apkPath -Force
# 参数 → 环境变量
if (-not $Keystore) { $Keystore = $env:AIRBRIDGE_KEYSTORE }
if (-not $StorePass) { $StorePass = $env:AIRBRIDGE_STOREPASS }
if (-not $KeyAlias) { $KeyAlias = $env:AIRBRIDGE_KEY_ALIAS }
if (-not $KeyAlias) { $KeyAlias = 'airbridge' }
if (-not $KeyPass) { $KeyPass = $env:AIRBRIDGE_KEYPASS }
if (-not $KeyPass -and $Keystore) { $KeyPass = $StorePass }

if (-not $Keystore) {
    # 没给正式 keystore：用自动生成的调试签名（和 Android 默认 debug.keystore 同一套约定）
    $Keystore = Join-Path $work 'debug.jks'
    $StorePass = 'android'; $KeyPass = 'android'; $KeyAlias = 'androiddebugkey'
    if (-not (Test-Path $Keystore)) {
        & "$Jdk\bin\keytool.exe" -genkeypair -keystore $Keystore -storepass $StorePass -keypass $KeyPass `
            -alias $KeyAlias -keyalg RSA -keysize 2048 -validity 10000 `
            -dname "CN=AirBridge Debug,O=AirBridge,C=US" 2>&1 | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "生成调试 keystore 失败" }
    }
    Write-Host "      注意：未提供 keystore，本次使用调试签名（可安装测试，不适合发布）"
}
& "$Jdk\bin\jarsigner.exe" -keystore $Keystore -storepass $StorePass -keypass $KeyPass `
    -sigalg SHA256withRSA -digestalg SHA-256 $apkPath $KeyAlias | Out-Null
if ($LASTEXITCODE -ne 0) { throw "签名失败" }

$outDir = Split-Path -Parent $Out
if ($outDir) { New-Item -ItemType Directory -Force -Path $outDir | Out-Null }
Copy-Item $apkPath $Out -Force
$apk = Get-Item $Out
Write-Host ""
Write-Host ("OK  {0}  {1:N0} 字节" -f $apk.FullName, $apk.Length)