using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tomlyn;
using Tomlyn.Model;

namespace ChuChartManager.Services;

public sealed class AppleChuConfigService
{
    private const string ConfigFileName = "AppleChu.toml";
    private const string SegatoolsFileName = "segatools.ini";

    public sealed record ConfigDiagnostic(
        [property: JsonPropertyName("level")] string Level,
        [property: JsonPropertyName("message")] string Message,
        [property: JsonPropertyName("field")] string? Field = null);

    public sealed record ConfigState(
        [property: JsonPropertyName("values")] Dictionary<string, object?> Values,
        [property: JsonPropertyName("explicit")] List<string> Explicit,
        [property: JsonPropertyName("derived")] Dictionary<string, object?> Derived,
        [property: JsonPropertyName("diagnostics")] List<ConfigDiagnostic> Diagnostics,
        [property: JsonPropertyName("valid")] bool Valid,
        [property: JsonPropertyName("migratedFromV1")] bool MigratedFromV1,
        [property: JsonPropertyName("migratedFromSegatools")] bool MigratedFromSegatools,
        [property: JsonPropertyName("createdNew")] bool CreatedNew,
        [property: JsonPropertyName("effectiveAimedb")] string EffectiveAimedb,
        [property: JsonPropertyName("effectiveAimePath")] string EffectiveAimePath);

    public sealed record SaveResult(
        [property: JsonPropertyName("state")] ConfigState State,
        [property: JsonPropertyName("backupPath")] string? BackupPath,
        [property: JsonPropertyName("segatoolsBackupDir")] string? SegatoolsBackupDir);

    private sealed class UnknownEntries
    {
        public List<(string Key, object Value)> TopLevel { get; } = [];
        public Dictionary<string, List<(string Key, object Value)>> Sections { get; } = new(StringComparer.Ordinal);
        public List<string> PreservedTopLevel { get; } = [];
        public Dictionary<string, List<string>> PreservedSections { get; } = new(StringComparer.Ordinal);
        public List<(string Section, List<string> Lines)> PreservedExtraSections { get; } = [];
    }

    private sealed class LoadedDocument
    {
        public Dictionary<string, object?> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Explicit { get; } = new(StringComparer.OrdinalIgnoreCase);
        public UnknownEntries Unknown { get; } = new();
        public List<ConfigDiagnostic> Diagnostics { get; } = [];
        public bool MigratedFromV1 { get; set; }
        public bool MigratedFromSegatools { get; set; }
        public bool CreatedNew { get; set; }
        public string? OriginalText { get; set; }
    }

    private readonly object writeLock = new();

    public ConfigState Load(string gamePath, AppleChuConfigMeta meta)
    {
        var doc = LoadInternal(gamePath, meta);
        return BuildState(doc, meta);
    }

    public ConfigState ValidatePayload(
        AppleChuConfigMeta meta,
        IReadOnlyDictionary<string, object?> requestedValues)
    {
        var doc = new LoadedDocument();
        InitializeDefaults(doc, meta, useInitialPreset: false);
        ApplyRequestedValues(doc, meta, requestedValues);
        SyncExplicitFlags(doc, meta);
        ValidateDocument(doc, meta);
        return BuildState(doc, meta);
    }

    public void WriteInitialIfMissing(string gamePath, AppleChuConfigMeta meta)
    {
        var binDir = Path.Combine(gamePath, "bin");
        var configPath = Path.Combine(binDir, ConfigFileName);
        var segatoolsPath = FindChildCaseInsensitive(binDir, SegatoolsFileName);
        lock (writeLock)
        {
            if (File.Exists(configPath) || segatoolsPath != null)
                return;

            var doc = CreateInitialDocument(meta);
            var rendered = RenderToml(doc, meta);
            WriteAtomically(configPath, rendered);
        }
    }

    public SaveResult Save(
        string gamePath,
        AppleChuConfigMeta meta,
        IReadOnlyDictionary<string, object?> requestedValues,
        bool allowSegatoolsBackup = true)
    {
        lock (writeLock)
        {
            var binDir = Path.Combine(gamePath, "bin");
            var configPath = Path.Combine(binDir, ConfigFileName);

            var existing = LoadInternal(gamePath, meta);
            var doc = new LoadedDocument
            {
                MigratedFromV1 = existing.MigratedFromV1,
                MigratedFromSegatools = existing.MigratedFromSegatools,
                CreatedNew = existing.CreatedNew,
                OriginalText = existing.OriginalText,
            };
            CopyUnknownEntries(existing.Unknown, doc.Unknown);
            InitializeDefaults(doc, meta, useInitialPreset: false);

            // 保留磁盘已有子表配置，避免前端未下发未展开子表时被覆盖
            foreach (var (path, val) in existing.Values)
                doc.Values[path] = val;
            foreach (var exp in existing.Explicit)
                doc.Explicit.Add(exp);

            ApplyRequestedValues(doc, meta, requestedValues);
            SyncExplicitFlags(doc, meta);
            ValidateDocument(doc, meta);

            var errors = doc.Diagnostics.Where(d => d.Level == "error").ToList();
            if (errors.Count > 0)
                throw new ArgumentException(string.Join("；", errors.Select(e => e.Message)));

            string? v1BackupPath = null;
            if (doc.MigratedFromV1 && doc.OriginalText != null)
                v1BackupPath = BackupV1File(binDir, doc.OriginalText);

            var rendered = RenderToml(doc, meta);
            _ = ParseTomlDocument(rendered, "生成的 AppleChu.toml");
            WriteAtomically(configPath, rendered);

            string? segatoolsBackupDir = null;
            if (allowSegatoolsBackup && doc.MigratedFromSegatools)
                segatoolsBackupDir = BackupSegatoolsFiles(binDir);

            var reloaded = LoadInternal(gamePath, meta);
            return new SaveResult(BuildState(reloaded, meta), v1BackupPath, segatoolsBackupDir);
        }
    }

