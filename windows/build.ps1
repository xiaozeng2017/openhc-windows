# 编译 Windows 端两个 exe：HeadUnit.exe（界面）和 LinkBridge.exe（蓝牙桥）。
# 只用系统自带的 .NET Framework 4 csc，不需要装 VS。
# 用法：.\build.ps1 -InTheHand "D:\toolchain\bt\InTheHand.Net.Personal.dll"
param(
    [string]$InTheHand = ''
)

$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "找不到 csc.exe：$csc" }

if (-not $InTheHand) { $InTheHand = Join-Path $here '..\vendor\InTheHand.Net.Personal.dll' }
if (-not (Test-Path $InTheHand)) { throw "缺少 InTheHand.Net.Personal.dll，请用 -InTheHand 指定路径" }

$out = Join-Path $here 'bin'
New-Item -ItemType Directory -Force -Path $out | Out-Null

& $csc /nologo /target:winexe /out:"$out\HeadUnit.exe" `
    /reference:System.Windows.Forms.dll /reference:System.Drawing.dll `
    (Join-Path $here 'HeadUnit.cs')
if ($LASTEXITCODE -ne 0) { throw "HeadUnit 编译失败" }

& $csc /nologo /target:exe /out:"$out\LinkBridge.exe" `
    /reference:"$InTheHand" `
    (Join-Path $here 'LinkBridge.cs')
if ($LASTEXITCODE -ne 0) { throw "LinkBridge 编译失败" }

Get-ChildItem $out | Select-Object Name, Length
