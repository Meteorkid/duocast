# 单路复现：看 buffered / drift 是否稳定在 60ms 附近，还是会出现水位暴涨 + 漂移饱和。
$ErrorActionPreference = 'Stop'
Remove-Item Env:http_proxy -ErrorAction SilentlyContinue
Remove-Item Env:https_proxy -ErrorAction SilentlyContinue

$dir = 'C:\Users\ASUS\WorkBuddy\2026-11-05-11-53-07\DuoCast-Windows-Dev-2026-11-05\duocast\bin\Debug\net8.0-windows'
$tone = 'C:\Users\ASUS\WorkBuddy\2026-11-05-11-53-07\test-tone.wav'
$env:DUOCAST_DEBUG = '1'

foreach ($round in 1..3) {
  $err = "$env:TEMP\dc-single-$round.err"
  Remove-Item $err -ErrorAction SilentlyContinue
  $a = @('--play', $tone, '--channels', '1', '--close-window', '600')
  $p = Start-Process -FilePath "$dir\DuoCast.exe" -ArgumentList $a -PassThru -RedirectStandardError $err
  Start-Sleep -Seconds 25
  Stop-Process -Id $p.Id -Force
  Start-Sleep -Milliseconds 800

  $m = Get-Content $err | Select-String -Pattern 'metrics'
  "第 $round 轮，共 $($m.Count) 条："
  $m | Select-Object -First 3 | ForEach-Object { "  " + $_.Line }
  "  ..."
  $m | Select-Object -Last 2 | ForEach-Object { "  " + $_.Line }
}
