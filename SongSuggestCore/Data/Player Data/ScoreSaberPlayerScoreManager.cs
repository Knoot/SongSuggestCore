using Newtonsoft.Json.Linq;
using SongSuggestNS;
using System;
using System.Collections.Generic;
using System.Linq;
using SongLibraryNS;
using ActivePlayerData;
using Actions;
using Curve;
using System.IO;
using WebDownloading;
using System.Globalization;

namespace PlayerScores
{
    internal class ScoreSaberPlayerScoreManager : IPlayerScores, BeatLeader.IBeatLeaderScoreSource
    {
        public ActivePlayer ActivePlayer { get; set; }

        public SongSuggest songSuggest => ActivePlayer.songSuggest;
        private volatile CachedScores cache = new CachedScores(new ScoreCollection(), null);
        internal string RefreshWarning { get; private set; }
        private string cacheName => $"SS-v2-r2-{ActivePlayer.PlayerID}";
        private string Version => $"pb1:2:{ActivePlayer.PlayerID}";
        internal bool ForceFullRefresh { get; set; }
        internal DateTime LastAttempt { get; private set; }
        private bool ScoresCurrent => HasCurrentScores(cache, Version);
        private IEnumerable<PlayerScore> playerScores
        {
            get
            {
                var snapshot = cache;
                return HasCurrentScores(snapshot, Version) ? snapshot.Collection.PlayerScores : Enumerable.Empty<PlayerScore>();
            }
        }

        private static bool HasCurrentScores(CachedScores snapshot, string dataVersion) =>
            snapshot.Lookup != null && snapshot.Collection.Validate(dataVersion) &&
            snapshot.Collection.ScoresMeta.LastSuccessfulFullRefresh.HasValue;

        public IEnumerable<PlayerScore> GetBeatLeaderScores(SongID id)
        {
            var record = GetPlayerScore(id);
            return record == null ? Enumerable.Empty<PlayerScore>() : new[] { record };
        }
        public bool BeatLeaderScoresCurrent => ScoresCurrent;

        public void Load()
        {
            var scores = songSuggest.fileHandler.LoadScoreCollection(cacheName);
            var lookup = scores.Validate(Version) && scores.ScoresMeta.LastSuccessfulFullRefresh > DateTime.MinValue &&
                scores.ScoresMeta.LastSuccessfulFullRefresh <= DateTime.UtcNow ? BuildScoreLookup(scores.PlayerScores) : null;
            if (lookup == null && scores.ScoresMeta?.DataVersion != null)
                songSuggest.WarnScoreSaber("Invalid saved PB history. Full refresh required.");
            cache = new CachedScores(scores, lookup);
            RefreshWarning = null;
        }

        public void Save()
        {
            var snapshot = cache;
            if (HasCurrentScores(snapshot, Version))
                songSuggest.fileHandler.SaveScoreCollection(snapshot.Collection, cacheName);
        }

        public void Refresh()
        {
            string dataVersion = Version;
            var previous = cache;
            LastAttempt = DateTime.UtcNow;
            bool fullRefresh = ForceFullRefresh || !HasCurrentScores(previous, dataVersion) ||
                previous.Collection.ScoresMeta.LastSuccessfulFullRefresh < LastAttempt.AddDays(-7);
            ForceFullRefresh = false;
            (int Page, int Row) position = default;
            try
            {
                var stagedScores = DownloadScores(fullRefresh ? null : previous.Lookup, ref position);
                position = default;
                if (stagedScores != null)
                {
                    if (ActivePlayer.PlayerID != songSuggest.activePlayerID || !ReferenceEquals(ActivePlayer, songSuggest.activePlayer))
                        throw new InvalidDataException("ScoreSaber player changed during the refresh.");
                    var staged = new ScoreCollection { PlayerScores = stagedScores.Values.ToList() };
                    staged.ScoresMeta.DataVersion = dataVersion;
                    staged.ScoresMeta.LastSuccessfulFullRefresh = fullRefresh ? DateTime.UtcNow : previous.Collection.ScoresMeta.LastSuccessfulFullRefresh;
                    Publish(new CachedScores(staged, stagedScores));
                }
                RefreshWarning = null;
            }
            catch (Exception ex) when (ex is InvalidDataException || ex is IOException || ex is UnauthorizedAccessException || ex is Newtonsoft.Json.JsonException || ex is FormatException || ex is ArgumentException || ex is InvalidCastException || ex is OverflowException)
            {
                bool retainedCurrentScores = ScoresCurrent;
                RefreshWarning = retainedCurrentScores ? "ScoreSaber refresh failed. Using saved history." : "ScoreSaber history unavailable. Retry update.";
                var stage = position.Page == 0 ? "publish" : $"page {position.Page}" +
                    (position.Row == 0 ? "" : $", row {position.Row}");
                songSuggest.WarnScoreSaber($"PB refresh failed at {stage} ({V2.Failure(ex)}). {RefreshWarning}");
                if (!retainedCurrentScores)
                    songSuggest.log?.WriteLine("ScoreSaber history is unavailable until a full refresh completes.");
            }
        }

