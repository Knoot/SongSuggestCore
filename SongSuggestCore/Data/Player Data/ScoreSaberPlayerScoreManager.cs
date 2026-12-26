using SongSuggestNS;
using System;
using System.Collections.Generic;
using System.Linq;
using SongLibraryNS;
using ActivePlayerData;
using Actions;
using Curve;
using System.IO;

namespace PlayerScores
{
    internal class ScoreSaberPlayerScoreManager : IPlayerScores, BeatLeader.IBeatLeaderScoreSource
    {
        public ActivePlayer ActivePlayer { get; set; }

        public SongSuggest songSuggest => ActivePlayer.songSuggest;
        private volatile CachedScores cache = new CachedScores(new ScoreCollection(), null);
        internal string RefreshWarning { get; private set; }
        private string cacheName => $"SS{ActivePlayer.PlayerID}";
        private bool ScoresCurrent => HasCurrentScores(cache, songSuggest.filesMeta.top10kVersion);
        private IEnumerable<PlayerScore> playerScores
        {
            get
            {
                var snapshot = cache;
                return HasCurrentScores(snapshot, songSuggest.filesMeta.top10kVersion) ? snapshot.Collection.PlayerScores : Enumerable.Empty<PlayerScore>();
            }
        }

        private static bool HasCurrentScores(CachedScores snapshot, string dataVersion) =>
            snapshot.Lookup != null && snapshot.Collection.Validate(dataVersion) &&
            (snapshot.Lookup.Count > 0 || snapshot.Collection.ScoresMeta.LastSuccessfulFullRefresh.HasValue);

        public IEnumerable<PlayerScore> GetBeatLeaderScores(SongID id)
        {
            var record = GetPlayerScore(id);
            return record == null ? Enumerable.Empty<PlayerScore>() : new[] { record };
        }
        public bool BeatLeaderScoresCurrent => ScoresCurrent;

        public void Load()
        {
            var scores = songSuggest.fileHandler.LoadScoreCollection(cacheName);
            var lookup = BuildScoreLookup(scores.PlayerScores);
            if (lookup == null)
                songSuggest.log?.WriteLine("Invalid ScoreSaber score records retained on disk; a full refresh is required.");
            cache = new CachedScores(scores, lookup);
            RefreshWarning = null;
        }

        public void Save()
        {
            var snapshot = cache;
            if (HasCurrentScores(snapshot, songSuggest.filesMeta.top10kVersion))
                songSuggest.fileHandler.SaveScoreCollection(snapshot.Collection, cacheName);
        }

        public void Refresh()
        {
            string dataVersion = songSuggest.filesMeta.top10kVersion;
            var previous = cache;
            bool fullRefresh = !HasCurrentScores(previous, dataVersion);
            try
            {
                var stagedScores = DownloadScores(fullRefresh ? null : previous.Lookup);
                if (stagedScores != null)
                {
                    if (dataVersion != songSuggest.filesMeta.top10kVersion)
                        throw new InvalidDataException("ScoreSaber data version changed during the refresh.");
                    var staged = new ScoreCollection { PlayerScores = stagedScores.Values.ToList() };
                    staged.ScoresMeta.DataVersion = dataVersion;
                    staged.ScoresMeta.LastSuccessfulFullRefresh = fullRefresh ? DateTime.UtcNow : previous.Collection.ScoresMeta.LastSuccessfulFullRefresh;
                    Publish(new CachedScores(staged, stagedScores));
                }
                RefreshWarning = null;
            }
            catch (Exception ex) when (ex is InvalidDataException || ex is IOException || ex is UnauthorizedAccessException || ex is Newtonsoft.Json.JsonException)
            {
                songSuggest.log?.WriteLine($"ScoreSaber refresh failed: {ex.Message}");
                bool retainedCurrentScores = ScoresCurrent;
                RefreshWarning = retainedCurrentScores ? "ScoreSaber refresh failed. Using saved history." : "ScoreSaber history unavailable. Retry update.";
                if (!retainedCurrentScores)
                    songSuggest.log?.WriteLine($"ScoreSaber history is unavailable for data version {songSuggest.filesMeta.top10kVersion} until a full refresh completes.");
            }
        }

