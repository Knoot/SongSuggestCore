using Actions;
using PlayerScores;
using Settings;
using SongLibraryNS;
using SongSuggestNS;
using WebDownloading;

internal static class PlayedScoreOwnershipTests
{
    public static void Run(Action<bool, string> check)
    {
        CheckFirstScore("A", check);
        CheckFirstScore("-1", check);
        foreach (bool recordLocal in new[] { false, true })
        {
            CheckCorruptLocal(recordLocal, check);
            CheckLockedExternalCaches(recordLocal, check);
        }
    }

    private static void CheckFirstScore(string initialPlayer, Action<bool, string> check)
    {
        WithCore(initialPlayer, (core, paths, _) =>
        {
            var previousPlayer = core.activePlayer;
            var previousSong = core.songLibrary.GetID("Standard", "Expert", new string('A', 40));
            var playedSong = core.songLibrary.GetID("Standard", "Expert", new string('B', 40));
            var sessionOnlySong = core.songLibrary.GetID("Standard", "Expert", new string('C', 40));
            var previousLocalPath = Path.Combine(paths.activePlayerDataPath, "LocalA.json");
            if (initialPlayer == "A")
                check(core.TryRecordPlayedScore(initialPlayer, previousSong, 0.86, "", recordLocal: true), "Could not seed account A");

            string? previousLocal = File.Exists(previousLocalPath) ? File.ReadAllText(previousLocalPath) : null;
            var filesBefore = Directory.GetFiles(paths.activePlayerDataPath).OrderBy(path => path).ToArray();
            foreach (string? invalidOwner in new[] { null, "", "  ", "-1" })
                check(!core.TryRecordPlayedScore(invalidOwner!, playedSong, 0.95, "", recordLocal: true), "Accepted an unavailable platform ID");
            check(ReferenceEquals(previousPlayer, core.activePlayer) && core.activePlayerID == initialPlayer, "Unknown owner changed the active player");
            check(!previousPlayer.Contains(playedSong, ScoreLocation.SessionScores), "Unknown owner wrote a Session score");
            check(filesBefore.SequenceEqual(Directory.GetFiles(paths.activePlayerDataPath).OrderBy(path => path)) &&
                (!File.Exists(previousLocalPath) || File.ReadAllText(previousLocalPath) == previousLocal), "Unknown owner wrote a Local score");

            const string newPlayer = "B";
            core.fileHandler.SaveScoreCollection(new ScoreCollection
            {
                PlayerScores = new List<PlayerScore>
                {
                    new PlayerScore { SongID = previousSong.GetSong().internalID, Accuracy = 0.90 }
                }
            }, "LocalB");
            check(core.TryRecordPlayedScore(newPlayer, playedSong, 0.97, "NF", recordLocal: true), $"{initialPlayer} -> B rejected the first score");
            check(core.songSuggest == null && core.oldestSongs == null, "Score was only recorded after generation");
            check(core.activePlayer.PlayerID == newPlayer && core.activePlayerID == newPlayer, "Core did not bind to B");
            check(core.activePlayer.ActiveScoreLocations.Contains(ScoreLocation.SessionScores) &&
                core.activePlayer.GetScoreLocation(ScoreLocation.SessionScores).GetScore(playedSong)?.Accuracy == 0.97, "B cannot see its Session score");
            check(!core.activePlayer.Contains(previousSong, ScoreLocation.SessionScores) &&
                !previousPlayer.Contains(playedSong, ScoreLocation.SessionScores), "Session scores crossed accounts");
            var savedB = core.fileHandler.LoadScoreCollection("LocalB").PlayerScores;
            check(savedB.Count == 2 && savedB.Any(score => score.SongID == previousSong.GetSong().internalID && score.Accuracy == 0.90) &&
                savedB.Any(score => score.SongID == playedSong.GetSong().internalID && score.Accuracy == 0.97 && score.Modifiers == "NF"),
                "B lost existing Local history or did not save the new score");
            check(initialPlayer != "A" || File.ReadAllText(previousLocalPath) == previousLocal, "B changed LocalA.json");
            check(!File.Exists(Path.Combine(paths.activePlayerDataPath, "Local-1.json")), "An unbound Local file was created");

            var playerB = core.activePlayer;
            check(core.TryRecordPlayedScore(newPlayer, sessionOnlySong, 0.94, "", recordLocal: false), "Session-only score was rejected");
            core.RefreshActivePlayer();
            check(ReferenceEquals(playerB, core.activePlayer) &&
                playerB.Contains(playedSong, ScoreLocation.SessionScores) && playerB.Contains(sessionOnlySong, ScoreLocation.SessionScores),
                "A same-owner write or refresh discarded Session scores");
            check(!playerB.Contains(sessionOnlySong, ScoreLocation.LocalScores) &&
                core.fileHandler.LoadScoreCollection("LocalB").PlayerScores.Count == 2, "Session-only score was written to Local");
            Console.WriteLine($"PASS score ownership {initialPlayer} -> B before generation and unavailable platform ID");
        });
    }

