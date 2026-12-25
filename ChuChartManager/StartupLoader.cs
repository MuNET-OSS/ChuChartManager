namespace ChuChartManager;

public sealed record StartupLoadStatus(
    string State,
    string Stage,
    string CurrentSource,
    int CompletedSources,
    int TotalSources,
    int ScannedCount,
    int TotalTracks,
    string? Error
);

public static class StartupLoader
{
    private static readonly object SyncLock = new();
    private static long _generation;
    private static StartupLoadStatus _status = new(
        State: "idle",
        Stage: "idle",
        CurrentSource: "",
        CompletedSources: 0,
        TotalSources: 0,
        ScannedCount: 0,
        TotalTracks: 0,
        Error: null
    );

    public static StartupLoadStatus GetStatus()
    {
        lock (SyncLock)
            return _status;
    }

    public static void StartBackgroundLoad(string gamePath)
    {
        long gen;
        lock (SyncLock)
        {
            gen = ++_generation;
            _status = new StartupLoadStatus(
                State: "loading",
                Stage: "initializing",
                CurrentSource: "",
                CompletedSources: 0,
                TotalSources: 0,
                ScannedCount: 0,
                TotalTracks: 0,
                Error: null
            );
        }

        _ = Task.Run(() =>
        {
            try
            {
                StaticSettings.ReadGameVersion();
                var scanner = new MusicScanner(gamePath);
                scanner.ScanAll(progress =>
                {
                    lock (SyncLock)
                    {
                        if (_generation != gen) return;
                        _status = new StartupLoadStatus(
                            State: "loading",
                            Stage: "scanning",
                            CurrentSource: progress.CurrentSource,
                            CompletedSources: progress.CompletedSources,
                            TotalSources: progress.TotalSources,
                            ScannedCount: progress.ScannedCount,
                            TotalTracks: progress.TotalTracks,
                            Error: null
                        );
                    }
                });

                lock (SyncLock)
                {
                    if (_generation != gen) return;
                    StaticSettings.Scanner = scanner;
                    var totalTracks = scanner.MusicBySource.Values.Sum(l => l.Count);
                    var totalSources = scanner.AvailableSources.Count;
                    _status = new StartupLoadStatus(
                        State: "ready",
                        Stage: "ready",
                        CurrentSource: "",
                        CompletedSources: totalSources,
                        TotalSources: totalSources,
                        ScannedCount: totalTracks,
                        TotalTracks: totalTracks,
                        Error: null
                    );
                }
            }
            catch (Exception ex)
            {
                Log.Error("后台加载游戏数据失败", ex);
                lock (SyncLock)
                {
                    if (_generation != gen) return;
                    _status = new StartupLoadStatus(
                        State: "error",
                        Stage: "error",
                        CurrentSource: "",
                        CompletedSources: 0,
                        TotalSources: 0,
                        ScannedCount: 0,
                        TotalTracks: 0,
                        Error: ex.Message
                    );
                }
            }
        });
    }

    public static void MarkReady(MusicScanner scanner)
    {
        lock (SyncLock)
        {
            _generation++;
            var totalTracks = scanner.MusicBySource.Values.Sum(l => l.Count);
            var totalSources = scanner.AvailableSources.Count;
            _status = new StartupLoadStatus(
                State: "ready",
                Stage: "ready",
                CurrentSource: "",
                CompletedSources: totalSources,
                TotalSources: totalSources,
                ScannedCount: totalTracks,
                TotalTracks: totalTracks,
                Error: null
            );
        }
    }
}
