# AirBridge 原生捕获/编码模块构建脚本
# 静态链接 CRT（/MT），目标机器不需要安装 VC++ 运行库。
# 用法： powershell -ExecutionPolicy Bypass -File native\build.ps1 [-Out <path>]
param(
    [string]$Out = "",
    [string]$VsPath = "",     # Visual Studio（含 C++ 生成工具）安装目录，默认自动探测
    [switch]$Clean
)

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$proj = Split-Path -Parent $here
if (-not $Out) { $Out = Join-Path $proj 'dist\bin\AirBridge.Native.exe' }

$vs = $VsPath
if (-not $vs) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path $vswhere) {
        $vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath | Select-Object -First 1
    }
}
if (-not $vs) {
    foreach ($e in 'BuildTools', 'Community', 'Professional', 'Enterprise') {
        $cand = "C:\Program Files (x86)\Microsoft Visual Studio\2022\$e"
        if (Test-Path (Join-Path $cand 'VC\Auxiliary\Build\vcvars64.bat')) { $vs = $cand; break }
    }
}
if (-not $vs) { throw '找不到 Visual Studio C++ 生成工具（需安装 VS 2022 Build Tools 的“使用 C++ 的桌面开发”工作负载），可用 -VsPath 指定安装目录' }
$vcvars = Join-Path $vs 'VC\Auxiliary\Build\vcvars64.bat'
if (-not (Test-Path $vcvars)) { throw "找不到 vcvars64.bat：$vcvars" }

# vcvars 只能在 cmd 会话里生效，所以把编译命令拼成一行交给 cmd
$src = Join-Path $here 'AirBridgeNative.cpp'
$obj = Join-Path $here 'obj'
$sdkInc = Get-ChildItem 'C:\Program Files (x86)\Windows Kits\10\Include' -Directory |
    Sort-Object Name -Descending | Select-Object -First 1
if (-not $sdkInc) { throw '找不到 Windows SDK Include 目录' }
$cppwinrt = Join-Path $sdkInc.FullName 'cppwinrt'
if (-not (Test-Path (Join-Path $cppwinrt 'winrt\base.h'))) { throw "C++/WinRT 头文件缺失：$cppwinrt" }

if ($Clean -and (Test-Path $obj)) { Remove-Item $obj -Recurse -Force }
New-Item -ItemType Directory -Force -Path $obj | Out-Null

# _SILENCE_EXPERIMENTAL_COROUTINE_DEPRECATION_WARNINGS：C++/WinRT 头文件会带进 <experimental/coroutine>，
# VS 2026（MSVC 14.5x）起默认把它当错误 STL1011，需要显式静音（旧版 MSVC 会忽略这个宏）。
$defines = '/DNDEBUG /DWIN32_LEAN_AND_MEAN /DNOMINMAX /DUNICODE /D_UNICODE /D_SILENCE_EXPERIMENTAL_COROUTINE_DEPRECATION_WARNINGS'
$flags = "/nologo /std:c++17 /utf-8 /EHsc /O2 /Oi /Ot /GL /MT /GS- /Gy /Gw $defines /I `"$cppwinrt`""
$libs = 'd3d11.lib dxgi.lib mfplat.lib mfuuid.lib mf.lib wmcodecdspuuid.lib ole32.lib oleaut32.lib user32.lib windowsapp.lib shlwapi.lib'
$outDir = Split-Path -Parent $Out
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

$objFile = Join-Path $obj 'AirBridgeNative.obj'
$pdbFile = Join-Path $obj 'AirBridgeNative.pdb'
$cmd = "chcp 65001 >nul && call `"$vcvars`" >nul && cl $flags /Fo`"$objFile`" /Fd`"$pdbFile`" `"$src`" /link /LTCG $libs /SUBSYSTEM:CONSOLE /OUT:`"$Out`""
Write-Host "building → $Out"
cmd /c $cmd
if ($LASTEXITCODE -ne 0) { throw "编译失败，退出码 $LASTEXITCODE" }
if (-not (Test-Path $Out)) { throw '编译没有产出 exe' }

$f = Get-Item $Out
Write-Host ("OK  {0}  {1:N0} bytes  {2}" -f $f.Name, $f.Length, $f.LastWriteTime)
