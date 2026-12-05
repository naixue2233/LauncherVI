using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI;
using LauncherVI.Engine;

// 启动器侧「分构建 + 下载 + 卸载」的契约检查：
//   1. repos.json 的 builds[] 解析（含旧版单 executable 回落与坏条目跳过）；
//   2. 显卡匹配只按 model > architecture > vendor > 通用，未知硬件不硬猜；
//   3. 下载端点的 Range 续传、429 额度、401 授权、SHA-256 校验与复用；
//   4. 卸载：目录安全判定、着色器开关、"删不掉就不清登记"的顺序。
//
// 卸载检查要跑真实的文件操作，所以先用 LAUNCHER_VI_DATA 把数据目录指到临时区
// （必须在任何代码第一次读 LauncherPaths.DataDir 之前设置）。
string removalRoot = Path.Combine(Path.GetTempPath(), "launcher-removal-checks-" + Guid.NewGuid().ToString("N"));
string removalDataDir = Path.Combine(removalRoot, "data");
Directory.CreateDirectory(removalDataDir);
Environment.SetEnvironmentVariable("LAUNCHER_VI_DATA", removalDataDir);

int passed = 0;
int failures = 0;

void Check(bool condition, string name)
{
    if (condition) { passed += 1; return; }
    failures += 1;
    Console.Error.WriteLine($"FAIL {name}");
}

// Local argv is one nonblank line per argument, including literal shell metacharacters.
string[] localArgs = LauncherLocalRepository.ParseArguments("--windowed\r\n\r\n--name=测试 Game\r  literal spaces  \n\"quoted\" & |\n\t\n");
Check(localArgs.SequenceEqual(["--windowed", "--name=测试 Game", "  literal spaces  ", "\"quoted\" & |"]),
    "local argument editor preserves spaces, Unicode, quotes and metacharacters across mixed line endings");
Check(LauncherLocalRepository.NormalizeArguments(["regular", "bad\0argument", "bad\nargument", " ", null!])
          .SequenceEqual(["regular"]) && LauncherLocalRepository.NormalizeArguments(null).Length == 0,
    "malformed persisted arguments are removed without affecting valid entries");
string localExePath = Path.Combine(removalDataDir, "Game with spaces.exe");
File.WriteAllBytes(localExePath, []);
Check(LauncherLocalRepository.IsExecutable(localExePath) && !LauncherLocalRepository.IsExecutable("Game with spaces.exe")
       && !LauncherLocalRepository.IsExecutable(Path.Combine(removalDataDir, "missing.exe")),
    "local launcher requires an existing absolute .exe path");
var localLaunch = LauncherLocalRepository.StartInfo(localExePath, localArgs);
Check(!localLaunch.UseShellExecute && localLaunch.FileName == localExePath && localLaunch.WorkingDirectory == removalDataDir,
    "local launch uses selected executable and its directory, with shell execution off");
Check(localLaunch.Arguments.Length == 0 && localLaunch.ArgumentList.SequenceEqual(localArgs),
    "local launch passes argv without constructing a command string");

// A repository .cmd is a launcher recipe: set variables become process environment,
// and its first executable line becomes the repository EXE plus argv.
string scriptDir = Path.Combine(removalRoot, "repository-script");
Directory.CreateDirectory(scriptDir);
string scriptExe = Path.Combine(scriptDir, "darner.exe");
File.WriteAllBytes(scriptExe, []);
string scriptPath = Path.Combine(scriptDir, "Play-Darner.cmd");
File.WriteAllText(scriptPath, """
    @echo off
    setlocal
    set "GAME=%~1"
    if not defined GAME set "GAME=%~dp0..\GTA6\game_scarlett_master.exe"
    for %%I in ("%GAME%") do set "GAME=%%~fI"
    set "DARNER_GAME_DIR=%%~dpI"
    set "DARNER_TEXTURE_NO_WAIT=1"
    set "DARNER_RELAY=2"
    set "DARNER_PIPELINE_WORKERS=4"
    if not exist "%~dp0logs" mkdir "%~dp0logs"
    "%~dp0darner.exe" run "%GAME%" --console series-s --execute > "%~dp0logs\victory.log" 2>&1
    pause
    """);
string testGameExe = Path.Combine(removalRoot, "GTA6", "game.exe");
bool parsedScript = LauncherLocalRepository.TryReadBatchScript(scriptPath, testGameExe,
    out string scriptLaunchExe, out string[] scriptLaunchArgs, out var scriptEnvironment, out string scriptError);
Check(parsedScript && scriptError.Length == 0 && scriptLaunchExe == scriptExe,
    "batch launcher resolves the repository EXE relative to the script");
Check(scriptLaunchArgs.SequenceEqual(["run", testGameExe, "--console", "series-s", "--execute"]),
    "batch launcher keeps the repository arguments and substitutes the global game path");
Check(scriptEnvironment.TryGetValue("DARNER_RELAY", out string? relay) && relay == "2" &&
      scriptEnvironment.TryGetValue("DARNER_TEXTURE_NO_WAIT", out string? noWait) && noWait == "1" &&
      scriptEnvironment.TryGetValue("DARNER_PIPELINE_WORKERS", out string? workers) && workers == "4" &&
      scriptEnvironment.TryGetValue("GAME", out string? game) && game == testGameExe &&
      scriptEnvironment.TryGetValue("DARNER_GAME_DIR", out string? gameDirectory) &&
      gameDirectory == Path.GetDirectoryName(testGameExe),
    "batch launcher captures set variables and the global game path");
var scriptLaunch = LauncherLocalRepository.StartInfo(scriptLaunchExe, scriptLaunchArgs,
    Path.GetDirectoryName(testGameExe), testGameExe, scriptEnvironment);
Check(scriptLaunch.Environment["DARNER_RELAY"] == "2" && scriptLaunch.Environment["GAME"] == testGameExe &&
      scriptLaunch.ArgumentList.SequenceEqual(scriptLaunchArgs),
    "batch environment reaches the repository process without a command string");

