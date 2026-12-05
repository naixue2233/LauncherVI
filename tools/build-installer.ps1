# 一条命令产出 alpha 安装包：发布应用 → 构建运行时助手 → Inno 编译 → 打更新包 → 生成签名清单。
# 用法：pwsh -NoProfile -File tools\build-installer.ps1 [-Version 0.2.0.2]
param(
    [string]$Version = '',
    [string]$Channel = 'alpha',
    [string]$TrustFile = 'Updates\trust.alpha.json'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'LauncherVI.csproj'
$projectXml = [xml](Get-Content -Raw -LiteralPath $project)
$fileVersion = [string]($projectXml.SelectSingleNode('/Project/PropertyGroup/FileVersion').'#text')
if (-not $Version) { $Version = $fileVersion }
if ($Version -cne $fileVersion -or $Version -cnotmatch '\A(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){3}\z') {
    throw "更新包必须用项目的四段 FileVersion：$fileVersion。发布标签请传给 sync-gtahub.ps1 的 -Label。"
}
$publish = Join-Path (Split-Path $root -Parent) '.preview\publish'
$appDir = Join-Path $publish 'alpha1'
$prereqDir = Join-Path $publish 'prereq'
$setupDir = Join-Path $publish 'setup'
$feedDir = Join-Path $publish 'feed'
$dotnet = if ($env:DOTNET_ROOT) { Join-Path $env:DOTNET_ROOT 'dotnet.exe' } else { 'dotnet' }

Write-Host "== 1/5 发布应用（框架依赖）"
if (Test-Path $appDir) { Remove-Item $appDir -Recurse -Force }
& $dotnet publish $project -c Release -r win-x64 -o $appDir `
    "-p:UpdateTrustConfigurationFile=$((Resolve-Path (Join-Path $root $TrustFile)).Path)" | Out-Null
if ($LASTEXITCODE -ne 0) { throw "启动器构建失败（退出码 $LASTEXITCODE）" }
$builtVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $appDir 'LauncherVI.exe')).FileVersion
if ($builtVersion -cne $Version) { throw "构建产物版本 $builtVersion 与发布版本 $Version 不一致。" }

Write-Host "== 2/5 构建运行时助手"
& $dotnet publish (Join-Path $root 'bootstrap\Prereq\LauncherVI.Prereq.csproj') -c Release -o $prereqDir | Out-Null
if ($LASTEXITCODE -ne 0) { throw "运行库助手构建失败（退出码 $LASTEXITCODE）" }

Write-Host "== 3/5 Inno Setup 编译"
$iscc = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
    'C:\Program Files\Inno Setup 6\ISCC.exe'
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw '找不到 ISCC.exe，请先安装 Inno Setup 6（winget install JRSoftware.InnoSetup）' }
& $iscc "/DAppVersion=$Version" "/DAppFiles=$appDir" "/DOutputDir=$setupDir" `
    "/DPrereqExe=$prereqDir\LauncherVI.Prereq.exe" (Join-Path $root 'bootstrap\installer\installer.iss') | Out-Null
if ($LASTEXITCODE -ne 0) { throw "安装包构建失败（退出码 $LASTEXITCODE）" }

Write-Host "== 4/5 自更新包（zip，根目录必须是 LauncherVI.exe）"
New-Item -ItemType Directory -Force -Path $feedDir | Out-Null
$zip = Join-Path $feedDir "LauncherVI-$Version.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
[System.IO.Compression.ZipFile]::CreateFromDirectory($appDir, $zip, [System.IO.Compression.CompressionLevel]::Optimal, $false)

Write-Host "== 5/5 签名清单"
$size = (Get-Item $zip).Length
$sha = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower()
$payload = [ordered]@{
    schema      = 1
    version     = $Version
    channel     = $Channel
    packageFile = "LauncherVI-$Version.zip"
    sha256      = $sha
    sizeBytes   = $size
    publishedAt = (Get-Date).ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'")
} | ConvertTo-Json -Compress
$payloadBytes = [Text.Encoding]::UTF8.GetBytes($payload)
$keyPath = Join-Path (Split-Path $root -Parent) '.server-access\launcher-update-alpha.private.pem'
if (-not (Test-Path $keyPath)) { throw "缺少更新签名私钥：$keyPath" }
$rsa = [System.Security.Cryptography.RSA]::Create()
$rsa.ImportFromPem((Get-Content $keyPath -Raw))
$signature = $rsa.SignData($payloadBytes, [System.Security.Cryptography.HashAlgorithmName]::SHA256,
    [System.Security.Cryptography.RSASignaturePadding]::Pss)
$rsa.Dispose()
$envelope = [ordered]@{
    payload   = [Convert]::ToBase64String($payloadBytes)
    signature = [Convert]::ToBase64String($signature)
} | ConvertTo-Json -Compress
[IO.File]::WriteAllText((Join-Path $feedDir 'manifest.json'), $envelope + "`n")
Copy-Item (Join-Path $feedDir 'manifest.json') (Join-Path $feedDir 'manifest-mirror.json') -Force

Write-Host ""
Write-Host ("安装包  : " + (Get-ChildItem $setupDir -Filter "LauncherVI-Setup-$Version.exe" | Select-Object -First 1).FullName)
Write-Host ("更新包  : $zip  ($([math]::Round($size/1MB,1)) MB)")
Write-Host ("清单    : " + (Join-Path $feedDir 'manifest.json'))
Write-Host ""
Write-Host "上传到 R2（读 tools\secrets\cloudflare-r2.token）："
Write-Host "  pwsh -NoProfile -File tools\publish-update.ps1 -Version $Version -Channel $Channel -Proxy http://127.0.0.1:7890"
Write-Host ""
Write-Host "同步到 gtahub（读 tools\secrets\gtahub.token，发版时必做）："
Write-Host "  pwsh -NoProfile -File tools\sync-gtahub.ps1 -Action mirror -Proxy http://127.0.0.1:7890"
Write-Host "  pwsh -NoProfile -File tools\sync-gtahub.ps1 -Action release -Version $Version -Prerelease -ChangelogFile <发布说明.md> -Proxy http://127.0.0.1:7890"