        private Dictionary<string, PlayerScore> DownloadScores(Dictionary<string, PlayerScore> cachedScores,
            ref (int Page, int Row) position)
        {
            var staged = cachedScores == null ? new Dictionary<string, PlayerScore>(StringComparer.OrdinalIgnoreCase) : null;
            var seenScores = new HashSet<long>();
            var seenBoards = new HashSet<long>();
            var seenKeys = new HashSet<string>();
            long received = 0, total = 0, pageSize = 0;
            DateTime previousTime = DateTime.MaxValue;

            for (int page = 1; ; page++)
            {
                position = (page, 0);
                var response = songSuggest.webDownloader.GetPersonalBests(ActivePlayer.PlayerID, page) ?? throw V2.Invalid();
                var metadata = V2.Object(response["metadata"]);
                var rows = V2.Array(response["data"]);
                if (page == 1)
                {
                    total = V2.Integer(metadata["totalItems"], 0);
                    pageSize = V2.Integer(metadata["itemsPerPage"]);
                }
                long pages = (long)Math.Ceiling((double)total / pageSize);
                long reported = V2.Integer(metadata["totalPages"], 0);
                if (V2.Integer(metadata["page"]) != page || V2.Integer(metadata["totalItems"], 0) != total ||
                    pageSize > 100 || V2.Integer(metadata["itemsPerPage"]) != pageSize ||
                    (reported != pages && !(total == 0 && reported == 1)) || rows.Count != Math.Min(pageSize, total - received))
                    throw V2.Invalid();

                bool reachedCachedScore = false;
                foreach (var item in rows)
                {
                    position.Row++;
                    var row = V2.Object(item);
                    var score = V2.Object(row["score"]);
                    var board = V2.Object(row["leaderboard"]);
                    var id = V2.Integer(board["id"]);
                    if (!seenScores.Add(V2.Integer(score["id"])) || !seenBoards.Add(id) ||
                        V2.Object(score["player"])["id"]?.ToString() != ActivePlayer.PlayerID ||
                        score["personalBest"]?.Type != JTokenType.Boolean || !(bool)score["personalBest"] ||
                        (string)score["playOutcome"] != "CLEAR") throw V2.Invalid();
                    var pp = V2.Number(score["pp"], 0, float.MaxValue);
                    bool ranked = V2.Ranked(board);
                    if (!ranked && pp != 0) throw V2.Invalid();
                    var accuracy = V2.Number(score["accuracy"], 0, 1);
                    var maximum = V2.Integer(board["maxScore"], ranked ? 1 : 0);
                    var raw = V2.Integer(score["unmodifiedScore"], 0);
                    if ((maximum > 0 && raw > maximum) || !DateTimeOffset.TryParse(
                        (string)score["createdAt"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp))
                        throw V2.Invalid();
                    var time = timestamp.UtcDateTime;
                    if (time > previousTime || time == DateTime.MinValue) throw V2.Invalid();
                    previousTime = time;
                    var mods = V2.Array(score["mods"]);
                    if (mods.Any(m => m.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)m))) throw V2.Invalid();
                    if (maximum == 0 && accuracy != 0) throw V2.Invalid();
                    // Unranked built-in level IDs and legacy hashes count toward pagination only.
                    var key = V2.Key(board, allowNonSha1: !ranked);
                    if (key == null) continue;
                    // A legacy unranked clear with no denominator proves play only.
                    if (maximum == 0)
                    {
                        if (!songSuggest.songLibrary.UIDStringToSong.ContainsKey(InternalID.GetUID(key))) continue;
                    }
                    if (!seenKeys.Add(key) ||
                        (songSuggest.songLibrary.UIDStringToSong.TryGetValue("SS" + id, out var known) && known.internalID != key))
                        throw V2.Invalid();

                    // Keep unranked clears for AccSaber, AutoBalancer and played filters. Only realm 2 carries PP.
                    var record = new PlayerScore
                    {
                        ModifiersVerified = maximum > 0,
                        SongName = (string)board["map"]["songName"], SongID = key, TimeSet = time,
                        Accuracy = accuracy, RatedScore = (float)pp, Modifiers = string.Join(",", mods.Values<string>()),
                        SourcePlays = checked((int)V2.Integer(board["totalScores"], 0)),
                        SourceRank = checked((int)V2.Integer(score["rank"], 0))
                    };
                    if (cachedScores != null && cachedScores.TryGetValue(key, out var cached) && cached.TimeSet == time)
                    {
                        reachedCachedScore = true;
                        if (cached.ModifiersVerified == record.ModifiersVerified && cached.RatedScore == record.RatedScore && cached.Accuracy == accuracy &&
                            cached.Modifiers == record.Modifiers && cached.SourceRank == record.SourceRank &&
                            cached.SourcePlays == record.SourcePlays) continue;
                    }
                    if (staged == null) staged = new Dictionary<string, PlayerScore>(cachedScores, cachedScores.Comparer);
                    staged[key] = record;
                }
                received += rows.Count;
                songSuggest.status = $"ScoreSaber PB {page}/{Math.Max(1, pages)}";
                if (received == total || reachedCachedScore) break;
            }
            return staged;
        }

