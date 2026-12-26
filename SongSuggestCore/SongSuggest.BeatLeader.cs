using System;
using System.Linq;
using System.IO;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using BeatLeader;
using Curve;
using Data;
using LinkedData;
using Newtonsoft.Json;
using SongLibraryNS;

namespace SongSuggestNS
{
    public partial class SongSuggest
    {
        public BeatLeaderDataset BeatLeaderData { get; private set; }
        private readonly object operationLock = new object();
        public string LastOperationError { get; private set; }

        private bool DeferBeatLeaderData => CoreSettings.RequireRankedCatalog && CoreSettings.LoadRuntimeDataOnInitialize;

        // Invoked under operationLock when a request consumes BL player or recommendation data.
        private void LoadRequestedBeatLeaderData()
        {
            if (!DeferBeatLeaderData || beatLeaderScoreBoard != null) return;
            status = "Loading BeatLeader data";
            if (BeatLeaderData.Manifest == null) BeatLeaderData.Load();
            if (BeatLeaderData.Manifest == null)
                EnsureBeatLeaderCache(snapshotAlreadyChecked: true);
            else if (CoreSettings.UpdateBeatLeaderLeaderboard)
            {
                try { BeatLeaderData.Refresh(force: false, snapshotAlreadyChecked: true); }
                catch (Exception ex)
                {
                    CoreSettings.Warning?.Invoke("BeatLeader update failed; using the verified local generation. " + ex.GetType().Name);
                }
            }
            try { ApplyBeatLeaderDataset(); }
            catch { beatLeaderScoreBoard = null; throw; }
        }

        public void RefreshBeatLeaderData(bool force = false)
        {
            lock (operationLock)
            {
                BeatLeaderData.Refresh(force);
                ApplyBeatLeaderDataset();
            }
        }

        private void ApplyBeatLeaderDataset()
        {
            if (BeatLeaderData.Manifest == null)
            {
                beatLeaderScoreBoard = new Top10kPlayers { songSuggest = this, FormatName = "BeatLeader PPv4" };
                return;
            }
            if (catalog == null)
            {
                var songs = songLibrary.UIDStringToSong.Values.Distinct().ToList();
                foreach (var song in songs.Where(s => (s.songCategory & SongCategory.BeatLeader) != 0))
                {
                    song.songCategory &= ~SongCategory.BeatLeader;
                    song.starBeatLeader = song.starAccBeatLeader = song.starPassBeatLeader = song.starTechBeatLeader = 0;
                    song.beatLeaderID = null;
                }
                songLibrary.ResetLibraryLinks();
                foreach (var song in BeatLeaderData.Songs) songLibrary.UpsertSong(song);
                songLibrary.Save();
            }
            status = "Loading BeatLeader recommendation data";
            var known = new HashSet<string>(BeatLeaderData.Songs.Where(s =>
                songLibrary.UIDStringToSong.TryGetValue(InternalID.GetUID(Song.GetInternalID(s.mode, s.difficulty, s.hash)), out var map) &&
                map.beatLeaderID == s.id && (map.songCategory & SongCategory.BeatLeader) != 0).Select(s => s.id));
            string inputKey = GetBeatLeaderBoardCacheKey(known);
            if (!TryLoadBeatLeaderBoard(inputKey))
                RebuildBeatLeaderBoard(known, inputKey);

            if (filesMeta.beatLeaderSongsUpdated != BeatLeaderData.Manifest.Revision ||
                filesMeta.beatLeaderLeaderboardUpdated != BeatLeaderData.Manifest.Revision)
            {
                filesMeta.beatLeaderSongsUpdated = filesMeta.beatLeaderLeaderboardUpdated = BeatLeaderData.Manifest.Revision;
                fileHandler.SaveFilesMeta(filesMeta);
            }
            activePlayer?.CachedRankings.Clear();
            log?.WriteLine($"BL {BeatLeaderCurve.ModelVersion}, context=noMods, revision={BeatLeaderData.Revision}, maps={BeatLeaderData.Ratings.Count}");
        }

