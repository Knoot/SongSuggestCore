using Data;
using FileHandling;
using LinkedData;
using Settings;
using SongSuggestNS;

internal static class CacheRecoveryTests
{
    public static void Run(Action<bool, string> check, Action<Action, string> throws)
    {
        string root = Path.Combine(Path.GetTempPath(), "SongSuggestCore.RecoveryTests", Guid.NewGuid().ToString("N"));
        var previous = SongSuggest.MainInstance;
        Directory.CreateDirectory(root);
        try
        {
            SongSuggest.MainInstance = null;
            var core = new SongSuggest(Options(root));
            string top = Path.Combine(root, "Top10KPlayers.json");
            check(!File.Exists(top), "Startup created a retired ScoreSaber population");
            File.WriteAllText(top, "legacy rollback data");
            var options = Options(root);
            options.LoadRuntimeDataOnInitialize = true;
            options.UseScoreSaberLeaderboard = true;
            SongSuggest.MainInstance = null;
            core = new SongSuggest(options);
            check(File.ReadAllText(top) == "legacy rollback data" && core.status == "Ready",
                "ScoreSaber startup inspected or replaced the obsolete population");

            string retryRoot = Path.Combine(root, "retry");
            Directory.CreateDirectory(retryRoot);
            File.WriteAllText(Path.Combine(retryRoot, "SongLibrary.json"), "{");
            SongSuggest.MainInstance = null;
            throws(() => new SongSuggest(Options(retryRoot)), "Failed startup succeeded");
            check(SongSuggest.MainInstance == null, "Failed constructor retained the global instance");
            File.WriteAllText(Path.Combine(retryRoot, "SongLibrary.json"), "[]");
            var retry = new SongSuggest(Options(retryRoot));
            check(ReferenceEquals(retry, SongSuggest.MainInstance) && retry.status == "Ready", "Startup retry did not recover");
        }
        finally
        {
            SongSuggest.MainInstance = previous;
            previous?.songLibrary.SetActive();
            Directory.Delete(root, true);
        }
    }

    private static CoreSettings Options(string root) => new CoreSettings { FilePathSettings = new FilePathSettings(root),
        UseScoreSaberLeaderboard = false, UseAccSaberLeaderboard = false, UseBeatLeaderLeaderboard = false,
        UpdateScoreSaberLeaderboard = false, UpdateAccSaberLeaderboard = false, UpdateBeatLeaderLeaderboard = false,
        ValidateCacheFilesOnInitialize = false, LoadRuntimeDataOnInitialize = false };
}
