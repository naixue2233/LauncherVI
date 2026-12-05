using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LauncherVI.Updates;

internal sealed record UpdateHelperRequest(int Schema, string InstallDirectory, string InstalledVersion, string FeedUri,
    string ManifestBase64, string PackageFile, string ParentPid, string ParentStartUtcTicks);

internal static class UpdateHelperProtocol
{
    internal static byte[] Protect(UpdateHelperRequest request)
    {
        byte[] clear = JsonSerializer.SerializeToUtf8Bytes(request);
        if (clear.Length > 400_000) throw new InvalidDataException("Update handoff is oversized.");
        return Transform(clear, protect: true);
    }

    internal static UpdateHelperRequest Unprotect(byte[] protectedBytes)
    {
        if (protectedBytes.Length is < 64 or > 600_000) throw new InvalidDataException("Update handoff file size is invalid.");
        byte[] clear = Transform(protectedBytes, protect: false);
        using JsonDocument document = JsonDocument.Parse(clear, new JsonDocumentOptions { MaxDepth = 4 });
        JsonElement root = document.RootElement;
        string[] expected = ["Schema", "InstallDirectory", "InstalledVersion", "FeedUri", "ManifestBase64", "PackageFile", "ParentPid", "ParentStartUtcTicks"];
        HashSet<string> names = new(expected, StringComparer.Ordinal);
        foreach (JsonProperty property in root.EnumerateObject()) if (!names.Remove(property.Name)) throw new InvalidDataException("Unknown or duplicate updater handoff field.");
        if (names.Count != 0) throw new InvalidDataException("Updater handoff is incomplete.");
        UpdateHelperRequest result = JsonSerializer.Deserialize<UpdateHelperRequest>(clear) ?? throw new InvalidDataException("Updater handoff is invalid.");
        if (result.Schema != 1 || !UpdateVersion.IsValid(result.InstalledVersion)
            // Previously signed feeds can use prerelease labels. The helper still
            // checks the exact name against the signed manifest before installing.
            || !System.Text.RegularExpressions.Regex.IsMatch(result.PackageFile,
                @"\ALauncherVI-[0-9]+(?:\.[0-9]+){2}(?:\.[0-9]+|-(?:alpha|rc)(?:\.[0-9]{1,9})?)\.zip\z")
            || !int.TryParse(result.ParentPid, out int pid) || pid <= 0
            || !long.TryParse(result.ParentStartUtcTicks, out long ticks) || ticks <= 0)
            throw new InvalidDataException("Updater handoff values are invalid.");
        return result;
    }

    private static byte[] Transform(byte[] input, bool protect)
    {
        GCHandle pin = GCHandle.Alloc(input, GCHandleType.Pinned);
        try
        {
            DataBlob source = new(input.Length, pin.AddrOfPinnedObject());
            bool ok = protect
                ? CryptProtectData(ref source, "Launcher VI update handoff", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out DataBlob output)
                : CryptUnprotectData(ref source, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!ok) throw new CryptographicException(Marshal.GetLastWin32Error());
            try
            {
                byte[] result = new byte[output.Length];
                Marshal.Copy(output.Data, result, 0, result.Length);
                return result;
            }
            finally { LocalFree(output.Data); }
        }
        finally { pin.Free(); }
    }

    [StructLayout(LayoutKind.Sequential)] private readonly struct DataBlob(int length, IntPtr data)
    { public readonly int Length = length; public readonly IntPtr Data = data; }
    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool CryptProtectData(ref DataBlob input, string description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);
    [DllImport("crypt32.dll", SetLastError = true)] private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
}
