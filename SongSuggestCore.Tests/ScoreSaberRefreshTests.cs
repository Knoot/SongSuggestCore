using Actions;
using PlayerScores;
using Settings;
using SongLibraryNS;
using SongSuggestNS;
using SS = ScoreSabersJson;
using Newtonsoft.Json.Linq;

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
            var warnings = new List<string>();
            string? reportedStatus = null;
            var core = new SongSuggest(new CoreSettings
            {
                UserID = "test",
                FilePathSettings = paths,
                Log = log,
                Warning = warnings.Add,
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
            const string cacheName = "SS-v2-r2-test";
            string path = Path.Combine(paths.activePlayerDataPath, cacheName + ".json");
            ScoreSaberPlayerScoreManager Manager() => (ScoreSaberPlayerScoreManager)core.activePlayer.GetScoreLocation(ScoreLocation.ScoreSaber);

            var legacy = new ScoreCollection
            {
                PlayerScores = new List<PlayerScore> { new() { SongID = old.GetSong().internalID, RatedScore = 90, TimeSet = ScoreTime(1) } }
            };
            legacy.ScoresMeta.DataVersion = "67.2";
            core.fileHandler.SaveScoreCollection(legacy, "SStest");
            string legacyPath = Path.Combine(paths.activePlayerDataPath, "SStest.json");
            string originalLegacy = File.ReadAllText(legacyPath);
            core.fileHandler.SaveScoreCollection(legacy, cacheName);
            string original = File.ReadAllText(path);
            downloader.Reply = _ => new JObject();
            core.songBanning = new BanLike.SongBanning { songSuggest = core };
            core.GenerateOldestSongs(new OldAndNewSettings { scoreSaberID = "test", playlistSettings = new PlaylistSettings() });
            Manager().Save();
            check(File.ReadAllText(path) == original, "Loading or saving after page one failed destroyed the old ScoreSaber file");
            check(!Manager().Contains(old) && Manager().GetRatedScore(old, LeaderboardType.ScoreSaber) == 0 &&
                Manager().GetRankedScoreIDs(SongCategory.ScoreSaber).Count == 0 && !Manager().GetBeatLeaderScores(old).Any(),
                "Incompatible ScoreSaber results were exposed to readers");
            check(log.ToString().Contains("history is unavailable"), "Missing ScoreSaber history was not diagnosed");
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
            check(warnings.Last().Contains("page 2, row 1") && warnings.Last().Contains("InvalidDataException"),
                "Missing PB validation location");

            downloader.Reply = page => page == 1 ? firstPage : Page(2, 2, Score(999, 1, 1));
            core.RefreshActivePlayer();
            var complete = core.fileHandler.LoadScoreCollection(cacheName);
            check(complete.Validate("pb1:2:test") && complete.ScoresMeta.LastSuccessfulFullRefresh.HasValue &&
                complete.PlayerScores.Count == 2 && Manager().Contains(first) && !Manager().Contains(old),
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

            downloader.Reply = _ => Page(1, 2, Score(20, 3, 320));
            core.RefreshActivePlayer();
            check(Manager().GetScore(second)?.RatedScore == 320, "Same-time reweight lost");
            var valid = Score(10, 2, 150);
            foreach (var (field, value) in new (string, JToken)[] {
                ("score.player.id", "other"), ("score.personalBest", false), ("score.accuracy", 1.1),
                ("leaderboard.map.hash", "BuiltInLevel"),
                ("leaderboard.realm.realmId", 1), ("leaderboard.realm.leaderboardStatus", "UNKNOWN"),
                ("score.pp", JValue.CreateNull()), ("score.playOutcome", "FAIL") })
            {
                var invalid = (JObject)valid.DeepClone();
                invalid.SelectToken(field)!.Replace(value);
                downloader.Reply = _ => Page(1, 1, invalid);
                core.RefreshActivePlayer();
                check(Manager().GetScore(second)?.RatedScore == 320 && Manager().RefreshWarning != null, "Accepted invalid " + field);
            }
            var unranked = Score(10, 2, 0);
            unranked["leaderboard"]!["realm"] = new JObject { ["realmId"] = 1, ["leaderboardStatus"] = "UNRANKED" };
            downloader.Reply = _ => Page(1, 1, unranked);
            core.RefreshScoreSaberHistory("test");
            check(Manager().GetScore(first)?.Accuracy == .95 && Manager().GetScore(first)?.RatedScore == 0 &&
                !Manager().Contains(second), "Full refresh lost unranked accuracy or kept obsolete PB");
            unranked["leaderboard"]!["realm"]!["leaderboardStatus"] = "LOVED";
            core.RefreshScoreSaberHistory("test");
            check(Manager().Contains(first), "Observed zero-PP loved PB lost");
            unranked["leaderboard"]!["realm"]!["leaderboardStatus"] = "UNRANKED";
            unranked["leaderboard"]!["maxScore"] = 0;
            unranked["score"]!["accuracy"] = 0;
            core.RefreshScoreSaberHistory("test");
            check(Manager().Contains(first) && Manager().GetScore(first).ModifiersVerified == false,
                "Unrated legacy clear with unknown maximum lost played state");
            unranked["leaderboard"]!["map"]!["hash"] = new string('B', 32);
            core.RefreshScoreSaberHistory("test");
            check(!Manager().Contains(first) && Manager().BeatLeaderScoresCurrent, "Legacy hash matched a SHA1 song");
            unranked["leaderboard"]!["map"]!["hash"] = "BuiltInLevel";
            downloader.Pages.Clear();
            downloader.Reply = page => page == 1 ? Page(1, 2, unranked) : Page(2, 2, Score(20, 1, 200));
            core.RefreshScoreSaberHistory("test");
            check(downloader.Pages.SequenceEqual(new[] { 1, 2 }) && Manager().Contains(second) && !Manager().Contains(first) &&
                core.fileHandler.LoadScoreCollection(cacheName).PlayerScores.Count == 1,
                "A built-in level ID broke pagination or was imported as a SHA1 song");
            var goodHistory = File.ReadAllText(path);
            foreach (var (field, value) in new (string, JToken)[] {
                ("score.pp", 1), ("score.player.id", "someone"), ("score.personalBest", false),
                ("leaderboard.realm.realmId", 2), ("leaderboard.map.hash", ""), ("leaderboard.map.hash", JValue.CreateNull()),
                ("leaderboard.difficulty.id", 77), ("score.accuracy", 0.95) })
            {
                var invalid = (JObject)unranked.DeepClone();
                invalid.SelectToken(field)!.Replace(value);
                downloader.Reply = _ => Page(1, 1, invalid);
                core.RefreshActivePlayer();
                check(Manager().RefreshWarning != null && File.ReadAllText(path) == goodHistory,
                    "Non-SHA1 ID bypassed validation of " + field);
            }
            downloader.Reply = _ => throw new IOException("private response text");
            core.RefreshActivePlayer();
            check(warnings.Last().Contains("page 1") && warnings.Last().Contains("IOException") &&
                !warnings.Last().Contains("private response text"), "PB error not reported safely");
            check(File.ReadAllText(legacyPath) == originalLegacy, "Default realm history changed");

            var legacyEmpty = new ScoreCollection();
            legacyEmpty.ScoresMeta.DataVersion = "pb1:2:test";
            core.fileHandler.SaveScoreCollection(legacyEmpty, cacheName);
            core.activePlayer.Load();
            downloader.Reply = _ => new JObject { ["metadata"] = new JObject { ["page"] = 1, ["itemsPerPage"] = 1 }, ["data"] = new JArray() };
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
                corrupt.ScoresMeta.DataVersion = "pb1:2:test";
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
                downloader.Reply = page => page == 1 ? firstPage : Page(2, 2, Score(332538, 1, 200));
                core.RefreshActivePlayer();
                var rebuilt = core.fileHandler.LoadScoreCollection(cacheName);
                double correctedAccuracy = 0.95;
                check(downloader.Pages.SequenceEqual(new[] { 1, 2 }) && rebuilt.PlayerScores.Count == 2 && rebuilt.Validate("pb1:2:test") &&
                    rebuilt.ScoresMeta.LastSuccessfulFullRefresh.HasValue && Manager().GetAccuracy(manuallyCorrected) == correctedAccuracy &&
                    Manager().Contains(first) && core.status == "Ready", "Full recovery did not read all pages or use published PPv3 accuracy");
            }

            File.WriteAllText(path, "legacy history in an unsupported format");
            core.activePlayer.Load();
            downloader.Reply = _ => null;
            core.RefreshActivePlayer();
            check(File.ReadAllText(path) == "legacy history in an unsupported format", "Unsupported ScoreSaber file was overwritten before refresh");
            core.SetUserID("new");
            core.RefreshActivePlayer();
            check(!File.Exists(Path.Combine(paths.activePlayerDataPath, "SS-v2-r2-new.json")), "Failed first refresh created a placeholder cache");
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

    private static JObject Score(long leaderboardId, int day, float pp, int baseScore = 950, int maxScore = 1000)
    {
        char hash = leaderboardId switch { 10 => 'A', 20 => 'B', 30 => 'C', 332538 => 'D', _ => 'E' };
        return JObject.FromObject(new
        {
            leaderboard = new { id = leaderboardId, maxScore, totalScores = 20, map = new { hash = new string(hash, 40) },
                realm = new { realmId = 2, leaderboardStatus = "RANKED" },
                difficulty = new { id = leaderboardId, gameMode = "SoloStandard", difficulty = 7 } },
            score = new { id = leaderboardId * 100 + day, createdAt = ScoreTime(day).ToString("o"), pp,
                unmodifiedScore = baseScore, rank = 2, accuracy = .95, mods = Array.Empty<string>(),
                player = new { id = "test" }, personalBest = true, playOutcome = "CLEAR" }
        });
    }

    private static JObject Page(int page, int total, params JObject[] scores) => new()
    {
        ["metadata"] = JObject.FromObject(new { page, totalItems = total, itemsPerPage = 1, totalPages = total }),
        ["data"] = new JArray(scores)
    };

    private sealed class ScoreDownloader : WebDownloading.WebDownloader
    {
        public Func<int, JObject?> Reply = _ => null;
        public List<int> Pages { get; } = new();

        internal override JObject GetPersonalBests(string playerID, int page)
        {
            Pages.Add(page);
            return Reply(page)!;
        }
    }
}
