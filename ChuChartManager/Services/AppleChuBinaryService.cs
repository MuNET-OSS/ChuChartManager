using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ChuChartManager.Services;

public sealed class AppleChuBinaryService
{
    private static readonly byte[] BuildMarkerPrefix = "APPLECHU_BUILD_ID="u8.ToArray();
    private static readonly byte[] ConfigMetaMagic = "APPLECHU_META_V2"u8.ToArray();
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private const uint ConfigMetaVersion = 2;
    private const int ConfigMetaHeaderLength = 56;
    private const int MaxBuildIdLength = 96;
    private const int MaxConfigMetaLength = 4 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public sealed record ParsedBuildId(
        string Raw,
        string Semver,
        ulong? Timestamp,
        string Hash);

    public sealed record InstalledBinaryStatus(
        bool WinhttpInstalled,
        string WinhttpVersion,
        string WinhttpBuildId,
        bool WinmmInstalled,
        string WinmmVersion,
        string WinmmBuildId,
        bool DllConsistent,
        bool HasConfigMeta);

    public sealed record ExtractedMeta(AppleChuConfigMeta Meta, string RawJson);

    public InstalledBinaryStatus InspectInstalled(string gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath))
            return new InstalledBinaryStatus(false, "", "", false, "", "", false, false);

        var binPath = Path.Combine(gamePath, "bin");
        var winhttpPath = Path.Combine(binPath, "winhttp.dll");
        var winmmPath = Path.Combine(binPath, "winmm.dll");

        var winhttpExists = File.Exists(winhttpPath);
        var winmmExists = File.Exists(winmmPath);

        string winhttpVersion = "";
        string winhttpBuildId = "";
        bool hasConfigMeta = false;
        if (winhttpExists)
        {
            var bytes = SafeReadAllBytes(winhttpPath);
            if (bytes != null)
            {
                var parsed = ExtractBuildId(bytes);
                if (parsed != null)
                {
                    winhttpBuildId = parsed.Raw;
                    winhttpVersion = parsed.Semver;
                }
                hasConfigMeta = TryExtractConfigMeta(bytes, out _);
            }
            if (string.IsNullOrEmpty(winhttpVersion))
                winhttpVersion = ReadFileVersion(winhttpPath);
        }

        string winmmVersion = "";
        string winmmBuildId = "";
        if (winmmExists)
        {
            var bytes = SafeReadAllBytes(winmmPath);
            if (bytes != null)
            {
                var parsed = ExtractBuildId(bytes);
                if (parsed != null)
                {
                    winmmBuildId = parsed.Raw;
                    winmmVersion = parsed.Semver;
                }
            }
            if (string.IsNullOrEmpty(winmmVersion))
                winmmVersion = ReadFileVersion(winmmPath);
        }

        var consistent = winhttpExists
                         && winmmExists
                         && !string.IsNullOrEmpty(winhttpBuildId)
                         && string.Equals(winhttpBuildId, winmmBuildId, StringComparison.Ordinal);

        return new InstalledBinaryStatus(
            winhttpExists,
            winhttpVersion,
            winhttpBuildId,
            winmmExists,
            winmmVersion,
            winmmBuildId,
            consistent,
            hasConfigMeta);
    }

    public ExtractedMeta ReadInstalledConfigMeta(string gamePath)
    {
        var path = Path.Combine(gamePath, "bin", "winhttp.dll");
        if (!File.Exists(path))
            throw new FileNotFoundException("未找到 AppleChu winhttp.dll", path);

        var bytes = File.ReadAllBytes(path);
        if (!TryExtractConfigMeta(bytes, out var meta) || meta == null)
            throw new InvalidDataException("当前安装的 winhttp.dll 未包含 AppleChu v2 配置元数据，请更新或重新安装 AppleChu");
        return meta;
    }

    public ParsedBuildId? ExtractBuildId(ReadOnlySpan<byte> bytes)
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

    public bool TryExtractConfigMeta(ReadOnlySpan<byte> bytes, out ExtractedMeta? result)
    {
        result = null;
        var offset = 0;
        while (offset + ConfigMetaHeaderLength <= bytes.Length)
        {
            var rel = bytes[offset..].IndexOf(ConfigMetaMagic);
            if (rel < 0)
                return false;

            var start = offset + rel;
            if (start + ConfigMetaHeaderLength > bytes.Length)
                return false;

            var header = bytes.Slice(start, ConfigMetaHeaderLength);
            var version = BinaryPrimitives.ReadUInt32LittleEndian(header[16..20]);
            var payloadLen = BinaryPrimitives.ReadUInt32LittleEndian(header[20..24]);
            if (version == ConfigMetaVersion && payloadLen is > 0 and <= MaxConfigMetaLength)
            {
                var payloadStart = start + ConfigMetaHeaderLength;
                if ((long)payloadStart + payloadLen <= bytes.Length)
                {
                    var payload = bytes.Slice(payloadStart, (int)payloadLen);
                    var expectedHash = header[24..56];
                    var actualHash = SHA256.HashData(payload);
                    if (CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
                    {
                        try
                        {
                            var json = StrictUtf8.GetString(payload);
                            var meta = JsonSerializer.Deserialize<AppleChuConfigMeta>(json, JsonOptions);
                            if (meta != null && meta.SchemaVersion == 2 && meta.Sections.Count > 0)
                            {
                                result = new ExtractedMeta(meta, json);
                                return true;
                            }
                        }
                        catch
                        {
                            // 魔数可能在随机字节中巧合碰撞，校验失败后继续向后扫描
                        }
                    }
                }
            }
            offset = start + ConfigMetaMagic.Length;
        }
        return false;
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
}

public sealed record AppleChuLocalizedText(
    [property: JsonPropertyName("zh")] string Zh,
    [property: JsonPropertyName("en")] string En);

public sealed record AppleChuCondition(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("equals")] JsonElement EqualsValue);

