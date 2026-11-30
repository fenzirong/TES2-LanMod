<#  清理本次实验添加到游戏目录的注入文件，恢复原状  #>
param([string]$GameDir = "E:\yl\steam\steamapps\common\The Escapists 2")
$ErrorActionPreference='Stop'
foreach($f in @('winhttp.dll','version.dll','mono.dll','doorstop_config.ini','.doorstop_version')){
    $p = Join-Path $GameDir $f
    if (Test-Path $p) { Remove-Item $p -Force; Write-Host "删除 $f" }
}
$bx = Join-Path $GameDir 'BepInEx'
if (Test-Path $bx) { Remove-Item $bx -Recurse -Force; Write-Host "删除 BepInEx\" }
Write-Host "完成。游戏本体未改动。"