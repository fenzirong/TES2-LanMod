<#
.SYNOPSIS
  一条命令给《The Escapists 2》装 BepInEx 5（x64）+ 本 Mod。
.EXAMPLE
  .\install-bepinex.ps1 -GameDir "E:\yl\steam\steamapps\common\The Escapists 2"
#>
param(
    [Parameter(Mandatory=$true)][string]$GameDir,
    [switch]$SkipMod
)

$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot

if (-not (Test-Path (Join-Path $GameDir 'TheEscapists2.exe'))) {
    throw "不是有效的游戏目录（找不到 TheEscapists2.exe）：$GameDir"
}

function Get-PeMachine([string]$path) {
    $fs = [IO.File]::OpenRead($path)
    $br = New-Object IO.BinaryReader($fs)
    $fs.Position = 0x3C
    $off = $br.ReadInt32()
    $fs.Position = $off
    $br.ReadUInt32() | Out-Null
    $m = $br.ReadUInt16()
    $fs.Close()
    if ($m -eq 0x14C) { return 'x86' }
    if ($m -eq 0x8664) { return 'x64' }
    return ('0x{0:X4}' -f $m)
}

$proc = Get-Process -Name 'TheEscapists2' -ErrorAction SilentlyContinue
if ($proc) {
    throw "游戏正在运行（PID $($proc.Id)），请先退出游戏再安装。"
}

# 按游戏 exe 的实际位数选 BepInEx 包（这个游戏是 32 位，之前写死 x64 会加载失败）
$arch = Get-PeMachine (Join-Path $GameDir 'TheEscapists2.exe')
$want = if ($arch -eq 'x64') { 'win_x64' } else { 'win_x86' }
Write-Host "== 0/4 游戏架构: $arch -> 需要 BepInEx $want ==" -ForegroundColor Cyan

Write-Host "== 1/4 查询 BepInEx 5 最新版 ==" -ForegroundColor Cyan
$rels = Invoke-RestMethod -Uri 'https://api.github.com/repos/BepInEx/BepInEx/releases?per_page=30' -Headers @{ 'User-Agent'='tes2-lanmod' } -TimeoutSec 40
$rel = $rels | Where-Object { $_.tag_name -match '^v5\.' } | Select-Object -First 1
if (-not $rel) { throw '没有找到 BepInEx v5 的 release' }
$asset = $rel.assets | Where-Object { $_.name -match $want } | Select-Object -First 1
if (-not $asset) { throw ('没有找到 ' + $want + ' 包') }
Write-Host "   $($rel.tag_name)  ->  $($asset.name)" -ForegroundColor Green

$tmp = Join-Path $env:TEMP ('bepinex_' + [guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -ItemType Directory -Force -Path $tmp | Out-Null
$zip = Join-Path $tmp $asset.name

Write-Host "== 2/4 下载 ==" -ForegroundColor Cyan
Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $zip -UseBasicParsing -TimeoutSec 180
Write-Host ("   " + [math]::Round((Get-Item $zip).Length/1MB,2) + " MB")

Write-Host "== 3/4 解压到游戏目录 ==" -ForegroundColor Cyan
Expand-Archive -Path $zip -DestinationPath $GameDir -Force
if (-not (Test-Path (Join-Path $GameDir 'BepInEx\core\BepInEx.dll'))) {
    throw "解压后仍找不到 BepInEx\core\BepInEx.dll，请检查压缩包结构"
}
if (-not (Test-Path (Join-Path $GameDir 'winhttp.dll'))) {
    Write-Warning '没找到 winhttp.dll（BepInEx 的注入器）'
} else {
    $dllArch = Get-PeMachine (Join-Path $GameDir 'winhttp.dll')
    if ($dllArch -ne $arch) { throw ('架构不匹配：游戏 ' + $arch + '，winhttp.dll ' + $dllArch + '（会加载失败）') }
    Write-Host ('   winhttp.dll 架构校验通过: ' + $dllArch) -ForegroundColor Green
}
Write-Host "   BepInEx 已就位" -ForegroundColor Green

if (-not $SkipMod) {
    Write-Host "== 4/4 构建并部署 Mod ==" -ForegroundColor Cyan
    & (Join-Path $here 'build.ps1') -GameDir $GameDir -Deploy
} else {
    Write-Host "== 4/4 跳过 Mod 部署（-SkipMod）" -ForegroundColor Yellow
}

Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue

Write-Host ""
Write-Host "完成。第一次启动游戏会生成 BepInEx\config 与 LogOutput.log。" -ForegroundColor Green
Write-Host "启动后按 F10 打开面板，F9 输出网络层探测报告。" -ForegroundColor Green