static string Sha256(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

const string CatalogJson = """
[
  {
    "repo": "trustno1-coder/VIctory-NVIDIA",
    "gpuVendor": "Nvidia",
    "title": { "zh-CN": "VIctory-NVIDIA", "en": "VIctory-NVIDIA" },
    "description": { "zh-CN": "面向 NVIDIA 的分支", "en": "NVIDIA fork" },
    "versions": [
      {
        "name": "20261203_1",
        "builtAt": "2026-12-03T00:00:00Z",
        "builds": [
          {
            "id": "nvidia-rtx",
            "label": { "zh-CN": "NVIDIA 专用构建", "en": "NVIDIA build" },
            "gpuCompatibility": { "vendors": ["Nvidia"], "architectures": ["Ada"], "models": ["GeForce RTX 40"] },
            "requires": ["NVIDIA DLSS runtime"],
            "executable": { "assetId": "victory-nvidia-20261203_1-exe", "fileName": "victory.exe", "sizeBytes": 85, "sha256": "SHA1" }
          }
        ]
      }
    ]
  },
  {
    "repo": "ProjectLeonida/mandy",
    "gpuVendor": "Nvidia",
    "versions": [
      {
        "name": "20261202_1",
        "executable": { "assetId": "mandy-legacy", "fileName": "leonida.exe", "sizeBytes": 101 }
      }
    ]
  },
  { "repo": "broken/entry", "versions": [ { "name": "x", "builds": [ { "id": "bad" } ] } ] },
  { "repo": "not a repo", "versions": [] }
]
""";

var catalog = RepositoryCatalog.Parse(CatalogJson);

Check(catalog.Repositories.Count == 2, "catalog keeps only valid repositories");
var victory = catalog.Find("trustno1-coder/VIctory-NVIDIA");
Check(victory is not null, "catalog finds VIctory-NVIDIA");
Check(victory!.Category == "Nvidia", "catalog normalizes the vendor");
Check(victory.Versions[0].Name == "20261203_1", "version keeps the date_counter name");
Check(victory.Versions[0].Builds[0].Id == "nvidia-rtx", "build id is parsed");
Check(victory.Versions[0].Builds[0].Label("zh-CN") == "NVIDIA 专用构建", "four-language label resolves");
Check(victory.Versions[0].Builds[0].Label("ja") == "NVIDIA 专用构建", "missing locale falls back to zh-CN");
Check(victory.Versions[0].Builds[0].Requires.Contains("NVIDIA DLSS runtime"), "runtime requirement is kept");

var mandy = catalog.Find("ProjectLeonida/mandy");
Check(mandy!.Versions[0].Builds.Count == 1 && mandy.Versions[0].Builds[0].Id == "default",
    "catalog without builds[] becomes one legacy build");
Check(mandy.Versions[0].Builds[0].Asset.AssetId == "mandy-legacy", "legacy build keeps its asset id");
Check(mandy.Versions[0].Builds[0].IsUnrestricted, "legacy build carries no compatibility claim");

bool threw = false;
try { RepositoryCatalog.Parse("{ not json"); } catch (InvalidDataException) { threw = true; }
Check(threw, "invalid catalog JSON is refused");
threw = false;
try { RepositoryCatalog.Parse("{}"); } catch (InvalidDataException) { threw = true; }
Check(threw, "catalog without repos array is refused");

// ---- matching -------------------------------------------------------------
var adapters = new[]
{
    new GpuAdapter("Nvidia", "GeForce RTX 40", "Ada", "NVIDIA GeForce RTX 4090"),
    new GpuAdapter("AMD", "Radeon RX 7000", "RDNA 3", "AMD Radeon RX 7900 XTX"),
};

RepositoryBuild Build(string id, string[] vendors, string[] architectures, string[] models) => new()
{
    Id = id,
    Vendors = vendors,
    Architectures = architectures,
    Models = models,
    Asset = new RepositoryBuildAsset { AssetId = id, FileName = "x.exe", SizeBytes = 1 },
};

var nvidia = Build("nvidia-rtx", ["Nvidia"], ["Ada", "Ampere"], []);
var amd = Build("amd-rdna4", ["AMD"], ["RDNA 4"], []);
var universal = Build("universal", [], [], []);

var selected = RepositoryBuildMatcher.Select([universal, amd, nvidia], adapters);
Check(selected?.Build.Id == "nvidia-rtx", "vendor+architecture match beats universal");
Check(selected?.Score == RepositoryBuildMatch.ArchitectureMatch, "architecture match scores 2");

var exact = Build("nvidia-rtx40", ["Nvidia"], ["Ada"], ["GeForce RTX 40"]);
Check(RepositoryBuildMatcher.Select([nvidia, exact], adapters)?.Build.Id == "nvidia-rtx40",
    "exact model match wins over architecture");

Check(RepositoryBuildMatcher.Select([amd], [adapters[0]]) is null, "no compatible build returns null");
Check(RepositoryBuildMatcher.Select([nvidia, amd], []) is null, "unknown hardware never picks a restricted build");
Check(RepositoryBuildMatcher.Select([nvidia, universal], [])?.Build.Id == "universal",
    "unknown hardware may use an unrestricted build");

var amdOnly = new[] { new GpuAdapter("AMD", "Radeon RX 9070 XT", "RDNA 4", "AMD Radeon RX 9070 XT") };
Check(RepositoryBuildMatcher.Select([amd], amdOnly)?.Score == RepositoryBuildMatch.ArchitectureMatch,
    "AMD RDNA 4 machine selects the RDNA 4 build");

// ---- GPU classification ---------------------------------------------------
var classified = LauncherGpuInventory.Classify("NVIDIA GeForce RTX 4090");
Check(classified.Vendor == "Nvidia" && classified.Model == "GeForce RTX 40" && classified.Architecture == "Ada",
    "RTX 40 classifies as Ada");
var rtx50 = LauncherGpuInventory.Classify("NVIDIA GeForce RTX 5070 Ti");
Check(rtx50.Architecture == "Blackwell", "RTX 50 classifies as Blackwell");
var rx9070 = LauncherGpuInventory.Classify("AMD Radeon RX 9070 XT");
Check(rx9070.Vendor == "AMD" && rx9070.Architecture == "RDNA 4" && rx9070.Model.Contains("9070"),
    "RX 9070 classifies as RDNA 4");
var arc = LauncherGpuInventory.Classify("Intel(R) Arc(TM) A770 Graphics");
Check(arc.Vendor == "Intel" && arc.Architecture == "Alchemist", "Arc A770 classifies as Alchemist");
var virtualAdapter = LauncherGpuInventory.Classify("Parsec Virtual Display Adapter");
Check(virtualAdapter.Vendor.Length == 0, "virtual adapters are ignored");
Check(LauncherGpuInventory.Classify("NVIDIA GeForce RTX 3080").Architecture == "Ampere", "RTX 30 classifies as Ampere");

// ---- quota payload --------------------------------------------------------
var quota = RepositoryQuota.Parse("""{"quota":{"scope":"guest","limitBytes":52428800,"remainingBytes":1234,"resetAt":"2026-12-03T07:00:00Z"}}""");
Check(quota is not null && quota.Scope == "guest" && quota.LimitBytes == 52428800 && quota.RemainingBytes == 1234,
    "quota payload parses");
Check(RepositoryQuota.Parse("""{"assets":[]}""") is null, "payload without a quota is not mistaken for one");

// ---- downloader against a local endpoint ----------------------------------
byte[] payload = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("vi-all-in-one-launcher-", 200)));
string payloadSha = Sha256(payload);
string root = Path.Combine(Path.GetTempPath(), "launcher-repo-checks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);

await using var server = new TestEndpoint(request =>
{
    string path = request.Path;
    if (path.EndsWith("/api/launcher/quota"))
        return TestResponse.Json("""{"quota":{"scope":"guest","limitBytes":52428800,"remainingBytes":52428000,"resetAt":""}}""");
    if (path.Contains("quota-429"))
        return TestResponse.TooManyRequests();
    if (path.Contains("denied-401"))
        return TestResponse.Refused(401);
    if (path.Contains("tampered"))
        return TestResponse.Bytes(200, "application/octet-stream", payload.Select(b => (byte)(b ^ 0xFF)).ToArray());
    if (path.Contains("catalog"))
        return TestResponse.Json(CatalogJson.Replace("\"SHA1\"", $"\"{payloadSha}\""));

    long start = request.RangeStart ?? 0;
    if (start > 0)
        return TestResponse.Bytes(206, "application/octet-stream", payload[(int)start..],
            ("Content-Range", $"bytes {start}-{payload.Length - 1}/{payload.Length}"));
    return TestResponse.Bytes(200, "application/octet-stream", payload);
});

var downloader = new RepositoryDownloader(new HttpClient(), server.BaseUrl, server.BaseUrl + "/catalog");
RepositoryBuildAsset Asset(string id) => new()
{
    AssetId = id,
    FileName = "victory.exe",
    SizeBytes = payload.Length,
    Sha256 = payloadSha,
};

var asset = Asset("victory-nvidia-20261203_1-exe");

string fullDir = Path.Combine(root, "full");
var full = await downloader.DownloadAsync(asset, fullDir, null, null, CancellationToken.None);
Check(File.ReadAllBytes(full.File).SequenceEqual(payload), "download writes the exact bytes");
Check(full.Bytes == payload.Length && !full.Reused, "download reports the transferred size");

var reuse = await downloader.DownloadAsync(asset, fullDir, null, null, CancellationToken.None);
Check(reuse.Reused && reuse.Bytes == payload.Length, "a verified copy is reused instead of downloaded again");

string resumeDir = Path.Combine(root, "resume");
Directory.CreateDirectory(resumeDir);
await File.WriteAllBytesAsync(Path.Combine(resumeDir, "victory.exe.part"), payload[..500]);
int before = server.RangeRequests;
var resumed = await downloader.DownloadAsync(asset, resumeDir, null, null, CancellationToken.None);
Check(server.RangeRequests == before + 1, "a partial file is resumed with a Range request");
Check(File.ReadAllBytes(resumed.File).SequenceEqual(payload), "resumed download produces the whole file");
Check(!File.Exists(Path.Combine(resumeDir, "victory.exe.part")), "the .part file is gone after a clean finish");

string quotaDir = Path.Combine(root, "quota");
threw = false;
try
{
    await downloader.DownloadAsync(Asset("quota-429"), quotaDir, null, null, CancellationToken.None);
}
catch (RepositoryQuotaException error)
{
    threw = error.RetryAfterSeconds == 30 && error.Quota?.RemainingBytes == 52428000;
}
Check(threw, "429 surfaces retry time and remaining quota");

string deniedDir = Path.Combine(root, "denied");
threw = false;
try { await downloader.DownloadAsync(Asset("denied-401"), deniedDir, "stale-token", null, CancellationToken.None); }
catch (RepositoryAuthorizationException) { threw = true; }
Check(threw, "an expired token surfaces as an authorization error");

string tamperedDir = Path.Combine(root, "tampered");
threw = false;
try { await downloader.DownloadAsync(Asset("tampered"), tamperedDir, null, null, CancellationToken.None); }
catch (InvalidDataException) { threw = true; }
Check(threw, "a hash mismatch is refused");
Check(!File.Exists(Path.Combine(tamperedDir, "victory.exe.part")), "a mismatched download is discarded");
Check(!File.Exists(Path.Combine(tamperedDir, "victory.exe")), "a mismatched download never becomes the final file");

var quotaSnapshot = await downloader.QuotaAsync(null, CancellationToken.None);
Check(quotaSnapshot?.RemainingBytes == 52428000, "quota endpoint is read through the same client");

var remoteCatalog = await downloader.FetchCatalogAsync(CancellationToken.None);
Check(remoteCatalog.Repositories.Count == 2 && remoteCatalog.Find("ProjectLeonida/mandy") is not null,
    "catalog fetch parses the served document");

Directory.Delete(root, recursive: true);

// ---- version.json 契约：解析、占位符展开、容错 ----
const string ContractJson = """
[
  {
    "repo": "TrustNo1/Darner",
    "gpuVendor": "Nvidia",
    "versions": [
      {
        "name": "20261203_1",
        "builtAt": "2026-12-03T00:00:00Z",
        "builds": [
          {
            "id": "universal",
            "executable": {
              "assetId": "darner-exe",
              "fileName": "darner.exe",
              "sizeBytes": 20221952,
              "sha256": "59ec4f75bcd2c1dd2988b60b935fb902dc4fbc608e2739e91c335b403ef76f9b",
              "entryPoint": "darner.exe"
            }
          }
        ],
        "settings": [
          { "key": "resolution", "type": "select", "default": "native", "options": ["native", "1440"], "apply": { "kind": "environment", "name": "DARNER_RESOLUTION" } },
          { "key": "rayTracing", "type": "boolean", "default": false, "apply": { "kind": "argument", "value": "-RayTracing" } },
          { "key": "shaderCacheDir", "type": "path", "default": "{cacheDir}", "apply": { "kind": "environment", "name": "DARNER_CACHE_DIR" } },
          { "type": "select", "default": "broken" }
        ],
        "launch": {
          "workingDirectory": "{installDir}",
          "executable": "{installDir}/darner.exe",
          "arguments": ["play"],
          "environment": { "DARNER_HOME": "{dataDir}" }
        },
        "shaderCache": {
          "supported": true,
          "settingKey": "shaderCacheDir",
          "environmentVariable": "DARNER_CACHE_DIR",
          "defaultPath": "{cacheDir}",
          "precompile": { "arguments": ["preload", "{gameDir}"], "workingDirectory": "{installDir}", "environment": {} }
        },
        "executable": { "assetId": "darner-exe", "fileName": "darner.exe", "sizeBytes": 20221952, "entryPoint": "darner.exe" }
      },
      {
        "name": "20260101_1",
        "builtAt": "2026-01-01T00:00:00Z",
        "builds": [
          { "id": "universal", "executable": { "assetId": "legacy-exe", "fileName": "legacy.exe", "sizeBytes": 1024 } }
        ]
      }
    ]
  }
]
""";

var contractCatalog = RepositoryCatalog.Parse(ContractJson);
var darner = contractCatalog.Find("TrustNo1/Darner");
Check(darner is not null && darner.Versions.Count == 2, "contract catalog parses both versions");
var contractVersion = darner!.Versions[0];
Check(contractVersion.Settings.Count == 3, "settings[] drops entries without a key");
Check(contractVersion.Launch.Arguments is ["play"], "launch.arguments parsed");
Check(contractVersion.ShaderCache is { Supported: true, SettingKey: "shaderCacheDir" } &&
      contractVersion.ShaderCache.Precompile is { Arguments.Count: 2 }, "shaderCache.precompile parsed");
Check(contractVersion.Executable?.EntryPoint == "darner.exe", "version-level entryPoint parsed");
Check(contractVersion.Builds[0].Asset.EntryPoint == "darner.exe", "build-level entryPoint parsed");

var contractless = darner.Versions[1];
Check(contractless.Launch.Executable.Length == 0 && !contractless.ShaderCache.Supported,
    "missing contract fields read as unsupported");

var contractContext = new VersionContractContext
{
    InstallDir = @"C:\port\Darner",
    GameDir = @"D:\Games\GTA6",
    GameExe = @"D:\Games\GTA6\game.exe",
    CacheDir = @"C:\cache\Darner",
    DataDir = @"C:\data\LauncherVI",
    UserCacheDir = @"C:\data\LauncherVI\cache",
    RepoSlug = "TrustNo1-Darner",
};

var contractLaunch = LauncherVersionContract.BuildLaunchPlan(contractVersion, contractContext, out string contractError);
Check(contractLaunch is not null, "launch contract expands (" + contractError + ")");
Check(contractLaunch!.Exe == @"C:\port\Darner\darner.exe", "launch.executable expands to install dir");
Check(contractLaunch.Workdir == @"C:\port\Darner", "workingDirectory {installDir} expands");
Check(contractLaunch.Args is ["play"], "argv keeps 'play' as a separate item");
Check(contractLaunch.Env.TryGetValue("DARNER_HOME", out string? home) && home == @"C:\data\LauncherVI",
    "environment {dataDir} expands");
Check(contractLaunch.Env.TryGetValue("DARNER_RESOLUTION", out string? resolution) && resolution == "native",
    "setting default goes to its environment variable");
Check(contractLaunch.Env.TryGetValue("DARNER_CACHE_DIR", out string? cacheVariable) && cacheVariable == @"C:\cache\Darner",
    "shader cache setting reaches its environment variable");
Check(!contractLaunch.Args.Contains("-RayTracing"), "boolean default false adds no flag");

var overriddenContext = new VersionContractContext
{
    InstallDir = contractContext.InstallDir,
    GameDir = contractContext.GameDir,
    GameExe = contractContext.GameExe,
    CacheDir = contractContext.CacheDir,
    DataDir = contractContext.DataDir,
    UserCacheDir = contractContext.UserCacheDir,
    RepoSlug = contractContext.RepoSlug,
    Overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["rayTracing"] = "true",
        ["resolution"] = "1440",
    },
};
var overriddenLaunch = LauncherVersionContract.BuildLaunchPlan(contractVersion, overriddenContext, out _);
Check(overriddenLaunch!.Args.Contains("-RayTracing"), "boolean override adds the argument flag");
Check(overriddenLaunch.Env["DARNER_RESOLUTION"] == "1440", "user override wins over the default");