    private static LoadedDocument LoadInternal(string gamePath, AppleChuConfigMeta meta)
    {
        var binDir = Path.Combine(gamePath, "bin");
        var configPath = Path.Combine(binDir, ConfigFileName);

        if (!File.Exists(configPath))
        {
            var segatoolsPath = FindChildCaseInsensitive(binDir, SegatoolsFileName);
            if (segatoolsPath != null)
            {
                var doc = MigrateSegatoolsFile(segatoolsPath, meta);
                ValidateDocument(doc, meta);
                return doc;
            }

            var initial = CreateInitialDocument(meta);
            ValidateDocument(initial, meta);
            return initial;
        }

        string source;
        try
        {
            source = File.ReadAllText(configPath, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            var errDoc = CreateErrorDocument(meta, $"无法读取 {ConfigFileName}: {ex.Message}");
            return errDoc;
        }

        var cleaned = source.StartsWith('\uFEFF') ? source[1..] : source;
        TomlTable root;
        try
        {
            root = ParseTomlDocument(cleaned, ConfigFileName);
        }
        catch (Exception ex)
        {
            return CreateErrorDocument(meta, $"TOML 语法解析失败: {ex.Message}");
        }

        return ParseFromTomlTable(root, source, meta);
    }

    private static LoadedDocument CreateInitialDocument(AppleChuConfigMeta meta)
    {
        var doc = new LoadedDocument { CreatedNew = true };
        InitializeDefaults(doc, meta, useInitialPreset: true);
        return doc;
    }

    private static LoadedDocument CreateErrorDocument(AppleChuConfigMeta meta, string message)
    {
        var doc = new LoadedDocument();
        InitializeDefaults(doc, meta, useInitialPreset: false);
        doc.Diagnostics.Add(new ConfigDiagnostic("error", message));
        return doc;
    }

    private static void InitializeDefaults(LoadedDocument doc, AppleChuConfigMeta meta, bool useInitialPreset)
    {
        foreach (var section in meta.Sections)
        {
            foreach (var entry in section.Entries)
            {
                var path = $"{section.Id}.{entry.Key}";
                var defaultValue = ReadJsonElementValue(entry.Default, entry);
                if (useInitialPreset && entry.InitialValue.HasValue
                    && entry.InitialValue.Value.ValueKind != JsonValueKind.Null)
                {
                    doc.Values[path] = ReadJsonElementValue(entry.InitialValue.Value, entry);
                    doc.Explicit.Add(path);
                }
                else
                {
                    doc.Values[path] = defaultValue;
                }

                if (entry.AlwaysEmit)
                    doc.Explicit.Add(path);
            }
        }
    }

    private static LoadedDocument ParseFromTomlTable(TomlTable root, string originalText, AppleChuConfigMeta meta)
    {
        if (!TryDetectVersion(root, out var version, out var versionError))
            return CreateErrorDocument(meta, versionError!);

        if (version.HasValue && version.Value > meta.ConfigVersion)
        {
            return CreateErrorDocument(
                meta,
                $"ConfigVersion = {version.Value} 高于当前 AppleChu 支持的版本 {meta.ConfigVersion}，请更新 AppleChu");
        }

        if (version.HasValue && version.Value <= 0)
        {
            return CreateErrorDocument(
                meta,
                $"无效的 ConfigVersion = {version.Value}，仅支持 1 或 {meta.ConfigVersion}");
        }

        LoadedDocument doc;
        if (version == meta.ConfigVersion)
        {
            doc = ParseV2Table(root, meta);
            doc.OriginalText = originalText;
        }
        else
        {
            doc = MigrateV1Table(root, meta);
            doc.MigratedFromV1 = true;
            doc.OriginalText = originalText;
        }

        ExtractPreservedUnknownLines(originalText, doc.Unknown);
        ValidateDocument(doc, meta);
        return doc;
    }

    private static LoadedDocument ParseV2Table(TomlTable root, AppleChuConfigMeta meta)
    {
        var doc = new LoadedDocument();
        InitializeDefaults(doc, meta, useInitialPreset: false);
        DetectDuplicateKeys(root, "顶层", doc.Diagnostics);

        var topSectionNames = meta.Sections
            .Where(s => !s.Id.Contains('.'))
            .Select(s => s.Id)
            .ToList();

        foreach (var (key, value) in root)
        {
            if (KeysEqual(key, "ConfigVersion") || KeysEqual(key, "Version"))
                continue;
            if (value is TomlTable && topSectionNames.Any(s => KeysEqual(key, s)))
                continue;

            if (value is TomlTable unknownTable)
            {
                doc.Diagnostics.Add(new ConfigDiagnostic("warning", $"未识别的配置段 [{key}]，已作为注释保留"));
                var list = GetOrCreateUnknownSection(doc.Unknown, key);
                foreach (var (subK, subV) in unknownTable)
                    list.Add((subK, subV));
            }
            else
            {
                doc.Diagnostics.Add(new ConfigDiagnostic("warning", $"未识别的顶层配置项 {key}，已作为注释保留"));
                doc.Unknown.TopLevel.Add((key, value));
            }
        }

        var subtablesByParent = meta.Sections
            .Where(s => s.Id.Contains('.'))
            .GroupBy(s => s.Id[..s.Id.IndexOf('.')], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.Select(s => s.Id[(s.Id.IndexOf('.') + 1)..]).ToList(),
                StringComparer.OrdinalIgnoreCase);

        foreach (var section in meta.Sections)
        {
            var table = FindSectionTable(root, section.Id);
            if (table == null)
                continue;

            DetectDuplicateKeys(table, section.Id, doc.Diagnostics);
            subtablesByParent.TryGetValue(section.Id, out var allowedSubtables);

            foreach (var entry in section.Entries)
            {
                if (!TryFindKey(table, entry.Key, out var rawVal))
                    continue;

                var path = $"{section.Id}.{entry.Key}";
                doc.Explicit.Add(path);
                if (TryParseEntryValue(entry, rawVal, section.Id, out var parsed, out var errMsg))
                {
                    doc.Values[path] = parsed;
                }
                else if (errMsg != null)
                {
                    doc.Diagnostics.Add(new ConfigDiagnostic("error", errMsg, path));
                }
            }

            foreach (var (rawKey, rawValue) in table)
            {
                if (section.Entries.Any(e => KeysEqual(rawKey, e.Key)))
                    continue;
                if (rawValue is TomlTable && allowedSubtables != null
                    && allowedSubtables.Any(sub => KeysEqual(rawKey, sub)))
                    continue;

                doc.Diagnostics.Add(new ConfigDiagnostic(
                    "warning",
                    $"未识别的配置项 [{section.Id}] {rawKey}，已作为注释保留"));
                GetOrCreateUnknownSection(doc.Unknown, section.Id).Add((rawKey, rawValue));
            }
        }

        return doc;
    }

    private static void ApplyRequestedValues(
        LoadedDocument doc,
        AppleChuConfigMeta meta,
        IReadOnlyDictionary<string, object?> requested)
    {
        var entriesByPath = BuildEntryMap(meta);

        foreach (var (rawPath, rawValue) in requested)
        {
            if (!entriesByPath.TryGetValue(rawPath, out var pair))
                continue;

            var (section, entry) = pair;
            var canonicalPath = $"{section.Id}.{entry.Key}";
            var unwrapped = UnwrapJson(rawValue);

            if (unwrapped == null)
            {
                if (entry.Optional)
                {
                    doc.Values[canonicalPath] = null;
                }
                else
                {
                    doc.Values[canonicalPath] = ReadJsonElementValue(entry.Default, entry);
                }
                continue;
            }

            if (TryParseEntryValue(entry, unwrapped, section.Id, out var parsed, out var errMsg))
            {
                doc.Values[canonicalPath] = parsed;
            }
            else
            {
                doc.Values[canonicalPath] = unwrapped;
                if (errMsg != null)
                    doc.Diagnostics.Add(new ConfigDiagnostic("error", errMsg, canonicalPath));
            }
        }
    }

    private static void SyncExplicitFlags(LoadedDocument doc, AppleChuConfigMeta meta)
    {
        foreach (var section in meta.Sections)
        {
            foreach (var entry in section.Entries)
            {
                var path = $"{section.Id}.{entry.Key}";
                if (entry.AlwaysEmit)
                {
                    doc.Explicit.Add(path);
                    continue;
                }

                doc.Values.TryGetValue(path, out var current);
                if (entry.Optional)
                {
                    if (current != null)
                        doc.Explicit.Add(path);
                    else
                        doc.Explicit.Remove(path);
                }
                else
                {
                    var defVal = ReadJsonElementValue(entry.Default, entry);
                    if (!ValuesEqual(current, defVal))
                        doc.Explicit.Add(path);
                    else
                        doc.Explicit.Remove(path);
                }
            }
        }
    }

    private static void ValidateDocument(LoadedDocument doc, AppleChuConfigMeta meta)
    {
        var existingErrors = new HashSet<string>(
            doc.Diagnostics.Where(d => d.Level == "error").Select(d => d.Message),
            StringComparer.Ordinal);

        void AddError(string msg, string? field)
        {
            if (existingErrors.Add(msg))
                doc.Diagnostics.Add(new ConfigDiagnostic("error", msg, field));
        }

        foreach (var section in meta.Sections)
        {
            foreach (var entry in section.Entries)
            {
                var path = $"{section.Id}.{entry.Key}";
                doc.Values.TryGetValue(path, out var value);

                if (entry.RequiredWhen != null && EvaluateCondition(entry.RequiredWhen, doc.Values))
                {
                    var text = value as string;
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        AddError(
                            $"[{section.Id}] {entry.Key} 在当前模式下为必填项",
                            path);
                    }
                }

                if (value == null)
                    continue;

                if (entry.Type == "int")
                {
                    if (!TryToLong(value, out var intVal))
                    {
                        AddError($"[{section.Id}] {entry.Key} 必须是整数", path);
                    }
                    else
                    {
                        if (entry.Min.HasValue && intVal < entry.Min.Value)
                            AddError($"[{section.Id}] {entry.Key} = {intVal} 无效，不能小于 {entry.Min.Value}", path);
                        if (entry.Max.HasValue && intVal > entry.Max.Value)
                            AddError($"[{section.Id}] {entry.Key} = {intVal} 无效，不能大于 {entry.Max.Value}", path);
                    }
                }
                else if (entry.Type == "enum" && entry.Options != null)
                {
                    if (value is not string s || !entry.Options.Any(o => string.Equals(o.Value, s, StringComparison.OrdinalIgnoreCase)))
                        AddError($"[{section.Id}] {entry.Key} 取值无效", path);
                }
                else if (entry.Type == "aime_mode")
                {
                    string? err = null;
                    if (value is not string s || !TryNormalizeAimeMode(s, out _, out err))
                        AddError($"[{section.Id}] {err ?? "Aime 格式无效"}", path);
                }
                else if (entry.Type == "controller_mode")
                {
                    string? err = null;
                    if (value is not string s || !TryNormalizeControllerMode(s, out _, out err))
                        AddError($"[{section.Id}] {err ?? "Controller 格式无效"}", path);
                }
                else if (entry.Type == "vk")
                {
                    if (!TryParseVirtualKey(value, out _))
                        AddError($"[{section.Id}] {entry.Key} 键位无效，请填写键名（如 \"Home\"、\"F1\"）或虚拟键码（如 \"0x70\"）", path);
                }

                if (string.Equals(entry.Validation, "keychip", StringComparison.OrdinalIgnoreCase))
                {
                    var keychipEnabled = GetBool(doc.Values, "Advanced.Keychip.Enable", true);
                    if (keychipEnabled)
                    {
                        var kc = value as string ?? "";
                        if (string.IsNullOrWhiteSpace(kc))
                        {
                            AddError(
                                $"[Server] Keychip 未填写，请填写 16 位狗号（格式：XXXX-YYYYYYYYYYY，例如 {meta.ExampleKeychip}）",
                                path);
                        }
                        else if (!IsValidKeychip(kc))
                        {
                            AddError(
                                $"[Server] Keychip = \"{kc}\" 格式无效，应为 16 位 XXXX-YYYYYYYYYYY（仅限大写字母与数字，例如 {meta.ExampleKeychip}）",
                                path);
                        }
                    }
                }
                else if (string.Equals(entry.Validation, "pcbid_serial", StringComparison.OrdinalIgnoreCase))
                {
                    var pcbidEnabled = GetBool(doc.Values, "Advanced.Pcbid", true);
                    if (pcbidEnabled)
                    {
                        var serial = value as string ?? "";
                        if (serial.Length != 15 || !serial.All(char.IsAscii))
                        {
                            AddError(
                                $"[Advanced] PcbidSerial = \"{serial}\" 无效，必须是恰好 15 位 ASCII 字符",
                                path);
                        }
                    }
                }
            }
        }
    }

