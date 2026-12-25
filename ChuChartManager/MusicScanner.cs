using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using ChuChartManager.Models;

namespace ChuChartManager;

public partial class MusicScanner
{
    public readonly record struct ScanProgress(
        string CurrentSource,
        int CompletedSources,
        int TotalSources,
        int ScannedCount,
        int TotalTracks
    );

    [GeneratedRegex(@"^[A-Z][A-Za-z0-9_-]*$")]
    private static partial Regex OptionDirRegex();

    private readonly string _gamePath;

    public Dictionary<string, List<MusicXml>> MusicBySource { get; } = [];
    public Dictionary<string, string> OptionPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> AvailableSources { get; } = [];
    public List<string> Errors { get; } = [];

    public MusicScanner(string gamePath)
    {
        _gamePath = gamePath;
    }

    public void ScanAll(Action<ScanProgress>? onProgress = null)
    {
        MusicBySource.Clear();
        OptionPaths.Clear();
        AvailableSources.Clear();
        Errors.Clear();

        Log.Info($"开始扫描: {_gamePath}");

        var baseMusic = Path.Combine(_gamePath, "data", "A000", "music");
        var hasBaseMusic = Directory.Exists(baseMusic);
        var optionDirectories = OptionPathResolver.EnumerateOptionDirectories(_gamePath).ToList();
        var validOptionDirs = optionDirectories.Where(d => OptionDirRegex().IsMatch(d.AssetDir)).ToList();

        // 预先列举各源子目录以得出总曲目数，让进度条从 0% 平滑推进
        var scanPlan = new List<(string AssetDir, string? MusicDir, List<string> SubDirs)>();
        if (hasBaseMusic)
        {
            scanPlan.Add(("A000", baseMusic, SafeEnumerateSubDirs(baseMusic)));
        }

        if (optionDirectories.Count == 0)
        {
            var expected = Path.Combine(_gamePath, "option");
            var fallback = Path.Combine(_gamePath, "bin", "option");
            Log.Warn($"option 目录不存在: {expected} 或 {fallback}");
            Errors.Add($"option 目录不存在: {expected} 或 {fallback}");
        }
        else
        {
            foreach (var (dirName, optDir) in validOptionDirs)
            {
                OptionPaths[dirName] = optDir;
                var musicDir = Path.Combine(optDir, "music");
                if (Directory.Exists(musicDir))
                    scanPlan.Add((dirName, musicDir, SafeEnumerateSubDirs(musicDir)));
                else
                    scanPlan.Add((dirName, null, []));
            }
        }

        var totalSources = scanPlan.Count;
        var totalTracks = scanPlan.Sum(p => p.SubDirs.Count);
        var completedSources = 0;
        var scannedCount = 0;

        foreach (var (assetDir, musicDir, subDirs) in scanPlan)
        {
            onProgress?.Invoke(new ScanProgress(assetDir, completedSources, totalSources, scannedCount, totalTracks));

            if (musicDir != null)
            {
                ScanMusicSubDirs(subDirs, assetDir, () =>
                {
                    var current = Interlocked.Increment(ref scannedCount);
                    if (onProgress != null && (current % 16 == 0 || current == totalTracks))
                        onProgress(new ScanProgress(assetDir, completedSources, totalSources, current, totalTracks));
                });
            }
            else
            {
                // 即使没有 music，也注册为空的源
                MusicBySource[assetDir] = new List<MusicXml>();
            }

            AvailableSources.Add(assetDir);
            completedSources++;
            onProgress?.Invoke(new ScanProgress(assetDir, completedSources, totalSources, Volatile.Read(ref scannedCount), totalTracks));
        }

        var total = MusicBySource.Values.Sum(l => l.Count);
        Log.Info($"扫描完成: {total} 首曲目, {AvailableSources.Count} 个 option, {Errors.Count} 个错误");
    }

    private List<string> SafeEnumerateSubDirs(string musicDir)
    {
        try
        {
            return Directory.EnumerateDirectories(musicDir).ToList();
        }
        catch (DirectoryNotFoundException ex)
        {
            Log.Warn($"扫描时目录已被删除: {musicDir}，{ex.Message}");
            Errors.Add($"目录访问失败: {musicDir}");
            return [];
        }
    }

    public static Dictionary<int, string> BuildGenreMap(MusicScanner? scanner)
    {
        var map = new Dictionary<int, string>();
        if (scanner != null)
        {
            foreach (var (_, musics) in scanner.MusicBySource)
            {
                foreach (var m in musics)
                {
                    if (m.GenreId < 0 || map.ContainsKey(m.GenreId)) continue;
                    var name = m.Genres.Count > 0 ? m.Genres[0] : "";
                    if (!string.IsNullOrEmpty(name))
                        map[m.GenreId] = name;
                }
            }
        }
        return map;
    }

    private int ScanMusicSubDirs(List<string> subDirs, string assetDir, Action? onItemDone = null)
    {
        if (subDirs.Count == 0)
        {
            Log.Debug($"  {assetDir}: 0 首");
            return 0;
        }

        var results = new ConcurrentBag<MusicXml>();
        var localErrors = new ConcurrentBag<string>();
        var parallelOpts = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8),
        };

        Parallel.ForEach(subDirs, parallelOpts, subDir =>
        {
            try
            {
                var xmlPath = Path.Combine(subDir, "Music.xml");
                if (!File.Exists(xmlPath)) return;

                try
                {
                    results.Add(MusicXml.Load(xmlPath, assetDir, ""));
                }
                catch (Exception ex)
                {
                    Log.Error($"加载 {xmlPath} 失败", ex);
                    localErrors.Add($"加载 {xmlPath} 失败: {ex.Message}");
                }
            }
            finally
            {
                onItemDone?.Invoke();
            }
        });

        foreach (var err in localErrors)
            Errors.Add(err);

        var list = results.ToList();
        list.Sort((a, b) => a.Id.CompareTo(b.Id));
        if (list.Count > 0)
            MusicBySource[assetDir] = list;

        Log.Debug($"  {assetDir}: {list.Count} 首");
        return list.Count;
    }
}