var contractPrecompile = LauncherVersionContract.BuildPrecompilePlan(contractVersion, contractContext, out string precompileError);
Check(contractPrecompile is not null, "precompile contract expands (" + precompileError + ")");
Check(contractPrecompile!.Exe == @"C:\port\Darner\darner.exe", "precompile uses the install-dir entry point");
Check(contractPrecompile.Args.Count == 2 && contractPrecompile.Args[1] == @"D:\Games\GTA6",
    "precompile arguments expand {gameDir}");
Check(contractPrecompile.CacheDir == @"C:\cache\Darner", "precompile cache dir comes from the setting");
Check(LauncherVersionContract.Expand("{unknownToken}", contractContext) == string.Empty,
    "unknown placeholders are cleared, never passed through");
Check(LauncherVersionContract.BuildLaunchPlan(contractless, contractContext, out _) is null,
    "contractless version yields no launch plan");

// 全局启动参数映射：console <-> seriesS、VIda 分辨率别名 / fsrQuality / frameGeneration，以及运行时环境变量与 F1 配置文件同步。
var leonidaFixture = RepositoryCatalog.Parse("""
{
  "repos": [
    {
      "repo": "ProjectLeonida/mandy",
      "versions": [
        {
          "name": "20261202_2",
          "builds": [
            {
              "id": "universal",
              "executable": {
                "assetId": "leonida-exe",
                "fileName": "leonida.exe",
                "sizeBytes": 100,
                "sha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
                "entryPoint": "leonida.exe"
              }
            }
          ],
          "launch": {
            "executable": "{installDir}/leonida.exe",
            "arguments": ["run", "{gameExe}", "--execute"],
            "environment": { "LEONIDA_HOME": "{dataDir}" }
          },
          "settings": [
            { "key": "console", "type": "select", "default": "series-x", "options": ["series-x", "series-s"], "apply": { "kind": "argument", "name": "--console" } },
            { "key": "resolution", "type": "select", "default": "auto", "options": ["auto", "1920x1080", "2560x1440", "3840x2160"], "apply": { "kind": "environment", "name": "TEST_OUTPUT" } },
            { "key": "fsrQuality", "type": "select", "default": "quality", "options": ["quality", "balanced", "performance"], "apply": { "kind": "environment", "name": "TEST_FSR" } },
            { "key": "frameGeneration", "type": "select", "default": "0", "options": ["0", "1"], "apply": { "kind": "environment", "name": "TEST_FG" } }
          ]
        }
      ]
    }
  ]
}
""").Repositories[0].Versions[0];

