#requires -Version 7.0
<#
.SYNOPSIS
  生成 CycloneDX SBOM（需要网络安装一次工具）。
#>
param(
    [string]$OutputRoot = "artifacts",
    [string]$ToolPath = "artifacts/.tools"
)

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$solution = Join-Path $repo "DuoCast.sln"
$tool = Join-Path $ToolPath "dotnet-CycloneDX.exe"

New-Item -ItemType Directory -Force -Path $OutputRoot | Out-Null
New-Item -ItemType Directory -Force -Path $ToolPath | Out-Null

if (-not (Test-Path $tool)) {
    dotnet tool install CycloneDX --tool-path $ToolPath
}

& $tool $solution --output (Join-Path $OutputRoot "sbom") --json
Write-Host "SBOM written to $(Join-Path $OutputRoot 'sbom')"
