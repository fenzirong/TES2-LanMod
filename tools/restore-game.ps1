<#  把游戏恢复到未修改状态（保留备份）  #>
param([string]$GameDir = "E:\yl\steam\steamapps\common\The Escapists 2")
$ErrorActionPreference='Stop'
$m = Join-Path $GameDir 'TheEscapists2_Data\Managed'
$bak = Join-Path $m 'Assembly-CSharp.dll.bak'
if (Test-Path $bak) {
    Copy-Item $bak (Join-Path $m 'Assembly-CSharp.dll') -Force
    Write-Host "已用备份恢复 Assembly-CSharp.dll"
}
foreach ($f in @('LanModLoader.dll','TES2LanMod.Core.dll','0Harmony.dll',
                 'MonoMod.RuntimeDetour.dll','MonoMod.Utils.dll','HarmonyXInterop.dll')) {
    $p = Join-Path $m $f
    if (Test-Path $p) { Remove-Item $p -Force; Write-Host "删除 $f" }
}
foreach ($f in @('LanMod.log','LanMod.Core.log')) {
    $p = Join-Path $GameDir $f
    if (Test-Path $p) { Remove-Item $p -Force }
}
Write-Host "完成。"