    private static ConfigState BuildState(LoadedDocument doc, AppleChuConfigMeta meta)
    {
        var derived = ComputeDerivedValues(doc.Values, meta);
        var defaultHost = GetString(doc.Values, "Server.Default", "play.mumur.net");
        var aimedb = GetString(doc.Values, "Server.Aimedb", "");
        var effectiveAimedb = string.IsNullOrWhiteSpace(aimedb) ? defaultHost : aimedb;

        var aimeMode = GetString(doc.Values, "Cabinet.Aime", "com");
        var defaultAimePath = GetString(doc.Values, "Advanced.Hardware.AimePath", @"DEVICE\aime.txt");
        var effectiveAimePath = aimeMode.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
            ? aimeMode
            : defaultAimePath;

        var valid = doc.Diagnostics.All(d => d.Level != "error");
        return new ConfigState(
            new Dictionary<string, object?>(doc.Values, StringComparer.Ordinal),
            doc.Explicit.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            derived,
            doc.Diagnostics,
            valid,
            doc.MigratedFromV1,
            doc.MigratedFromSegatools,
            doc.CreatedNew,
            effectiveAimedb,
            effectiveAimePath);
    }

    private static Dictionary<string, object?> ComputeDerivedValues(
        IReadOnlyDictionary<string, object?> values,
        AppleChuConfigMeta meta)
    {
        var derived = new Dictionary<string, object?>(StringComparer.Ordinal);
        var controller = GetString(values, "Cabinet.Controller", "keyboard");
        var mode = GetString(values, "Cabinet.Mode", "SP");
        var notNative = !string.Equals(controller, "native", StringComparison.OrdinalIgnoreCase);
        var isSp = string.Equals(mode, "SP", StringComparison.OrdinalIgnoreCase);

        bool EffectiveBool(string path, bool fallback)
        {
            if (values.TryGetValue(path, out var v) && v is bool b)
                return b;
            return fallback;
        }

        foreach (var section in meta.Sections)
        {
            foreach (var entry in section.Entries)
            {
                if (string.IsNullOrEmpty(entry.DerivedRule))
                    continue;
                var path = $"{section.Id}.{entry.Key}";
                var autoVal = entry.DerivedRule switch
                {
                    "controller_not_native" => notNative,
                    "sp_and_controller_not_native" => isSp && notNative,
                    "led15093_or_slider" => EffectiveBool("Advanced.Led15093", notNative)
                                            || EffectiveBool("Advanced.Slider", notNative),
                    _ => notNative,
                };
                derived[path] = autoVal;
            }
        }

        return derived;
    }

