using System.Text.Json.Serialization;
using System.Xml;

namespace ChuChartManager.Models;

public enum Difficulty
{
    Basic = 0,
    Advanced = 1,
    Expert = 2,
    Master = 3,
    Ultima = 4,
    WorldsEnd = 5
}

public class FumenData
{
    public Difficulty Difficulty { get; set; }
    public string DifficultyName { get; set; } = "";
    public bool Enable { get; set; }
    public string FilePath { get; set; } = "";
    public int Level { get; set; }
    public int LevelDecimal { get; set; }
    public string NotesDesigner { get; set; } = "";
    public float DefaultBpm { get; set; }
    public int NoteCount { get; set; }

    // 谱面定数
    [JsonIgnore]
    public decimal LevelValue => Level + LevelDecimal / 100m;

    // 等级显示
    public string LevelDisplay
    {
        get
        {
            if (LevelDecimal >= 70) return $"{Level}+";
            return Level.ToString();
        }
    }

    public string LevelDetailDisplay
    {
        get
        {
            if (LevelDecimal == 0) return Level.ToString();
            if (LevelDecimal >= 70) return $"{Level}+";
            return $"{Level}.{LevelDecimal / 10}";
        }
    }

    public static FumenData FromXml(XmlNode node)
    {
        var typeId = int.TryParse(node.SelectSingleNode("type/id")?.InnerText, out var tid) ? tid : 0;
        var typeStr = node.SelectSingleNode("type/str")?.InnerText ?? "";

        return new FumenData
        {
            Difficulty = (Difficulty)typeId,
            DifficultyName = typeStr,
            Enable = bool.TryParse(node.SelectSingleNode("enable")?.InnerText, out var en) && en,
            FilePath = node.SelectSingleNode("file/path")?.InnerText ?? "",
            Level = int.TryParse(node.SelectSingleNode("level")?.InnerText, out var lv) ? lv : 0,
            LevelDecimal = int.TryParse(node.SelectSingleNode("levelDecimal")?.InnerText, out var ld) ? ld : 0,
            NotesDesigner = node.SelectSingleNode("notesDesigner")?.InnerText ?? "",
            DefaultBpm = float.TryParse(node.SelectSingleNode("defaultBpm")?.InnerText, out var bpm) ? bpm : 0f,
        };
    }

    public static string ReadCreatorFromC2s(string c2sPath)
    {
        return ReadC2sSummary(c2sPath, readCreator: true).Creator;
    }

    public static int CountNotesFromC2s(string c2sPath)
    {
        return ReadC2sSummary(c2sPath, readCreator: false).NoteCount;
    }

    // 单次扫描原始 UTF-8 字节同时获取谱师与音符数，避免每首曲目重复读盘及逐行字符串分配
    public static (string Creator, int NoteCount) ReadC2sSummary(string c2sPath, bool readCreator)
    {
        var data = File.ReadAllBytes(c2sPath);
        var span = data.AsSpan();
        var creator = "";
        var foundCreator = !readCreator;
        var count = 0;

        var pos = 0;
        while (pos < span.Length)
        {
            var lineEnd = span[pos..].IndexOf((byte)'\n');
            var line = lineEnd >= 0 ? span.Slice(pos, lineEnd) : span[pos..];
            pos = lineEnd >= 0 ? pos + lineEnd + 1 : span.Length;

            if (line.Length < 4) continue;

            if (line[3] == (byte)'\t' && IsNoteTag(line[0], line[1], line[2]))
            {
                count++;
                continue;
            }

            if (!foundCreator && line.Length > 8 && line.StartsWith("CREATOR\t"u8))
            {
                var value = line[8..];
                if (value.Length > 0 && value[^1] == (byte)'\r')
                    value = value[..^1];
                creator = System.Text.Encoding.UTF8.GetString(value).Trim();
                foundCreator = true;
            }
        }

        return (creator, count);
    }

    private static bool IsNoteTag(byte a, byte b, byte c)
    {
        return (a, b, c) switch
        {
            ((byte)'T', (byte)'A', (byte)'P') => true,
            ((byte)'C', (byte)'H', (byte)'R') => true,
            ((byte)'H', (byte)'L', (byte)'D') => true,
            ((byte)'S', (byte)'L', (byte)'D') => true,
            ((byte)'S', (byte)'L', (byte)'C') => true,
            ((byte)'F', (byte)'L', (byte)'K') => true,
            ((byte)'A', (byte)'I', (byte)'R') => true,
            ((byte)'A', (byte)'U', (byte)'R') => true,
            ((byte)'A', (byte)'U', (byte)'L') => true,
            ((byte)'A', (byte)'H', (byte)'D') => true,
            ((byte)'A', (byte)'D', (byte)'W') => true,
            ((byte)'A', (byte)'D', (byte)'L') => true,
            ((byte)'A', (byte)'D', (byte)'R') => true,
            ((byte)'M', (byte)'N', (byte)'E') => true,
            _ => false,
        };
    }
}
