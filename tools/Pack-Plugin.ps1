# Builds plugins/<id> and packs a distributable zip into dist/.
# ASCII-only on purpose: Windows PowerShell 5.1 reads BOM-less scripts as ANSI.
# Usage: powershell -ExecutionPolicy Bypass -File tools/Pack-Plugin.ps1 -Id com.vi.liquidglass
[CmdletBinding()]
param(
    [string] $Id = 'com.vi.liquidglass',
    [string] $Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$pluginDir = Join-Path $repo (Join-Path 'plugins' $Id)
$manifestPath = Join-Path $pluginDir 'plugin.json'
if (-not (Test-Path $manifestPath)) { throw "manifest not found: $manifestPath" }

# plugin.json is UTF-8 without BOM; PS 5.1 would otherwise decode it as ANSI.
$manifest = Get-Content $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$project = Get-ChildItem (Join-Path $pluginDir 'src') -Filter '*.csproj' | Select-Object -First 1
if (-not $project) { throw "project not found: $pluginDir\src\*.csproj" }

$dotnet = $null
$dotnetCommand = Get-Command dotnet -ErrorAction SilentlyContinue
if ($dotnetCommand) { $dotnet = $dotnetCommand.Source }
if (-not $dotnet) { throw 'dotnet not on PATH' }

Write-Host "== build $($project.Name) -c $Configuration"
& $dotnet build $project.FullName -c $Configuration -v m
if ($LASTEXITCODE -ne 0) { throw "build failed (exit $LASTEXITCODE)" }

$assembly = [string] $manifest.entryAssembly
if (-not $assembly) { throw 'entryAssembly 为空：声明式插件没有可打包的程序集' }
$outputs = @((Join-Path $pluginDir 'plugin.json'), (Join-Path $pluginDir $assembly))
$deps = Join-Path $pluginDir ([System.IO.Path]::GetFileNameWithoutExtension($assembly) + '.deps.json')
if (Test-Path $deps) { $outputs += $deps }
$readme = Join-Path $pluginDir 'README.md'
if (Test-Path $readme) { $outputs += $readme }

foreach ($file in $outputs) {
    if (-not (Test-Path $file)) { throw "missing artifact: $file" }
}

$dist = Join-Path $repo 'dist'
New-Item -ItemType Directory -Path $dist -Force | Out-Null
$zipName = '{0}-{1}.zip' -f $manifest.id, $manifest.version
$zipPath = Join-Path $dist $zipName
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

# Hand-written ZipArchive entries keep '/' separators so the archive unpacks
# correctly outside Windows (Compress-Archive writes '\').
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$stream = [System.IO.File]::Open($zipPath, [System.IO.FileMode]::CreateNew)
$archive = New-Object System.IO.Compression.ZipArchive($stream, [System.IO.Compression.ZipArchiveMode]::Create, $false)
try {
    foreach ($file in $outputs) {
        $item = Get-Item $file
        $entryName = $Id + '/' + $item.Name
        $entry = $archive.CreateEntry($entryName, [System.IO.Compression.CompressionLevel]::Optimal)
        $entry.LastWriteTime = $item.LastWriteTime
        $target = $entry.Open()
        try {
            $source = [System.IO.File]::OpenRead($item.FullName)
            try { $source.CopyTo($target) } finally { $source.Dispose() }
        } finally { $target.Dispose() }
        Write-Host ("  + {0} ({1} B)" -f $entryName, $item.Length)
    }
} finally {
    $archive.Dispose()
    $stream.Dispose()
}

$hash = (Get-FileHash $zipPath -Algorithm SHA256).Hash
Write-Host ""
Write-Host "zip:    $zipPath"
Write-Host ("size:   {0} B" -f (Get-Item $zipPath).Length)
Write-Host "sha256: $hash"
