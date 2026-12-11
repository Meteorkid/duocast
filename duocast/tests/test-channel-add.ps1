# 加通道自动补设备的回归测试：先跑 2 路把设置压成两槽，再拉到 3 路看新槽是否被自动填上。
$ErrorActionPreference = 'Stop'
Remove-Item Env:http_proxy -ErrorAction SilentlyContinue
Remove-Item Env:https_proxy -ErrorAction SilentlyContinue

$dir = 'C:\Users\ASUS\WorkBuddy\2026-11-05-11-53-07\DuoCast-Windows-Dev-2026-11-05\duocast\bin\Debug\net8.0-windows'
$tone = 'C:\Users\ASUS\WorkBuddy\2026-11-05-11-53-07\test-tone.wav'
$err2 = "$env:TEMP\dc-two.err"
$err3 = "$env:TEMP\dc-three.err"
$env:DUOCAST_DEBUG = '1'

Remove-Item $err2, $err3 -ErrorAction SilentlyContinue

$args2 = @('--play', $tone, '--channels', '2', '--close-window', '600')
$p2 = Start-Process -FilePath "$dir\DuoCast.exe" -ArgumentList $args2 -PassThru -RedirectStandardError $err2
Start-Sleep -Seconds 9
Stop-Process -Id $p2.Id -Force
Start-Sleep -Milliseconds 1200

$args3 = @('--play', $tone, '--channels', '3', '--close-window', '600')
$p3 = Start-Process -FilePath "$dir\DuoCast.exe" -ArgumentList $args3 -PassThru -RedirectStandardError $err3
Start-Sleep -Seconds 12
$proc = Get-Process -Id $p3.Id
"CPU 三路: {0:N1}% · 工作集 {1:N0}MB" -f (($proc.TotalProcessorTime.TotalSeconds) / 12 * 100), ($proc.WorkingSet64 / 1MB)
Stop-Process -Id $p3.Id -Force

"--- 启动日志 ---"
Get-Content $err3 | Select-String -Pattern '通道数|输出 A|输出 B|输出 C' | Select-Object -First 6
"--- 最后两条 metrics ---"
Get-Content $err3 | Select-String -Pattern 'metrics' | Select-Object -Last 2