    private static string RenderToml(LoadedDocument doc, AppleChuConfigMeta meta)
    {
        var derived = ComputeDerivedValues(doc.Values, meta);
        var sb = new StringBuilder(4096);
        sb.Append(meta.Header.Replace("\r\n", "\n"));
        sb.Append('\n');
        sb.Append("ConfigVersion = ").Append(meta.ConfigVersion).Append('\n');

        foreach (var (k, v) in doc.Unknown.TopLevel)
            sb.Append("#~ ").Append(FormatTomlKey(k)).Append(" = ").Append(FormatTomlRawValue(v)).Append('\n');
        foreach (var line in doc.Unknown.PreservedTopLevel)
            sb.Append(line).Append('\n');

        var knownSections = new HashSet<string>(meta.Sections.Select(s => s.Id), StringComparer.Ordinal);

        foreach (var section in meta.Sections)
        {
            if (section.Subtable)
            {
                var prefix = section.Id + ".";
                var hasAnyExplicit = doc.Explicit.Any(e => e.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                var hasUnknown = doc.Unknown.Sections.ContainsKey(section.Id)
                                 || doc.Unknown.PreservedSections.ContainsKey(section.Id);
                if (!hasAnyExplicit && !hasUnknown)
                    continue;
            }

            sb.Append("\n## ").Append(section.Comment).Append('\n');
            sb.Append('[').Append(section.Id).Append("]\n");

            foreach (var entry in section.Entries)
            {
                var path = $"{section.Id}.{entry.Key}";
                AppendCommentLines(sb, entry.CommentBefore);
                AppendCommentLines(sb, entry.Comment);

                doc.Values.TryGetValue(path, out var val);
                if (entry.AlwaysEmit)
                {
                    sb.Append(entry.Key).Append(" = ").Append(FormatEntryTomlLiteral(entry, val)).Append('\n');
                }
                else if (entry.Optional)
                {
                    if (val != null)
                    {
                        sb.Append(entry.Key).Append(" = ").Append(FormatEntryTomlLiteral(entry, val)).Append('\n');
                    }
                    else
                    {
                        object? shown = null;
                        if (entry.Type == "bool" && derived.TryGetValue(path, out var dVal))
                            shown = dVal;
                        else if (entry.Example.HasValue)
                            shown = ReadJsonElementValue(entry.Example.Value, entry);
                        else
                            shown = "";
                        sb.Append('#').Append(entry.Key).Append(" = ")
                            .Append(FormatEntryTomlLiteral(entry, shown)).Append('\n');
                    }
                }
                else
                {
                    var active = doc.Explicit.Contains(path);
                    if (!active)
                        sb.Append('#');
                    sb.Append(entry.Key).Append(" = ").Append(FormatEntryTomlLiteral(entry, val)).Append('\n');
                }
            }

            AppendUnknownForSection(sb, doc.Unknown, section.Id);
        }

        foreach (var (name, entries) in doc.Unknown.Sections)
        {
            if (knownSections.Contains(name))
                continue;
            var header = FormatSectionHeader(name);
            sb.Append("\n## 未识别的配置段（已保留为注释）\n#[").Append(header).Append("]\n");
            foreach (var (k, v) in entries)
                sb.Append("#~ ").Append(FormatTomlKey(k)).Append(" = ").Append(FormatTomlRawValue(v)).Append('\n');

            var emitted = new HashSet<string>(StringComparer.Ordinal);
            var preserved = new List<string>();
            if (doc.Unknown.PreservedSections.TryGetValue(name, out var sLines))
                preserved.AddRange(sLines);
            foreach (var (extraName, extraLines) in doc.Unknown.PreservedExtraSections)
            {
                if (string.Equals(extraName, name, StringComparison.Ordinal))
                    preserved.AddRange(extraLines);
            }

            foreach (var line in preserved)
            {
                var keyPart = ExtractPreservedKey(line);
                var dup = keyPart != null && entries.Any(e =>
                    string.Equals(keyPart, FormatTomlKey(e.Key), StringComparison.Ordinal)
                    || string.Equals(keyPart, e.Key, StringComparison.Ordinal));
                if (!dup && emitted.Add(line))
                    sb.Append(line).Append('\n');
            }
        }

        foreach (var (name, lines) in doc.Unknown.PreservedExtraSections)
        {
            if (knownSections.Contains(name) || doc.Unknown.Sections.ContainsKey(name))
                continue;
            var header = FormatSectionHeader(name);
            sb.Append("\n## 未识别的配置段（已保留为注释）\n#[").Append(header).Append("]\n");
            foreach (var line in lines)
                sb.Append(line).Append('\n');
        }

        return sb.ToString();
    }

    private static void AppendCommentLines(StringBuilder sb, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0)
                sb.Append("## ").Append(trimmed).Append('\n');
        }
    }

    private static void AppendUnknownForSection(StringBuilder sb, UnknownEntries unknown, string section)
    {
        if (unknown.Sections.TryGetValue(section, out var entries))
        {
            foreach (var (k, v) in entries)
                sb.Append("#~ ").Append(FormatTomlKey(k)).Append(" = ").Append(FormatTomlRawValue(v)).Append('\n');
        }
        if (unknown.PreservedSections.TryGetValue(section, out var lines))
        {
            foreach (var line in lines)
                sb.Append(line).Append('\n');
        }
    }

    private static string FormatEntryTomlLiteral(AppleChuMetaEntry entry, object? value)
    {
        return entry.Type switch
        {
            "bool" => value is true ? "true" : "false",
            "int" => TryToLong(value, out var n) ? n.ToString(CultureInfo.InvariantCulture) : "0",
            "vk" => value is string vkStr && TryParseVirtualKey(vkStr, out var code)
                ? FormatTomlString(FormatVirtualKey(code))
                : TryParseVirtualKey(value, out var code2)
                    ? FormatTomlString(FormatVirtualKey(code2))
                    : FormatTomlString(value?.ToString() ?? ""),
            "string_array" => FormatStringArray(value),
            _ => FormatTomlString(value?.ToString() ?? ""),
        };
    }

    private static string FormatStringArray(object? value)
    {
        if (value is IEnumerable<object?> items && value is not string)
        {
            var parts = items.Select(item => FormatTomlString(item?.ToString() ?? ""));
            return $"[{string.Join(", ", parts)}]";
        }
        if (value is IEnumerable<string> strings)
            return $"[{string.Join(", ", strings.Select(FormatTomlString))}]";
        return "[]";
    }

    private static string FormatTomlString(string value)
    {
        if (value.Contains('\\') && !value.Contains('\'') && !value.Contains('\n') && !value.Contains('\r'))
            return $"'{value}'";

        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\b': sb.Append("\\b"); break;
                case '\t': sb.Append("\\t"); break;
                case '\n': sb.Append("\\n"); break;
                case '\f': sb.Append("\\f"); break;
                case '\r': sb.Append("\\r"); break;
                case < '\u0020': sb.Append($"\\u{(int)c:X4}"); break;
                case '\u007f': sb.Append("\\u007F"); break;
                default: sb.Append(c); break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    private static string FormatTomlKey(string key)
    {
        if (key.Length > 0 && key.All(c => char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-'))
            return key;
        return FormatTomlString(key);
    }

    private static string FormatSectionHeader(string name) =>
        string.Join(".", name.Split('.').Select(FormatTomlKey));

    private static string FormatTomlRawValue(object value) => value switch
    {
        bool b => b ? "true" : "false",
        string s => FormatTomlString(s),
        byte or sbyte or short or ushort or int or uint or long or ulong =>
            Convert.ToString(value, CultureInfo.InvariantCulture) ?? "0",
        float or double or decimal => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "0",
        TomlArray arr => $"[{string.Join(", ", arr.Select(v => v == null ? "\"\"" : FormatTomlRawValue(v)))}]",
        _ => FormatTomlString(value.ToString() ?? ""),
    };

    private static bool TryParseEntryValue(
        AppleChuMetaEntry entry,
        object? raw,
        string sectionId,
        out object? parsed,
        out string? error)
    {
        parsed = null;
        error = null;
        switch (entry.Type)
        {
            case "bool":
                if (raw is bool b)
                {
                    parsed = b;
                    return true;
                }
                error = $"[{sectionId}] {entry.Key} 类型或格式无效，期望：布尔值 (true/false)";
                return false;

            case "string":
                if (raw is string s)
                {
                    if (entry.Optional)
                    {
                        var trimmed = s.Trim();
                        parsed = trimmed.Length == 0 ? null : s;
                    }
                    else
                    {
                        parsed = s;
                    }
                    return true;
                }
                error = $"[{sectionId}] {entry.Key} 类型或格式无效，期望：字符串";
                return false;

            case "enum":
                if (raw is string es && entry.Options != null)
                {
                    var match = entry.Options.FirstOrDefault(o =>
                        string.Equals(o.Value, es.Trim(), StringComparison.OrdinalIgnoreCase));
                    if (match != null)
                    {
                        parsed = match.Value;
                        return true;
                    }
                }
                error = $"[{sectionId}] {entry.Key} 类型或格式无效";
                return false;

            case "aime_mode":
                if (raw is string aimeStr)
                {
                    if (TryNormalizeAimeMode(aimeStr, out var norm, out var aimeErr))
                    {
                        parsed = norm;
                        return true;
                    }
                    error = $"[{sectionId}] {aimeErr}";
                    return false;
                }
                error = $"[{sectionId}] {entry.Key} 类型或格式无效，期望：字符串 (\"com\" / \"com<数字>\" / \"file\" / \"*.txt\" / \"*.dll\")";
                return false;

            case "controller_mode":
                if (raw is string ctrlStr)
                {
                    if (TryNormalizeControllerMode(ctrlStr, out var norm, out var ctrlErr))
                    {
                        parsed = norm;
                        return true;
                    }
                    error = $"[{sectionId}] {ctrlErr}";
                    return false;
                }
                error = $"[{sectionId}] {entry.Key} 类型或格式无效，期望：字符串 (\"keyboard\" / \"native\" / \"split\" / \"*.dll\")";
                return false;

            case "int":
                if (TryToLong(raw, out var n))
                {
                    parsed = n;
                    return true;
                }
                error = $"[{sectionId}] {entry.Key} 类型或格式无效，期望：整数";
                return false;

            case "vk":
                if (entry.Optional && raw is string optVk && string.IsNullOrWhiteSpace(optVk))
                {
                    parsed = null;
                    return true;
                }
                if (TryParseVirtualKey(raw, out var code))
                {
                    parsed = FormatVirtualKey(code);
                    return true;
                }
                error = $"[{sectionId}] {entry.Key} 类型或格式无效，期望：键名（如 \"Home\"、\"F1\"）或虚拟键码（如 \"0x70\"）";
                return false;

            case "string_array":
                if (raw is TomlArray tomlArr)
                {
                    var list = new List<string>(tomlArr.Count);
                    foreach (var item in tomlArr)
                    {
                        if (item is not string itemStr)
                        {
                            error = $"[{sectionId}] {entry.Key} 类型或格式无效，期望：字符串数组";
                            return false;
                        }
                        list.Add(itemStr);
                    }
                    parsed = list;
                    return true;
                }
                if (raw is IEnumerable<object?> seq && raw is not string)
                {
                    var list = new List<string>();
                    foreach (var item in seq)
                    {
                        if (UnwrapJson(item) is not string itemStr)
                        {
                            error = $"[{sectionId}] {entry.Key} 类型或格式无效，期望：字符串数组";
                            return false;
                        }
                        list.Add(itemStr);
                    }
                    parsed = list;
                    return true;
                }
                if (raw is IEnumerable<string> strSeq)
                {
                    parsed = strSeq.ToList();
                    return true;
                }
                error = $"[{sectionId}] {entry.Key} 类型或格式无效，期望：字符串数组";
                return false;

            default:
                parsed = raw;
                return true;
        }
    }

    public static bool IsValidKeychip(string value)
    {
        if (value.Length != 16 || value[4] != '-')
            return false;
        for (var i = 0; i < value.Length; i++)
        {
            if (i == 4) continue;
            var c = value[i];
            if (!((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')))
                return false;
        }
        return true;
    }

    public static bool TryNormalizeAimeMode(string value, out string normalized, out string? error)
    {
        normalized = "";
        error = null;
        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            error = "Aime 不能为空，请填写 \"com\" / \"com<数字>\" / \"file\" / \"*.txt\" / \"*.dll\"";
            return false;
        }
        var lower = trimmed.ToLowerInvariant();
        if (lower == "com" || lower == "file")
        {
            normalized = lower;
            return true;
        }
        if (lower.StartsWith("com", StringComparison.Ordinal))
        {
            var rest = lower[3..];
            if (rest.Length > 0 && rest.All(char.IsAsciiDigit))
            {
                if (uint.TryParse(rest, out var port) && port is >= 1 and <= 255)
                {
                    normalized = $"com{port}";
                    return true;
                }
                error = $"Aime = \"{trimmed}\" 端口号超出范围，有效范围为 1~255";
                return false;
            }
        }
        if (lower.EndsWith(".txt", StringComparison.Ordinal) || lower.EndsWith(".dll", StringComparison.Ordinal))
        {
            normalized = trimmed;
            return true;
        }
        error = $"Aime = \"{trimmed}\" 无效，请填写 \"com\" / \"com<数字>\" / \"file\" / \"*.txt\" / \"*.dll\"";
        return false;
    }

    public static bool TryNormalizeControllerMode(string value, out string normalized, out string? error)
    {
        normalized = "";
        error = null;
        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            error = "Controller 不能为空，请填写 \"keyboard\" / \"native\" / \"split\" / \"*.dll\"";
            return false;
        }
        var lower = trimmed.ToLowerInvariant();
        if (lower is "keyboard" or "native" or "split")
        {
            normalized = lower;
            return true;
        }
        if (lower.EndsWith(".dll", StringComparison.Ordinal))
        {
            normalized = trimmed;
            return true;
        }
        error = $"Controller = \"{trimmed}\" 无效，请填写 \"keyboard\" / \"native\" / \"split\" / \"*.dll\"";
        return false;
    }

    public static bool TryParseVirtualKey(object? raw, out byte code)
    {
        code = 0;
        if (TryToLong(raw, out var n))
        {
            if (n is >= 0 and <= 255)
            {
                code = (byte)n;
                return true;
            }
            return false;
        }
        if (raw is not string text)
            return false;

        var key = text.Trim();
        if (key.Length == 0)
            return false;
        if (key.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return byte.TryParse(key[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out code);
        if (key.All(char.IsAsciiDigit))
            return byte.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out code);

        var normalized = key.Replace(" ", "").Replace("-", "").Replace("_", "").ToUpperInvariant();
        if (normalized.StartsWith("VK", StringComparison.Ordinal))
            normalized = normalized[2..];

        int? mapped = normalized switch
        {
            "BACKSPACE" or "BACK" => 0x08,
            "TAB" => 0x09,
            "ENTER" or "RETURN" => 0x0D,
            "SHIFT" => 0x10,
            "CTRL" or "CONTROL" => 0x11,
            "ALT" or "MENU" => 0x12,
            "PAUSE" => 0x13,
            "CAPSLOCK" or "CAPITAL" => 0x14,
            "ESC" or "ESCAPE" => 0x1B,
            "SPACE" => 0x20,
            "PAGEUP" or "PRIOR" => 0x21,
            "PAGEDOWN" or "NEXT" => 0x22,
            "END" => 0x23,
            "HOME" => 0x24,
            "LEFT" => 0x25,
            "UP" => 0x26,
            "RIGHT" => 0x27,
            "DOWN" => 0x28,
            "INSERT" => 0x2D,
            "DELETE" or "DEL" => 0x2E,
            _ => null,
        };
        if (mapped.HasValue)
        {
            code = (byte)mapped.Value;
            return true;
        }
        if (normalized.Length == 1 && char.IsAscii(normalized[0]))
        {
            code = (byte)normalized[0];
            return true;
        }
        if (normalized.StartsWith('F')
            && byte.TryParse(normalized[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var fnum)
            && fnum is >= 1 and <= 24)
        {
            code = (byte)(0x70 + fnum - 1);
            return true;
        }
        return false;
    }

    public static string FormatVirtualKey(byte code)
    {
        if (code is (>= 0x31 and <= 0x39) or (>= 0x41 and <= 0x5A))
            return ((char)code).ToString();
        if (code is >= 0x70 and <= 0x87)
            return $"F{code - 0x70 + 1}";

        return code switch
        {
            0x08 => "Backspace",
            0x09 => "Tab",
            0x0D => "Enter",
            0x10 => "Shift",
            0x11 => "Ctrl",
            0x12 => "Alt",
            0x13 => "Pause",
            0x14 => "CapsLock",
            0x1B => "Esc",
            0x20 => "Space",
            0x21 => "PageUp",
            0x22 => "PageDown",
            0x23 => "End",
            0x24 => "Home",
            0x25 => "Left",
            0x26 => "Up",
            0x27 => "Right",
            0x28 => "Down",
            0x2D => "Insert",
            0x2E => "Delete",
            _ => $"0x{code:X2}",
        };
    }

    private static LoadedDocument MigrateV1Table(TomlTable root, AppleChuConfigMeta meta)
    {
        var doc = new LoadedDocument();
        InitializeDefaults(doc, meta, useInitialPreset: false);
        var entriesByPath = BuildEntryMap(meta);

        void Set(string path, object? val)
        {
            if (!entriesByPath.TryGetValue(path, out var pair))
                return;
            doc.Values[$"{pair.Section.Id}.{pair.Entry.Key}"] = val;
        }

        bool SectionEnabled(TomlTable t, bool defaultOn)
        {
            if (TryFindKey(t, "Enable", out var ev) && TryCoerceBool(ev, out var b))
                return b;
            if (TryFindKey(t, "Disabled", out var dv) && TryCoerceBool(dv, out var dis))
                return !dis;
            return defaultOn;
        }

        if (TryGetTable(root, "System", out var sys) && SectionEnabled(sys, true))
        {
            if (TryGetBool(sys, "EnableConsole", out var b)) Set("Advanced.EnableConsole", b);
            if (TryGetBool(sys, "EnableCrashHandler", out b)) Set("Advanced.EnableCrashHandler", b);
            if (TryGetBool(sys, "LanSlave", out b)) Set("Cabinet.LanSlave", b);
            if (TryGetStr(sys, "Mode", out var m) && m.Trim().ToUpperInvariant() is "SP" or "CVT")
                Set("Cabinet.Mode", m.Trim().ToUpperInvariant());
        }

        if (TryGetTable(root, "Amdaemon", out var amd))
        {
            if (!SectionEnabled(amd, true))
                Set("Advanced.Amdaemon.Enable", false);
            else
            {
                if (TryGetBool(amd, "AutoStart", out var b)) Set("Cabinet.AutoStartAmdaemon", b);
                if (TryGetBool(amd, "HideWindow", out b)) Set("Advanced.HideAmdaemonWindow", b);
                if (TryGetStr(amd, "Executable", out var s)) Set("Advanced.Amdaemon.Executable", s);
                if (TryGetBool(amd, "TerminateOnExit", out b)) Set("Advanced.Amdaemon.TerminateOnExit", b);
                if (TryGetBool(amd, "AppendConfigArgs", out b)) Set("Advanced.Amdaemon.AppendConfigArgs", b);
                if (TryFindKey(amd, "ConfigFiles", out var cf) && cf is TomlArray arr)
                    Set("Advanced.Amdaemon.ConfigFiles", arr.OfType<string>().ToList());
            }
        }

        if (TryGetTable(root, "Dns", out var dns))
        {
            if (!SectionEnabled(dns, true))
                Set("Advanced.Dns.Enable", false);
            else
            {
                if (TryGetStr(dns, "Default", out var defHost) && !string.IsNullOrWhiteSpace(defHost))
                    Set("Server.Default", defHost.Trim());
                var curDefault = GetString(doc.Values, "Server.Default", "play.mumur.net");
                if (TryGetStr(dns, "Aimedb", out var aimedb))
                {
                    var trimmed = aimedb.Trim();
                    if (trimmed.Length > 0 && !string.Equals(trimmed, curDefault, StringComparison.OrdinalIgnoreCase))
                        Set("Server.Aimedb", trimmed);
                }
                else if (string.Equals(curDefault, "play.mumur.net", StringComparison.OrdinalIgnoreCase))
                {
                    Set("Server.Aimedb", "aime.mumur.net");
                }
                if (TryGetStr(dns, "Router", out var r)) Set("Advanced.Dns.Router", r);
                if (TryGetStr(dns, "Startup", out var st)) Set("Advanced.Dns.Startup", st);
                if (TryGetStr(dns, "Billing", out var bi)) Set("Advanced.Dns.Billing", bi);
                if (TryGetStr(dns, "Title", out var ti)) Set("Advanced.Dns.Title", ti);
                if (TryGetBool(dns, "ReplaceHost", out var rh)) Set("Advanced.Dns.ReplaceHost", rh);
                if (TryGetLong(dns, "StartupPort", out var sp)) Set("Advanced.Dns.StartupPort", sp);
                if (TryGetLong(dns, "BillingPort", out var bp)) Set("Advanced.Dns.BillingPort", bp);
                if (TryGetLong(dns, "AimedbPort", out var ap)) Set("Advanced.Dns.AimedbPort", ap);
            }
        }

        if (TryGetTable(root, "Keychip", out var kc))
        {
            if (!SectionEnabled(kc, true))
                Set("Advanced.Keychip.Enable", false);
            else
            {
                if (TryGetStr(kc, "Id", out var id)) Set("Server.Keychip", id.Trim());
                if (TryGetStr(kc, "GameId", out var gid)) Set("Server.GameId", gid.Trim());
                if (TryGetStr(kc, "PlatformId", out var pid)) Set("Advanced.Keychip.PlatformId", pid);
                if (TryGetLong(kc, "Region", out var reg)) Set("Advanced.Keychip.Region", reg);
                if (TryGetLong(kc, "BillingType", out var bt)) Set("Advanced.Keychip.BillingType", bt);
                if (TryGetLong(kc, "SystemFlag", out var sf)) Set("Advanced.Keychip.SystemFlag", sf);
                if (TryGetStr(kc, "Subnet", out var sub)) Set("Advanced.Keychip.Subnet", sub);
                if (TryGetStr(kc, "BillingCa", out var ca)) Set("Advanced.Keychip.BillingCa", ca);
                if (TryGetStr(kc, "BillingPub", out var pub)) Set("Advanced.Keychip.BillingPub", pub);
            }
        }

        if (TryGetTable(root, "ChuniIo", out var chuniIo))
        {
            if (SectionEnabled(chuniIo, false))
            {
                TryGetStr(chuniIo, "Path", out var singlePath);
                TryGetStr(chuniIo, "Path32", out var p32);
                TryGetStr(chuniIo, "Path64", out var p64);
                if (!string.IsNullOrWhiteSpace(p32) || !string.IsNullOrWhiteSpace(p64))
                {
                    Set("Cabinet.Controller", "split");
                    if (!string.IsNullOrWhiteSpace(p32)) Set("Cabinet.ChuniIo32", p32.Trim());
                    if (!string.IsNullOrWhiteSpace(p64)) Set("Cabinet.ChuniIo64", p64.Trim());
                }
                else if (!string.IsNullOrWhiteSpace(singlePath))
                {
                    Set("Cabinet.Controller", singlePath.Trim());
                }
            }
        }

        if (TryGetTable(root, "Aime", out var aime) || TryGetTable(root, "AimeIo", out aime))
        {
            if (SectionEnabled(aime, false))
            {
                if (TryGetStr(aime, "Dll", out var dll) && !string.IsNullOrWhiteSpace(dll))
                    Set("Cabinet.Aime", dll.Trim());
                else if (TryGetStr(aime, "Path", out var ap) && !string.IsNullOrWhiteSpace(ap))
                    Set("Cabinet.Aime", ap.Trim().EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? ap.Trim() : ap.Trim());
                else
                    Set("Cabinet.Aime", "file");
            }
        }

        if (TryGetTable(root, "Windowed", out var win) && SectionEnabled(win, false))
        {
            Set("Display.Windowed", true);
            if (TryGetBool(win, "Framed", out var fr)) Set("Display.Framed", fr);
            if (TryGetLong(win, "Monitor", out var mon)) Set("Display.Monitor", mon);
        }

        if (TryGetTable(root, "FpsDisplay", out var fps) && SectionEnabled(fps, false))
            Set("Display.ShowFps", true);
        if (TryGetTable(root, "DpiAware", out var dpi) && SectionEnabled(dpi, false))
            Set("Display.DpiAware", true);
        if (TryGetTable(root, "ForceSharedAudio", out var fsa) && SectionEnabled(fsa, false))
            Set("Display.ForceSharedAudio", true);
        if (TryGetTable(root, "Force2chAudio", out var f2c) && SectionEnabled(f2c, false))
            Set("Display.Force2chAudio", true);

        if (TryGetTable(root, "FreePlay", out var fp) && SectionEnabled(fp, false))
            Set("Gameplay.FreePlay", true);
        if (TryGetTable(root, "CustomFreePlay", out var cfp) && SectionEnabled(cfp, false)
            && TryGetStr(cfp, "Text", out var cfpText) && !string.IsNullOrWhiteSpace(cfpText))
            Set("Gameplay.FreePlayText", cfpText);
        if (TryGetTable(root, "CreditFreeze", out var cfz) && SectionEnabled(cfz, false))
            Set("Gameplay.CreditFreeze", true);
        if (TryGetTable(root, "SkipStartup", out var ss) && SectionEnabled(ss, false))
            Set("Gameplay.SkipStartup", true);
        if (TryGetTable(root, "SkipWarning", out var sw) && SectionEnabled(sw, false))
            Set("Gameplay.SkipWarning", true);
        if (TryGetTable(root, "SkipMapAnimation", out var sma) && SectionEnabled(sma, false))
            Set("Gameplay.SkipMapAnimation", true);
        if (TryGetTable(root, "DisableSongTimer", out var dst) && SectionEnabled(dst, false))
            Set("Gameplay.DisableSongTimer", true);
        if (TryGetTable(root, "UnlockTracks", out var ut) && SectionEnabled(ut, false)
            && TryGetLong(ut, "MaxTracks", out var mt))
            Set("Gameplay.MaxTracks", mt);
        if (TryGetTable(root, "UnlockAllDifficulty", out var uad) && SectionEnabled(uad, false))
            Set("Gameplay.UnlockAllDifficulty", true);
        if (TryGetTable(root, "CustomVersion", out var cv) && SectionEnabled(cv, false)
            && TryGetStr(cv, "Version", out var cvStr) && !string.IsNullOrWhiteSpace(cvStr))
            Set("Gameplay.CustomVersion", cvStr);
        if (TryGetTable(root, "Autoplay", out var apTab) && SectionEnabled(apTab, false))
        {
            if (TryFindKey(apTab, "Key", out var k) && TryParseVirtualKey(k, out var code))
                Set("Gameplay.AutoplayKey", FormatVirtualKey(code));
            else
                Set("Gameplay.AutoplayKey", "Home");
        }
        if (TryGetTable(root, "RestartSong", out var rsTab) && SectionEnabled(rsTab, false))
        {
            if (TryFindKey(rsTab, "Key", out var k) && TryParseVirtualKey(k, out var code))
                Set("Gameplay.RestartSongKey", FormatVirtualKey(code));
            else
                Set("Gameplay.RestartSongKey", "F5");
        }
        if (TryGetTable(root, "CustomTimers", out var ct) && SectionEnabled(ct, false))
        {
            Set("Advanced.MapSelectTimer", TryGetLong(ct, "MapSelect", out var m1) ? m1 : 60L);
            Set("Advanced.TicketSelectTimer", TryGetLong(ct, "TicketSelect", out var m2) ? m2 : 60L);
            Set("Advanced.CourseSelectTimer", TryGetLong(ct, "CourseSelect", out var m3) ? m3 : 60L);
        }
        if (TryGetTable(root, "Unlocker", out var unl))
        {
            var en = SectionEnabled(unl, false);
            Set("Unlocker.Enable", en);
            if (en)
            {
                if (TryGetBool(unl, "Chara", out var b)) Set("Unlocker.Chara", b);
                if (TryGetBool(unl, "Music", out b)) Set("Unlocker.Music", b);
                if (TryGetBool(unl, "NamePlate", out b)) Set("Unlocker.NamePlate", b);
                if (TryGetBool(unl, "SystemVoice", out b)) Set("Unlocker.SystemVoice", b);
                if (TryGetBool(unl, "Event", out b)) Set("Unlocker.Event", b);
                if (TryGetBool(unl, "MapIcon", out b)) Set("Unlocker.MapIcon", b);
                if (TryGetBool(unl, "Trophy", out b)) Set("Unlocker.Trophy", b);
            }
        }

        if (TryGetTable(root, "Buttons", out var btns))
        {
            if (TryFindKey(btns, "Test", out var tk) && TryParseVirtualKey(tk, out var tc))
                Set("Cabinet.TestKey", FormatVirtualKey(tc));
            if (TryFindKey(btns, "Service", out var sk) && TryParseVirtualKey(sk, out var sc))
                Set("Cabinet.ServiceKey", FormatVirtualKey(sc));
            if (TryFindKey(btns, "Coin", out var ck) && TryParseVirtualKey(ck, out var cc))
                Set("Cabinet.CoinKey", FormatVirtualKey(cc));
        }

        SyncExplicitFlags(doc, meta);
        doc.Diagnostics.Add(new ConfigDiagnostic(
            "warning",
            "检测到旧版 v1 配置文件，保存时将自动备份为 AppleChu.toml.v1.bak 并迁移为 v2"));
        return doc;
    }

    private static LoadedDocument MigrateSegatoolsFile(string segatoolsPath, AppleChuConfigMeta meta)
    {
        var doc = new LoadedDocument { MigratedFromSegatools = true };
        InitializeDefaults(doc, meta, useInitialPreset: false);
        var entriesByPath = BuildEntryMap(meta);

        void Set(string path, object? val)
        {
            if (entriesByPath.TryGetValue(path, out var pair))
                doc.Values[$"{pair.Section.Id}.{pair.Entry.Key}"] = val;
        }

        string text;
        try
        {
            text = File.ReadAllText(segatoolsPath, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            doc.Diagnostics.Add(new ConfigDiagnostic("error", $"读取 segatools.ini 失败：{ex.Message}"));
            return doc;
        }

        var ini = ParseIni(text);

        string? IniGet(string sec, string key) =>
            ini.TryGetValue(sec, out var s) && s.TryGetValue(key, out var v) ? v : null;

        bool IniBool(string sec, string key, bool fallback)
        {
            var raw = IniGet(sec, key)?.Trim().ToLowerInvariant();
            return raw switch
            {
                "1" or "true" or "yes" or "on" => true,
                "0" or "false" or "no" or "off" => false,
                _ => fallback,
            };
        }

        if (IniGet("dns", "default") is { Length: > 0 } defHost)
            Set("Server.Default", defHost.Trim());
        if (IniGet("dns", "aimedb") is { Length: > 0 } aimedbHost)
            Set("Server.Aimedb", aimedbHost.Trim());
        if (IniGet("keychip", "id") is { Length: > 0 } kcId)
            Set("Server.Keychip", kcId.Trim());
        if (IniGet("keychip", "subnet") is { Length: > 0 } subnet)
            Set("Advanced.Keychip.Subnet", subnet.Trim());

        if (IniGet("system", "dipsw2") != null || IniGet("gpio", "dipsw2") != null)
        {
            var isCvt = IniBool("system", "dipsw2", false) || IniBool("gpio", "dipsw2", false);
            Set("Cabinet.Mode", isCvt ? "CVT" : "SP");
        }
        if (IniGet("system", "dipsw1") != null || IniGet("gpio", "dipsw1") != null)
        {
            var master = IniBool("system", "dipsw1", true) && IniBool("gpio", "dipsw1", true);
            Set("Cabinet.LanSlave", !master);
        }

        var p32 = IniGet("chuniio", "path32")?.Trim();
        var p64 = IniGet("chuniio", "path64")?.Trim();
        var pSingle = IniGet("chuniio", "path")?.Trim();
        if (!string.IsNullOrEmpty(p32) || !string.IsNullOrEmpty(p64))
        {
            Set("Cabinet.Controller", "split");
            if (!string.IsNullOrEmpty(p32)) Set("Cabinet.ChuniIo32", p32);
            if (!string.IsNullOrEmpty(p64)) Set("Cabinet.ChuniIo64", p64);
        }
        else if (!string.IsNullOrEmpty(pSingle))
        {
            Set("Cabinet.Controller", pSingle);
        }

        if (IniGet("aimeio", "path") is { Length: > 0 } aimeDll)
            Set("Cabinet.Aime", aimeDll.Trim());
        else if (IniBool("aime", "enable", false))
            Set("Cabinet.Aime", "file");

        if (IniBool("gfx", "windowed", false))
        {
            Set("Display.Windowed", true);
            Set("Display.Framed", IniBool("gfx", "framed", true));
            if (int.TryParse(IniGet("gfx", "monitor"), out var mon) && mon >= 0)
                Set("Display.Monitor", (long)mon);
        }

        if (IniGet("vfs", "amfs") is { Length: > 0 } amfs) Set("Advanced.Amfs", amfs.Trim());
        if (IniGet("vfs", "appdata") is { Length: > 0 } appdata) Set("Advanced.Appdata", appdata.Trim());
        if (IniGet("vfs", "option") is { Length: > 0 } option) Set("Advanced.Option", option.Trim());

        SyncExplicitFlags(doc, meta);
        doc.Diagnostics.Add(new ConfigDiagnostic(
            "warning",
            "已从 segatools.ini 载入迁移配置，保存后将生成 AppleChu.toml 并自动备份旧文件到 backup 目录"));
        return doc;
    }

    private static Dictionary<string, Dictionary<string, string>> ParseIni(string source)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var cleaned = source.StartsWith('\uFEFF') ? source[1..] : source;
        string? current = null;
        foreach (var rawLine in cleaned.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#'))
                continue;
            if (line.StartsWith('[') && line.IndexOf(']') is var end and > 1)
            {
                current = line[1..end].Trim();
                if (!result.ContainsKey(current))
                    result[current] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                continue;
            }
            if (current == null)
                continue;
            var eq = line.IndexOf('=');
            if (eq <= 0)
                continue;
            var key = line[..eq].Trim();
            var val = line[(eq + 1)..].Trim();
            if (val.Length >= 2 && val.StartsWith('"') && val.EndsWith('"'))
                val = val[1..^1];
            result[current][key] = val;
        }
        return result;
    }

    private static void ExtractPreservedUnknownLines(string source, UnknownEntries unknown)
    {
        string? currentSection = null;
        var inCommentedSection = false;
        foreach (var rawLine in source.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("#[", StringComparison.Ordinal) && line.EndsWith(']'))
            {
                currentSection = line[2..^1].Trim();
                inCommentedSection = true;
                continue;
            }
            if (line.StartsWith('[') && line.EndsWith(']') && !line.StartsWith("[[", StringComparison.Ordinal))
            {
                currentSection = line[1..^1].Trim();
                inCommentedSection = false;
                continue;
            }
            if (!line.StartsWith("#~", StringComparison.Ordinal))
                continue;

            var entryKey = ExtractPreservedKey(line);
            if (currentSection == null)
            {
                var dup = entryKey != null && unknown.TopLevel.Any(e => KeysMatchPreserved(e.Key, entryKey));
                if (!dup && !unknown.PreservedTopLevel.Contains(line))
                    unknown.PreservedTopLevel.Add(line);
            }
            else if (inCommentedSection)
            {
                var found = unknown.PreservedExtraSections.FindIndex(x =>
                    string.Equals(x.Section, currentSection, StringComparison.Ordinal));
                if (found >= 0)
                {
                    if (!unknown.PreservedExtraSections[found].Lines.Contains(line))
                        unknown.PreservedExtraSections[found].Lines.Add(line);
                }
                else
                {
                    unknown.PreservedExtraSections.Add((currentSection, [line]));
                }
            }
            else
            {
                var dup = entryKey != null
                          && unknown.Sections.TryGetValue(currentSection, out var secEntries)
                          && secEntries.Any(e => KeysMatchPreserved(e.Key, entryKey));
                if (!dup)
                {
                    if (!unknown.PreservedSections.TryGetValue(currentSection, out var list))
                    {
                        list = [];
                        unknown.PreservedSections[currentSection] = list;
                    }
                    if (!list.Contains(line))
                        list.Add(line);
                }
            }
        }
    }

    private static string? ExtractPreservedKey(string line)
    {
        if (!line.StartsWith("#~", StringComparison.Ordinal))
            return null;
        var rest = line[2..];
        var eq = rest.IndexOf('=');
        return eq > 0 ? rest[..eq].Trim() : null;
    }

    private static bool KeysMatchPreserved(string rawKey, string commentKey)
    {
        if (string.Equals(rawKey, commentKey, StringComparison.Ordinal))
            return true;
        if (commentKey.Length >= 2 && commentKey.StartsWith('"') && commentKey.EndsWith('"'))
            return string.Equals(rawKey, commentKey[1..^1], StringComparison.Ordinal);
        return false;
    }

    private static void CopyUnknownEntries(UnknownEntries src, UnknownEntries dst)
    {
        dst.TopLevel.AddRange(src.TopLevel);
        foreach (var (k, list) in src.Sections)
            dst.Sections[k] = [.. list];
        dst.PreservedTopLevel.AddRange(src.PreservedTopLevel);
        foreach (var (k, list) in src.PreservedSections)
            dst.PreservedSections[k] = [.. list];
        foreach (var (sec, lines) in src.PreservedExtraSections)
            dst.PreservedExtraSections.Add((sec, [.. lines]));
    }

    private static string BackupV1File(string binDir, string originalText)
    {
        var first = Path.Combine(binDir, $"{ConfigFileName}.v1.bak");
        if (!File.Exists(first))
        {
            WriteAtomically(first, originalText);
            return first;
        }
        for (var i = 1; i <= 999; i++)
        {
            var candidate = Path.Combine(binDir, $"{ConfigFileName}.v1.{i}.bak");
            if (!File.Exists(candidate))
            {
                WriteAtomically(candidate, originalText);
                return candidate;
            }
        }
        throw new IOException("无法创建 v1 配置备份文件，备份槽位已满");
    }

    private static string BackupSegatoolsFiles(string binDir)
    {
        var (backupDir, backupName) = CreateUniqueBackupDir(binDir);
        MoveMatchingFiles(binDir, backupDir, IsSegatoolsLegacyFile, false);

        if (string.Equals(Path.GetFileName(binDir), "bin", StringComparison.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(binDir);
            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                MoveMatchingFiles(parent, backupDir, IsLauncherScript, true);
        }
        return backupName;
    }

    private static (string Dir, string Name) CreateUniqueBackupDir(string targetDir)
    {
        var first = Path.Combine(targetDir, "backup");
        if (!Directory.Exists(first) && !File.Exists(first))
        {
            Directory.CreateDirectory(first);
            return (first, "backup");
        }
        for (var i = 1; i <= 999; i++)
        {
            var name = $"backup_{i}";
            var candidate = Path.Combine(targetDir, name);
            if (!Directory.Exists(candidate) && !File.Exists(candidate))
            {
                Directory.CreateDirectory(candidate);
                return (candidate, name);
            }
        }
        throw new IOException("无法创建备份目录：backup 编号已用尽");
    }

    private static void MoveMatchingFiles(string fromDir, string backupDir, Func<string, bool> predicate, bool fromParent)
    {
        foreach (var file in Directory.EnumerateFiles(fromDir, "*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(file);
            if (string.IsNullOrEmpty(name) || !predicate(name))
                continue;
            var dst = UniqueBackupFilePath(backupDir, name, fromParent);
            File.Move(file, dst, overwrite: true);
        }
    }

    private static string UniqueBackupFilePath(string backupDir, string name, bool fromParent)
    {
        var direct = Path.Combine(backupDir, name);
        if (!File.Exists(direct))
            return direct;
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        var suffix = fromParent ? "_parent" : "";
        if (suffix.Length > 0)
        {
            var cand = Path.Combine(backupDir, $"{stem}{suffix}{ext}");
            if (!File.Exists(cand))
                return cand;
        }
        for (var i = 1; i <= 999; i++)
        {
            var cand = Path.Combine(backupDir, $"{stem}{suffix}_{i}{ext}");
            if (!File.Exists(cand))
                return cand;
        }
        return direct;
    }

    private static bool IsSegatoolsLegacyFile(string name)
    {
        var lower = name.ToLowerInvariant();
        if (lower is "segatools.ini" or "inject_x86.exe" or "inject_x64.exe")
            return true;
        if (lower.EndsWith(".dll", StringComparison.Ordinal)
            && (lower.StartsWith("chusanhook", StringComparison.Ordinal)
                || lower.StartsWith("chusanamhook", StringComparison.Ordinal)))
            return true;
        return IsLauncherScript(name);
    }

    private static bool IsLauncherScript(string name)
    {
        var lower = name.ToLowerInvariant();
        return lower is "start.bat" or "start.cmd" or "launch.bat" or "launch.cmd" or "启动.bat" or "启动.cmd";
    }

    private static Dictionary<string, (AppleChuMetaSection Section, AppleChuMetaEntry Entry)> BuildEntryMap(
        AppleChuConfigMeta meta)
    {
        var map = new Dictionary<string, (AppleChuMetaSection, AppleChuMetaEntry)>(StringComparer.OrdinalIgnoreCase);
        foreach (var section in meta.Sections)
        {
            foreach (var entry in section.Entries)
                map[$"{section.Id}.{entry.Key}"] = (section, entry);
        }
        return map;
    }

    private static bool EvaluateCondition(AppleChuCondition condition, IReadOnlyDictionary<string, object?> values)
    {
        values.TryGetValue(condition.Path, out var current);
        var expected = UnwrapJson(condition.EqualsValue);
        if (current is string cs && expected is string es)
            return string.Equals(cs, es, StringComparison.OrdinalIgnoreCase);
        return ValuesEqual(current, expected);
    }

    private static bool TryDetectVersion(TomlTable root, out long? version, out string? error)
    {
        version = null;
        error = null;
        if (!TryFindKey(root, "ConfigVersion", out var raw) && !TryFindKey(root, "Version", out raw))
            return true;

        if (TryToLong(raw, out var intVer))
        {
            version = intVer;
            return true;
        }
        if (raw is string str)
        {
            var trimmed = str.Trim();
            if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                version = parsed;
                return true;
            }
            var major = trimmed.Split('.')[0];
            if (long.TryParse(major, NumberStyles.Integer, CultureInfo.InvariantCulture, out var majParsed))
            {
                version = majParsed;
                return true;
            }
            error = $"无效的 ConfigVersion 值: {trimmed}";
            return false;
        }
        error = "ConfigVersion 必须是整数";
        return false;
    }

    private static void DetectDuplicateKeys(TomlTable table, string sectionName, List<ConfigDiagnostic> diagnostics)
    {
        var keys = table.Keys.ToList();
        for (var i = 0; i < keys.Count; i++)
        {
            for (var j = 0; j < i; j++)
            {
                if (KeysEqual(keys[j], keys[i]))
                {
                    diagnostics.Add(new ConfigDiagnostic(
                        "error",
                        $"[{sectionName}] 存在重复的配置键：\"{keys[j]}\" 与 \"{keys[i]}\"（忽略大小写与下划线后冲突）"));
                    break;
                }
            }
        }
    }

    private static TomlTable? FindSectionTable(TomlTable root, string sectionId)
    {
        var current = root;
        foreach (var part in sectionId.Split('.'))
        {
            if (!TryFindKey(current, part, out var val) || val is not TomlTable next)
                return null;
            current = next;
        }
        return current;
    }

    private static bool TryFindKey(TomlTable table, string key, out object? value)
    {
        if (table.TryGetValue(key, out value))
            return true;
        foreach (var (candidate, candidateVal) in table)
        {
            if (KeysEqual(candidate, key))
            {
                value = candidateVal;
                return true;
            }
        }
        value = null;
        return false;
    }

    private static bool TryGetTable(TomlTable root, string name, out TomlTable table)
    {
        if (TryFindKey(root, name, out var val) && val is TomlTable t)
        {
            table = t;
            return true;
        }
        table = null!;
        return false;
    }

    private static bool TryGetStr(TomlTable table, string key, out string value)
    {
        if (TryFindKey(table, key, out var raw) && raw is string s)
        {
            value = s;
            return true;
        }
        value = "";
        return false;
    }

    private static bool TryGetBool(TomlTable table, string key, out bool value)
    {
        if (TryFindKey(table, key, out var raw) && TryCoerceBool(raw, out value))
            return true;
        value = false;
        return false;
    }

    private static bool TryCoerceBool(object? raw, out bool value)
    {
        value = false;
        if (raw is bool b)
        {
            value = b;
            return true;
        }
        if (TryToLong(raw, out var n))
        {
            value = n != 0;
            return true;
        }
        if (raw is string s)
        {
            var lower = s.Trim().ToLowerInvariant();
            if (lower is "true" or "1" or "yes" or "on")
            {
                value = true;
                return true;
            }
            if (lower is "false" or "0" or "no" or "off")
            {
                value = false;
                return true;
            }
        }
        return false;
    }

    private static bool TryGetLong(TomlTable table, string key, out long value)
    {
        if (TryFindKey(table, key, out var raw) && TryToLong(raw, out value))
            return true;
        value = 0;
        return false;
    }

    private static bool GetBool(IReadOnlyDictionary<string, object?> values, string path, bool fallback) =>
        values.TryGetValue(path, out var v) && v is bool b ? b : fallback;

    private static string GetString(IReadOnlyDictionary<string, object?> values, string path, string fallback) =>
        values.TryGetValue(path, out var v) && v is string s ? s : fallback;

    private static object? ReadJsonElementValue(JsonElement element, AppleChuMetaEntry entry)
    {
        if (element.ValueKind == JsonValueKind.Null || element.ValueKind == JsonValueKind.Undefined)
            return null;
        return entry.Type switch
        {
            "bool" => element.GetBoolean(),
            "int" => element.GetInt64(),
            "string_array" => element.EnumerateArray().Select(e => e.GetString() ?? "").ToList(),
            _ => element.GetString() ?? "",
        };
    }

    private static object? UnwrapJson(object? value)
    {
        if (value is not JsonElement el)
            return value;
        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number when el.TryGetInt64(out var i) => i,
            JsonValueKind.Number => el.GetDouble(),
            JsonValueKind.Array => el.EnumerateArray().Select(item => UnwrapJson(item)).ToList(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => el.GetRawText(),
        };
    }

    private static bool TryToLong(object? value, out long result)
    {
        value = UnwrapJson(value);
        switch (value)
        {
            case byte b: result = b; return true;
            case sbyte sb: result = sb; return true;
            case short s: result = s; return true;
            case ushort us: result = us; return true;
            case int i: result = i; return true;
            case uint ui: result = ui; return true;
            case long l: result = l; return true;
            case ulong ul when ul <= long.MaxValue: result = (long)ul; return true;
            case double d when double.IsFinite(d) && d == Math.Truncate(d) && d >= long.MinValue && d <= long.MaxValue:
                result = (long)d;
                return true;
            default:
                result = 0;
                return false;
        }
    }

    private static bool ValuesEqual(object? left, object? right)
    {
        if (left == null && right == null) return true;
        if (left == null || right == null) return false;
        if (TryToLong(left, out var l) && TryToLong(right, out var r))
            return l == r;
        if (left is IEnumerable<string> ls && right is IEnumerable<string> rs)
            return ls.SequenceEqual(rs, StringComparer.Ordinal);
        return Equals(left, right);
    }

    private static bool KeysEqual(string left, string right) => string.Equals(
        left.Replace("_", "", StringComparison.Ordinal),
        right.Replace("_", "", StringComparison.Ordinal),
        StringComparison.OrdinalIgnoreCase);

    private static List<(string Key, object Value)> GetOrCreateUnknownSection(UnknownEntries unknown, string section)
    {
        if (!unknown.Sections.TryGetValue(section, out var list))
        {
            list = [];
            unknown.Sections[section] = list;
        }
        return list;
    }

    private static string? FindChildCaseInsensitive(string dir, string targetName)
    {
        if (!Directory.Exists(dir))
            return null;
        var direct = Path.Combine(dir, targetName);
        if (File.Exists(direct))
            return direct;
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
        {
            if (string.Equals(Path.GetFileName(file), targetName, StringComparison.OrdinalIgnoreCase))
                return file;
        }
        return null;
    }

    private static TomlTable ParseTomlDocument(string source, string name)
    {
        try
        {
            return TomlSerializer.Deserialize<TomlTable>(source)
                ?? throw new InvalidDataException($"{name} 为空");
        }
        catch (Exception ex) when (ex is not InvalidDataException)
        {
            throw new InvalidDataException($"{name} 不是有效的 TOML: {ex.Message}", ex);
        }
    }

    private static void WriteAtomically(string path, string contents)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, contents, new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }
}
