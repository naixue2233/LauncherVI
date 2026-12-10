# 发布载荷的两件事，从 build-installer.ps1 里拆出来单独放，方便单独验证：
#
#   1) 运行时指纹 —— 自更新 zip 不带运行时，所以要能判断「清单假设的运行时」和
#      「本机装着的运行时」是不是同一份。算法必须和 Updates\UpdateRuntimeIdentity.cs 完全一致：
#      三个文件的 FileVersion 去掉空格后的构建号，逗号归一成点。
#   2) 载荷分类 —— 安装包(payload)与更新包(app-only zip)的分工。分类只有三种结果：
#      app / runtime / 未知（未知直接报错，构建失败）。这保证了以后新加的文件不会悄悄
#      漏进更新包（更新完缺文件），也不会把几百 MB 运行时塞进 zip。
#
# 更新包与安装包的分工（用户明确的硬需求）：
#   安装包 LauncherVI-Setup-<ver>.exe：完整自包含 payload，首次安装靠它，运行时全都在。
#   更新包 LauncherVI-<ver>.zip     ：只放启动器自己的东西（exe/dll、插件、资源、
#                                     InfoHost 自身、helper、脚本），运行时与 SDK 一坨留给
#                                     已经装好的那一份 —— 覆盖式更新不会删它们。

Set-StrictMode -Version Latest

# 判断某个相对路径属于「启动器自有」还是「运行时/SDK」。
$script:AppFileNames = @(
    'LauncherVI.exe'
    'LauncherVI.dll'
    'LauncherVI.deps.json'
    'LauncherVI.runtimeconfig.json'
    'LauncherVI.pri'
    'LauncherVI.PluginApi.dll'
    'LauncherVI.PluginApi.pri'
    'LauncherVI.PluginApi.xml'
    'LauncherVI.Updates.dll'
    'LauncherVI.UpdateHelper.exe'
    'LauncherVI.UpdateHelper.dll'
    'LauncherVI.UpdateHelper.deps.json'
    'LauncherVI.UpdateHelper.runtimeconfig.json'
    'LauncherVI.UpdateHelper.files'
    'LauncherVI.pdb'
    'LauncherVI.PluginApi.pdb'
    'LauncherVI.Updates.pdb'
    'LauncherVI.InfoHost.pdb'
    'Markdig.dll'
    'App.xbf'
    # WebView2 的托管/原生宿主：主题画布要用，版本跟着代码走，不算「运行时那一坨」。
    'Microsoft.Web.WebView2.Core.dll'
    'Microsoft.Web.WebView2.Core.Projection.dll'
    'WebView2Loader.dll'
    'Register-LauncherProtocol.ps1'
    'Unregister-LauncherProtocol.ps1'
)

$script:AppPrefixes = @(
    'plugins\'
    'assets\'
    'src\'
    'Resources\'
    'themepack\'
    'data\'
)

$script:AppNamePrefixes = @(
    'LauncherVI.InfoHost.'
    'LauncherVI.ConsoleHost.'
)

$script:RuntimeFileNames = @(
    'coreclr.dll'
    'clrjit.dll'
    'clrgc.dll'
    'clretwrc.dll'
    'hostfxr.dll'
    'hostpolicy.dll'
    'mscordaccore.dll'
    'mscordbi.dll'
    'mscorrc.dll'
    'createdump.exe'
    'mscorlib.dll'
    'netstandard.dll'
    'Microsoft.CSharp.dll'
    'Microsoft.VisualBasic.dll'
    'Microsoft.VisualBasic.Core.dll'
    'Microsoft.DiaSymReader.Native.amd64.dll'
    'WindowsBase.dll'
    'System.dll'
    'System.Core.dll'
    'System.Xml.dll'
    'System.Data.dll'
    'MRM.dll'
    'DWriteCore.dll'
    'dcompi.dll'
    'dwmcorei.dll'
    'DwmSceneI.dll'
    'CoreMessagingXP.dll'
    'marshal.dll'
    'wuceffectsi.dll'
    'WinUIEdit.dll'
    'msquic.dll'
    'RestartAgent.exe'
    'WindowsAppRuntime.png'
    'Microsoft.Windows.SDK.NET.dll'
    'WinRT.Runtime.dll'
    'Microsoft.WinUI.dll'
    'Microsoft.WindowsAppRuntime.pri'
    'DirectML.dll'
    'onnxruntime.dll'
    'onnxruntime_providers_shared.dll'
    'Microsoft.ML.OnnxRuntime.dll'
    'PushNotificationsLongRunningTask.ProxyStub.dll'
    'SessionHandleIPCProxyStub.dll'
)

$script:RuntimePatterns = @(
    '^(System|Microsoft\.Win32)\.[^\\]+\.(dll|exe)$'
    '^System\.IO\.Compression\.Native\.dll$'
    '^mscordaccore_amd64_.*\.dll$'
    '^Microsoft\.Windows\.[^\\]+\.(dll|winmd)$'
    '^Microsoft\.WindowsAppRuntime(\..*)?$'
    '^Microsoft\.UI\..*$'
    '^Microsoft\.Graphics(\..*)?$'
    '^Microsoft\.Foundation\.winmd$'
    '^Microsoft\.Security\..*$'
    '^Microsoft\.Internal\..*$'
    '^Microsoft\.InteractiveExperiences\..*$'
    '^Microsoft\.DirectManipulation\.dll$'
    '^Microsoft\.InputStateManager\.dll$'
    '^WindowsAppSdk\..*$'
    '^WindowsAppRuntime\..*$'
    '^workloads.*\.json$'
    '^NpuDetect\\.*$'
    '^[^\\]+\\[^\\]+\.mui$'
)

