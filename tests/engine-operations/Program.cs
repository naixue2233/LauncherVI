using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LauncherVI.Engine;

bool focused = args.Length == 2 && args[1] == "--downloads-and-saves";
if ((args.Length != 1 && !focused) || !Path.IsPathFullyQualified(args[0]))
    throw new ArgumentException("Pass an absolute temporary test directory on the project drive [--downloads-and-saves].");

string root = Path.GetFullPath(args[0]);
if (Directory.Exists(root))
    Directory.Delete(root, recursive: true);
Directory.CreateDirectory(root);
int passed = 0;

void Check(bool condition, string name)
{
    if (!condition)
        throw new InvalidOperationException("FAIL: " + name);
    passed += 1;
    Console.WriteLine("PASS: " + name);
}

try
{
    string download = Path.Combine(root, "optional.zip");
    await ServeDownloadAsync(async url =>
    {
        try
        {
            await LauncherNet.DownloadAsync(url, download, 100, null, CancellationToken.None,
                idleTimeout: TimeSpan.FromSeconds(1));
            throw new InvalidOperationException("The stalled download completed.");
        }
        catch (IOException)
        {
            Check(!File.Exists(download) && await File.ReadAllTextAsync(download + ".part") == "ab",
                "stalled downloads keep the received bytes without publishing an incomplete archive");
        }
    }, "HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\nab", stall: true);
    await ServeDownloadAsync(async url =>
    {
        await LauncherNet.DownloadAsync(url, download, 100, null, CancellationToken.None,
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("abcd"u8)),
            idleTimeout: TimeSpan.FromSeconds(2));
        Check(await File.ReadAllTextAsync(download) == "abcd" && !File.Exists(download + ".part"),
            "the next mirror resumes the partial archive and verifies it before publishing");
    }, "HTTP/1.1 206 Partial Content\r\nContent-Range: bytes 2-3/4\r\nContent-Length: 2\r\n\r\ncd", expectedRange: "Range: bytes=2-");

    File.Move(download, download + ".part");
    await ServeDownloadAsync(async url =>
    {
        await LauncherNet.DownloadAsync(url, download, 100, null, CancellationToken.None,
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("abcd"u8)),
            idleTimeout: TimeSpan.FromSeconds(2));
        Check(await File.ReadAllTextAsync(download) == "abcd" && !File.Exists(download + ".part"),
            "HTTP 416 recovers a completed partial only after its hash matches");
    }, "HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */4\r\nContent-Length: 0\r\n\r\n", expectedRange: "Range: bytes=4-");

    const string repo = "TrustNo1/Darner";
    const string oldSlot = "SARC0001~1111111111111111";
    const string chosenSlot = "SARC0015~f3ad35e1a05a7da0";
    string sourceSaves = Path.Combine(root, "imported");
    string gameSaves = Path.Combine(root, "runtime");
    string archiveSaves = Path.Combine(root, "save-archive");
    string runtimeFile = SaveFixture(gameSaves, chosenSlot, "old runtime save");
    SaveFixture(sourceSaves, oldSlot, "previous selection");
    SaveFixture(archiveSaves, chosenSlot, "new save");
    string saveArchive = Path.Combine(root, "save.zip");
    ZipFile.CreateFromDirectory(archiveSaves, saveArchive);
    var settings = new LauncherSettings();
    settings.Saves.BackupDir = Path.Combine(root, "save-backups");
    var import = await LauncherSaves.ImportArchiveAsync(settings, saveArchive, sourceSaves, null, CancellationToken.None);
    Check(import.Ok && import.Slots.Select(slot => slot.Id).SequenceEqual([chosenSlot]),
        "import returns the slots written from the archive, excluding the previous selection");

    settings.Saves.ActiveSlots[repo] = chosenSlot;
    settings.Saves.PendingSlotSources[repo] = sourceSaves;
    var applied = LauncherSaves.ApplyPendingSlot(settings, repo, gameSaves, () => true);
    Check(applied is { Ok: true } && File.ReadAllText(runtimeFile) == "new save" &&
          Directory.EnumerateFiles(settings.Saves.BackupDir, "*before-activate.zip").Any(),
        "next launch backs up the old game save and applies the selected imported data even when the slot IDs match");

    File.WriteAllText(runtimeFile, "game progressed");
    Check(LauncherSaves.ApplyPendingSlot(settings, repo, gameSaves, () => true) is null &&
          File.ReadAllText(runtimeFile) == "game progressed",
        "later launches do not copy the imported snapshot over progress written by the game");

    if (focused) return;

    string port = Path.Combine(root, "ports", "owner_repo");
    string executable = Path.Combine(port, "runtime", "game.exe");
    Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
    await File.WriteAllTextAsync(executable, "inside");
    string outside = Path.Combine(root, "outside.exe");
    await File.WriteAllTextAsync(outside, "outside");

    Check(LauncherPaths.TryResolveFileInside(port, "runtime/game.exe", out var resolved) && resolved == executable,
        "resolve an existing executable beneath its deployment root");
    Check(!LauncherPaths.TryResolveFileInside(port, outside, out _) &&
          !LauncherPaths.TryResolveFileInside(port, "..\\..\\outside.exe", out _),
        "reject absolute and traversal executable paths outside the deployment root");

    string destination = Path.Combine(root, "replace-me");
    string staging = destination + ".staging";
    Directory.CreateDirectory(destination);
    await File.WriteAllTextAsync(Path.Combine(destination, "old.txt"), "old");
    Directory.CreateDirectory(staging);
    await File.WriteAllTextAsync(Path.Combine(staging, "new.txt"), "new");
    LauncherPaths.ReplaceDirectory(staging, destination);
    Check(!File.Exists(Path.Combine(destination, "old.txt")) &&
          await File.ReadAllTextAsync(Path.Combine(destination, "new.txt")) == "new",
        "replace a directory without merging stale files from the previous install");

    string zipPath = Path.Combine(root, "safe.zip");
    using (var file = File.Create(zipPath))
    using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
    {
        using var content = new StreamWriter(zip.CreateEntry("bin/game.exe").Open());
        content.Write("zip payload");
    }
    string zipOutput = Path.Combine(root, "zip-output");
    await LauncherArchive.ExtractAsync(zipPath, zipOutput, null, CancellationToken.None);
    Check(await File.ReadAllTextAsync(Path.Combine(zipOutput, "bin/game.exe")) == "zip payload",
        "extract a valid ZIP through the managed extractor");

    string traversalZip = Path.Combine(root, "traversal.zip");
    using (var file = File.Create(traversalZip))
    using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
    using (var content = new StreamWriter(zip.CreateEntry("../escaped.txt").Open()))
        content.Write("escape");
    bool rejected = false;
    try
    {
        await LauncherArchive.ExtractAsync(traversalZip, Path.Combine(root, "reject-output"), null,
            CancellationToken.None);
    }
    catch (InvalidDataException)
    {
        rejected = true;
    }
    Check(rejected && !File.Exists(Path.Combine(root, "escaped.txt")),
        "reject ZIP traversal before writing outside the extraction root");

    string tarPath = Path.Combine(root, "small.tar.gz");
    await using (var output = File.Create(tarPath))
    await using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize))
    using (var tar = new TarWriter(gzip))
    {
        tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "tar-file.txt")
        {
            DataStream = new MemoryStream("tar payload"u8.ToArray()),
        });
    }
    string tarOutput = Path.Combine(root, "tar-output");
    await LauncherArchive.ExtractAsync(tarPath, tarOutput, null, CancellationToken.None);
    Check(await File.ReadAllTextAsync(Path.Combine(tarOutput, "tar-file.txt")) == "tar payload",
        "extract a valid TAR.GZ through the bounded external extractor");

    foreach (var (ext, expectedKind) in new[]
             {
                 ("saves.zip", "zip"),
                 ("saves.7z", "7z"),
                 ("saves.rar", "rar"),
                 ("saves.tar", "tar"),
                 ("saves.tar.gz", "tar.gz"),
                 ("saves.tgz", "tar.gz"),
                 ("saves.tar.bz2", "tar.bz2"),
                 ("saves.tbz2", "tar.bz2"),
                 ("saves.tar.xz", "tar.xz"),
                 ("saves.txz", "tar.xz"),
                 ("saves.tar.zst", "tar.zst"),
                 ("saves.tzst", "tar.zst"),
                 ("saves.cab", "cab"),
                 ("saves.iso", "iso"),
             })
    {
        Check(LauncherArchive.KindOf(ext) == expectedKind && LauncherArchive.IsExtractable(ext),
            $"recognize mainstream archive format {ext} -> {expectedKind}");
    }

    string sourceDir = Path.Combine(root, "pack-src");
    Directory.CreateDirectory(sourceDir);
    await File.WriteAllTextAsync(Path.Combine(sourceDir, "slot.txt"), "archive payload");
    string tarTool = LauncherProcess.SystemTool("tar.exe") ?? "tar";
    foreach (var (fileName, flag) in new[]
             {
                 ("pack.tar.bz2", "-cjf"),
                 ("pack.tar.xz", "-cJf"),
                 ("pack.tar.zst", "--zstd -cf"),
             })
    {
        string archivePath = Path.Combine(root, fileName);
        var tarArgs = flag.Split(' ', StringSplitOptions.RemoveEmptyEntries).Concat([archivePath, "-C", sourceDir, "slot.txt"]);
        using var pack = System.Diagnostics.Process.Start(LauncherProcess.StartInfo(tarTool, tarArgs));
        if (pack is not null)
        {
            await pack.WaitForExitAsync();
            if (pack.ExitCode == 0)
            {
                string outDir = Path.Combine(root, "out-" + fileName);
                await LauncherArchive.ExtractAsync(archivePath, outDir, null, CancellationToken.None);
                Check(await File.ReadAllTextAsync(Path.Combine(outDir, "slot.txt")) == "archive payload",
                    $"extract {fileName} via LauncherArchive");
            }
        }
    }

    Console.WriteLine($"PASS: {passed} engine operation checks");
}
finally
{
    LauncherPaths.DeleteTree(root);
}

