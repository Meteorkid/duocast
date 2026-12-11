# 验证「先启动、后播放」这个顺序：启动时没有声音，不能把整场播放静音掉。
$ErrorActionPreference = 'Stop'
Remove-Item Env:http_proxy -ErrorAction SilentlyContinue
Remove-Item Env:https_proxy -ErrorAction SilentlyContinue

$exe = 'C:\Users\ASUS\WorkBuddy\2026-11-05-11-53-07\DuoCast-Windows-Dev-2026-11-05\duocast\bin\Debug\net8.0-windows\DuoCast.exe'
$tone = 'C:\Users\ASUS\WorkBuddy\2026-11-05-11-53-07\test-tone-60s.wav'
$env:DUOCAST_DEBUG = '1'
$err = "$env:TEMP\muteorder.err"; Remove-Item $err -ErrorAction SilentlyContinue

"1) 先启动分发（此刻没有任何声音）"
$p = Start-Process -FilePath $exe -ArgumentList @('--system', '--channels', '2', '--close-window', '600') -PassThru -RedirectStandardError $err
Start-Sleep -Seconds 4

"2) 再开始播放 60 秒素材"
$player = New-Object System.Media.SoundPlayer($tone)
$player.PlaySync()
$player.Dispose()

Start-Sleep -Seconds 1
Stop-Process -Id $p.Id -Force
Start-Sleep -Milliseconds 600

"3) 日志里的静音结论"
Get-Content $err | Select-String -Pattern '静音|原输出' | Select-Object -First 4 | ForEach-Object { "   " + $_.Line }

"4) 指标轨迹（每秒一条）"
Get-Content $err | Select-String -Pattern 'metrics' | ForEach-Object { "   " + $_.Line }
