<#
.SYNOPSIS
    构建 Loader / Core / 单文件安装器，产出 dist\TES2LanMod-Setup.exe 与创意工坊指南 zip。

.DESCRIPTION
    1/4 构建（Release）2/4 复制 Setup.exe 3/4 打指南 zip 4/4 报告路径/大小/SHA256/上传步骤。
    不硬编码盘符：-GameDir 只在显式传入时转发为 -p:GameDir=...，否则交给 Directory.Build.props。

.EXAMPLE
    .\make-workshop-package.ps1

.EXAMPLE
    .\make-workshop-package.ps1 -GameDir 'E:\Steam\steamapps\common\The Escapists 2' -OutDir .\dist
#>
[CmdletBinding()]
param(
    [string]$GameDir = "",
    [string]$OutDir  = ""
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$dist = if ([string]::IsNullOrWhiteSpace($OutDir)) { Join-Path $root 'dist' } else { [System.IO.Path]::GetFullPath($OutDir) }
New-Item -ItemType Directory -Path $dist -Force | Out-Null

# ---------------------------------------------------------------- 0. GameDir
$buildArgs = @()
if ([string]::IsNullOrWhiteSpace($GameDir)) {
    Write-Host 'GameDir  : (自动探测 Directory.Build.props / $env:TES2_GAME_DIR)' -ForegroundColor DarkGray
} else {
    if (-not (Test-Path $GameDir)) { throw "游戏目录不存在: $GameDir" }
    $GameDir = (Resolve-Path $GameDir).Path
    $buildArgs = @("-p:GameDir=$GameDir")
    Write-Host "GameDir  : $GameDir" -ForegroundColor DarkGray
}
Write-Host "OutDir   : $dist" -ForegroundColor DarkGray

# ---------------------------------------------------------------- 1. 构建
Write-Host ''
Write-Host '== 1/4 构建（Release）==' -ForegroundColor Cyan
foreach ($proj in @('loader\LanModLoader\LanModLoader.csproj',
                    'core\TES2LanMod.Core.csproj',
                    'package\TES2LanMod.Setup.csproj')) {
    if (-not (Test-Path (Join-Path $root $proj))) { throw "找不到工程文件: $proj" }
    Write-Host "  -> $proj" -ForegroundColor Gray
    & dotnet build $proj -c Release --nologo @buildArgs
    if ($LASTEXITCODE -ne 0) { throw "构建失败: $proj (exit $LASTEXITCODE)；可指定 -GameDir '<含 TheEscapists2_Data 的目录>' 或设置 `$env:TES2_GAME_DIR" }
}

# ---------------------------------------------------------------- 2. Setup.exe
Write-Host '== 2/4 收集单文件安装器 ==' -ForegroundColor Cyan
$candidates = @(
    (Join-Path $root 'package\bin\Release\net472\TES2LanMod-Setup.exe'),
    (Join-Path $root 'package\bin\Release\TES2LanMod-Setup.exe')
)
$builtExe = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $builtExe) { throw ("找不到 TES2LanMod-Setup.exe，已检查:`n  " + ($candidates -join "`n  ")) }
$distExe = Join-Path $dist 'TES2LanMod-Setup.exe'
Copy-Item -LiteralPath $builtExe -Destination $distExe -Force
Write-Host "  $builtExe -> $distExe" -ForegroundColor Gray

# --- 单文件自检：三个载荷必须真的躺在 exe 的资源表里 -------------------------
# csc 静默丢 /resource、产物仍是"构建成功"的情况真实发生过
# （成因见 package\TES2LanMod.Setup.csproj 里 Tes2EmbedCecil 的注释）。
$payloadNames = @('Payload.Mono.Cecil.dll', 'Payload.LanModLoader.dll', 'Payload.TES2LanMod.Core.dll')
$exeBytes = [System.IO.File]::ReadAllBytes($distExe)
$latin1 = [System.Text.Encoding]::GetEncoding(28591)          # Latin1：二进制安全的 1:1 映射
$exeText = $latin1.GetString($exeBytes)
foreach ($n in $payloadNames) {
    if ($exeText.IndexOf($n, [System.StringComparison]::Ordinal) -lt 0) {
        throw "单文件自检失败：$distExe 内找不到托管资源 $n（csc 可能把它从 /resource 里丢了）"
    }
}
$loaderLen = (Get-Item -LiteralPath (Join-Path $root 'loader\LanModLoader\bin\Release\LanModLoader.dll')).Length
$coreLen   = (Get-Item -LiteralPath (Join-Path $root 'core\bin\Release\TES2LanMod.Core.dll')).Length
$cecilPath = Get-ChildItem -LiteralPath (Join-Path $env:USERPROFILE '.nuget\packages\mono.cecil') -Recurse -Filter 'Mono.Cecil.dll' -ErrorAction SilentlyContinue |
             Where-Object { $_.FullName -match '\\lib\\net40\\Mono\.Cecil\.dll$' } |
             Sort-Object FullName -Descending | Select-Object -First 1
