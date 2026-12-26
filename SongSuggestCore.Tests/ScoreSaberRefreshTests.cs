using Actions;
using PlayerScores;
using Settings;
using SongLibraryNS;
using SongSuggestNS;
using SS = ScoreSabersJson;

internal static class ScoreSaberRefreshTests
{
    public static void Run(Action<bool, string> check)
    {
        var root = Directory.CreateTempSubdirectory("SongSuggestCore-ss-refresh-");
        var previous = SongSuggest.MainInstance;
        SongSuggest.MainInstance = null;
        try
        {
            var paths = new FilePathSettings(root.FullName);
            using var log = new StringWriter();
            string? reportedStatus = null;
            var core = new SongSuggest(new CoreSettings
            {
                UserID = "test",
                FilePathSettings = paths,
                Log = log,
                StatusChanged = value => reportedStatus = value,
                UseScoreSaberLeaderboard = true,
                UpdateScoreSaberLeaderboard = false,
                UseAccSaberLeaderboard = false,
                UpdateAccSaberLeaderboard = false,
                UseBeatLeaderLeaderboard = false,
                UpdateBeatLeaderLeaderboard = false,
                ValidateCacheFilesOnInitialize = false,
                LoadRuntimeDataOnInitialize = false
            });
            var downloader = new ScoreDownloader();
            core.webDownloader = downloader;
            var first = AddSong(core, 10, 'A');
            var second = AddSong(core, 20, 'B');
            var old = AddSong(core, 30, 'C');
            var manuallyCorrected = AddSong(core, 332538, 'D');
            const string cacheName = "SStest";
            string path = Path.Combine(paths.activePlayerDataPath, cacheName + ".json");
            ScoreSaberPlayerScoreManager Manager() => (ScoreSaberPlayerScoreManager)core.activePlayer.GetScoreLocation(ScoreLocation.ScoreSaber);

            var legacy = new ScoreCollection
            {
                PlayerScores = new List<PlayerScore> { new() { SongID = old.GetSong().internalID, RatedScore = 90, TimeSet = ScoreTime(1) } }
            };
            legacy.ScoresMeta.DataVersion = "67.2";
            core.fileHandler.SaveScoreCollection(legacy, cacheName);
            string original = File.ReadAllText(path);

            core.filesMeta.top10kVersion = "67.2";
            downloader.Reply = _ => Page(1, 2, Score(30, 1, 90));
            core.RefreshActivePlayer();
            check(Manager().GetScore(old)?.RatedScore == 90 && File.ReadAllText(path) == original &&
                downloader.Pages.SequenceEqual(new[] { 1 }), "A compatible nonempty legacy cache lost incremental refresh");

            core.filesMeta.top10kVersion = "67.3";
            core.activePlayer.Load();
            downloader.Reply = _ => new SS.PlayerScoreCollection();
            core.songBanning = new BanLike.SongBanning { songSuggest = core };
            core.GenerateOldestSongs(new OldAndNewSettings { scoreSaberID = "test", playlistSettings = new PlaylistSettings() });
            Manager().Save();
            check(File.ReadAllText(path) == original, "Loading or saving after page one failed destroyed the old ScoreSaber file");
            check(!Manager().Contains(old) && Manager().GetRatedScore(old, LeaderboardType.ScoreSaber) == 0 &&
                Manager().GetRankedScoreIDs(SongCategory.ScoreSaber).Count == 0 && !Manager().GetBeatLeaderScores(old).Any(),
                "Incompatible ScoreSaber results were exposed to readers");
            check(log.ToString().Contains("history is unavailable for data version 67.3"), "Missing ScoreSaber history was not diagnosed");
            check(core.status == reportedStatus && reportedStatus == "ScoreSaber history unavailable. Retry update.",
                "Completing playlist generation hid the ScoreSaber history warning");

            var firstPage = Page(1, 2, Score(10, 2, 100));
            foreach (var badPage in new[] { null, Page(2, 2), Page(1, 2, Score(20, 1, 200)),
                Page(2, 2, Score(10, 2, 100)), Page(2, 3, Score(20, 1, 200)) })
            {
                downloader.Reply = page => page == 1 ? firstPage : badPage;
                core.RefreshActivePlayer();
                check(File.ReadAllText(path) == original && !Manager().Contains(first), "An incomplete ScoreSaber refresh published partial history");
            }

            foreach (var invalidScore in new[]
            {
                Score(10, 2, 100, maxScore: 0), Score(10, 2, 100, maxScore: -100),
                Score(10, 2, 100, baseScore: -1), Score(10, 2, 100, baseScore: 1001),
                Score(10, 2, float.NaN), Score(10, 2, float.PositiveInfinity), Score(10, 2, -1)
            })
            {
                downloader.Reply = _ => Page(1, 1, invalidScore);
                core.RefreshActivePlayer();
                check(File.ReadAllText(path) == original && !Manager().Contains(first) && !Manager().BeatLeaderScoresCurrent,
                    "Invalid ScoreSaber score replaced the previous version or completed a full refresh");
            }

            downloader.Reply = page => page == 1 ? firstPage : Page(2, 2, Score(20, 1, 200, maxScore: 0));
            core.RefreshActivePlayer();
            check(File.ReadAllText(path) == original && !Manager().Contains(first), "An invalid later score published an earlier page");

            downloader.Reply = page => page == 1 ? firstPage : Page(2, 2, Score(999, 1, 1));
            core.RefreshActivePlayer();
            var complete = core.fileHandler.LoadScoreCollection(cacheName);
            check(complete.Validate("67.3") && complete.ScoresMeta.LastSuccessfulFullRefresh.HasValue &&
                complete.PlayerScores.Count == 1 && Manager().Contains(first) && !Manager().Contains(old),
                "A complete refresh did not replace old results or counted only songs known by the library");
            string current = File.ReadAllText(path);

            downloader.Reply = page => page == 1 ? Page(1, 2, Score(10, 3, 300)) : null;
            core.RefreshActivePlayer();
            check(Manager().GetScore(first)?.RatedScore == 100 && File.ReadAllText(path) == current,
                "Failed incremental refresh modified the live PlayerScore or its saved copy");
            check(core.status == reportedStatus && reportedStatus == "ScoreSaber refresh failed. Using saved history.",
                "The user was not told that ScoreSaber used saved history after an incremental failure");

            downloader.Reply = page => page == 1 ? Page(1, 3, Score(20, 3, 200)) : Page(2, 3, Score(10, 2, 100));
            string blocked = Path.Combine(root.FullName, "blocked");
            File.WriteAllText(blocked, "file blocks creation of a directory at this path");
            paths.activePlayerDataPath = "blocked";
            try { core.RefreshActivePlayer(); }
            finally { paths.activePlayerDataPath = "Players"; }
            check(Manager().GetScore(first)?.RatedScore == 100 && !Manager().Contains(second) && File.ReadAllText(path) == current,
                "Write failure published staged ScoreSaber history");

            downloader.Pages.Clear();
            core.RefreshActivePlayer();
            check(downloader.Pages.SequenceEqual(new[] { 1, 2 }) && Manager().Contains(first) && Manager().Contains(second) &&
                core.fileHandler.LoadScoreCollection(cacheName).ScoresMeta.LastSuccessfulFullRefresh == complete.ScoresMeta.LastSuccessfulFullRefresh,
                "Incremental retry did not stop at the cached score and preserve the full refresh marker");
            check(core.status == "Ready" && reportedStatus == core.status, "The ScoreSaber warning persisted after a successful refresh");

            var legacyEmpty = new ScoreCollection();
            legacyEmpty.ScoresMeta.DataVersion = "67.3";
            core.fileHandler.SaveScoreCollection(legacyEmpty, cacheName);
            core.activePlayer.Load();
            downloader.Reply = _ => new SS.PlayerScoreCollection { metadata = new SS.Metadata { page = 1, itemsPerPage = 1 }, playerScores = [] };
            core.RefreshActivePlayer();
            check(!Manager().BeatLeaderScoresCurrent && !core.fileHandler.LoadScoreCollection(cacheName).ScoresMeta.LastSuccessfulFullRefresh.HasValue,
                "Missing pagination total falsely confirmed empty ScoreSaber history");
            downloader.Reply = _ => Page(1, 0);
            core.RefreshActivePlayer();
            var confirmedEmpty = core.fileHandler.LoadScoreCollection(cacheName);
            check(confirmedEmpty.PlayerScores.Count == 0 && confirmedEmpty.ScoresMeta.LastSuccessfulFullRefresh.HasValue &&
                Manager().BeatLeaderScoresCurrent, "An empty API history could not replace the unconfirmed legacy empty cache");
            string empty = File.ReadAllText(path);
            core.activePlayer.Load();
            core.RefreshActivePlayer();
            check(Manager().BeatLeaderScoresCurrent && File.ReadAllText(path) == empty, "Confirmed empty history was treated as needing a full refresh");

            string firstId = first.GetSong().internalID;
            var cachedScore = new PlayerScore { SongID = firstId, TimeSet = ScoreTime(2), Accuracy = 0.95, RatedScore = 100 };
            foreach (var invalidRecord in new PlayerScore[]
            {
                cachedScore, new() { SongID = firstId.ToLowerInvariant() }, null!,
                new() { SongID = " " }, new() { SongID = second.GetSong().internalID, Accuracy = double.PositiveInfinity },
                new() { SongID = second.GetSong().internalID, RatedScore = float.NaN }
            })
            {
                var corrupt = new ScoreCollection { PlayerScores = new List<PlayerScore> { cachedScore, invalidRecord } };
                corrupt.ScoresMeta.DataVersion = "67.3";
                corrupt.ScoresMeta.LastSuccessfulFullRefresh = DateTime.UtcNow;
                core.fileHandler.SaveScoreCollection(corrupt, cacheName);
                string originalCorrupt = File.ReadAllText(path);
                core.activePlayer.Load();
                check(!Manager().BeatLeaderScoresCurrent && !Manager().Contains(first) && Manager().GetScoreIDs().Count == 0,
                    "Invalid on-disk records were visible before the next ScoreSaber refresh");

                downloader.Pages.Clear();
                downloader.Reply = _ => null;
                core.RefreshActivePlayer();
                Manager().Save();
                check(downloader.Pages.SequenceEqual(new[] { 1 }) && File.ReadAllText(path) == originalCorrupt && !Manager().Contains(first),
                    "Invalid cached records blocked page one or their file was replaced before recovery");

                downloader.Pages.Clear();
                downloader.Reply = page => page == 1 ? firstPage : Page(2, 2, Score(332538, 1, 200, maxScore: 0));
                core.RefreshActivePlayer();
                var rebuilt = core.fileHandler.LoadScoreCollection(cacheName);
                double correctedAccuracy = 950d / ManualData.SongMaxScore("332538", 0);
                check(downloader.Pages.SequenceEqual(new[] { 1, 2 }) && rebuilt.PlayerScores.Count == 2 && rebuilt.Validate("67.3") &&
                    rebuilt.ScoresMeta.LastSuccessfulFullRefresh.HasValue && Manager().GetAccuracy(manuallyCorrected) == correctedAccuracy &&
                    Manager().Contains(first) && core.status == "Ready", "Full recovery did not read all pages or apply the known maximum score correction");
            }

            File.WriteAllText(path, "legacy history in an unsupported format");
            core.activePlayer.Load();
            downloader.Reply = _ => null;
            core.RefreshActivePlayer();
            check(File.ReadAllText(path) == "legacy history in an unsupported format", "Unsupported ScoreSaber file was overwritten before refresh");
            core.SetUserID("new");
            core.RefreshActivePlayer();
            check(!File.Exists(Path.Combine(paths.activePlayerDataPath, "SSnew.json")), "Failed first refresh created a placeholder cache");
            Console.WriteLine("PASS ScoreSaber history refresh, failure recovery and legacy caches");
        }
        finally
        {
            if (SongSuggest.MainInstance != null) SongLibrary.ClearActiveLibrary(SongSuggest.MainInstance.songLibrary);
            SongSuggest.MainInstance = previous;
            previous?.songLibrary.SetActive();
            root.Delete(recursive: true);
        }
    }

