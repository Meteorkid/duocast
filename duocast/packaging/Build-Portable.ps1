#requires -Version 7.0
<#
.SYNOPSIS
  生成 DuoCast 的自包含便携发布包，并写 SHA256 与 manifest。
.PARAMETER Version
  发布版本号，默认 0.1.19。
.PARAMETER Runtime
  RID，默认 win-x64。
.PARAMETER OutputRoot
  产物根目录，默认仓库下 artifacts。
#>
param(
    [string]$Version = "0.1.19",
    [string]$Runtime = "win-x64",
    [string]$OutputRoot = "artifacts",
    [string]$SignPfxBase64 = "",
    [string]$SignPfxPassword = ""
)

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo "src/duocast/DuoCast.csproj"
$publish = Join-Path $OutputRoot "publish-$Runtime"
$zip = Join-Path $OutputRoot "DuoCast-v$Version-$Runtime-portable.zip"
$sums = Join-Path $OutputRoot "SHA256SUMS.txt"
$manifest = Join-Path $OutputRoot "release-manifest.json"

if (-not (Test-Path $project)) {
    throw "找不到主工程：$project"
}

New-Item -ItemType Directory -Force -Path $OutputRoot | Out-Null

Write-Host "==> restore (locked mode)"
dotnet restore (Join-Path $repo "DuoCast.sln") --locked-mode

Write-Host "==> test"
dotnet test (Join-Path $repo "DuoCast.sln") -c Release --no-restore

Write-Host "==> publish $Runtime"
if (Test-Path $publish) {
    Remove-Item -LiteralPath $publish -Recurse -Force
}

dotnet publish $project `
    -c Release `
    -r $Runtime `
    --self-contained true `
    -p:Version=$Version `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $publish

if ($SignPfxBase64) {
    Write-Host "==> sign"
    $pfx = Join-Path ([IO.Path]::GetTempPath()) ("duocast-" + [Guid]::NewGuid().ToString("N") + ".pfx")
    try {
        [IO.File]::WriteAllBytes($pfx, [Convert]::FromBase64String($SignPfxBase64))
        $signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin" -Recurse -Filter signtool.exe -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match "x64" } | Select-Object -First 1
        if (-not $signtool) {
            throw "找不到 signtool.exe；请安装 Windows SDK 或去掉签名参数。"
        }

        & $signtool.FullName sign /f $pfx /p $SignPfxPassword /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 `
            (Join-Path $publish "DuoCast.exe")
    } finally {
        Remove-Item -LiteralPath $pfx -Force -ErrorAction SilentlyContinue
    }
}

$license = Join-Path $repo "LICENSE"
if (Test-Path -LiteralPath $license) {
    Write-Host "==> license"
    Copy-Item -LiteralPath $license -Destination (Join-Path $publish "LICENSE.txt") -Force
} else {
    Write-Host "==> license (missing at $license, skipped)"
}

Write-Host "==> zip"
if (Test-Path $zip) {
    Remove-Item -LiteralPath $zip -Force
}

Compress-Archive -Path (Join-Path $publish "*") -DestinationPath $zip -CompressionLevel Optimal

$zipHash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
$exe = Join-Path $publish "DuoCast.exe"
$exeVersion = if (Test-Path $exe) { (Get-Item -LiteralPath $exe).VersionInfo.FileVersion } else { "" }
$commit = ""
try {
    $git = Get-Command git -ErrorAction SilentlyContinue
    if ($git) {
        $commit = (& $git.Source -C $repo rev-parse HEAD).Trim()
    }
} catch {
    $commit = ""
}

$manifestObject = [ordered]@{
    product = "DuoCast"
    version = $Version
    runtime = $Runtime
    commit = $commit
    builtAt = (Get-Date).ToString("yyyy-MM-dd HH:mm:ss")
    exeFileVersion = $exeVersion
    zip = (Split-Path -Leaf $zip)
    zipSha256 = $zipHash
    files = (Get-ChildItem -LiteralPath $publish -File | Select-Object -ExpandProperty Name)
}
$manifestObject | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $manifest -Encoding utf8

"$zipHash  $(Split-Path -Leaf $zip)" | Set-Content -LiteralPath $sums -Encoding ascii

Write-Host "publish: $publish"
Write-Host "zip:     $zip"
Write-Host "sha256:  $zipHash"
Write-Host "manifest:$manifest"