if (-not $cecilPath) { throw "找不到 NuGet 缓存里的 Mono.Cecil.dll，无法做体积自检。" }
$minBytes = $loaderLen + $coreLen + $cecilPath.Length
if ($exeBytes.Length -lt $minBytes) {
    throw ("单文件自检失败：{0} 只有 {1} 字节，小于三个载荷之和 {2}" -f $distExe, $exeBytes.Length, $minBytes)
}
# dist 里不许出现 sidecar（否则等于没做到单文件）
$sidecars = Get-ChildItem -LiteralPath $dist -Filter '*.dll' -ErrorAction SilentlyContinue
if ($sidecars) { throw ("dist 里出现了 sidecar DLL：" + (($sidecars | ForEach-Object { $_.Name }) -join ', ')) }
Write-Host ("  自检通过：3 个内嵌载荷齐全，dist 无 sidecar DLL（{0:N0} 字节 ≥ {1:N0}）" -f $exeBytes.Length, $minBytes) -ForegroundColor DarkGray

# ---------------------------------------------------------------- 3. 指南 zip
Write-Host '== 3/4 打包创意工坊指南 ==' -ForegroundColor Cyan
$zipOut = Join-Path $dist 'TES2LanMod-Workshop-Guide.zip'
if (Test-Path $zipOut) { Remove-Item $zipOut -Force }

Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
# 白名单式建包：legacy BepInEx*.zip / TES2LanMod.dll 结构上进不来
$guideNames = @('创意工坊描述.txt', 'README-安装说明.txt')
$zip = [System.IO.Compression.ZipFile]::Open($zipOut, 'Create')
try {
    foreach ($name in $guideNames) {
        $src = Join-Path $root ('workshop\' + $name)
        if (-not (Test-Path -LiteralPath $src)) { throw "缺少指南文件: $src" }
        $entry = $zip.CreateEntry($name, [System.IO.Compression.CompressionLevel]::Optimal)
        $entry.LastWriteTime = (Get-Item -LiteralPath $src).LastWriteTime
        $stream = $entry.Open()
        try { $bytes = [System.IO.File]::ReadAllBytes($src); $stream.Write($bytes, 0, $bytes.Length) } finally { $stream.Dispose() }
        Write-Host "  收入: $name" -ForegroundColor Gray
    }
} finally { $zip.Dispose() }

# --- zip 自检：只许那两个 .txt，任何 BepInEx zip / dll / 目录都不许混进来 -----
$zipRead = [System.IO.Compression.ZipFile]::OpenRead($zipOut)
try {
    $entryNames = @($zipRead.Entries | ForEach-Object { $_.FullName })
    $entryCount = $entryNames.Count
    foreach ($e in $zipRead.Entries) { Write-Host ("  校验条目: {0}  ({1} 字节)" -f $e.FullName, $e.Length) -ForegroundColor DarkGray }
} finally { $zipRead.Dispose() }

$expected = @($guideNames | Sort-Object)
$actual   = @($entryNames | Sort-Object)
if ($entryCount -ne $expected.Count -or (Compare-Object $expected $actual)) {
    throw ("指南 zip 条目不符合白名单：期望 [" + ($expected -join ', ') + "]  实际 [" + ($actual -join ', ') + "]")
}
$bad = $actual | Where-Object { $_ -notmatch '\.txt$' -or $_ -match '(?i)bepinex|\.dll$|\.exe$|/' }
if ($bad) { throw ("指南 zip 含非指南条目：" + ($bad -join ', ')) }
Write-Host "  自检通过：zip 内只有 $entryCount 个指南 .txt，无 BepInEx zip / dll" -ForegroundColor DarkGray

# ---------------------------------------------------------------- 4. 报告
function Get-SizeText {
    param([string]$Path)
    $len = (Get-Item -LiteralPath $Path).Length
    if ($len -ge 1MB) { return ('{0:N2} MB' -f ($len / 1MB)) }
    return ('{0:N1} KB' -f ($len / 1KB))
}

Write-Host ''
Write-Host '== 4/4 完成 ==' -ForegroundColor Cyan
Write-Host '产物：' -ForegroundColor Yellow
Write-Host ("  {0}  ({1})" -f $distExe, (Get-SizeText $distExe))
Write-Host ("  {0}  ({1})" -f $zipOut,  (Get-SizeText $zipOut))
Write-Host ("  SHA256 (Setup.exe) = " + (Get-FileHash -LiteralPath $distExe -Algorithm SHA256).Hash) -ForegroundColor Gray
Write-Host ''
Write-Host 'Steam 创意工坊上传步骤：' -ForegroundColor Yellow
Write-Host '  1. Steam -> 库 -> 右键《The Escapists 2》-> 创意工坊 -> 创建物品（类型「指南 Guide」）'
Write-Host '  2. 描述：整份粘贴 workshop\创意工坊描述.txt（已是 Steam BBCode）'
Write-Host '  3. 附件：上传 dist\TES2LanMod-Workshop-Guide.zip'
Write-Host '  4. 正文安装链接指向 GitHub Releases 的 TES2LanMod-Setup.exe（工坊内不放 exe）'
Write-Host '  5. 放 1 张游戏内面板截图后提交发布'
Write-Host ''
Write-Host '注意：创意工坊只能加载地图，不能执行代码，安装器必须走外部链接。' -ForegroundColor DarkGray
