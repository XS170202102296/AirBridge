# AvcDecoder 参考链保护（resync）状态机测试：在电脑 JVM 上用桩 MediaCodec 记录被喂进解码器的帧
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
    (Join-Path $repo 'tvapp\src\tv\airbridge\AvcDecoder.java'),
    (Join-Path $here 'tv\airbridge\AvcDecoderTest.java'))
& "$Jdk\bin\javac.exe" -encoding UTF-8 -d $out @files
if ($LASTEXITCODE -ne 0) { throw 'javac failed' }
& "$Jdk\bin\java.exe" '-Dfile.encoding=UTF-8' -cp $out tv.airbridge.AvcDecoderTest
exit $LASTEXITCODE