    private static void CheckCorruptLocal(bool recordLocal, Action<bool, string> check)
    {
        WithCore("A", (core, paths, log) =>
        {
            var played = core.songLibrary.GetID("Standard", "Expert", new string('B', 40));
            var recoveryPlay = core.songLibrary.GetID("Standard", "Expert", new string('C', 40));
            string localPath = Path.Combine(paths.activePlayerDataPath, "LocalB.json");
            string legacyPath = Path.Combine(paths.activePlayerDataPath, "Local Scores.json");
            byte[] original = System.Text.Encoding.UTF8.GetBytes(recordLocal ? """{"PlayerScores":[null]}""" : "[broken");
            File.WriteAllBytes(localPath, original);
            File.WriteAllText(legacyPath, "[]");

            check(core.TryRecordPlayedScore("B", played, 0.95, "", recordLocal), "Invalid Local history blocked the Session score");
            var player = core.activePlayer;
            check(player.PlayerID == "B" && player.Contains(played, ScoreLocation.SessionScores) &&
                !player.Contains(played, ScoreLocation.LocalScores), "Invalid Local history did not isolate the Session score");
            check(File.ReadAllBytes(localPath).SequenceEqual(original), "Recording overwrote unreadable Local history");
            check(log.ToString().Contains("Local writes are blocked") == recordLocal, "Session-only recording opened Local or Local recording failed silently");

            Generate(core);
            check(ReferenceEquals(player, core.activePlayer) && player.Contains(played, ScoreLocation.SessionScores), "Generation lost B's Session score");
            check(File.ReadAllBytes(localPath).SequenceEqual(original) && File.Exists(legacyPath), "Generation overwrote unreadable Local history or deleted its legacy input");

            core.fileHandler.SaveScoreCollection(new ScoreCollection
            {
                PlayerScores = new List<PlayerScore> { new() { SongID = played.GetSong().internalID, Accuracy = 0.91 } }
            }, "LocalB");
            check(core.TryRecordPlayedScore("B", recoveryPlay, 0.97, "", recordLocal: true), "Recording did not resume after Local recovery");
            var recovered = core.fileHandler.LoadScoreCollection("LocalB").PlayerScores;
            check(recovered.Count == 2 && recovered.Any(score => score.SongID == played.GetSong().internalID && score.Accuracy == 0.91) &&
                recovered.Any(score => score.SongID == recoveryPlay.GetSong().internalID && score.Accuracy == 0.97),
                "Recording after recovery did not retain restored history or persisted the rejected Local score");
            Console.WriteLine($"PASS corrupt Local protection and recovery (recordLocal={recordLocal})");
        });
    }