var leonidaOverrides = LauncherVersionContract.BuildLaunchOverrides(
    leonidaFixture,
    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["console"] = "series-x" },
    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["seriesS"] = "true",
        ["res"] = "4k",
        ["dlss"] = "performance",
        ["framegen"] = "2",
    });
Check(leonidaOverrides["console"] == "series-s", "seriesS overrides console=series-s");
Check(leonidaOverrides["resolution"] == "3840x2160", "res=4k maps to WxH option");
Check(leonidaOverrides["fsrQuality"] == "performance", "dlss maps to fsrQuality");
Check(leonidaOverrides["frameGeneration"] == "1", "framegen>0 maps to frameGeneration=1");

var leonidaPlan = LauncherVersionContract.BuildLaunchPlan(
    leonidaFixture,
    new VersionContractContext
    {
        InstallDir = @"C:\port\mandy",
        GameDir = contractContext.GameDir,
        GameExe = contractContext.GameExe,
        CacheDir = @"C:\cache\mandy",
        DataDir = contractContext.DataDir,
        UserCacheDir = contractContext.UserCacheDir,
        RepoSlug = "ProjectLeonida-mandy",
        Overrides = leonidaOverrides,
    },
    out _,
    new LauncherVersionContract.ContractLaunchExtras
    {
        SupportsSet = false,
        Sets = [new KeyValuePair<string, string>("LEONIDA_FPS_CAP", "120")],
        Args = ["--strict"],
        Env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["LEONIDA_HOME"] = @"C:\wrong\override",
            ["LEONIDA_FPS_CAP"] = "0",
            ["LEONIDA_TEARING"] = "1",
        },
    });
Check(leonidaPlan is not null, "leonida plan with extras builds cleanly");
Check(leonidaPlan!.Args.Contains("--console") && leonidaPlan.Args.Contains("series-s"), "seriesS reaches --console series-s");
Check(leonidaPlan.Args.Contains("--strict"), "extra args append to argv");
Check(leonidaPlan.Env["LEONIDA_HOME"] == contractContext.DataDir, "contract environment wins over default extras env");
Check(leonidaPlan.Env["LEONIDA_TEARING"] == "1", "runtime extra env populates missing key");
Check(leonidaPlan.Env["LEONIDA_FPS_CAP"] == "120", "user ExtraSets override runtime extra env");

string menuTempPath = Path.Combine(Path.GetTempPath(), $"launchervi-menu-check-{Guid.NewGuid():N}.txt");
try
{
    File.WriteAllLines(menuTempPath,
    [
        "# Saved by the F1 menu",
        "DARNER_MENU_S_RES=540",
        "DARNER_MENU_DLSS=performance",
        "DARNER_MENU_FRAMEGEN=6",
        "DARNER_DLSS_PRESET=auto",
    ]);
    var menuChanged = LauncherVersionContract.SyncMenuSettingsFile(menuTempPath, new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["DARNER_MENU_DLSS"] = "balanced",
        ["DARNER_MENU_S_RES"] = "626",
        ["DARNER_MENU_FRAMEGEN"] = "",
        ["DARNER_MENU_CONSOLE"] = "series-s",
    });
    string[] updatedLines = File.ReadAllLines(menuTempPath);
    Check(menuChanged.Count == 3, "sync updates only existing managed keys");
    Check(updatedLines[0] == "# Saved by the F1 menu", "comments preserved in F1 settings file");
    Check(updatedLines[1] == "DARNER_MENU_S_RES=626" && updatedLines[4] == "DARNER_DLSS_PRESET=auto", "Series S res synced and unmanaged F1 keys preserved");
    Check(updatedLines[2] == "DARNER_MENU_DLSS=balanced", "stale DLSS F1 override replaced with launcher setting");
    Check(updatedLines[3] == "DARNER_MENU_FRAMEGEN=", "stale framegen F1 override cleared when launcher has framegen off");
}
finally
{
    if (File.Exists(menuTempPath))
        File.Delete(menuTempPath);
}

// BLAKE3：Darner 用 blake3(exe)[:16] 当"已预热"的标记名，算错就等于没写。
// 官方向量：空串与 "abc"。
Check(Convert.ToHexString(LauncherBlake3.Hash(ReadOnlySpan<byte>.Empty)).ToLowerInvariant()
      == "af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adc112b7cc9a93cae41f3262",
    "blake3 matches the empty-input vector");
Check(Convert.ToHexString(LauncherBlake3.Hash(Encoding.ASCII.GetBytes("abc"))).ToLowerInvariant()
      == "6437b3ac38465133ffb63b75273a8db548c558465d79db03fd359c6cd5bd9d85",
    "blake3 matches the abc vector");
Check(LauncherBlake3.Hash(Encoding.ASCII.GetBytes(new string('a', 1024))).Length == 32,
    "blake3 handles a full chunk");
Check(Convert.ToHexString(LauncherBlake3.Hash(Encoding.ASCII.GetBytes(new string('a', 1025)))).ToLowerInvariant()
      != Convert.ToHexString(LauncherBlake3.Hash(Encoding.ASCII.GetBytes(new string('a', 1024)))).ToLowerInvariant(),
    "blake3 crosses the chunk boundary differently");

// ---- 主题包目录：容错解析（坏条目跳过）+ 同源 URL + 语言回退 --------------
const string ThemeSha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
var themeOrigin = new Uri("https://dl.ramirinko.top/theme-packs/themes.json");
string themeCatalogFixture = $$"""
{
  "schemaVersion": 1,
  "updatedAt": "2026-12-03T10:00:00.000Z",
  "packs": [
    {
      "id": "vi-classic",
      "displayName": "GTA VI",
      "gameVariant": "vi",
      "version": "20261203_1",
      "sizeBytes": 91500000,
      "sha256": "{{ThemeSha}}",
      "url": "theme-packs/vi-classic/20261203_1/vi-classic.vitheme",
      "previewImage": "theme-packs/vi-classic/preview.webp",
      "description": { "zh-CN": "迈阿密霓虹", "en": "Vice City neon" }
    },
    {
      "id": "v-classic",
      "displayName": "GTA V",
      "gameVariant": "v",
      "version": "20261201_1",
      "sizeBytes": 2400000,
      "sha256": "{{ThemeSha}}",
      "url": "https://dl.ramirinko.top/theme-packs/v-classic/20261201_1/v-classic.vitheme",
      "previewImage": "https://cdn.example.invalid/theme-packs/v-classic/preview.webp",
      "description": { "zh-CN": "洛圣都" }
    },
    { "id": "no-sha", "displayName": "No hash", "gameVariant": "v", "version": "1", "sizeBytes": 10,
      "url": "theme-packs/no-sha/1/no-sha.vitheme" },
    { "id": "bad-variant", "displayName": "Bad variant", "gameVariant": "vii", "version": "1", "sizeBytes": 10,
      "sha256": "{{ThemeSha}}", "url": "theme-packs/bad-variant/1/bad-variant.vitheme" },
    { "id": "escape", "displayName": "Escape", "gameVariant": "v", "version": "1", "sizeBytes": 10,
      "sha256": "{{ThemeSha}}", "url": "theme-packs/../escape.vitheme" },
    { "id": "foreign", "displayName": "Foreign host", "gameVariant": "v", "version": "1", "sizeBytes": 10,
      "sha256": "{{ThemeSha}}", "url": "https://example.invalid/theme-packs/foreign/1/foreign.vitheme" },
    { "id": "mismatch", "displayName": "Key mismatch", "gameVariant": "v", "version": "1", "sizeBytes": 10,
      "sha256": "{{ThemeSha}}", "url": "theme-packs/other/1/other.vitheme" },
    { "id": "not-a-pack", "displayName": "Not a pack", "gameVariant": "v", "version": "1", "sizeBytes": 10,
      "sha256": "{{ThemeSha}}", "url": "theme-packs/not-a-pack/1/not-a-pack.zip" },
    { "id": "UPPER", "displayName": "Uppercase slug", "gameVariant": "v", "version": "1", "sizeBytes": 10,
      "sha256": "{{ThemeSha}}", "url": "theme-packs/UPPER/1/UPPER.vitheme" },
    { "id": "vi-classic", "displayName": "Duplicate id", "gameVariant": "vi", "version": "2", "sizeBytes": 10,
      "sha256": "{{ThemeSha}}", "url": "theme-packs/vi-classic/2/vi-classic.vitheme" },
    { "id": "negative", "displayName": "Negative size", "gameVariant": "v", "version": "1", "sizeBytes": -5,
      "sha256": "{{ThemeSha}}", "url": "theme-packs/negative/1/negative.vitheme" },
    "not-an-object"
  ]
}
""";

