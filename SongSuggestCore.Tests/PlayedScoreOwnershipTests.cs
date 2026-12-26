using Actions;
using PlayerScores;
using Settings;
using SongLibraryNS;
using SongSuggestNS;

internal static class PlayedScoreOwnershipTests
{
    public static void Run(Action<bool, string> check)
    {
        CheckFirstScore("A", check);
        CheckFirstScore("-1", check);
    }

    private static void CheckFirstScore(string initialPlayer, Action<bool, string> check)
    {
        var root = Directory.CreateTempSubdirectory("SongSuggestCore-ownership-");
        SongSuggest? core = null;
        try
        {
            var paths = new FilePathSettings(root.FullName);
            core = new SongSuggest(new CoreSettings
            {
                FilePathSettings = paths,
                UserID = initialPlayer,
                UseScoreSaberLeaderboard = false,
                UpdateScoreSaberLeaderboard = false,
                UseAccSaberLeaderboard = false,
                UpdateAccSaberLeaderboard = false,
                UseBeatLeaderLeaderboard = false,
                UpdateBeatLeaderLeaderboard = false,
                ValidateCacheFilesOnInitialize = false
            });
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
        }
        finally
        {
            if (core != null) SongLibrary.ClearActiveLibrary(core.songLibrary);
            SongSuggest.MainInstance = null;
            root.Delete(recursive: true);
        }
    }
}
