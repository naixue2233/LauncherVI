[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$Version = '0.1.2-alpha.4',
    [switch]$SkipPublish
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$dist = Join-Path $root 'dist'
$folder = Join-Path $dist 'portable-folder'
$payload = Join-Path $dist 'portable-payload.zip'
$stub = Join-Path $dist ("LauncherVI-Portable-$Version.exe")
$project = Join-Path $root 'LauncherVI.csproj'
$trust = Join-Path $root 'Updates\trust.alpha.json'

$dotnet = $env:LAUNCHER_DOTNET
if ([string]::IsNullOrWhiteSpace($dotnet)) {
    $local = Join-Path $env:LOCALAPPDATA 'LauncherVI-dotnet8\dotnet.exe'
    $dotnet = if (Test-Path -LiteralPath $local) { $local } else { 'dotnet' }
}

New-Item -ItemType Directory -Path $dist -Force | Out-Null

if (-not $SkipPublish) {
    if (Test-Path -LiteralPath $folder) { Remove-Item -LiteralPath $folder -Recurse -Force }
    Write-Host 'Publishing self-contained Windows x64 payload...'
    & $dotnet publish $project -c $Configuration -r win-x64 --self-contained true -o $folder `
        -p:WindowsAppSDKSelfContained=true `
        -p:EnableMsixTooling=true `
        -p:LauncherSelfContained=true `
        -p:LauncherSkipNativeBootstrap=true `
        -p:PublishSingleFile=false `
        -p:UpdateTrustConfigurationFile="$trust" `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -v minimal
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }
}

if (-not (Test-Path -LiteralPath (Join-Path $folder 'LauncherVI.exe'))) {
    throw "Publish output is missing LauncherVI.exe under $folder"
}

Write-Host 'Compressing the complete payload...'
if (Test-Path -LiteralPath $payload) { Remove-Item -LiteralPath $payload -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($folder, $payload, [IO.Compression.CompressionLevel]::Optimal, $false)

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc)) { throw "The .NET Framework C# compiler was not found at $csc" }

$stubSource = Join-Path $PSScriptRoot 'PortableStub.cs'
$icon = Join-Path $root 'assets\launcher-vi.ico'
if (-not (Test-Path -LiteralPath $icon)) { throw "Application icon is missing: $icon" }

if (Test-Path -LiteralPath $stub) { Remove-Item -LiteralPath $stub -Force }
Write-Host 'Building the single-file portable executable...'
& $csc /nologo /target:winexe /platform:x64 /optimize+ `
    "/win32icon:$icon" `
    "/out:$stub" `
    "/resource:$payload,LauncherVI.Payload.zip" `
    /r:System.Windows.Forms.dll `
    /r:System.Drawing.dll `
    /r:System.IO.Compression.dll `
    /r:System.IO.Compression.FileSystem.dll `
    $stubSource
if ($LASTEXITCODE -ne 0) { throw "csc failed with exit code $LASTEXITCODE" }

$size = (Get-Item -LiteralPath $stub).Length
$hash = (Get-FileHash -LiteralPath $stub -Algorithm SHA256).Hash
$shaFile = "$stub.sha256"
Set-Content -LiteralPath $shaFile -Value ("{0}  {1}" -f $hash, (Split-Path $stub -Leaf)) -Encoding ASCII
Write-Host ("Portable EXE: {0}" -f $stub)
Write-Host ("Size: {0:N1} MB" -f ($size / 1MB))
Write-Host ("SHA256: {0}" -f $hash)
Write-Host ("Checksum file: {0}" -f $shaFile)
