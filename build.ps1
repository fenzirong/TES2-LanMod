<#
.SYNOPSIS
  构建 The Escapists 2 局域网 Mod（BepInEx 5 插件）。
.DESCRIPTION
  GameDir / ManagedDir / BepInExDir 由仓库根目录的 Directory.Build.props 统一发现。
  优先级（高 -> 低）：
    1. -GameDir "路径"
    2. $env:TES2_GAME_DIR
    3. Directory.Build.props 里的 Steam 常见路径探测
    4. <repo>\.build（离线回退）
  本脚本只把已确定的 GameDir 显式透传成 -p:GameDir=...，其余情况交给 props 自己发现。
.EXAMPLE
  .\build.ps1 -CheckOnly        # 只做离线编译校验（不需要游戏文件）
.EXAMPLE
  .\build.ps1                   # 用 props 自动发现的游戏目录构建
.EXAMPLE
  .\build.ps1 -GameDir "D:\SteamLibrary\steamapps\common\The Escapists 2" -Deploy
#>
[CmdletBinding()]
param(
    [string]$GameDir = "",
    [switch]$Deploy,
    [switch]$CheckOnly,
    [switch]$EchoPaths
)

$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot

# ---- 1) 解析 GameDir：参数 > 环境变量 > props 自动发现 ----
if ([string]::IsNullOrWhiteSpace($GameDir)) {
    if (-not [string]::IsNullOrWhiteSpace($env:TES2_GAME_DIR)) {
        $GameDir = $env:TES2_GAME_DIR
        Write-Host "GameDir 来自环境变量 TES2_GAME_DIR: $GameDir" -ForegroundColor DarkGray
    }
} else {
    Write-Host "GameDir 来自 -GameDir 参数: $GameDir" -ForegroundColor DarkGray
}

# 供 Directory.Build.props 使用（dotnet 进程继承环境变量）
if (-not [string]::IsNullOrWhiteSpace($GameDir)) {
    $env:TES2_GAME_DIR = $GameDir
}

# ---- 2) 离线校验：不需要游戏 / BepInEx ----
if ($CheckOnly) {
    Write-Host "== 离线编译校验（stubcheck，不需要游戏文件）==" -ForegroundColor Cyan
    dotnet build (Join-Path $here 'stubcheck\StubCheck.csproj') -c Release --nologo
    exit $LASTEXITCODE
}

# ---- 3) 正式构建 ----
$dotnetArgs = @((Join-Path $here 'TES2LanMod.csproj'), '-c', 'Release', '--nologo')
if (-not [string]::IsNullOrWhiteSpace($GameDir)) { $dotnetArgs += "-p:GameDir=$GameDir" }
if ($Deploy) { $dotnetArgs += '-p:DeployMod=true' }
if ($EchoPaths) { $dotnetArgs += '-p:Tes2EchoPaths=true' }

Write-Host "== 构建 TES2LanMod ==" -ForegroundColor Cyan
Write-Host ("dotnet build " + ($dotnetArgs -join ' ')) -ForegroundColor DarkGray
dotnet build @dotnetArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# ---- 4) 回显 props 实际解析结果，方便确认没有走错目录 ----
$propArgs = @((Join-Path $here 'TES2LanMod.csproj'), '-getProperty:GameDir', '-getProperty:ManagedDir', '-getProperty:BepInExDir')
$resolved = & dotnet msbuild @propArgs 2>$null
if ($LASTEXITCODE -eq 0 -and $resolved) {
    Write-Host ""
    Write-Host "== Directory.Build.props 解析结果 ==" -ForegroundColor Cyan
    $resolved | Where-Object { $_ -match '\S' } | ForEach-Object { Write-Host "  $_" }
}

$out = Join-Path $here 'bin\Release\TES2LanMod.dll'
if (Test-Path -LiteralPath $out) {
    Write-Host ""
    Write-Host "产物: $out" -ForegroundColor Green
    if (-not $Deploy) {
        Write-Host "手动部署: 复制到 <游戏>\BepInEx\plugins\TES2LanMod\" -ForegroundColor Yellow
    }
} else {
    Write-Host ""
    Write-Host "未找到产物 $out" -ForegroundColor Yellow
    exit 1
}
