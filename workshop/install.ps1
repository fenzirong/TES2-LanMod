[CmdletBinding()]
param(
    [string]$GameDir = "",
    [switch]$Uninstall,
    [switch]$Force,
    [switch]$WhatIf
)

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$LogPath = Join-Path $env:TEMP 'TES2LanMod-install.log'
$ModName = 'TES2LanMod'

function Say([string]$m, [string]$c = 'Gray') {
    Write-Host $m -ForegroundColor $c
    try { Add-Content -Path $LogPath -Value ('[' + (Get-Date -Format 'HH:mm:ss') + '] ' + $m) } catch { }
}
function Fail([string]$m) {
    Say $m 'Red'
    Say ('日志: ' + $LogPath) 'DarkGray'
    exit 1
}

Say '==================================================' 'Cyan'
Say '  The Escapists 2 - LAN Mod 安装器' 'Cyan'
Say '==================================================' 'Cyan'
Say ('日志: ' + $LogPath) 'DarkGray'
Say ''

# ---------------------------------------------------------------- Steam 库
function Get-SteamLibraries {
    $libs = New-Object System.Collections.Generic.List[string]
    $keys = @('HKCU:\Software\Valve\Steam', 'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam', 'HKLM:\SOFTWARE\Valve\Steam')
    foreach ($k in $keys) {
        try {
            $p = Get-ItemProperty -Path $k -ErrorAction Stop
            $v = $null
            if ($p.PSObject.Properties.Name -contains 'SteamPath') { $v = $p.SteamPath }
            elseif ($p.PSObject.Properties.Name -contains 'InstallPath') { $v = $p.InstallPath }
            if ($v) {
                $v = ($v -replace '/', '\')
                if ((Test-Path $v) -and (-not $libs.Contains($v))) { $libs.Add($v) }
            }
        } catch { }
    }
    $base = @($libs)
    foreach ($r in $base) {
        $vdf = Join-Path $r 'steamapps\libraryfolders.vdf'
        if (Test-Path $vdf) {
            $txt = Get-Content $vdf -Raw
            foreach ($m in [regex]::Matches($txt, '"path"\s+"([^"]+)"')) {
                $lp = $m.Groups[1].Value -replace '\\\\', '\' -replace '/', '\'
                if ((Test-Path $lp) -and (-not $libs.Contains($lp))) { $libs.Add($lp) }
            }
            foreach ($m in [regex]::Matches($txt, '"(\d+)"\s+"([A-Za-z]:[^"]+)"')) {
                $lp = $m.Groups[2].Value -replace '\\\\', '\'
                if ((Test-Path $lp) -and (-not $libs.Contains($lp))) { $libs.Add($lp) }
            }
        }
    }
    $uniq = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    foreach ($x in $libs) { [void]$uniq.Add($x) }
    return @($uniq)
}

function Find-GameDirs([object]$libs) {
    $found = New-Object System.Collections.Generic.List[string]
    foreach ($l in $libs) {
        $g = Join-Path $l 'steamapps\common\The Escapists 2'
        if (Test-Path (Join-Path $g 'TheEscapists2.exe')) {
            if (-not $found.Contains($g)) { $found.Add($g) }
        }
    }
    $uq = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    foreach ($x in $found) { [void]$uq.Add($x) }
    return @($uq)
}

# ---------------------------------------------------------------- 定位游戏
if ([string]::IsNullOrWhiteSpace($GameDir)) {
    Say '正在定位 Steam 库...'
    $libs = @(Get-SteamLibraries)
    Say ('  找到 ' + $libs.Count + ' 个 Steam 库') 'DarkGray'
    foreach ($l in $libs) { Say ('    ' + $l) 'DarkGray' }

    $games = @(Find-GameDirs $libs)
    if ($games.Count -eq 0) {
        Say ''
        Say '没有自动找到游戏目录。' 'Yellow'
        $GameDir = Read-Host '请输入游戏路径（含 TheEscapists2.exe 的目录）'
    } elseif ($games.Count -eq 1) {
        $GameDir = $games[0]
    } else {
        Say ''
        Say '找到多个安装：' 'Yellow'
        for ($i = 0; $i -lt $games.Count; $i++) { Say ('  [' + $i + '] ' + $games[$i]) }
        $sel = Read-Host '选择编号'
        $GameDir = $games[[int]$sel]
    }
}

if (-not (Test-Path (Join-Path $GameDir 'TheEscapists2.exe'))) {
    Fail ('不是有效的游戏目录：' + $GameDir)
}
Say ('游戏目录: ' + $GameDir) 'Green'

$BepInExDir = Join-Path $GameDir 'BepInEx'
$PluginsDir = Join-Path $BepInExDir 'plugins'
$ModDir = Join-Path $PluginsDir $ModName
$ManifestPath = Join-Path $ModDir 'installed.json'

# ---------------------------------------------------------------- 卸载
if ($Uninstall) {
    Say ''
    Say '== 卸载 ==' 'Cyan'
    $removedBepInEx = $false
    if (Test-Path $ManifestPath) {
        try {
            $mf = Get-Content $ManifestPath -Raw | ConvertFrom-Json
            if ($mf.InstalledBepInEx) { $removedBepInEx = $true }
        } catch { }
    }
    if ($WhatIf) {
        Say ('[模拟] 将删除 ' + $ModDir)
        if ($removedBepInEx) { Say '[模拟] 将删除 BepInEx（安装器装的那份）' }
        return
    }
    if (Test-Path $ModDir) { Remove-Item $ModDir -Recurse -Force; Say ('已删除 ' + $ModDir) 'Green' }
    if ($removedBepInEx -and (Test-Path $BepInExDir)) {
        Remove-Item $BepInExDir -Recurse -Force
        foreach ($f in @('winhttp.dll', 'doorstop_config.ini', '.doorstop_version')) {
            $fp = Join-Path $GameDir $f
            if (Test-Path $fp) { Remove-Item $fp -Force }
        }
        Say '已删除 BepInEx（游戏文件恢复原状）' 'Green'
    }
    Say '卸载完成。' 'Green'
    return
}

# ---------------------------------------------------------------- 游戏是否在跑
$proc = Get-Process -Name 'TheEscapists2' -ErrorAction SilentlyContinue
if ($proc -and -not $WhatIf) {
    Fail ('游戏正在运行（PID ' + $proc.Id + '），请先退出游戏。')
}

# ---------------------------------------------------------------- BepInEx
Say ''
Say '== 检查 BepInEx ==' 'Cyan'
$installedBepInEx = $false
if (Test-Path (Join-Path $BepInExDir 'core\BepInEx.dll')) {
    Say '  已有 BepInEx，跳过' 'DarkGray'
} else {
    # 这个游戏是 32 位进程，必须用 win_x86 的 BepInEx
    $zipLocal = Join-Path $here 'BepInEx_win_x86.zip'
    if (-not (Test-Path $zipLocal)) { $zipLocal = Join-Path $here 'BepInEx_win_x64.zip' }
    $zip = $null
    if (Test-Path $zipLocal) { $zip = $zipLocal; Say '  使用随包的 BepInEx（x86）' 'DarkGray' }
    else {
        Say '  本地没有 BepInEx 包，从 GitHub 下载...'
        $tmpZip = Join-Path $env:TEMP ('bepinex_' + [guid]::NewGuid().ToString('N').Substring(0, 6) + '.zip')
        try {
            $rels = Invoke-RestMethod -Uri 'https://api.github.com/repos/BepInEx/BepInEx/releases?per_page=30' -Headers @{ 'User-Agent' = 'tes2-lanmod-installer' } -TimeoutSec 40
            $rel = $rels | Where-Object { $_.tag_name -match '^v5\.' } | Select-Object -First 1
            $asset = $rel.assets | Where-Object { $_.name -match 'win_x86' } | Select-Object -First 1
            if (-not $asset) { Fail 'GitHub 上找不到 BepInEx 5 win_x86 包' }
            Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $tmpZip -UseBasicParsing -TimeoutSec 180
            $zip = $tmpZip
        } catch {
            Fail ('下载 BepInEx 失败：' + $_.Exception.Message + '。请手动装 BepInEx 5 后重跑本安装器。')
        }
    }
    if ($WhatIf) {
        Say ('[模拟] 将解压 BepInEx 到 ' + $GameDir)
    } else {
        Expand-Archive -Path $zip -DestinationPath $GameDir -Force
        if (-not (Test-Path (Join-Path $BepInExDir 'core\BepInEx.dll'))) { Fail '解压后仍找不到 BepInEx\core\BepInEx.dll' }
        $installedBepInEx = $true
        Say '  BepInEx 已就位' 'Green'
    }
}

# ---------------------------------------------------------------- 部署 Mod
Say ''
Say '== 部署 Mod ==' 'Cyan'
$dllSrc = Join-Path $here ($ModName + '.dll')
if (-not (Test-Path $dllSrc)) {
    $alt = Join-Path $here 'payload\' + $ModName + '.dll'
    if (Test-Path $alt) { $dllSrc = $alt } else { Fail ('安装包里找不到 ' + $ModName + '.dll（应在 ' + $here + '）') }
}
Say ('  源: ' + $dllSrc) 'DarkGray'

if ($WhatIf) {
    Say ('[模拟] 将创建 ' + $ModDir)
    Say ('[模拟] 将复制 ' + $dllSrc)
} else {
    if (-not (Test-Path $ModDir)) { New-Item -ItemType Directory -Path $ModDir -Force | Out-Null }
    Copy-Item $dllSrc (Join-Path $ModDir ($ModName + '.dll')) -Force
    Say ('  已复制到 ' + $ModDir) 'Green'
}

# ---------------------------------------------------------------- 配置模板
$cfgDir = Join-Path $BepInExDir 'config'
$cfgPath = Join-Path $cfgDir 'tes2.lanmod.cfg'
if (-not $WhatIf) {
    if (-not (Test-Path $cfgDir)) { New-Item -ItemType Directory -Path $cfgDir -Force | Out-Null }
    if (-not (Test-Path $cfgPath)) {
        $tmpl = @"
[General]

## 总开关
# Setting type: Boolean
# Default value: true
Enabled = true

[Network]

## 服务器局域网 IP（跑 Photon Server 的那台机器）
# Setting type: String
# Default value:
ConnectIp =

[Photon]

## 自建 Photon Server 端口
# Setting type: Int32
# Default value: 5055
SelfHostPort = 5055

## 留空 = 沿用游戏自带 AppId
# Setting type: String
# Default value:
PhotonAppId =

## UseMyServer（推荐）| ConnectToMaster | Off
# Setting type: String
# Default value: UseMyServer
RedirectMode = UseMyServer
"@
        Set-Content -Path $cfgPath -Value $tmpl -Encoding UTF8
        Say ('  已写入配置模板 ' + $cfgPath) 'Green'
    } else {
        Say '  配置已存在，保留原样' 'DarkGray'
    }
}

# ---------------------------------------------------------------- 安装清单
if (-not $WhatIf) {
    $mf = @{
        mod          = $ModName
        version      = '0.1.0'
        installedAt  = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')
        gameDir      = $GameDir
        InstalledBepInEx = [bool]$installedBepInEx
    } | ConvertTo-Json
    Set-Content -Path $ManifestPath -Value $mf -Encoding UTF8
}

Say ''
Say '==================================================' 'Green'
Say '  安装完成' 'Green'
Say '==================================================' 'Green'
Say ''
Say '下一步：' 'Cyan'
Say '  1. 在一台局域网机器上跑 Photon Server（端口 5055）' 'Gray'
Say '  2. 编辑 BepInEx\config\tes2.lanmod.cfg，把 ConnectIp 填成那台机器的 IP' 'Gray'
Say '  3. 启动游戏，按 F10 打开面板，点「连自建服」' 'Gray'
Say '  4. F9 会输出 probe_report.txt（含游戏自带 AppId）' 'Gray'
Say ''
Say '卸载：运行 卸载.cmd' 'DarkGray'

