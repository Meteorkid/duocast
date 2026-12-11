# 长跑压测：两路循环播放，逐秒采样欠载/水位/漂移。
# 受单条命令 10 分钟上限约束，单轮取 9 分 15 秒；跑两轮覆盖 18 分半。
$ErrorActionPreference = 'Stop'
Remove-Item Env:http_proxy -ErrorAction SilentlyContinue
Remove-Item Env:https_proxy -ErrorAction SilentlyContinue

$exe = 'C:\Users\ASUS\AppData\Local\Programs\DuoCast\DuoCast.exe'
$tone = 'C:\Users\ASUS\WorkBuddy\2026-11-05-11-53-07\test-tone.wav'
$env:DUOCAST_DEBUG = '1'

function Run-Soak([int]$channels, [int]$seconds, [string]$tag) {
  $err = "$env:TEMP\soak-$tag.err"
  Remove-Item $err -ErrorAction SilentlyContinue

  $a = @('--play', $tone, '--channels', "$channels", '--close-window', '6000')
  $p = Start-Process -FilePath $exe -ArgumentList $a -PassThru -RedirectStandardError $err
  Start-Sleep -Seconds $seconds
  $proc = Get-Process -Id $p.Id -ErrorAction SilentlyContinue
  $cpu = if ($proc) { $proc.TotalProcessorTime.TotalSeconds } else { -1 }
  if ($proc) { Stop-Process -Id $p.Id -Force }
  Start-Sleep -Milliseconds 900

  $m = Get-Content $err | Select-String -Pattern 'metrics'
  $bad = $m | Where-Object { $_.Line -notmatch 'underrun A 0\.0' }
  $maxUnder = 0.0
  foreach ($line in $m) {
    if ($line.Line -match 'underrun A ([\d\.]+)') {
      $v = [double]$Matches[1]
      if ($v -gt $maxUnder) { $maxUnder = $v }
    }
  }

  "[$tag] $channels 路 · 时长 $seconds s · 采样 $($m.Count) 条 · 欠载非零 $($bad.Count) 条 · 最大欠载 $maxUnder ms · CPU 累计 $([Math]::Round($cpu,1)) s"
  if ($m.Count -gt 0) {
    "   首：" + ($m | Select-Object -First 1).Line
    "   末：" + ($m | Select-Object -Last 1).Line
  }
}

Run-Soak 2 555 'a'
Run-Soak 2 555 'b'