public sealed record AppleChuMetaOption(
    [property: JsonPropertyName("value")] string Value,
    [property: JsonPropertyName("label")] AppleChuLocalizedText Label);

public sealed record AppleChuMetaEntry(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("optional")] bool Optional,
    [property: JsonPropertyName("alwaysEmit")] bool AlwaysEmit,
    [property: JsonPropertyName("default")] JsonElement Default,
    [property: JsonPropertyName("initialValue")] JsonElement? InitialValue,
    [property: JsonPropertyName("example")] JsonElement? Example,
    [property: JsonPropertyName("enableDefault")] JsonElement? EnableDefault,
    [property: JsonPropertyName("min")] long? Min,
    [property: JsonPropertyName("max")] long? Max,
    [property: JsonPropertyName("widget")] string? Widget,
    [property: JsonPropertyName("unit")] AppleChuLocalizedText? Unit,
    [property: JsonPropertyName("validation")] string? Validation,
    [property: JsonPropertyName("derivedRule")] string? DerivedRule,
    [property: JsonPropertyName("requiredWhen")] AppleChuCondition? RequiredWhen,
    [property: JsonPropertyName("enabledWhen")] AppleChuCondition? EnabledWhen,
    [property: JsonPropertyName("comment")] string? Comment,
    [property: JsonPropertyName("commentBefore")] string? CommentBefore,
    [property: JsonPropertyName("label")] AppleChuLocalizedText? Label,
    [property: JsonPropertyName("description")] AppleChuLocalizedText? Description,
    [property: JsonPropertyName("placeholder")] AppleChuLocalizedText? Placeholder,
    [property: JsonPropertyName("options")] List<AppleChuMetaOption>? Options);

public sealed record AppleChuMetaSection(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("comment")] string Comment,
    [property: JsonPropertyName("subtable")] bool Subtable,
    [property: JsonPropertyName("entries")] List<AppleChuMetaEntry> Entries);

public sealed record AppleChuMetaCard(
    [property: JsonPropertyName("title")] AppleChuLocalizedText? Title,
    [property: JsonPropertyName("collapsible")] bool Collapsible,
    [property: JsonPropertyName("section")] string? Section,
    [property: JsonPropertyName("fields")] List<string>? Fields);

public sealed record AppleChuMetaPage(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("label")] AppleChuLocalizedText Label,
    [property: JsonPropertyName("cards")] List<AppleChuMetaCard> Cards);

public sealed record AppleChuConfigMeta(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("configVersion")] int ConfigVersion,
    [property: JsonPropertyName("exampleKeychip")] string ExampleKeychip,
    [property: JsonPropertyName("header")] string Header,
    [property: JsonPropertyName("sections")] List<AppleChuMetaSection> Sections,
    [property: JsonPropertyName("pages")] List<AppleChuMetaPage> Pages);
