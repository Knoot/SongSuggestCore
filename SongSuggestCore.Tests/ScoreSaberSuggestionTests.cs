using Actions;
using LinkedData;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Settings;
using SongLibraryNS;
using SongSuggestNS;
using System.Security.Cryptography;
using System.Text;
using WebDownloading;

internal static class ScoreSaberSuggestionTests
{
    private sealed class Fixture : WebDownloader
    {
        public int Calls, Checks, Pages;
        public Func<string> Reply = () => throw new TimeoutException();
        public (byte[] Manifest, byte[] Library) Catalog;
        internal override string GetSuggestions(string owner) { Calls++; return Reply(); }
        internal override JObject GetPersonalBests(string owner, int page) { Pages++; throw new IOException(); }
        internal override byte[] GetCatalogFile(string file)
        {
            if (file == "SongLibrary.meta") { Checks++; return Catalog.Manifest; }
            if (file == "SongLibrary.json") return Catalog.Library;
            throw new InvalidOperationException("Unexpected ranked catalog path: " + file);
        }
    }

    private static Song Map(int id, string mode = "Standard") => new()
    {
        name = $"Map {id}", hash = new string(id == 2 ? 'A' : (char)('A' + id - 1), 40),
        difficulty = "7", characteristic = mode, scoreSaberID = id.ToString(), maxScoreSaber = 1000,
        songCategory = SongCategory.ScoreSaber, njs = 15, nps = 5, seconds = 120, starScoreSaber = 8
    };

    private static JObject Row(Song song, double gain = 4) => JObject.FromObject(new
    {
        leaderboard = new { id = int.Parse(song.scoreSaberID), map = new { song.hash },
            difficulty = new { id = int.Parse(song.scoreSaberID), difficulty = 7, gameMode = "Solo" + song.characteristic },
            realm = new { realmId = 2, leaderboardStatus = "RANKED" } },
        accuracy = .95, pp = 450, gain
    });