static async Task ServeDownloadAsync(Func<string, Task> download, string response,
    bool stall = false, string? expectedRange = null)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    Task server = RespondAsync();
    try
    {
        await download($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/component.zip")
            .WaitAsync(deadline.Token);
        if (!stall) await server;
    }
    finally
    {
        deadline.Cancel();
        listener.Stop();
        try { await server; }
        catch (OperationCanceledException) when (stall) { }
    }

    async Task RespondAsync()
    {
        using var connection = await listener.AcceptTcpClientAsync(deadline.Token);
        await using var stream = connection.GetStream();
        using var reader = new StreamReader(stream, leaveOpen: true);
        bool matches = expectedRange is null;
        while (await reader.ReadLineAsync(deadline.Token) is { Length: > 0 } line)
            matches |= string.Equals(line, expectedRange, StringComparison.OrdinalIgnoreCase);
        if (!matches) throw new InvalidOperationException("Missing expected resume Range.");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response), deadline.Token);
        if (stall) await Task.Delay(Timeout.Infinite, deadline.Token);
    }
}

static string SaveFixture(string root, string slot, string contents)
{
    string version = Path.Combine(root, "0009000000000001", "test-user", slot, "v1");
    Directory.CreateDirectory(version);
    string blob = Path.Combine(version, "0");
    File.WriteAllText(blob, contents);
    return blob;
}
