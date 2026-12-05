# DuoCast 发布流程（P4）

本文只描述**可以重复执行**的发布动作。正式发布前，先满足 `docs/RELEASE-CHECKLIST.md` 的门禁。

## 1. 本机发布

前置：

- Windows 10/11 x64
- .NET 8 SDK
- 可选：Windows SDK（仅签名时需要 `signtool.exe`）
- 首次 restore 需要能访问 NuGet

执行：

```powershell
./packaging/Build-Portable.ps1 -Version 0.1.10 -Runtime win-x64 -OutputRoot artifacts
./packaging/Verify-Portable.ps1 -Zip (Get-ChildItem artifacts/*-portable.zip | Select-Object -First 1).FullName
```

产物：

- `artifacts/DuoCast-v0.1.10-win-x64-portable.zip`
- `artifacts/SHA256SUMS.txt`
- `artifacts/release-manifest.json`
- `artifacts/publish-win-x64/`（未压缩目录，便于现场排障）

脚本会依次执行 `restore --locked-mode`、Core 单测、`dotnet publish`、签名（如果传入证书）、zip 和 SHA256。**先签名再压缩**，避免“签名后重新打包导致哈希与 manifest 不一致”。

## 2. 带签名的发布

代码签名证书通过环境变量注入，不写进仓库：

```powershell
$env:DUOCAST_PFX_BASE64 = [Convert]::ToBase64String([IO.File]::ReadAllBytes("C:\secure\duocast.pfx"))
./packaging/Build-Portable.ps1 -Version 0.1.10 `
  -SignPfxBase64 $env:DUOCAST_PFX_BASE64 `
  -SignPfxPassword "证书密码"
```

脚本使用 SHA256 + RFC3161 时间戳（DigiCert）。证书私钥、密码和 PFX 不得进入 Git、日志或聊天记录。

## 3. GitHub Actions

`.github/workflows/release.yml` 由 `v*` tag 或手动触发：

1. `actions/setup-dotnet` 安装 .NET 8
2. `Build-Portable.ps1` 完成 restore/test/publish/签名/zip/SHA
3. `Verify-Portable.ps1` 校验 zip 和 manifest
4. 上传 artifact，并创建 GitHub Release

仓库 Secret：

- `WINDOWS_CERT_PFX_BASE64`：PFX 的 Base64
- `WINDOWS_CERT_PASSWORD`：PFX 密码

未配置 Secret 时脚本跳过签名，CI 仍会产出**未签名**包；这种包不能作为正式对外版本。

## 4. 版本与分支

- 版本号以 `src/duocast/DuoCast.csproj` 的 `Version` 为准；发布时 `-Version` 必须与 tag 一致。
- 修复走 `fix/*` 分支；发布 tag 打在通过门禁的提交上。
- 每个发布包必须记录 `release-manifest.json` 中的 commit、版本、RID、SHA256。

## 5. 当前未完成的外部条件

- 没有代码签名证书，P4 只能完成脚手架和未签名包验证。
- 没有 MSIX/应用商店证书，暂不发布 MSIX。
- Velopack 仍是候选方案，尚未替换便携 zip；原因是自动更新需要签名和托管地址，当前环境不具备。
- 真实物理多设备、蓝牙/HDMI 热插拔、真实锁屏/休眠、多显示器混合 DPI 的验收不在 CI 覆盖范围内，必须由人工在目标机器上完成。



