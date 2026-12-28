using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace ChuChartManager.Services;

public sealed partial class AppleChuBinaryService
{
    private static readonly byte[] BuildMarkerPrefix = "APPLECHU_BUILD_ID="u8.ToArray();
    private const int MaxBuildIdLength = 96;

    public const string GameProxyAsset = "winhttp.dll";
    public const string AmdaemonProxyAsset = "winmm.dll";
    public const string ConfigGuiAsset = "AppleChuConfig.exe";

    public sealed record ParsedBuildId(
        string Raw,
        string Semver,
        ulong? Timestamp,
        string Hash);

    public sealed record InstalledBinaryStatus(
        string TargetBinDir,
        bool WinhttpInstalled,
        string WinhttpVersion,
        string WinhttpBuildId,
        bool WinmmInstalled,
        string WinmmVersion,
        string WinmmBuildId,
        bool GuiInstalled,
        string GuiPath,
        string GuiVersion,
        string GuiBuildId,
        bool DllConsistent,
        bool GuiConsistent,
        bool IsLegacyVersion);

    public InstalledBinaryStatus InspectInstalled(string? gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath))
        {
            return new InstalledBinaryStatus(
                "",
                false, "", "",
                false, "", "",
                false, "", "", "",
                false, false, false);
        }

        var binPath = Path.Combine(gamePath, "bin");
        var winhttpPath = Path.Combine(binPath, GameProxyAsset);
        var winmmPath = Path.Combine(binPath, AmdaemonProxyAsset);
        var guiPath = ResolveGuiPath(gamePath, binPath);

        var (winhttpExists, winhttpVer, winhttpBuildId) = InspectBinary(winhttpPath);
        var (winmmExists, winmmVer, winmmBuildId) = InspectBinary(winmmPath);
        var (guiExists, guiVer, guiBuildId) = string.IsNullOrEmpty(guiPath)
            ? (false, "", "")
            : InspectBinary(guiPath);

        var dllConsistent = winhttpExists
                            && winmmExists
                            && !string.IsNullOrEmpty(winhttpBuildId)
                            && string.Equals(winhttpBuildId, winmmBuildId, StringComparison.Ordinal);

        var guiConsistent = guiExists
                            && (!winhttpExists
                                || string.IsNullOrEmpty(winhttpBuildId)
                                || string.IsNullOrEmpty(guiBuildId)
                                || string.Equals(winhttpBuildId, guiBuildId, StringComparison.Ordinal));

        // 缺少 APPLECHU_BUILD_ID 视为 v1 旧版
        var isLegacy = (winhttpExists && string.IsNullOrEmpty(winhttpBuildId))
                       || (winmmExists && string.IsNullOrEmpty(winmmBuildId))
                       || (guiExists && string.IsNullOrEmpty(guiBuildId));

        return new InstalledBinaryStatus(
            binPath,
            winhttpExists,
            winhttpVer,
            winhttpBuildId,
            winmmExists,
            winmmVer,
            winmmBuildId,
            guiExists,
            guiExists ? guiPath : "",
            guiVer,
            guiBuildId,
            dllConsistent,
            guiConsistent,
            isLegacy);
    }

    public static bool IsRemoteNewer(
        string? installedVersion,
        string? installedBuildId,
        string? remoteVersion,
        long? remotePublishedAt = null)
    {
        if (string.IsNullOrWhiteSpace(remoteVersion))
            return false;

        var parsedInstalled = TryParseSemver(installedVersion);
        var parsedRemote = TryParseSemver(remoteVersion);

        if (parsedInstalled == null)
            return true;
        if (parsedRemote == null)
            return false;

        var cmp = parsedRemote.Value.CompareTo(parsedInstalled.Value);
        if (cmp != 0)
            return cmp > 0;

        // 同 semver 按构建时间戳比大小
        if (remotePublishedAt is > 0 && !string.IsNullOrWhiteSpace(installedBuildId))
        {
            var build = ParseBuildId(installedBuildId);
            if (build?.Timestamp is > 0 && (ulong)remotePublishedAt.Value > build.Timestamp.Value + 60)
                return true;
        }

        return false;
    }

    public static ParsedBuildId? ParseBuildId(string raw)
    {
        var trimmed = raw.Trim();
        var plusIdx = trimmed.IndexOf('+');
        if (plusIdx <= 0)
            return null;

        var verStr = trimmed[..plusIdx];
        var rest = trimmed[(plusIdx + 1)..];
        var verParts = verStr.Split('.');
        if (verParts.Length != 3
            || !ulong.TryParse(verParts[0], out _)
            || !ulong.TryParse(verParts[1], out _)
            || !ulong.TryParse(verParts[2], out _))
        {
            return null;
        }

        ulong? timestamp = null;
        string hash;
        var secondPlus = rest.IndexOf('+');
        if (secondPlus >= 0)
        {
            if (!ulong.TryParse(rest[..secondPlus], out var ts))
                return null;
            timestamp = ts;
            hash = rest[(secondPlus + 1)..];
        }
        else
        {
            hash = rest;
        }

        if (hash.Length == 0 || hash.Any(c => c < 0x21 || c > 0x7E))
            return null;

        return new ParsedBuildId(trimmed, verStr, timestamp, hash);
    }

    public static ParsedBuildId? ExtractBuildId(ReadOnlySpan<byte> bytes)
    {
        var offset = 0;
        while (offset + BuildMarkerPrefix.Length <= bytes.Length)
        {
            var rel = bytes[offset..].IndexOf(BuildMarkerPrefix);
            if (rel < 0)
                return null;

            var start = offset + rel + BuildMarkerPrefix.Length;
            var end = Math.Min(start + MaxBuildIdLength, bytes.Length);
            var slice = bytes[start..end];
            var nul = slice.IndexOf((byte)0);
            if (nul > 0)
            {
                var candidate = slice[..nul];
                var valid = true;
                for (var i = 0; i < candidate.Length; i++)
                {
                    var b = candidate[i];
                    if (b < 0x21 || b > 0x7E || b == (byte)'=')
                    {
                        valid = false;
                        break;
                    }
                }
                if (valid)
                {
                    var raw = Encoding.ASCII.GetString(candidate);
                    var parsed = ParseBuildId(raw);
                    if (parsed != null)
                        return parsed;
                }
            }
            offset = start;
        }
        return null;
    }

    private static string ResolveGuiPath(string gamePath, string binPath)
    {
        var inBin = Path.Combine(binPath, ConfigGuiAsset);
        if (File.Exists(inBin))
            return inBin;

        var inRoot = Path.Combine(gamePath, ConfigGuiAsset);
        if (File.Exists(inRoot))
            return inRoot;

        return "";
    }

    private static (bool Exists, string Version, string BuildId) InspectBinary(string path)
    {
        if (!File.Exists(path))
            return (false, "", "");

        var version = "";
        var buildId = "";
        var bytes = SafeReadAllBytes(path);
        if (bytes != null)
        {
            var parsed = ExtractBuildId(bytes);
            if (parsed != null)
            {
                buildId = parsed.Raw;
                version = parsed.Semver;
            }
        }

        if (string.IsNullOrEmpty(version))
            version = ReadFileVersion(path);

        return (true, version, buildId);
    }

    private static (int Major, int Minor, int Patch)? TryParseSemver(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var match = SemverRegex().Match(raw.Trim());
        if (!match.Success)
            return null;

        if (int.TryParse(match.Groups[1].Value, out var major)
            && int.TryParse(match.Groups[2].Value, out var minor)
            && int.TryParse(match.Groups[3].Value, out var patch))
        {
            return (major, minor, patch);
        }

        return null;
    }

    private static byte[]? SafeReadAllBytes(string path)
    {
        try
        {
            return File.ReadAllBytes(path);
        }
        catch
        {
            return null;
        }
    }

    private static string ReadFileVersion(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            var version = info.ProductVersion ?? info.FileVersion;
            return string.IsNullOrWhiteSpace(version) || version == "0.0.0.0" ? "" : version.Trim();
        }
        catch
        {
            return "";
        }
    }

    [GeneratedRegex(@"v?(\d+)\.(\d+)\.(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex SemverRegex();
}