    private static SongID AddSong(SongSuggest core, long id, char hash) => core.songLibrary.UpsertSong(new SS.LeaderboardInfo
    {
        id = id, songHash = new string(hash, 40), songName = $"Fixture {id}", ranked = true,
        difficulty = new SS.Difficulty { gameMode = "SoloStandard", difficulty = 7 }
    });

    private static DateTime ScoreTime(int day) => new(2026, 12, day, 0, 0, 0, DateTimeKind.Utc);

    private static SS.PlayerScore Score(long leaderboardId, int day, float pp, int baseScore = 950, int maxScore = 1000) => new()
    {
        leaderboard = new SS.LeaderboardInfo { id = leaderboardId, maxScore = maxScore, plays = 20 },
        score = new SS.Score { id = leaderboardId * 100 + day, timeSet = ScoreTime(day), pp = pp, baseScore = baseScore, rank = 2, modifiers = "" }
    };

    private static SS.PlayerScoreCollection Page(int page, int total, params SS.PlayerScore[] scores) => new()
    {
        metadata = new SS.Metadata { page = page, total = total, itemsPerPage = 1 }, playerScores = scores
    };

    private sealed class ScoreDownloader : WebDownloading.WebDownloader
    {
        public Func<int, SS.PlayerScoreCollection?> Reply = _ => null;
        public List<int> Pages { get; } = new();

        public override SS.PlayerScoreCollection GetScoreSaberPlayerScores(string playerID, string sorting, int count, int page)
        {
            Pages.Add(page);
            return Reply(page)!;
        }
    }
}
