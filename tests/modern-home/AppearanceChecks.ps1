# Run with pwsh after the Debug build. Exercise the real appearance store without starting WinUI.
#Requires -Version 7.4
param([string]$LauncherAssembly = "$PSScriptRoot/../../bin/x64/Debug/net8.0-windows10.0.22621.0/win-x64/LauncherVI.dll")

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $LauncherAssembly).Path)
$store = $assembly.GetType('LauncherVI.LauncherAppearanceFile', $true)
$flags = [Reflection.BindingFlags]'Static,NonPublic'
$load = $store.GetMethod('Load', $flags)
$save = $store.GetMethod('Save', $flags)
$previous = $env:LAUNCHER_APPEARANCE_DIR
$directory = [IO.Directory]::CreateTempSubdirectory('LauncherVI-Appearance-')
$file = Join-Path $directory.FullName 'appearance.json'
try {
    $env:LAUNCHER_APPEARANCE_DIR = $directory.FullName
    $defaults = $load.Invoke($null, @())
    if ($defaults.ModernHome -or $defaults.ShowSettingsRail) { throw 'New installations should use the classic defaults.' }

    foreach ($rail in $false, $true) {
        # Older builds saved the rail preference but had no layout switch.
        @{ enableSettingsRail = $rail; pinnedSettingsPages = @('account') } | ConvertTo-Json | Set-Content -LiteralPath $file
        $settings = $load.Invoke($null, @())
        if ($settings.ModernHome -or $settings.ShowSettingsRail -ne $rail) { throw 'Legacy rail preference changed.' }

        $settings.PinnedSettingsPages = @('account', 'widgets')
        foreach ($modern in $true, $false) {
            $settings.ModernHome = $modern
            if (!$save.Invoke($null, @($settings))) { throw 'Appearance save failed.' }
            $stored = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json -AsHashtable
            if ($stored.Contains('showSettingsRail')) { throw 'The derived rail state leaked into the settings file.' }
            $settings = $load.Invoke($null, @())
            if ($settings.ModernHome -ne $modern -or $settings.EnableSettingsRail -ne $rail -or
                $settings.ShowSettingsRail -ne ($modern -or $rail) -or $settings.PinnedSettingsPages -join ',' -ne 'account,widgets') {
                throw "Unexpected appearance after reload (modern=$modern, classic rail=$rail)."
            }
        }
    }
    Write-Output 'PASS classic defaults, legacy settings and modern layout round trips for both rail preferences'
} finally {
    $env:LAUNCHER_APPEARANCE_DIR = $previous
    if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file }
    $directory.Delete()
}