function Get-LauncherPayloadClass {
    param([Parameter(Mandatory = $true)][string]$RelativePath)

    $relative = $RelativePath.Replace('/', '\')
    $name = Split-Path -Path $relative -Leaf

    if ($script:AppFileNames -contains $name) { return 'app' }
    foreach ($prefix in $script:AppNamePrefixes) {
        if ($name.StartsWith($prefix, [StringComparison]::Ordinal)) { return 'app' }
    }
    foreach ($prefix in $script:AppPrefixes) {
        if ($relative.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { return 'app' }
    }
    if ($script:RuntimeFileNames -contains $name) { return 'runtime' }
    foreach ($pattern in $script:RuntimePatterns) {
        if ($relative -match $pattern) { return 'runtime' }
    }
    return 'unknown'
}

# 把发布目录分成 app / runtime 两份；出现无法分类的文件就抛错（构建失败，别静默漏文件）。
function Split-LauncherPayload {
    param([Parameter(Mandatory = $true)][string]$Root)

    $resolved = (Resolve-Path -LiteralPath $Root).Path
    $prefix = $resolved.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    $app = [Collections.Generic.List[string]]::new()
    $runtime = [Collections.Generic.List[string]]::new()
    $unknown = [Collections.Generic.List[string]]::new()

    foreach ($file in Get-ChildItem -LiteralPath $resolved -Recurse -File) {
        $relative = $file.FullName.Substring($prefix.Length)
        switch (Get-LauncherPayloadClass -RelativePath $relative) {
            'app' { $app.Add($relative) }
            'runtime' { $runtime.Add($relative) }
            default { $unknown.Add($relative) }
        }
    }

    if ($unknown.Count -gt 0) {
        throw (("发布载荷里有 {0} 个文件分不清是「启动器自有」还是「运行时」：`n  {1}`n" +
            '请在 tools\LauncherPayload.ps1 的分类表里补上它 —— 分不清就代表更新包会漏文件或带着几百 MB 运行时。') -f
            $unknown.Count, ($unknown -join "`n  "))
    }

    [pscustomobject]@{ Root = $resolved; App = $app.ToArray(); Runtime = $runtime.ToArray() }
}

# 运行时指纹：必须与 Updates\UpdateRuntimeIdentity.cs 的实现一致。
function ConvertTo-LauncherRuntimeVersion {
    param([string]$FileVersion)
    if ([string]::IsNullOrWhiteSpace($FileVersion)) { return '' }
    $head = $FileVersion.Split(' ')[0].Replace(',', '.')
    if ($head -notmatch '^[0-9.]+$') { return '' }
    return $head
}

function Get-LauncherRuntimeIdentity {
    param([Parameter(Mandatory = $true)][string]$Root)

    $parts = [Collections.Generic.List[string]]::new()
    foreach ($component in @(
            @{ Label = 'net'; File = 'coreclr.dll' }
            @{ Label = 'winui'; File = 'Microsoft.ui.xaml.dll' }
            @{ Label = 'sdk'; File = 'Microsoft.Windows.SDK.NET.dll' })) {
        $path = Join-Path $Root $component.File
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "算运行时指纹缺文件：$path（自包含发布里必须有它）。"
        }
        $version = ConvertTo-LauncherRuntimeVersion ([Diagnostics.FileVersionInfo]::GetVersionInfo($path).FileVersion)
        if (-not $version) { throw "运行时指纹取不到版本号：$path" }
        $parts.Add("$($component.Label)=$version")
    }
    return ($parts -join ';')
}

# 只把 app 那份打进 zip；zip 根目录必须是 LauncherVI.exe。
function Write-LauncherAppOnlyZip {
    param(
        [Parameter(Mandatory = $true)]$Payload,
        [Parameter(Mandatory = $true)][string]$Destination
    )

    if (Test-Path -LiteralPath $Destination) { Remove-Item -LiteralPath $Destination -Force }
    $stream = [IO.File]::Open($Destination, [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite)
    try {
        $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $true)
        try {
            foreach ($relative in ($Payload.App | Sort-Object)) {
                $source = Join-Path $Payload.Root $relative
                $entry = $archive.CreateEntry(($relative.Replace('\', '/')), [IO.Compression.CompressionLevel]::Optimal)
                $entry.LastWriteTime = (Get-Item -LiteralPath $source).LastWriteTime
                $input = [IO.File]::OpenRead($source)
                try {
                    $output = $entry.Open()
                    try { $input.CopyTo($output) } finally { $output.Dispose() }
                }
                finally { $input.Dispose() }
            }
        }
        finally { $archive.Dispose() }
    }
    finally { $stream.Dispose() }

    $total = (($Payload.App | ForEach-Object { (Get-Item -LiteralPath (Join-Path $Payload.Root $_)).Length } |
            Measure-Object -Sum).Sum)
    [pscustomobject]@{ Path = $Destination; Count = $Payload.App.Count; Bytes = $total }
}