    private static (byte[] Manifest, byte[] Library) Snapshot(Song[] songs, int day)
    {
        var data = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(songs));
        var sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        var json = JsonConvert.SerializeObject(new
        {
            schemaVersion = 1, scoreSaberRealmId = 2, generatedAtUtc = new DateTime(2026, 1, day, 0, 0, 0, DateTimeKind.Utc),
            revision = sha, sha256 = sha, size = data.Length, total = songs.Length, beatLeader = 2,
            scoreSaber = songs.Length - 1, shared = 1
        });
        return (Encoding.UTF8.GetBytes(json), data);
    }

    public static void Run(Action<bool, string> check, Action<Action, string> throws)
    {
        var previous = SongSuggest.MainInstance;
        var root = Directory.CreateTempSubdirectory("PPv3-lists-");
        try
        {
            var a = Map(1);
            var b = Map(2, "OneSaber");
            var c = Map(3);
            var bl = Map(4);
            var missing = Map(5);
            bl.songCategory = SongCategory.BeatLeader;
            c.songCategory |= SongCategory.BeatLeader;
            bl.beatLeaderID = "bl4"; c.beatLeaderID = "bl3";
            bl.starBeatLeader = c.starBeatLeader = 9;
            var ranked = Snapshot([a, b, c, bl], 1);
            var dir = root.CreateSubdirectory("RankedCatalog");
            File.WriteAllBytes(Path.Combine(dir.FullName, "SongLibrary.meta"), ranked.Manifest);
            File.WriteAllBytes(Path.Combine(dir.FullName, "SongLibrary.json"), ranked.Library);
            var meta = RankedCatalog.Parse(Encoding.UTF8.GetString(ranked.Manifest));
            throws(() => meta.Validate(ranked.Library[..^1]), "Truncated catalog accepted");
            foreach (string field in new[] { "scoreSaberRealmId", "schemaVersion" })
            {
                var altered = JObject.Parse(Encoding.UTF8.GetString(ranked.Manifest));
                altered[field] = 42;
                throws(() => RankedCatalog.Parse(altered.ToString()), "Invalid catalog " + field);
            }
            File.WriteAllText(Path.Combine(root.FullName, "Banned Songs.json"), """[{"songID":"1","expire":"2099-01-01T00:00:00Z"}]""");
            File.WriteAllText(Path.Combine(root.FullName, "Liked Songs.json"), """[{"songID":"2"}]""");
            var warnings = new List<string>();
            var options = new CoreSettings
            {
                Warning = warnings.Add,
                FilePathSettings = new FilePathSettings(root.FullName), RequireRankedCatalog = true,
                UseBeatLeaderLeaderboard = false, UseAccSaberLeaderboard = false, ValidateCacheFilesOnInitialize = false,
                UpdateAccSaberLeaderboard = false, UpdateBeatLeaderLeaderboard = false
            };
            var response = new JObject
            {
                ["playNext"] = new JArray(Row(a, 10), Row(bl, 2), Row(missing, 1), Row(b, 0.01)),
                ["improve"] = new JArray(Row(c))
            };
            response["improve"]![0]!["current"] = new JObject { ["pp"] = 390, ["accuracy"] = .93 };
            var overlap = (JObject)response.DeepClone();
            overlap["playNext"] = new JArray(Row(b), Row(c, 15), Row(a, 10), Row(missing));
            var combined = new ScoreSaberLists(overlap.ToString()).Ranked;
            check(combined.Select(x => x.LeaderboardId).SequenceEqual(new[] { "1", "2", "3", "5" }) &&
                combined[2].CurrentRawPp == 390, "Overlap lost PB, duplicated a map or changed stable gain order");
            overlap["playNext"] = new JArray();
            check(new ScoreSaberLists(overlap.ToString()).Ranked.Single().LeaderboardId == "3", "Empty playNext hid improve");
            overlap["playNext"] = new JArray(Row(b));
            overlap["improve"] = new JArray();
            check(new ScoreSaberLists(overlap.ToString()).Ranked.Single().LeaderboardId == "2", "Empty improve hid playNext");
            var api = new Fixture { Catalog = ranked, Reply = () => response.ToString() };
            SongSuggest Start()
            {
                SongSuggest.MainInstance = null;
                return new SongSuggest(options) { webDownloader = api };
            }
            var core = Start();
            check(core.songBanning.IsBanned((ScoreSaberID)"1") && core.songLiking.IsLiked((ScoreSaberID)"2"), "Legacy ban/like migration");
            var req = new SongSuggestSettings
            {
                PlayerID = "123", PlaylistLength = 1, UseLocalScores = true, IgnorePlayedDays = 0,
                PlaylistSettings = new PlaylistSettings { fileName = "fixture" }
            };
            RankedSongSuggest Generate()
            {
                core.GenerateSongSuggestions(req);
                return core.songSuggest;
            }
            var first = Generate();
            check(first.Predictions.Select(x => x.LeaderboardId).SequenceEqual(new[] { "1", "3", "4", "5", "2" }) &&
                first.sortedSuggestions.Count == 3 && first.filteredSuggestions.Count == 2 && first.Unmatched == 2 &&
                first.songSuggestIDs.Single().GetSong().scoreSaberID == "3", "Combined gain order, ranked identity, ban or playlist limit");
            var path = Path.Combine(root.FullName, "Playlists", "fixture.bplist");
            string playlist = File.ReadAllText(path);
            check((string?)JObject.Parse(playlist)["songs"]![0]!["hash"] == c.hash.ToLowerInvariant(), "Wrong exported song");
            req.PlaylistLength = 30;
            req.FilterSettings.minNjs = 99;
            check(Generate().songSuggestIDs.Count == 0 && File.ReadAllText(path) == playlist, "Empty result replaced playlist");
            req.FilterSettings.minNjs = 0;
            req.FilterSettings.ignoreOneSaber = true;
            check(Generate().songSuggestIDs.Single().GetSong().scoreSaberID == "3", "OneSaber filtering failed");
            req.FilterSettings.ignoreOneSaber = false;
            var merged = Generate();
            check(merged.songSuggestIDs.Select(x => x.GetSong().scoreSaberID).SequenceEqual(new[] { "3", "2" }),
                "Playlist did not combine improve and playNext by gain");
            var improve = merged.Predictions.Single(x => x.CurrentRawPp.HasValue);
            check(improve.CurrentRawPp == 390 && improve.RawPp == 450 && improve.Gain == 4 && api.Pages == 0 &&
                api.Calls == 1 && api.Checks == 1, "Filtering changed forecast or fetched data");
            req.IgnorePlayedAll = true;
            check(Generate().songSuggestIDs.Single().GetSong().scoreSaberID == "2" && api.Pages == 0,
                "Played filter ignored current PB or requested history");
            req.IgnorePlayedAll = false;
            req.IgnorePlayedDays = 7;
            throws(() => Generate(), "Missing PB history treated as unplayed");
            req.IgnorePlayedDays = 0;
            var f = new FilterSettings { minNjs = 15, maxNjs = 15, minNps = 5, maxNps = 5, minSeconds = 120, maxSeconds = 120,
                minScoreSaberStars = 8, maxScoreSaberStars = 8, minBeatLeaderStars = 9, maxBeatLeaderStars = 9 };
            check(RankedSongSuggest.SongMatchesMetadataFilters(c, f) && !RankedSongSuggest.SongMatchesMetadataFilters(a, f),
                "Exact filter boundaries or SS-only difficulty");
            foreach (string name in new[] { "Njs", "Nps", "Seconds", "ScoreSaberStars", "BeatLeaderStars" })
            {
                var filter = new FilterSettings();
                var min = typeof(FilterSettings).GetProperty("min" + name)!;
                min.SetValue(filter, 1000d);
                check(!RankedSongSuggest.SongMatchesMetadataFilters(c, filter), "Ignored min " + name);
                min.SetValue(filter, 0d);
                typeof(FilterSettings).GetProperty("max" + name)!.SetValue(filter, 1d);
                check(!RankedSongSuggest.SongMatchesMetadataFilters(c, filter), "Ignored max " + name);
            }
            string cache = Directory.GetFiles(options.FilePathSettings.activePlayerDataPath, "Suggestions*.json").Single();
            string saved = File.ReadAllText(cache);
            req.RefreshScoreSaber = true;
            foreach (var corrupt in new Action<JObject>[] {
                j => j["improve"]![0]!["leaderboard"]!["realm"]!["realmId"] = 1,
                j => j["playNext"]![0]!["accuracy"] = 1.01,
                j => j["playNext"]![0]!["gain"] = double.NaN,
                j => j["improve"]![0]!["current"]!["pp"] = -1,
                j => ((JArray)j["playNext"]!).Add(Row(a)),
                j => j.Remove("improve") })
            {
                var invalid = (JObject)response.DeepClone();
                corrupt(invalid);
                api.Reply = () => invalid.ToString();
                check(Generate().ResultSummary.Contains("ago") && File.ReadAllText(cache) == saved, "Corrupt suggestions published");
            }
            var now = DateTime.UtcNow;
            check(WebDownloader.RetryAfter("45", now) == now.AddSeconds(45) &&
                WebDownloader.RetryAfter(now.AddMinutes(2).ToString("R"), now) > now.AddMinutes(1), "Retry-After ignored");
            var limited = new WebDownloader();
            check(limited.ApplyRetry(429, "120", true), "429 was not recognized");
            api.Reply = () => limited.GetSuggestions(req.PlayerID);
            check(Generate().ResultSummary.Contains("ago") && File.ReadAllText(cache) == saved,
                "429 Retry-After did not preserve the saved response");
            check(warnings.Last().Contains("retry delay") && warnings.Last().Contains("Using saved response"),
                "Rate limit not reported with verbose logging disabled");
            api.Reply = () => throw new TimeoutException("private response text");
            check(Generate().ResultSummary.Contains("ago"), "Timeout discarded compatible suggestions");
            check(warnings.Last().Contains("TimeoutException") && !warnings.Last().Contains("private response text"),
                "Suggestion failure not reported safely");
            req.PlayerID = "456";
            throws(() => Generate(), "Suggestions crossed accounts");
            check(warnings.Last().Contains("No saved response"), "Missing suggestion failure without compatible cache");
            req.PlayerID = "123";
            req.RefreshScoreSaber = false;
            core = Start();
            int calls = api.Calls;
            check(Generate().Predictions.Count == 5 && calls == api.Calls, "Offline restart lost saved lists");
            req.RefreshScoreSaber = true;
            var gains = new JObject { ["playNext"] = new JArray(Row(b, 0)), ["improve"] = new JArray(Row(c, -1)) };
            api.Reply = () => gains.ToString();
            playlist = File.ReadAllText(path);
            var noGain = Generate();
            check(noGain.sortedSuggestions.Count == 0 && noGain.songSuggestIDs.Count == 0 &&
                noGain.ResultSummary.Contains("No predicted PP gain") && File.ReadAllText(path) == playlist,
                "Zero or negative gain survived or replaced the previous export");
            gains["playNext"] = new JArray(Row(b, 0.01));
            check(Generate().songSuggestIDs.Single().GetSong().scoreSaberID == "2", "Small positive gain was lost");
            gains["playNext"] = new JArray(Row(b, 0));
            gains["improve"] = new JArray(Row(c, 4));
            check(Generate().songSuggestIDs.Single().GetSong().scoreSaberID == "3", "Zero gain reached the export");
            api.Reply = () => response.ToString();
            core.AddSessionScore((ScoreSaberID)"3", .98, "");
            api.Catalog = Snapshot([a, b, c, bl, missing], 2);
            check(Generate().Unmatched == 1 && core.activePlayer.Contains((ScoreSaberID)"3", ScoreLocation.SessionScores),
                "Catalog update lost session or newly ranked map");
            api.Catalog = Snapshot([a, b, c, bl], 3);
            api.Catalog.Library[0] = 0;
            check(Generate().Unmatched == 1 && core.CatalogWarning != null, "Bad catalog replaced valid revision");
            check(warnings.Last().Contains("Catalog update failed"), "Failed catalog update not logged");
            // A server rollback can even predate the installed bundle. It must survive restart.
            var newerBundle = Snapshot([a, b, c, bl, missing], 4);
            File.WriteAllBytes(Path.Combine(dir.FullName, "SongLibrary.meta"), newerBundle.Manifest);
            File.WriteAllBytes(Path.Combine(dir.FullName, "SongLibrary.json"), newerBundle.Library);
            core = Start();
            api.Catalog = ranked;
            check(Generate().Unmatched == 2, "Older server-selected catalog was ignored");
            core = Start();
            check(!core.songLibrary.UIDStringToSong.ContainsKey(new ScoreSaberID { Value = "5" }.UniqueID), "Restart undid catalog rollback");
            api.Reply = () => """{"playNext":[],"improve":[]}""";
            playlist = File.ReadAllText(path);
            check(Generate().Predictions.Count == 0 && File.ReadAllText(path) == playlist, "Empty server list replaced export");
            api.Reply = () => { core.SetUserID("456"); return response.ToString(); };
            throws(() => Generate(), "Late reply published after player changed");
            check(File.ReadAllText(path) == playlist, "Stale reply replaced the playlist");
            api.Reply = () => response.ToString();
            req.RefreshScoreSaber = false;
            req.PlayerID = "789";
            calls = api.Calls;
            Task.WaitAll(Task.Run(Generate), Task.Run(Generate));
            check(api.Calls == calls + 1, "Concurrent generation did not share the response");
            req.PlayerID = "123";
            foreach (var source in new[] { LeaderboardType.AccSaber, LeaderboardType.AutoBalancer })
            {
                req.Leaderboard = source;
                throws(() => Generate(), "Missing player data not reported for " + source);
                var local = new SuggestSourceManager { songSuggest = core, leaderboardType = source };
                check(local.Leaderboard() == (source == LeaderboardType.AccSaber ? core.accSaberScoreBoard : core.autoBalancerScoreBoard),
                    "Incorrect population for " + source);
                var category = source == LeaderboardType.AccSaber ? SongCategory.AccSaberTrue : SongCategory.AutoBalancer;
                var seed = ((ScoreSaberID)"2").GetSong();
                var target = ((ScoreSaberID)"3").GetSong();
                seed.songCategory |= category;
                target.songCategory |= category;
                string Id(Song song) => source == LeaderboardType.AccSaber ? song.scoreSaberID : song.internalID;
                local.Leaderboard().LoadPlayers(new List<Top10kPlayer> {
                    new() { id = "other", rank = 1, top10kScore = new List<Top10kScore> {
                        new() { songID = Id(seed), pp = 300, rank = 1 },
                        new() { songID = Id(target), pp = 290, rank = 2 } } } });
                req.UseLikedSongs = true;
                req.FillLikedSongs = false;
                req.IgnoreNonImproveable = false;
                var generated = Generate();
                check(generated.songSuggestIDs.Single().GetSong().internalID == target.internalID,
                    source + " did not use its own player data");

            }
            Console.WriteLine("PASS PPv3 catalog, filters, server lists, offline caches and export");
        }
        finally
        {
            SongLibrary.ClearActiveLibrary(SongSuggest.MainInstance?.songLibrary);
            SongSuggest.MainInstance = previous;
            previous?.songLibrary.SetActive();
            root.Delete(true);
        }
    }
}