var themeCatalog = LauncherThemeCatalog.Parse(themeCatalogFixture, themeOrigin);
Check(themeCatalog.Packs.Count == 2, "theme catalogue keeps only the valid packs");
Check(themeCatalog.Skipped == 10, "theme catalogue skips every malformed entry");
Check(themeCatalog.Packs[0].Id == "v-classic" && themeCatalog.Packs[1].Id == "vi-classic",
    "theme catalogue sorts packs by display name");
var viCatalogPack = themeCatalog.Packs.Single(pack => pack.Id == "vi-classic");
Check(viCatalogPack.Url.AbsoluteUri == "https://dl.ramirinko.top/theme-packs/vi-classic/20261203_1/vi-classic.vitheme",
    "a relative pack URL resolves against the catalogue origin");
Check(viCatalogPack.PreviewImage == "https://dl.ramirinko.top/theme-packs/vi-classic/preview.webp",
    "a relative preview image resolves against the catalogue origin");
var vCatalogPack = themeCatalog.Packs.Single(pack => pack.Id == "v-classic");
Check(vCatalogPack.Description.Count == 1 && vCatalogPack.Label("ja") == "洛圣都",
    "a missing locale falls back to zh-CN");
Check(vCatalogPack.PreviewImage is null, "a cross-host preview image is dropped without dropping the pack");

foreach (string broken in new[] { "{ not json", "[]", "{\"packs\":{}}", "{\"schemaVersion\":2,\"packs\":[]}" })
{
    threw = false;
    try { LauncherThemeCatalog.Parse(broken, themeOrigin); }
    catch (InvalidDataException) { threw = true; }
    Check(threw, "a broken catalogue document is refused: " + broken);
}

// ---- 主题包下载：体积 / SHA-256 校验 + 取消 + 交给 store 安装 ---------------
byte[] themePackage = BuildThemePackage("good");
string themePackageSha = Sha256(themePackage);
string themeRoot = Path.Combine(Path.GetTempPath(), "launcher-theme-checks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(themeRoot);

string themeDownloadCatalog = $$"""
{
  "schemaVersion": 1,
  "packs": [
    { "id": "good", "displayName": "Good theme", "gameVariant": "vi", "version": "20261203_1",
      "sizeBytes": {{themePackage.Length}}, "sha256": "{{themePackageSha}}",
      "url": "theme-packs/good/20261203_1/good.vitheme",
      "description": { "zh-CN": "测试主题" } },
    { "id": "tampered", "displayName": "Tampered theme", "gameVariant": "vi", "version": "20261203_1",
      "sizeBytes": {{themePackage.Length}}, "sha256": "{{themePackageSha}}",
      "url": "theme-packs/tampered/20261203_1/tampered.vitheme" },
    { "id": "short", "displayName": "Short theme", "gameVariant": "vi", "version": "20261203_1",
      "sizeBytes": {{themePackage.Length}}, "sha256": "{{themePackageSha}}",
      "url": "theme-packs/short/20261203_1/short.vitheme" }
  ]
}
""";

try
{
    await using var themeServer = new TestEndpoint(request =>
    {
        string path = request.Path;
        if (path.EndsWith("/themes.json", StringComparison.Ordinal))
            return TestResponse.Json(themeDownloadCatalog);
        if (path.Contains("/tampered/", StringComparison.Ordinal))
            return TestResponse.Bytes(200, "application/octet-stream",
                themePackage.Select(value => (byte)(value ^ 0xFF)).ToArray());
        if (path.Contains("/short/", StringComparison.Ordinal))
            return TestResponse.Bytes(200, "application/octet-stream", themePackage[..100]);
        return TestResponse.Bytes(200, "application/octet-stream", themePackage);
    });

    var themeClient = new LauncherThemeCatalogClient(new HttpClient(),
        themeServer.BaseUrl + "/theme-packs/themes.json");
    var remoteThemeCatalog = await themeClient.FetchAsync(CancellationToken.None);
    Check(remoteThemeCatalog.Packs.Count == 3, "the served catalogue parses into three packs");

    string downloadDir = Path.Combine(themeRoot, "downloads");
    long progressReports = 0;
    var themeProgress = new InlineProgress<LauncherThemeDownloadProgress>(_ => progressReports += 1);
    var goodCatalogPack = remoteThemeCatalog.Packs.Single(pack => pack.Id == "good");
    string downloadedPack = await themeClient.DownloadAsync(goodCatalogPack, downloadDir, themeProgress,
        CancellationToken.None);
    Check(File.ReadAllBytes(downloadedPack).SequenceEqual(themePackage), "the downloaded pack matches the served bytes");
    Check(downloadedPack.EndsWith(".vitheme", StringComparison.Ordinal), "a finished download is renamed to .vitheme");
    Check(Directory.GetFiles(downloadDir, "*.part").Length == 0, "no .part file survives a clean download");
    Check(progressReports > 0, "download progress is reported");

    string rejectedDir = Path.Combine(themeRoot, "rejected");
    threw = false;
    try
    {
        await themeClient.DownloadAsync(remoteThemeCatalog.Packs.Single(pack => pack.Id == "tampered"), rejectedDir,
            null, CancellationToken.None);
    }
    catch (LauncherThemeDownloadException error)
    {
        threw = error.Failure == LauncherThemeDownloadFailure.HashMismatch;
    }
    Check(threw, "a SHA-256 mismatch is refused");
    Check(!Directory.EnumerateFileSystemEntries(rejectedDir).Any(), "a hash-mismatched download leaves no file behind");

    threw = false;
    try
    {
        await themeClient.DownloadAsync(remoteThemeCatalog.Packs.Single(pack => pack.Id == "short"), rejectedDir,
            null, CancellationToken.None);
    }
    catch (LauncherThemeDownloadException error)
    {
        threw = error.Failure == LauncherThemeDownloadFailure.SizeMismatch;
    }
    Check(threw, "a size mismatch is refused");
    Check(!Directory.EnumerateFileSystemEntries(rejectedDir).Any(), "a short download leaves no file behind");

    string copyPath = Path.Combine(themeRoot, "verify-copy.vitheme");
    File.WriteAllBytes(copyPath, themePackage);
    threw = false;
    try
    {
        await LauncherThemeCatalogClient.VerifyAsync(copyPath, themePackage.Length + 1, themePackageSha,
            CancellationToken.None);
    }
    catch (LauncherThemeDownloadException error)
    {
        threw = error.Failure == LauncherThemeDownloadFailure.SizeMismatch;
    }
    Check(threw, "verification rejects a wrong length");

    threw = false;
    try
    {
        await LauncherThemeCatalogClient.VerifyAsync(copyPath, themePackage.Length, new string('0', 64),
            CancellationToken.None);
    }
    catch (LauncherThemeDownloadException error)
    {
        threw = error.Failure == LauncherThemeDownloadFailure.HashMismatch;
    }
    Check(threw, "verification rejects a wrong hash");

    using var cancelSource = new CancellationTokenSource();
    int cancelReports = 0;
    var cancellingProgress = new InlineProgress<LauncherThemeDownloadProgress>(value =>
    {
        if (value.Received > 0 && Interlocked.Increment(ref cancelReports) == 1)
            cancelSource.Cancel();
    });
    string cancelDir = Path.Combine(themeRoot, "cancelled");
    threw = false;
    try
    {
        await themeClient.DownloadAsync(goodCatalogPack, cancelDir, cancellingProgress, cancelSource.Token);
    }
    catch (OperationCanceledException)
    {
        threw = true;
    }
    Check(threw, "a cancelled download surfaces as OperationCanceledException");
    Check(!Directory.EnumerateFileSystemEntries(cancelDir).Any(), "a cancelled download removes its .part file");

    string themeStorePath = Path.Combine(themeRoot, "store");
    Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", themeStorePath);
    try
    {
        var themeStore = new LauncherThemePackStore();
        var installedTheme = await themeStore.InstallArchiveAsync(downloadedPack);
        Check(installedTheme.Id == "good" && installedTheme.GameVariant == "vi",
            "a verified download installs through the theme store");
        Check(themeStore.LoadInstalled().Single().Id == "good", "the store lists the freshly installed pack");
        Check(themeStore.Uninstall("good"), "the freshly installed pack uninstalls");
    }
    finally
    {
        Environment.SetEnvironmentVariable("LAUNCHER_THEME_DIR", null);
    }

    var installRecords = new LauncherThemeInstallRecords(Path.Combine(themeRoot, "records", "installed.json"));
    installRecords.Record("good", "20261203_1", DateTimeOffset.UtcNow);
    Check(installRecords.Version("good") == "20261203_1", "the install record remembers the catalogue version");
    installRecords.Prune(Array.Empty<string>());
    Check(installRecords.Version("good") is null, "pruning drops records for removed themes");
    var missingRecords = new LauncherThemeInstallRecords(Path.Combine(themeRoot, "records", "absent.json"));
    Check(missingRecords.Version("good") is null, "a missing record file reads as empty");
}
finally
{
    Directory.Delete(themeRoot, recursive: true);
}

// 有效 .vitheme（ZIP）：theme.json + 两张「不可压缩」的帧，保证下载跨越多次读取，
// 这样进度与取消才不会因为一次读完而测不到。
static byte[] BuildThemePackage(string id)
{
    var random = new Random(20261203);
    using var memory = new MemoryStream();
    using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
    {
        var manifest = new
        {
            schemaVersion = 1,
            id,
            displayName = "GTA VI Store Test",
            gameVariant = "vi",
            loadingTextLayout = "VI",
            frameDurationMilliseconds = 100,
            buttonSounds = Array.Empty<object>(),
            launcherIntroFrames = new[] { "intro.webp" },
            gameLaunchLoopFrames = new[] { "loop.webp" }
        };
        using (var writer = new StreamWriter(archive.CreateEntry("theme.json").Open(), new UTF8Encoding(false)))
            writer.Write(JsonSerializer.Serialize(manifest));
        foreach (string name in new[] { "intro.webp", "loop.webp" })
        {
            byte[] frame = new byte[180_000];
            random.NextBytes(frame);
            using var stream = archive.CreateEntry(name, CompressionLevel.Fastest).Open();
            stream.Write(frame);
        }
    }

    return memory.ToArray();
}
// ---- 本地仓库卸载：目录安全判定、着色器开关、删不掉就不清登记 ----
// 卸载的顺序是"先删文件、确认删干净、再清登记"，所以这里不但验判定，也验真实删除与失败分支。
string removalGameDir = Path.Combine(removalRoot, "game");
Directory.CreateDirectory(removalGameDir);
Check(LauncherPaths.DataDir == removalDataDir, "the check data dir points at the temp area");
foreach (string unsafeRoot in new[] { AppContext.BaseDirectory, Path.Combine(AppContext.BaseDirectory, "user-data") })
{
    bool refused = false;
    try { LauncherPaths.EnsureDataOutsideInstallation(unsafeRoot); }
    catch (InvalidOperationException) { refused = true; }
    Check(refused, "an update must not swap the active data directory out of the installation");
}
LauncherPaths.EnsureDataOutsideInstallation(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory) + "-data");