    private static void CheckLockedExternalCaches(bool recordLocal, Action<bool, string> check)
    {
        WithCore("A", (core, paths, _) =>
        {
            var played = core.songLibrary.GetID("Standard", "Expert", new string('C', 40));
            var cached = core.songLibrary.GetID("Standard", "Expert", new string('D', 40));
            var scores = new ScoreCollection
            {
                PlayerScores = new List<PlayerScore> { new() { SongID = cached.GetSong().internalID, Accuracy = 0.9 } }
            };
            scores.ScoresMeta.DataVersion = "pb1:2:C";
            scores.ScoresMeta.LastSuccessfulFullRefresh = DateTime.UtcNow;
            scores.PlayerScores[0].TimeSet = DateTime.UtcNow;
            core.fileHandler.SaveScoreCollection(scores, "SS-v2-r2-C");
            core.fileHandler.SaveScoreCollection(scores, "BLC");

            using (File.Open(Path.Combine(paths.activePlayerDataPath, "SS-v2-r2-C.json"), FileMode.Open, FileAccess.Read, FileShare.None))
            using (File.Open(Path.Combine(paths.activePlayerDataPath, "BLC.json"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                check(core.TryRecordPlayedScore("C", played, 0.95, "", recordLocal), "Locked external caches blocked the new profile's recording");
            }
            var player = core.activePlayer;
            check(player.PlayerID == "C" && player.Contains(played, ScoreLocation.SessionScores), "The result was not recorded in Session C");
            check(File.Exists(Path.Combine(paths.activePlayerDataPath, "LocalC.json")) == recordLocal &&
                player.Contains(played, ScoreLocation.LocalScores) == recordLocal, "Local persistence did not respect recordLocal");
            check(!player.Contains(cached, ScoreLocation.ScoreSaber) && !player.Contains(cached, ScoreLocation.BeatLeader),
                "Recording inspected external score caches");

            core.CoreSettings.UseScoreSaberLeaderboard = true;
            core.CoreSettings.UseBeatLeaderLeaderboard = true;
            core.webDownloader = new UnavailableScoreSaber();
            core.RefreshActivePlayer();
            Generate(core);
            check(ReferenceEquals(player, core.activePlayer) && player.Contains(played, ScoreLocation.SessionScores), "Loading external scores discarded Session C");
            check(player.Contains(cached, ScoreLocation.ScoreSaber) && player.Contains(cached, ScoreLocation.BeatLeader),
                "First generation did not load both unlocked external caches");
            Console.WriteLine($"PASS locked external caches and first generation (recordLocal={recordLocal})");
        });
    }

    private static void Generate(SongSuggest core)
    {
        core.GenerateSongSuggestions(new SongSuggestSettings
        {
            PlayerID = core.activePlayerID,
            Leaderboard = LeaderboardType.ScoreSaber,
            PlaylistSettings = new PlaylistSettings { fileName = "ownership" }
        });
    }

    private sealed class UnavailableScoreSaber : WebDownloader
    {
        internal override Newtonsoft.Json.Linq.JObject GetPersonalBests(string playerID, int page)
            => null!;
        internal override string GetSuggestions(string owner) => @"{""playNext"":[],""improve"":[]}";
    }

    private static void WithCore(string initialPlayer, Action<SongSuggest, FilePathSettings, StringWriter> run)
    {
        var root = Directory.CreateTempSubdirectory("SongSuggestCore-ownership-");
        SongSuggest? core = null;
        using var log = new StringWriter();
        try
        {
            var paths = new FilePathSettings(root.FullName);
            core = new SongSuggest(new CoreSettings
            {
                FilePathSettings = paths,
                UserID = initialPlayer,
                Log = log,
                UseScoreSaberLeaderboard = false,
                UpdateScoreSaberLeaderboard = false,
                UseAccSaberLeaderboard = false,
                UpdateAccSaberLeaderboard = false,
                UseBeatLeaderLeaderboard = false,
                UpdateBeatLeaderLeaderboard = false,
                ValidateCacheFilesOnInitialize = false
            });
            core.webDownloader = new UnavailableScoreSaber();
            run(core, paths, log);
        }
        finally
        {
            if (core != null) SongLibrary.ClearActiveLibrary(core.songLibrary);
            SongSuggest.MainInstance = null;
            root.Delete(recursive: true);
        }
    }
}
