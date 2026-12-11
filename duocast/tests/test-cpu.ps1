# CPU / 内存 / 欠载：1–3 路各跑一轮，取预热后的 20 秒增量。
$ErrorActionPreference = 'Stop'
Remove-Item Env:http_proxy -ErrorAction SilentlyContinue
Remove-Item Env:https_proxy -ErrorAction SilentlyContinue

$dir = 'C:\Users\ASUS\WorkBuddy\2026-11-05-11-53-07\DuoCast-Windows-Dev-2026-11-05\duocast\bin\Debug\net8.0-windows'
$tone = 'C:\Users\ASUS\WorkBuddy\2026-11-05-11-53-07\test-tone.wav'
$env:DUOCAST_DEBUG = '1'

function Measure-Run([int]$channels, [int]$warmup, [int]$sample) {
  $err = "$env:TEMP\dc-load-$channels.err"
  Remove-Item $err -ErrorAction SilentlyContinue
  $a = @('--play', $tone, '--channels', "$channels", '--close-window', '600')
  $p = Start-Process -FilePath "$dir\DuoCast.exe" -ArgumentList $a -PassThru -RedirectStandardError $err
  Start-Sleep -Seconds $warmup
  $proc = Get-Process -Id $p.Id
  $cpu0 = $proc.TotalProcessorTime.TotalSeconds
  $mem0 = $proc.WorkingSet64
  Start-Sleep -Seconds $sample
  $proc.Refresh()
  $cpu1 = $proc.TotalProcessorTime.TotalSeconds
  $mem1 = $proc.WorkingSet64
  Stop-Process -Id $p.Id -Force
  Start-Sleep -Milliseconds 1000

  $lines = Get-Content $err | Select-String -Pattern 'metrics' | Select-Object -Last 1
  $bad = (Get-Content $err | Select-String -Pattern 'underrun' | Where-Object { $_ -notmatch 'underrun A 0\.0( B 0\.0)?( C 0\.0)? ms' }).Count
  "{0} 路: CPU {1,5:N1}% 单核 | 内存 {2:N0}MB -> {3:N0}MB | 欠载异常行 {4}" -f `
    $channels, (($cpu1 - $cpu0) / $sample * 100), ($mem0 / 1MB), ($mem1 / 1MB), $bad
  "   " + ($lines -join ' ')
}

Measure-Run 1 10 20
Measure-Run 2 10 20
Measure-Run 3 10 20