string installDir = Path.Combine(removalGameDir, "repo", "owner_name", "20261203_1", "universal");
string shaderDir = Path.Combine(removalDataDir, "cache", "per-port", "owner-name");
Directory.CreateDirectory(installDir);
Directory.CreateDirectory(shaderDir);
File.WriteAllText(Path.Combine(installDir, "victory.exe"), "binary");
File.WriteAllText(Path.Combine(shaderDir, "pipeline.bin"), new string('x', 128));

Check(LauncherRepositoryRemoval.SafetyRefusal("", removalDataDir, removalGameDir).Length > 0,
    "an empty folder is refused");
Check(LauncherRepositoryRemoval.SafetyRefusal(@"relative\port", removalDataDir, removalGameDir).Length > 0,
    "a relative folder is refused");
Check(LauncherRepositoryRemoval.SafetyRefusal(@"C:\", removalDataDir, removalGameDir).Length > 0,
    "a drive root is refused");
Check(LauncherRepositoryRemoval.SafetyRefusal(removalDataDir, removalDataDir, removalGameDir).Length > 0,
    "the data dir itself is refused");
Check(LauncherRepositoryRemoval.SafetyRefusal(Path.Combine(removalDataDir, "cache"), removalDataDir, removalGameDir).Length > 0,
    "a direct child of the data dir is refused");
Check(LauncherRepositoryRemoval.SafetyRefusal(shaderDir, removalDataDir, removalGameDir).Length == 0,
    "a cache folder deep inside the data dir is allowed (that is where shader caches live)");
Check(LauncherRepositoryRemoval.SafetyRefusal(removalRoot, removalDataDir, removalGameDir).Length > 0,
    "an ancestor of the data dir is refused");
Check(LauncherRepositoryRemoval.SafetyRefusal(removalGameDir, removalDataDir, removalGameDir).Length > 0,
    "the game dir itself is refused");
Check(LauncherRepositoryRemoval.SafetyRefusal(installDir, removalDataDir, removalGameDir).Length == 0,
    "an install folder under the game dir is allowed");

var keepShaders = LauncherRepositoryRemoval.Plan("owner/name", [installDir], [shaderDir],
    deleteFiles: true, deleteShaders: false, removalDataDir, removalGameDir);
Check(keepShaders.Folders.Count == 1 && keepShaders.Folders[0] == installDir,
    "the shader cache stays out of the plan when the toggle is off");

var withShaders = LauncherRepositoryRemoval.Plan("owner/name", [installDir, installDir], [shaderDir],
    deleteFiles: true, deleteShaders: true, removalDataDir, removalGameDir);
Check(withShaders.Folders.Count == 2, "install and shader folders are both planned, duplicates dropped");
Check(withShaders.Refused.Count == 0, "no valid folder is refused");

var mixedPlan = LauncherRepositoryRemoval.Plan("owner/name", [removalDataDir, installDir], [],
    deleteFiles: true, deleteShaders: false, removalDataDir, removalGameDir);
Check(mixedPlan.Folders.Count == 1 && mixedPlan.Refused.Count == 1,
    "a folder inside the data dir is refused while the safe one still goes");
Check(mixedPlan.Refused[0].Reason.Length > 0, "a refused folder carries its reason");

var unregisterPlan = LauncherRepositoryRemoval.Plan("owner/name", [installDir], [shaderDir],
    deleteFiles: false, deleteShaders: false, removalDataDir, removalGameDir);
Check(unregisterPlan.Folders.Count == 0, "removing from the list only touches no folder");

LauncherInstalledBuilds.Record(new InstalledBuild
{
    Repo = "owner/name",
    Version = "20261203_1",
    BuildId = "universal",
    Directory = installDir,
    FileName = "victory.exe",
    SizeBytes = 6,
    Sha256 = "deadbeef",
    InstalledAt = DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
});
Check(LauncherInstalledBuilds.IsVersionInstalled("owner/name", "20261203_1"),
    "the recorded build reads as installed while the exe is there");

var outcome = LauncherRepositoryRemoval.Execute(withShaders);
Check(outcome.Ok && outcome.Leftover.Count == 0, "execute deletes every planned folder");
Check(!Directory.Exists(installDir), "the install folder is gone after execute");
Check(!Directory.Exists(shaderDir), "the shader cache is gone after execute");

LauncherRepositoryRemoval.PruneEmptyParents(installDir, Path.Combine(removalGameDir, "repo"));
Check(!Directory.Exists(Path.Combine(removalGameDir, "repo", "owner_name")),
    "empty repository folders are pruned");
Check(Directory.Exists(Path.Combine(removalGameDir, "repo")), "pruning stops at the ports root");

LauncherInstalledBuilds.Forget("owner/name", "20261203_1", "universal");
Check(LauncherInstalledBuilds.Load().All(entry => entry.Repo != "owner/name"),
    "the build record is cleared once the files are gone");

// 删不掉的时候必须报失败：调用方据此保留登记，用户还能重试。
string lockedDir = Path.Combine(removalGameDir, "repo", "locked_repo", "20261203_1");
Directory.CreateDirectory(lockedDir);
string lockedFile = Path.Combine(lockedDir, "locked.exe");
File.WriteAllText(lockedFile, "still open");
using (new FileStream(lockedFile, FileMode.Open, FileAccess.Read, FileShare.None))
{
    var lockedPlan = LauncherRepositoryRemoval.Plan("locked/repo", [lockedDir], [],
        deleteFiles: true, deleteShaders: false, removalDataDir, removalGameDir);
    var lockedOutcome = LauncherRepositoryRemoval.Execute(lockedPlan);
    Check(!lockedOutcome.Ok, "a locked install folder reports failure instead of pretending to be gone");
    Check(lockedOutcome.Leftover.Contains(lockedDir), "the still-present folder is reported as leftover");
}
Check(Directory.Exists(lockedDir), "the folder survives, so the registration can be kept for a retry");
Directory.Delete(removalRoot, recursive: true);

// ------------------------------------------------------------------ extras 的 source schema
// 可选组件（DLSS / FidelityFX 这类）现在由契约声明怎么装：启动器代下（source）或端口自己的命令（command）。
// 这里锁住解析结果，免得以后加字段把老契约读坏 —— 老契约只有 command，必须照旧能用。
const string ExtrasJson = """
[
  {
    "repo": "owner/extras",
    "title": { "zh-CN": "extras", "en": "extras" },
    "versions": [
      {
        "name": "20261204_1",
        "builds": [
          {
            "id": "universal",
            "executable": { "assetId": "a1", "fileName": "port.exe", "sizeBytes": 4, "sha256": "00" }
          }
        ],
        "extras": [
          {
            "id": "vendor-a",
            "target": "{dataDir}/vendor-a",
            "marker": "a_*.dll",
            "settingKey": "upscaler",
            "skipWhen": ["off"],
            "source": {
              "kind": "zip",
              "url": "https://example.invalid/sdk.zip",
              "sizeBytes": 123,
              "entries": ["*/bin/x64/*.dll", "*/license.txt"],
              "keepLayout": false,
              "stripPrefix": "/pkg/",
              "dir": "Streamline"
            }
          },
          {
            "id": "vendor-b",
            "target": "{dataDir}/vendor-b",
            "marker": "",
            "source": {
              "kind": "files",
              "files": [
                { "url": "https://example.invalid/kits/signedbin/x.dll", "sha256": "ABC123" },
                { "url": "https://example.invalid/kits/signedbin/y.dll", "name": "renamed.dll", "dir": "sub" }
              ]
            }
          },
          {
            "id": "legacy",
            "target": "{dataDir}/legacy",
            "marker": "old.dll",
            "command": ["get-old"]
          },
          { "id": "no-way", "target": "{dataDir}/no-way", "marker": "x.dll" },
          { "id": "no-target", "marker": "x.dll", "command": ["get-x"] }
        ]
      }
    ]
  }
]
""";

var extrasCatalog = RepositoryCatalog.Parse(ExtrasJson);
var extrasVersion = extrasCatalog.Find("owner/extras")?.Versions
    .FirstOrDefault(version => version.Name == "20261204_1");
Check(extrasVersion is { Extras.Count: 3 }, "extras with no install route or no target are dropped from the contract");

var zipExtra = extrasVersion!.Extras.First(extra => extra.Id == "vendor-a");
var zip = zipExtra.Source;
Check(zip is { Kind: "zip", IsUsable: true, Url: "https://example.invalid/sdk.zip", SizeBytes: 123, Dir: "Streamline" }
       && zip.Entries.Count == 2,
    "a zip source keeps url / size / entries / dir");
Check(zip is { KeepLayout: false, StripPrefix: "pkg" },
    "keepLayout: false and a slash-wrapped stripPrefix parse into the layout knobs");
Check(zipExtra.Command.Count == 0 && zipExtra.IsActionable && zipExtra.Marker == "a_*.dll"
       && zipExtra.SkipWhen.SequenceEqual(["off"]) && zipExtra.SettingKey == "upscaler",
    "source alone is enough: marker, skipWhen and settingKey still parse next to it");

var filesExtra = extrasVersion.Extras.First(extra => extra.Id == "vendor-b");
var files = filesExtra.Source;
Check(files is { Kind: "files", KeepLayout: true, StripPrefix: "" } && files.Files.Count == 2,
    "a files source defaults to keeping layout and to an empty stripPrefix");
Check(files!.Files[0].FileName == "x.dll" && files.Files[0].Sha256 == "abc123" && files.Files[0].Dir.Length == 0,
    "a file without a name falls back to the URL's last segment and lowercases its sha256");
Check(files.Files[1].FileName == "renamed.dll" && files.Files[1].Dir == "sub",
    "an explicit file name and subdirectory survive parsing");
Check(filesExtra.Marker.Length == 0 && filesExtra.IsActionable,
    "an extras entry may leave the marker empty and rely on its declared file list");

var legacyExtra = extrasVersion.Extras.First(extra => extra.Id == "legacy");
Check(legacyExtra.Source is null && legacyExtra.Command.SequenceEqual(["get-old"]) && legacyExtra.IsActionable,
    "an old contract with only a port command still parses and stays installable");


// ——— 管线预热判据（Darner 部署后「完全不 warm」那次事故）———————————————
// 端口 pipelines 目录里除了台账全是索引/输入。旧判据「有非空文件就算预热过」让玩家玩过一局
// 就永久打上 warm 标，从此一条管线都不热。新判据是白名单：warm-done.txt 有内容，或者
// host-pipelines.bin 晚于本次预编译的开始时间。这里按真机目录的样子一件件摆出来验。
string warmRoot = Path.Combine(Path.GetTempPath(), "launcher-warm-checks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(warmRoot);

string WarmDir(string name)
{
    string dir = Path.Combine(warmRoot, name, "pipelines");
    Directory.CreateDirectory(dir);
    return dir;
}

void PortFile(string dir, string name, int bytes, DateTime? writtenUtc = null)
{
    string path = Path.Combine(dir, name);
    File.WriteAllBytes(path, new byte[bytes]);
    if (writtenUtc is { } written)
        File.SetLastWriteTimeUtc(path, written);
}

// 真机现场（C:\...\ports\trustno1-darner\20261204_4\home\cache\pipelines）：
// 三本台账 + 索引 + 锁 + adapters + hardware-*，warm-done.txt 一直是 0 字节。
string realDir = WarmDir("real-deploy");
PortFile(realDir, "known-pipelines.bin", 4096);
PortFile(realDir, "known-shaders.bin", 2048);
PortFile(realDir, "early-pipelines.txt", 900);
PortFile(realDir, "slow-pipelines.txt", 300);
PortFile(realDir, "static-samplers.txt", 684);
PortFile(realDir, "adapters", 1);
PortFile(realDir, "hardware-10de-28a0", 1);
PortFile(realDir, "host-pipelines.lock", 0);
PortFile(realDir, "warm-done.txt", 0);
PortFile(realDir, "warm-bad.txt", 0);
DateTime since = new(2026, 12, 4, 10, 1, 47, DateTimeKind.Utc);
Check(!LauncherPipelineWarmup.Output(realDir, null).Produced,
    "indexes, locks, adapters and sampler ledgers are not pipeline warm output");
Check(!LauncherPipelineWarmup.Output(realDir, since).Produced,
    "the same index-only directory stays unproduced when checked against a run start");

// 玩一局时端口写出的 host-pipelines.bin：晚于本次开始才算这一轮的产物。
string libraryDir = WarmDir("library");
PortFile(libraryDir, "known-pipelines.bin", 4096, since);
PortFile(libraryDir, "host-pipelines.bin", 512, since.AddMinutes(5));
var freshLibrary = LauncherPipelineWarmup.Output(libraryDir, since);
Check(freshLibrary.Produced && freshLibrary.Evidence == LauncherPipelineWarmup.LibraryFile,
    "host-pipelines.bin written after the run start proves this run produced a pipeline library");
PortFile(libraryDir, "host-pipelines.bin", 512, since.AddMinutes(-5));
Check(!LauncherPipelineWarmup.Output(libraryDir, since).Produced,
    "host-pipelines.bin left over from an earlier run does not prove this run produced anything");
Check(!LauncherPipelineWarmup.Output(libraryDir, null).Produced,
    "without a run start an old library file never counts on its own");
PortFile(libraryDir, "host-pipelines.bin", 512, since);
Check(!LauncherPipelineWarmup.Output(libraryDir, since).Produced,
    "a library written exactly at the run start is not treated as newer");

// 只有 warm-done.txt 有内容才是与本次运行无关的既成事实。
string doneDir = WarmDir("warm-done");
PortFile(doneDir, "known-pipelines.bin", 4096);
PortFile(doneDir, "warm-done.txt", 3);
var doneOutput = LauncherPipelineWarmup.Output(doneDir, null);
Check(doneOutput.Produced && doneOutput.Evidence == LauncherPipelineWarmup.DoneFile,
    "a non-empty warm-done.txt is pipeline warm output on its own");
Check(LauncherPipelineWarmup.Output(Path.Combine(warmRoot, "missing", "pipelines"), since).Produced == false,
    "a directory that does not exist produces nothing");

// 索引指纹：大小 / 写入时间一变，上一次的 warm 记录就不再作数（P1 的失效与旧格式兼容）。
string indexDir = WarmDir("index-stamp");
string indexFile = Path.Combine(indexDir, "known-pipelines.bin");
PortFile(indexDir, "known-pipelines.bin", 1024, since);
var stamp = LauncherPipelineWarmup.IndexStamp.Read(indexDir);
Check(stamp.Exists && stamp.Size == 1024 && stamp.WriteTicks == since.Ticks,
    "the pipeline index fingerprint is its size plus last write time");
var warmRecord = new LauncherPipelineWarmup.WarmRecord("20261204_4", 1, true, stamp);
string encodedRecord = warmRecord.Encode();
Check(LauncherPipelineWarmup.WarmRecord.TryParse(encodedRecord, out var roundTripped)
       && roundTripped.Version == "20261204_4" && roundTripped.Attempts == 1 && roundTripped.Warmed
       && roundTripped.Index == stamp,
    "a warm record round-trips its version, attempts and index fingerprint");
Check(warmRecord.IsWarmFor("20261204_4", stamp)
       && !warmRecord.IsWarmFor("20261204_5", stamp),
    "the fingerprint keeps the warm mark valid for one version only");
PortFile(indexDir, "known-pipelines.bin", 1024, since.AddMinutes(3));
var newerMtime = LauncherPipelineWarmup.IndexStamp.Read(indexDir);
Check(newerMtime.Exists && newerMtime.Size == stamp.Size && newerMtime.WriteTicks != stamp.WriteTicks
       && !warmRecord.IsWarmFor("20261204_4", newerMtime),
    "playing another round (same index size, newer write time) invalidates the warm mark");
PortFile(indexDir, "known-pipelines.bin", 2048, since.AddMinutes(3));
var grownIndex = LauncherPipelineWarmup.IndexStamp.Read(indexDir);
Check(grownIndex.Size == 2048 && !warmRecord.IsWarmFor("20261204_4", grownIndex),
    "a grown pipeline index invalidates the warm mark");
PortFile(indexDir, "known-pipelines.bin", 0, since);
Check(LauncherPipelineWarmup.IndexStamp.Read(indexDir) == LauncherPipelineWarmup.IndexStamp.Missing,
    "a zero-byte index is treated as missing: the port cannot read any pipeline from it");
File.Delete(indexFile);
Check(!LauncherPipelineWarmup.IndexStamp.Read(indexDir).Exists, "a removed index reports as missing");

// 旧格式（没有指纹）还要读得出来，但不能再当「已经预热过」——那个 warm 标就是坏判据打的。
Check(LauncherPipelineWarmup.WarmRecord.TryParse("20261204_4|0|2026-12-04T10:01:47.8024695Z|warm", out var legacyWarm)
       && legacyWarm.Warmed && legacyWarm.Attempts == 0
       && legacyWarm.Index == LauncherPipelineWarmup.IndexStamp.Unknown
       && !legacyWarm.IsWarmFor("20261204_4", grownIndex),
    "a legacy record without a fingerprint parses but no longer counts as warm");
Check(LauncherPipelineWarmup.WarmRecord.TryParse("20261204_4|2|2026-12-04T10:01:47Z", out var legacyAttempts)
       && !legacyAttempts.Warmed && legacyAttempts.Attempts == 2,
    "a legacy record without the warm flag still reports its attempt count");
Check(!LauncherPipelineWarmup.WarmRecord.TryParse("20261204_4|nope|x|warm", out _)
       && !LauncherPipelineWarmup.WarmRecord.TryParse("", out _)
       && !LauncherPipelineWarmup.WarmRecord.TryParse("||||", out _),
    "malformed warm records are dropped instead of disabling pipeline warm for good");

try
{
    Directory.Delete(warmRoot, true);
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException)
{
    // 临时目录删不掉不影响结论。
}


Console.WriteLine($"PASS: {passed} repository build checks");
if (failures > 0)
{
    Console.Error.WriteLine($"FAILED: {failures}");
    return 1;
}
return 0;

internal sealed record TestRequest(string Path, long? RangeStart);
internal sealed record TestResponse(int Status, string ContentType, byte[] Body,
    (string Name, string Value)[] Headers)
{
    internal static TestResponse Bytes(int status, string contentType, byte[] body, params (string, string)[] headers) =>
        new(status, contentType, body, headers);

    internal static TestResponse Json(string json, int status = 200) =>
        new(status, "application/json", Encoding.UTF8.GetBytes(json), []);

    internal static TestResponse TooManyRequests() => new(429, "application/json",
        Encoding.UTF8.GetBytes("""{"error":"download_quota_exceeded","quota":{"scope":"guest","limitBytes":52428800,"remainingBytes":52428000,"resetAt":"2026-12-03T07:00:00Z"},"retryAfterSeconds":30}"""),
        [("Retry-After", "30")]);

    internal static TestResponse Refused(int status) =>
        new(status, "application/json", Encoding.UTF8.GetBytes("""{"error":"test"}"""), []);
}

/// <summary>Minimal HTTP/1.1 server (no URL ACL, one request per connection).</summary>
internal sealed class TestEndpoint : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly Func<TestRequest, TestResponse> _handler;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    internal TestEndpoint(Func<TestRequest, TestResponse> handler)
    {
        _handler = handler;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _loop = Task.Run(LoopAsync);
    }

    internal string BaseUrl => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
    internal int RangeRequests { get; private set; }

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
            catch (OperationCanceledException) { return; }
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                NetworkStream stream = client.GetStream();
                var header = new StringBuilder();
                byte[] buffer = new byte[4096];
                while (!header.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    int read = await stream.ReadAsync(buffer);
                    if (read <= 0) return;
                    header.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }

                string text = header.ToString();
                string requestLine = text.Split("\r\n")[0];
                string path = requestLine.Split(' ').Length > 1 ? requestLine.Split(' ')[1] : "/";
                long? rangeStart = null;
                string? rangeHeader = text.Split("\r\n")
                    .FirstOrDefault(line => line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase));
                if (rangeHeader is not null)
                {
                    string value = rangeHeader["Range:".Length..].Trim();
                    if (value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                    {
                        string number = value[6..].Split('-')[0];
                        if (long.TryParse(number, out long parsed))
                        {
                            rangeStart = parsed;
                            RangeRequests += 1;
                        }
                    }
                }

                TestResponse response = _handler(new TestRequest(path, rangeStart));
                var head = new StringBuilder()
                    .Append($"HTTP/1.1 {response.Status} {StatusText(response.Status)}\r\n")
                    .Append($"Content-Type: {response.ContentType}\r\n")
                    .Append($"Content-Length: {response.Body.Length}\r\n")
                    .Append("Connection: close\r\n");
                foreach ((string name, string value) in response.Headers)
                    head.Append($"{name}: {value}\r\n");
                head.Append("\r\n");
                byte[] headBytes = Encoding.ASCII.GetBytes(head.ToString());
                await stream.WriteAsync(headBytes);
                await stream.WriteAsync(response.Body);
                await stream.FlushAsync();
            }
            catch (IOException)
            {
                // Client went away; nothing to report in a check run.
            }
        }
    }

    private static string StatusText(int status) => status switch
    {
        200 => "OK",
        206 => "Partial Content",
        401 => "Unauthorized",
        429 => "Too Many Requests",
        _ => "Status",
    };

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        try { await _loop; } catch (OperationCanceledException) { }
        _stop.Dispose();
    }
}

/// <summary>同步上报的进度实现：Progress&lt;T&gt; 会 post 到线程池，检查里等不到。</summary>
internal sealed class InlineProgress<T> : IProgress<T>
{
    private readonly Action<T> _report;

    internal InlineProgress(Action<T> report) => _report = report;

    public void Report(T value) => _report(value);
}