        private void Publish(CachedScores staged)
        {
            songSuggest.fileHandler.SaveScoreCollection(staged.Collection, cacheName);
            cache = staged;
            ActivePlayer.CachedRankings.Clear();
        }

        public void Clear()
        {
            var empty = new ScoreCollection();
            empty.ScoresMeta.DataVersion = Version;
            Publish(new CachedScores(empty, null));
            LastAttempt = default;
            RefreshWarning = null;
        }

        public void ClearIfOutdated() { /* Keep the last complete file. Reads require a compatible collection. */ }

        public List<SongID> GetRankedScoreIDs(SongCategory songCategory)
        {
            var songIDs = playerScores
                .Where(c => songSuggest.songLibrary.UIDStringToSong.ContainsKey(InternalID.GetUID(c.SongID)))
                .Select(c => (SongID)(InternalID)c.SongID)
                .Where(c => SongLibrary.HasAnySongCategory(c, songCategory)) //Select scores from Leaderboard with at least 1 match
                .ToList();

            return songIDs;
        }

        public List<SongID> GetScoreIDs()
        {
            var songIDs = playerScores
                .Where(c => songSuggest.songLibrary.UIDStringToSong.ContainsKey(InternalID.GetUID(c.SongID)))
                .Select(c => (SongID)(InternalID)c.SongID)
                .ToList();

            return songIDs;
        }

        public DateTime GetTimeSet(SongID songID)
        {
            var score = GetPlayerScore(songID);
            if (score == null) return DateTime.MinValue;
            return score.TimeSet;
        }

        public double GetAccuracy(SongID songID)
        {
            var score = GetPlayerScore(songID);
            if (score == null) return 0;
            return score.Accuracy;
        }

        public double GetRatedScore(SongID songID, LeaderboardType leaderboardType)
        {
            var song = songID.GetSong();

            var score = GetPlayerScore(songID);

            if (score == null) return 0;

            switch (leaderboardType)
            {
                case LeaderboardType.ScoreSaber:
                    return score.RatedScore;
                case LeaderboardType.AccSaber:
                    return AccSaberCurve.AP(score.Accuracy, song.complexityAccSaber);
                case LeaderboardType.BeatLeader:
                    return ActivePlayer.BeatLeaderValue(songID, this).Value;
                case LeaderboardType.AutoBalancer:
                    return AutoBalancerCurve.PP(score.Accuracy, song.complexityAutoBalancer);
                default:
                    return 0;
            }
        }

        public PlayerScore GetScore(SongID songID)
        {
            return GetPlayerScore(songID);
        }

        public bool Contains(SongID songID)
        {
            return GetPlayerScore(songID) != null;
        }

        private static Dictionary<string, PlayerScore> BuildScoreLookup(List<PlayerScore> scores)
        {
            if (scores == null) return null;
            var lookup = new Dictionary<string, PlayerScore>(scores.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var score in scores)
            {
                if (score == null || string.IsNullOrWhiteSpace(score.SongID) || score.TimeSet == DateTime.MinValue ||
                    !System.Text.RegularExpressions.Regex.IsMatch(score.SongID, @"^[A-Za-z0-9]+-[13579]-[0-9A-Fa-f]{40}$") || !HasValidScoreValues(score.Accuracy, score.RatedScore) ||
                    lookup.ContainsKey(score.SongID)) return null;
                lookup.Add(score.SongID, score);
            }
            return lookup;
        }

        private static bool HasValidScoreValues(double accuracy, float pp) =>
            accuracy >= 0 && accuracy <= 1 && pp >= 0 && !float.IsInfinity(pp);

        private PlayerScore GetPlayerScore(SongID songID)
        {
            var snapshot = cache;
            if (!HasCurrentScores(snapshot, Version)) return null;
            string internalId = songID?.GetSong()?.internalID;
            return internalId != null && snapshot.Lookup.TryGetValue(internalId, out var score) ? score : null;
        }

        public void ShowCache(TextWriter log)
        {

            log?.WriteLine($"ScoreSaber Score Count: {playerScores.Count()}");
        }

        private sealed class CachedScores
        {
            public ScoreCollection Collection { get; }
            public Dictionary<string, PlayerScore> Lookup { get; }

            public CachedScores(ScoreCollection collection, Dictionary<string, PlayerScore> lookup)
            {
                Collection = collection;
                Lookup = lookup;
            }
        }
    }
}