        private void RebuildBeatLeaderBoard(HashSet<string> known, string inputKey)
        {
            status = "Building BeatLeader recommendation data";
            var players = BeatLeaderData.Players.Select(p => new Top10kPlayer
            {
                id = p.id,
                name = p.name,
                rank = p.rank,
                top10kScore = p.top10kScore.Where(s => known.Contains(s.songID))
                    .Select(s => new Top10kScore { songID = s.songID, pp = s.pp, rank = s.rank }).ToList()
            }).Where(p => p.top10kScore.Count >= 20).ToList();
            if (players.Count == 0) throw new InvalidDataException("PPv4 population has no supported profiles.");
            var distributed = BuildComparativeBestLeaderboard(players);
            beatLeaderScoreBoard = new Top10kPlayers { songSuggest = this, FormatName = "BeatLeader PPv4" };
            if (CoreSettings.FilterScoreSaberBiasInBeatLeader)
            {
                var ranked = new HashSet<SongID>(SongLibrary.GetAllRankedSongIDs(SongCategory.ScoreSaber));
                distributed.top10kPlayers = distributed.top10kPlayers
                    .Where(p => p.top10kScore.Any(s => !ranked.Contains((BeatLeaderID)s.songID))).ToList();
            }
            beatLeaderScoreBoard.LoadPlayers(distributed.top10kPlayers);
            string payload = JsonConvert.SerializeObject(beatLeaderScoreBoard.top10kPlayers);
            BeatLeaderDataset.AtomicWrite(BeatLeaderBoardPath, payload);
            try
            {
                using (var sha = SHA256.Create())
                {
                    string hash = Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(payload)));
                    BeatLeaderDataset.AtomicWrite(BeatLeaderBoardCachePath,
                        JsonConvert.SerializeObject(new BeatLeaderBoardCache { InputKey = inputKey, Hash = hash }));
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                log?.WriteLine("Could not save BeatLeader recommendation cache metadata: " + ex.Message);
            }
        }

        private string BeatLeaderBoardPath => Path.Combine(fileHandler.filePathSettings.leaderboardPath, "BeatLeaderLeaderboard.json");
        private string BeatLeaderBoardCachePath => Path.Combine(fileHandler.filePathSettings.leaderboardPath, "BeatLeaderLeaderboardCache.meta");

        private sealed class BeatLeaderBoardCache
        {
            public string InputKey { get; set; }
            public string Hash { get; set; }
        }

        private string GetBeatLeaderBoardCacheKey(HashSet<string> known)
        {
            var manifest = BeatLeaderData.Manifest;
            bool filterBias = CoreSettings.FilterScoreSaberBiasInBeatLeader;
            var scoreSaberIds = filterBias
                ? new HashSet<SongID>(SongLibrary.GetAllRankedSongIDs(SongCategory.ScoreSaber))
                : null;
            // This is the exact catalog membership observed by the bias filter.
            var sharedMaps = filterBias
                ? known.Where(id => scoreSaberIds.Contains((BeatLeaderID)id)).OrderBy(id => id, StringComparer.Ordinal).ToArray()
                : Array.Empty<string>();
            return JsonConvert.SerializeObject(new
            {
                Format = 2, Catalog = catalog?.Revision,
                manifest.SchemaVersion, manifest.PpModelVersion, manifest.Context, manifest.Revision,
                Hashes = manifest.Hashes.OrderBy(pair => pair.Key, StringComparer.Ordinal),
                FilterBias = filterBias,
                SharedMaps = sharedMaps
            });
        }

        private bool TryLoadBeatLeaderBoard(string inputKey)
        {
            if (!File.Exists(BeatLeaderBoardCachePath) || !File.Exists(BeatLeaderBoardPath)) return false;
            try
            {
                var meta = JsonConvert.DeserializeObject<BeatLeaderBoardCache>(File.ReadAllText(BeatLeaderBoardCachePath));
                if (meta?.InputKey != inputKey) return false;
                using (var stream = File.OpenRead(BeatLeaderBoardPath))
                {
                    if (HashBoard(stream) != meta.Hash) return false;
                    stream.Position = 0;
                    using (var reader = new JsonTextReader(new StreamReader(stream)))
                    {
                        var players = JsonSerializer.CreateDefault(
                            new JsonSerializerSettings { CheckAdditionalContent = true }).Deserialize<List<Top10kPlayer>>(reader);
                        if (players == null) return false;
                        var board = new Top10kPlayers { songSuggest = this, FormatName = "BeatLeader PPv4" };
                        board.LoadPlayers(players);
                        beatLeaderScoreBoard = board;
                    }
                }
                log?.WriteLine("Reused BeatLeader recommendation cache.");
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException)
            {
                log?.WriteLine("Could not read BeatLeader recommendation cache: " + ex.Message);
                return false;
            }
        }

        private static string HashBoard(Stream stream)
        {
            using (var sha = SHA256.Create())
                return Convert.ToBase64String(sha.ComputeHash(stream));
        }

        public double CalculateBeatLeaderPp(double accuracy, SongLibraryNS.Song song)
        {
            var rating = BeatLeaderData.GetRating(song?.beatLeaderID);
            if (rating == null) throw new InvalidOperationException("Missing PPv4 metadata for " + song?.name + ". Refresh BeatLeader data.");
            return BeatLeaderCurve.PP(accuracy, rating);
        }
    }
}
