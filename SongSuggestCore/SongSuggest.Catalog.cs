using Data;
using Newtonsoft.Json;
using SongLibraryNS;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace SongSuggestNS
{
    internal sealed class RankedCatalog
    {
        private static readonly string[] Difficulties = { "1", "3", "5", "7", "9" };
        public int SchemaVersion { get; set; }
        public string Revision { get; set; }
        public DateTime GeneratedAtUtc { get; set; }
        public int ScoreSaberRealmId { get; set; }
        public long Size { get; set; }
        public string Sha256 { get; set; }
        public int ScoreSaber { get; set; }
        public int BeatLeader { get; set; }
        public int Shared { get; set; }
        public int Total { get; set; }

        internal static RankedCatalog Parse(string json)
        {
            var meta = JsonConvert.DeserializeObject<RankedCatalog>(json);
            if (meta == null || meta.SchemaVersion != 1 || meta.ScoreSaberRealmId != 2 ||
                meta.Revision?.Length != 64 || !meta.Revision.All(Uri.IsHexDigit) || meta.Sha256 != meta.Revision ||
                meta.GeneratedAtUtc.Kind != DateTimeKind.Utc || meta.GeneratedAtUtc > DateTime.UtcNow.AddMinutes(5) ||
                meta.ScoreSaber <= 0 || meta.BeatLeader <= 0 || meta.Size <= 0 || meta.Size > 64000000)
                throw new InvalidDataException("Unsupported ranked catalog.");
            return meta;
        }

        internal List<Song> Validate(byte[] bytes)
        {
            using (var sha = SHA256.Create())
                if (bytes.LongLength != Size || BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant() != Sha256)
                    throw new InvalidDataException("Ranked catalog checksum mismatch.");
            var songs = JsonConvert.DeserializeObject<List<Song>>(Encoding.UTF8.GetString(bytes));
            if (songs?.Count != Total) throw new InvalidDataException("Incomplete ranked catalog.");
            var keys = new HashSet<string>();
            var ssIds = new HashSet<string>();
            var blIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int ss = 0, bl = 0, shared = 0;
            foreach (var map in songs)
            {
                if (map?.hash?.Length != 40 || !map.hash.All(Uri.IsHexDigit) || string.IsNullOrWhiteSpace(map.characteristic) ||
                    !Difficulties.Contains(map.difficulty) || !keys.Add(map.internalID) ||
                    (!string.IsNullOrEmpty(map.scoreSaberID) && !ssIds.Add(map.scoreSaberID)) ||
                    (!string.IsNullOrEmpty(map.beatLeaderID) && !blIds.Add(map.beatLeaderID)))
                    throw new InvalidDataException("Invalid or duplicate catalog identity.");
                bool rankedSS = (map.songCategory & SongCategory.ScoreSaber) != 0;
                bool rankedBL = (map.songCategory & SongCategory.BeatLeader) != 0;
                if (rankedSS && (!long.TryParse(map.scoreSaberID, out long id) || id <= 0 || map.maxScoreSaber <= 0 ||
                    !(map.starScoreSaber > 0 && map.starScoreSaber < double.MaxValue)) ||
                    rankedBL && (string.IsNullOrWhiteSpace(map.beatLeaderID) || !(map.starBeatLeader > 0 && map.starBeatLeader < double.MaxValue)))
                    throw new InvalidDataException("Invalid ranked catalog entry.");
                if (rankedSS) ss++; else map.starScoreSaber = 0;
                if (rankedBL) bl++; else map.starBeatLeader = 0;
                if (rankedBL && rankedSS) shared++;
            }
            if (ss != ScoreSaber || bl != BeatLeader || shared != Shared)
                throw new InvalidDataException("Ranked catalog counts mismatch.");
            return songs;
        }
    }

    public partial class SongSuggest
    {
        private RankedCatalog catalog;
        private string bundledCatalogRevision;
        private DateTime nextCatalogCheck;
        private string CatalogRoot => Path.Combine(fileHandler.filePathSettings.songLibraryPath, "RankedCatalog");
        private string CatalogCache => Path.Combine(fileHandler.filePathSettings.songLibraryPath, "RankedCatalogCache");
        public string CatalogWarning { get; private set; }

        private bool LoadRankedCatalog()
        {
            if (!CoreSettings.LoadRuntimeDataOnInitialize) return false;
            List<Song> selected = null;
            foreach (var dir in new[] { CatalogRoot, CatalogCache })
            {
                var path = Path.Combine(dir, "SongLibrary.meta");
                if (!File.Exists(path)) continue;
                try
                {
                    string json = File.ReadAllText(path);
                    var candidate = RankedCatalog.Parse(json);
                    // The last server-selected generation may be a deliberate rollback.
                    // Older cache files use their generation date until the next activation.
                    if (catalog != null && catalog.GeneratedAtUtc >= candidate.GeneratedAtUtc &&
                        (string)Newtonsoft.Json.Linq.JObject.Parse(json)["selectedOverBundle"] != catalog.Revision) continue;
                    string file = dir == CatalogRoot ? "SongLibrary.json" : candidate.Revision + ".json";
                    selected = candidate.Validate(File.ReadAllBytes(Path.Combine(dir, file)));
                    catalog = candidate;
                    if (dir == CatalogRoot) bundledCatalogRevision = candidate.Revision;
                }
                catch (Exception e) when (e is IOException || e is InvalidDataException || e is JsonException || e is UnauthorizedAccessException)
                { log?.WriteLine("Rejected ranked catalog: " + e.Message); }
            }
            if (catalog == null)
            {
                if (CoreSettings.RequireRankedCatalog) throw new InvalidDataException("Ranked catalog unavailable. Reinstall the data files.");
                return false;
            }
            songLibrary.SetLibrary(selected);
            return true;
        }

        // Called under operationLock, before resolving any candidate IDs for this generation.
        private void CheckRankedCatalog(bool force)
        {
            if (catalog == null || (!force && (!CoreSettings.UpdateScoreSaberLeaderboard || DateTime.UtcNow < nextCatalogCheck))) return;
            nextCatalogCheck = DateTime.UtcNow.AddHours(6);
            try
            {
                string json = Encoding.UTF8.GetString(webDownloader.GetCatalogFile("SongLibrary.meta"));
                var candidate = RankedCatalog.Parse(json);
                CatalogWarning = null;
                if (candidate.Revision == catalog.Revision) return;
                var bytes = webDownloader.GetCatalogFile("SongLibrary.json");
                var maps = candidate.Validate(bytes);
                var library = new SongLibraryInstance { songSuggest = this };
                library.SetLibrary(maps);
                BeatLeaderDataset.AtomicWrite(Path.Combine(CatalogCache, candidate.Revision + ".json"), Encoding.UTF8.GetString(bytes));
                var selection = Newtonsoft.Json.Linq.JObject.Parse(json);
                selection["selectedOverBundle"] = bundledCatalogRevision;
                BeatLeaderDataset.AtomicWrite(Path.Combine(CatalogCache, "SongLibrary.meta"), selection.ToString());
                catalog = candidate;
                songLibrary = library;
                if (ReferenceEquals(MainInstance, this)) library.SetActive();
                activePlayer?.CachedRankings.Clear();
                if (songBanning != null) songBanning.bannedSongs = UpdateOldRecords(songBanning.bannedSongs);
                if (songLiking != null) songLiking.likedSongs = UpdateOldRecords(songLiking.likedSongs);
                if (CoreSettings.UseBeatLeaderLeaderboard && BeatLeaderData.Manifest != null) PrepareBeatLeaderBoard();
            }
            catch (Exception e) when (e is IOException || e is InvalidDataException || e is System.Net.WebException ||
                e is UnauthorizedAccessException || e is JsonException)
            {
                CatalogWarning = $"Catalog {catalog.GeneratedAtUtc:yyyy-MM-dd}";
                WarnScoreSaber($"Catalog update failed ({e.GetType().Name}). Using {CatalogWarning}.");
            }
        }

        private void PrepareBeatLeaderBoard()
        {
            try { LoadBeatLeaderLeaderBoard(); }
            catch (Exception e) when (e is InvalidDataException || e is IOException || e is UnauthorizedAccessException || e is JsonException)
            {
                beatLeaderScoreBoard = null;
                log?.WriteLine("BeatLeader unavailable: " + e.Message);
            }
        }
    }
}
