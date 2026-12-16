<#
.SYNOPSIS
    Windows 端长稳取样：跑一段时间的真实分发，按分钟记录每路的「欠载」和工作集。

.DESCRIPTION
    只做两件事：启动 DuoCast（文件或系统模式）、每分钟从窗口里读一次 UI 文本。
    刻意不枚举整个桌面：`AutomationElement.RootElement` + Descendants 会在 16 GB 机器上
    把内存吃光（2026-12-12 实测，一次取样连带 3 个进程连锁崩溃），所以这里只查

        RootElement.Children(ProcessId) -> 窗口子树

    并且窗口必须保持可见（`--close-window` 会把窗口收进托盘，读不到仪表）。

.PARAMETER Minutes
    跑多少分钟，默认 45。

.PARAMETER Exe
    DuoCast.exe 的完整路径。

.PARAMETER Play
    可选。给了就按「本地文件」开跑；不给则按当前设置里的模式启动。

.PARAMETER SettingsBackup
    可选。测试前用哪个 settings.json 备份覆盖当前配置；结束时再恢复一次。

.EXAMPLE
    pwsh tools\soak-windows.ps1 -Minutes 45 -Exe D:\Temp\DuoCast\DuoCast.exe `
        -Play D:\Temp\DuoCast\tone.wav -SettingsBackup D:\Temp\settings-original.json
#>
[CmdletBinding()]
param(
    [int]$Minutes = 45,
    [Parameter(Mandatory = $true)][string]$Exe,
    [string]$Play,
    [string]$SettingsBackup,
    [string]$Csv = (Join-Path $PSScriptRoot 'soak-samples.csv')
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$settingsPath = Join-Path $env:APPDATA 'DuoCast\settings.json'

if ($SettingsBackup) {
    Copy-Item -LiteralPath $SettingsBackup -Destination $settingsPath -Force
}

Get-Process DuoCast -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 800

$cliArgs = @()
if ($Play) { $cliArgs += @('--play', $Play) }
& $Exe @cliArgs
Start-Sleep -Seconds 8

$app = Get-Process DuoCast -ErrorAction SilentlyContinue
if (-not $app) { throw 'DuoCast 没有起来' }

'ts,wsMB,privMB,underrun,status' | Set-Content -LiteralPath $Csv -Encoding utf8NoBOM

$AE = [System.Windows.Automation.AutomationElement]
$CT = [System.Windows.Automation.ControlType]
$pidCond = New-Object System.Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $app.Id)
$typeCond = New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::Window)
$winCond = New-Object System.Windows.Automation.AndCondition($pidCond, $typeCond)
$textCond = New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::Text)

try {
    for ($i = 0; $i -lt $Minutes; $i++) {
        Start-Sleep -Seconds 60

        $p = Get-Process DuoCast -ErrorAction SilentlyContinue
        if (-not $p) {
            "$((Get-Date).ToString('HH:mm:ss')),DEAD,,,," | Add-Content -LiteralPath $Csv -Encoding utf8NoBOM
            break
        }

        $ws = [math]::Round($p.WorkingSet64 / 1MB, 1)
        $priv = [math]::Round($p.PrivateMemorySize64 / 1MB, 1)

        try {
            $w = $AE::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Children, $winCond)
            if ($null -eq $w) {
                "$((Get-Date).ToString('HH:mm:ss')),$ws,$priv,NOWIN," | Add-Content -LiteralPath $Csv -Encoding utf8NoBOM
                continue
            }

            $names = @()
            foreach ($e in $w.FindAll([System.Windows.Automation.TreeScope]::Descendants, $textCond)) {
                $names += $e.Current.Name
            }

            $under = @($names | Where-Object { $_ -like '欠载*' }) -join ' / '
            $status = @($names | Where-Object { $_ -like '*分发*' -or $_ -like '*已连接*' }) -join ' | '
            "$((Get-Date).ToString('HH:mm:ss')),$ws,$priv,$under,$status" | Add-Content -LiteralPath $Csv -Encoding utf8NoBOM
        }
        catch {
            "$((Get-Date).ToString('HH:mm:ss')),$ws,$priv,UIAERR,$($_.Exception.Message)" | Add-Content -LiteralPath $Csv -Encoding utf8NoBOM
        }
    }
}
finally {
    & $Exe --quit
    Start-Sleep -Seconds 4
    Get-Process DuoCast -ErrorAction SilentlyContinue | Stop-Process -Force
    if ($SettingsBackup) {
        Copy-Item -LiteralPath $SettingsBackup -Destination $settingsPath -Force
    }
}

"$Csv 已写好：$((Import-Csv -LiteralPath $Csv | Measure-Object).Count) 行"