        private Dictionary<string, PlayerScore> DownloadScores(Dictionary<string, PlayerScore> cachedScores)
        {
            const int requestedPageSize = 100;
            var stagedScores = cachedScores == null ? new Dictionary<string, PlayerScore>(StringComparer.OrdinalIgnoreCase) : null;
            var seenScoreIds = new HashSet<long>();
            int received = 0, total = 0, pageSize = 0;

            for (int page = 1; ; page++)
            {
                var response = songSuggest.webDownloader.GetScoreSaberPlayerScores(ActivePlayer.PlayerID, "recent", requestedPageSize, page);
                var metadata = response?.metadata;
                if (metadata == null || response.playerScores == null || metadata.page != page ||
                    metadata.total < 0 || metadata.itemsPerPage <= 0)
                    throw new InvalidDataException($"Invalid ScoreSaber scores page {page}.");

                if (page == 1)
                {
                    total = metadata.total;
                    pageSize = metadata.itemsPerPage;
                }
                if (metadata.total != total || metadata.itemsPerPage != pageSize ||
                    response.playerScores.Length != Math.Min(pageSize, total - received))
                    throw new InvalidDataException($"Incomplete ScoreSaber scores page {page} or pagination changed.");

                foreach (var record in response.playerScores)
                {
                    if (record?.score == null || record.leaderboard == null || record.score.id <= 0 ||
                        record.leaderboard.id <= 0 || !seenScoreIds.Add(record.score.id))
                        throw new InvalidDataException($"Invalid or repeated ScoreSaber score on page {page}.");
                }
                received += response.playerScores.Length;

                bool reachedCachedScore = false;
                foreach (var record in response.playerScores)
                {
                    string leaderboardId = $"{record.leaderboard.id}";
                    var song = ((ScoreSaberID)leaderboardId).GetSong();
                    if (song == null) continue;

                    int maxScore = ManualData.SongMaxScore(leaderboardId, record.leaderboard.maxScore);
                    if (maxScore <= 0)
                        throw new InvalidDataException($"Invalid maximum score for ScoreSaber leaderboard {leaderboardId} on page {page}.");
                    double accuracy = (double)record.score.baseScore / maxScore;
                    if (!HasValidScoreValues(accuracy, record.score.pp))
                        throw new InvalidDataException($"Invalid accuracy or PP for ScoreSaber leaderboard {leaderboardId} on page {page}.");

                    if (cachedScores != null && cachedScores.TryGetValue(song.internalID, out var cached) && cached.TimeSet == record.score.timeSet)
                    {
                        reachedCachedScore = true;
                        break;
                    }

                    var existing = stagedScores ?? cachedScores;
                    if (existing.TryGetValue(song.internalID, out var score) && score.TimeSet >= record.score.timeSet) continue;

                    if (stagedScores == null) stagedScores = new Dictionary<string, PlayerScore>(cachedScores, cachedScores.Comparer);
                    stagedScores[song.internalID] = new PlayerScore
                    {
                        SongName = song.name,
                        SongID = song.internalID,
                        TimeSet = record.score.timeSet,
                        RatedScore = record.score.pp,
                        Accuracy = accuracy,
                        SourcePlays = record.leaderboard.plays,
                        SourceRank = record.score.rank,
                        Modifiers = record.score.modifiers
                    };
                }

                int pages = Math.Max(1, (int)Math.Ceiling((double)total / pageSize));
                string progress = $"ScoreSaber Completed Pages: {page}/{pages}";
                songSuggest.log?.WriteLine(progress);
                songSuggest.status = progress;
                if (reachedCachedScore || received == total) break;
            }

            return stagedScores;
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
            empty.ScoresMeta.DataVersion = songSuggest.filesMeta.top10kVersion;
            Publish(new CachedScores(empty, null));
            RefreshWarning = null;
        }

        public void ClearIfOutdated() { /* Keep the last complete file. Reads require a compatible collection. */ }

        public List<SongID> GetRankedScoreIDs(SongCategory songCategory)
        {
            var songIDs = playerScores
                .Select(c => (SongID)(InternalID)c.SongID)
                .Where(c => SongLibrary.HasAnySongCategory(c, songCategory)) //Select scores from Leaderboard with at least 1 match
                .ToList();

            return songIDs;
        }

        public List<SongID> GetScoreIDs()
        {
            var songIDs = playerScores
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
                if (score == null || string.IsNullOrWhiteSpace(score.SongID) || !HasValidScoreValues(score.Accuracy, score.RatedScore) ||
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
            if (!HasCurrentScores(snapshot, songSuggest.filesMeta.top10kVersion)) return null;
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
