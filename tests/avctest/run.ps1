# 电视端纯 Java 逻辑的 JVM 测试（不需要真电视 / Android SDK）：
#   1) AvcDecoder 参考链保护状态机（桩 MediaCodec，24 项）
#   2) Plc 5 ms 丢包隐藏 + Proto pv/cap 解析（纯 Java，无桩）
# 用法： pwsh -File tests\avctest\run.ps1 [-Jdk <JDK目录>]
param([string]$Jdk = "")
$ErrorActionPreference = "Stop"
$here = $PSScriptRoot
$repo = Split-Path -Parent (Split-Path -Parent $here)

if (-not $Jdk) { $Jdk = $env:JAVA_HOME }
if (-not $Jdk) {
    $javacCmd = Get-Command javac.exe -ErrorAction SilentlyContinue
    if ($javacCmd) { $Jdk = Split-Path -Parent (Split-Path -Parent $javacCmd.Source) }
}
if (-not $Jdk -or -not (Test-Path (Join-Path $Jdk 'bin\javac.exe'))) {
    throw '找不到 JDK：请用 -Jdk 指定 JDK 17+ 的安装目录，或设置 JAVA_HOME'
}

$out = Join-Path $here 'out'
Remove-Item $out -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path $out | Out-Null

$files = @(
    (Join-Path $here 'android\util\Log.java'),
    (Join-Path $here 'android\view\Surface.java'),
    (Join-Path $here 'android\media\MediaFormat.java'),
    (Join-Path $here 'android\media\MediaCodec.java'),
    (Join-Path $repo 'tvapp\src\tv\airbridge\Sps.java'),
    (Join-Path $repo 'tvapp\src\tv\airbridge\Proto.java'),
    (Join-Path $repo 'tvapp\src\tv\airbridge\Plc.java'),
    (Join-Path $repo 'tvapp\src\tv\airbridge\AvcDecoder.java'),
    (Join-Path $here 'tv\airbridge\AvcDecoderTest.java'),
    (Join-Path $here 'tv\airbridge\PlcTest.java'))
& "$Jdk\bin\javac.exe" -encoding UTF-8 -d $out @files
if ($LASTEXITCODE -ne 0) { throw 'javac failed' }
& "$Jdk\bin\java.exe" '-Dfile.encoding=UTF-8' -cp $out tv.airbridge.AvcDecoderTest
$rc1 = $LASTEXITCODE
& "$Jdk\bin\java.exe" '-Dfile.encoding=UTF-8' -cp $out tv.airbridge.PlcTest
$rc2 = $LASTEXITCODE
if ($rc1 -ne 0 -or $rc2 -ne 0) { exit 1 }
exit 0