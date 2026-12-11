# 三路回归：30 秒，检查欠载、水位、峰值是否仍然精确。
$ErrorActionPreference = 'Stop'
Remove-Item Env:http_proxy -ErrorAction SilentlyContinue
Remove-Item Env:https_proxy -ErrorAction SilentlyContinue

$dir = 'C:\Users\ASUS\WorkBuddy\2026-11-05-11-53-07\DuoCast-Windows-Dev-2026-11-05\duocast\bin\Debug\net8.0-windows'
$tone = 'C:\Users\ASUS\WorkBuddy\2026-11-05-11-53-07\test-tone.wav'
$err = "$env:TEMP\dc-regress3.err"
Remove-Item $err -ErrorAction SilentlyContinue

$env:DUOCAST_DEBUG = '1'
$a = @('--play', $tone, '--channels', '3', '--close-window', '600')
$p = Start-Process -FilePath "$dir\DuoCast.exe" -ArgumentList $a -PassThru -RedirectStandardError $err
Start-Sleep -Seconds 30
$proc = Get-Process -Id $p.Id
"CPU 三路（全程平均，含启动）: {0:N1}%" -f ($proc.TotalProcessorTime.TotalSeconds / 30 * 100)
Stop-Process -Id $p.Id -Force
Start-Sleep -Milliseconds 600

$m = Get-Content $err | Select-String -Pattern 'metrics'
"共 {0} 条 metrics" -f $m.Count
"--- 首条 ---"
$m | Select-Object -First 1 | ForEach-Object { $_.Line }
"--- 中段三条 ---"
$m | Select-Object -Skip 14 -First 3 | ForEach-Object { $_.Line }
"--- 末条 ---"
$m | Select-Object -Last 1 | ForEach-Object { $_.Line }

$bad = ($m | Where-Object { $_.Line -notmatch 'underrun A 0\.0 B 0\.0 C 0\.0 ms' }).Count
"欠载非零的行数：$bad"
