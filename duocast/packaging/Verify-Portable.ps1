#requires -Version 7.0
<#
.SYNOPSIS
  校验便携发布包：SHA256、manifest 版本、关键文件是否存在。
#>
param(
    [Parameter(Mandatory = $true)][string]$Zip,
    [string]$Manifest = ""
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path -LiteralPath $Zip)) {
    throw "找不到发布包：$Zip"
}

if ([string]::IsNullOrWhiteSpace($Manifest)) {
    $Manifest = Join-Path (Split-Path -Parent $Zip) "release-manifest.json"
}

$hash = (Get-FileHash -LiteralPath $Zip -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Host "zip sha256: $hash"

if (-not (Test-Path -LiteralPath $Manifest)) {
    throw "找不到 manifest：$Manifest"
}

$data = Get-Content -LiteralPath $Manifest -Raw | ConvertFrom-Json
if ($data.zipSha256 -ne $hash) {
    throw "SHA256 不匹配：manifest=$($data.zipSha256) actual=$hash"
}

$temp = Join-Path ([IO.Path]::GetTempPath()) ("duocast-verify-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $temp | Out-Null

try {
    Expand-Archive -LiteralPath $Zip -DestinationPath $temp -Force
    $required = @("DuoCast.exe", "DuoCast.dll", "DuoCast.Core.dll")
    foreach ($name in $required) {
        if (-not (Test-Path -LiteralPath (Join-Path $temp $name))) {
            throw "发布包缺少 $name"
        }
    }

    $exeVersion = (Get-Item -LiteralPath (Join-Path $temp "DuoCast.exe")).VersionInfo.FileVersion
    if ($exeVersion -and $data.exeFileVersion -and $exeVersion -ne $data.exeFileVersion) {
        throw "exe 版本不匹配：manifest=$($data.exeFileVersion) actual=$exeVersion"
    }

    Write-Host "OK: version=$($data.version) runtime=$($data.runtime) exe=$exeVersion"
} finally {
    Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue
}
