using Actions;
using Newtonsoft.Json;
using Settings;
using SongLibraryNS;
using SongSuggestNS;
using System.Security.Cryptography;
using System.Text;

internal static class OnDemandBeatLeaderTests
{
    internal static void Run(string root, FakeBeatLeaderDownloader source, Action<bool, string> check, Action<Action, string> throws)
    {
        var previous = SongSuggest.MainInstance;
        var revision = source.Revision;
        try
        {
            string install = Path.Combine(root, "fresh");
            string bundle = Directory.CreateDirectory(Path.Combine(install, "RankedCatalog")).FullName;
            var maps = source.Songs.Select(s => new Song { hash = s.hash, characteristic = s.mode, difficulty = Song.GetDifficultyValue(s.difficulty),
                beatLeaderID = s.id, starBeatLeader = s.stars, songCategory = SongCategory.BeatLeader, name = s.name }).ToList();
            maps[0].scoreSaberID = "123";
            maps[0].songCategory |= SongCategory.ScoreSaber;
            maps[0].maxScoreSaber = 1000;
            maps[0].starScoreSaber = 5;
            var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(maps));
            string hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            File.WriteAllBytes(Path.Combine(bundle, "SongLibrary.json"), bytes);
            File.WriteAllText(Path.Combine(bundle, "SongLibrary.meta"), JsonConvert.SerializeObject(new {
                schemaVersion = 1, revision = hash, sha256 = hash, generatedAtUtc = DateTime.UtcNow, scoreSaberRealmId = 2,
                size = bytes.Length, scoreSaber = 1, beatLeader = maps.Count, shared = 1, total = maps.Count }));
            var options = new CoreSettings { FilePathSettings = new FilePathSettings(install), RequireRankedCatalog = true, UserID = "123",
                UseAccSaberLeaderboard = false, UpdateAccSaberLeaderboard = false, UpdateScoreSaberLeaderboard = false,
                UseScoreSaberLeaderboard = false, UseBeatLeaderLeaderboard = true, UpdateBeatLeaderLeaderboard = true };
            SongSuggest Start()
            {
                SongSuggest.MainInstance = null;
                return new SongSuggest(options) { webDownloader = source };
            }
            var core = Start();
            string manifest = Path.Combine(install, "BeatLeaderDataset.meta");
            check(core.status == "Ready" && !File.Exists(manifest) && core.BeatLeaderData.Manifest == null &&
                ((BeatLeaderID)maps[0].beatLeaderID).GetSong() == ((ScoreSaberID)"123").GetSong(), "Fresh install requires BL population for catalog lookup");
            var req = new SongSuggestSettings { PlayerID = "123", Leaderboard = LeaderboardType.BeatLeader,
                PlaylistLength = 3, IgnorePlayedDays = 0, IgnoreNonImproveable = false, UseLocalScores = true,
                PlaylistSettings = new PlaylistSettings { fileName = "on-demand" } };
            core.AddLocalScore((BeatLeaderID)maps[0].beatLeaderID, .975, "");
            source.Revision = 0;
            throws(() => core.GenerateSongSuggestions(req), "Missing BL connection silently generated a playlist");
            check(!File.Exists(manifest) && core.status == "Ready" && core.LastOperationError != null, "Failed first BL request committed data");
            source.Revision = revision;
            core.GenerateSongSuggestions(req);
            check(File.Exists(manifest) && core.songSuggest.songSuggestIDs.Count == 3, "First BL request did not recover and generate");
            string generation = core.BeatLeaderData.Manifest!.Generation;
            core = Start();
            check(core.BeatLeaderData.Manifest == null, "Restart eagerly loaded the complete BL population");
            source.Revision = 0;
            core.GenerateSongSuggestions(req);
            check(core.BeatLeaderData.Manifest?.Generation == generation && core.songSuggest.songSuggestIDs.Count == 3,
                "Failed network refresh lost the local generation");
        }
        finally
        {
            source.Revision = revision;
            SongSuggest.MainInstance = previous;
            previous?.songLibrary.SetActive();
        }
    }
}
