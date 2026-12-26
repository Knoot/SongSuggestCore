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
        private ScoreCollection scoreCollection = new ScoreCollection();
        private Dictionary<string, PlayerScore> scoreLookup;
        private string cacheName => $"SS{ActivePlayer.PlayerID}";
        private bool ScoresCurrent => HasCurrentScores(songSuggest.filesMeta.top10kVersion);
        private IEnumerable<PlayerScore> playerScores => ScoresCurrent ? scoreCollection.PlayerScores : Enumerable.Empty<PlayerScore>();

        private bool HasCurrentScores(string dataVersion) => scoreCollection.Validate(dataVersion) &&
            (scoreCollection.PlayerScores.Count > 0 || scoreCollection.ScoresMeta.LastSuccessfulFullRefresh.HasValue);

        public IEnumerable<PlayerScore> GetBeatLeaderScores(SongID id)
        {
            var record = GetPlayerScore(id);
            return record == null ? Enumerable.Empty<PlayerScore>() : new[] { record };
        }
        public bool BeatLeaderScoresCurrent => ScoresCurrent;

        public void Load()
        {
            scoreCollection = songSuggest.fileHandler.LoadScoreCollection(cacheName);
            scoreLookup = null;
        }

        public void Save()
        {
            if (ScoresCurrent) songSuggest.fileHandler.SaveScoreCollection(scoreCollection, cacheName);
        }

        public void Refresh()
        {
            string dataVersion = songSuggest.filesMeta.top10kVersion;
            bool fullRefresh = !HasCurrentScores(dataVersion);
            try
            {
                var staged = DownloadScores(fullRefresh, dataVersion);
                if (staged != null)
                {
                    if (dataVersion != songSuggest.filesMeta.top10kVersion)
                        throw new InvalidDataException("ScoreSaber data version changed during the refresh.");
                    Publish(staged);
                }
            }
            catch (Exception ex) when (ex is InvalidDataException || ex is IOException || ex is UnauthorizedAccessException || ex is Newtonsoft.Json.JsonException)
            {
                songSuggest.log?.WriteLine($"ScoreSaber refresh failed: {ex.Message}");
                if (!ScoresCurrent)
                    songSuggest.log?.WriteLine($"ScoreSaber history is unavailable for data version {songSuggest.filesMeta.top10kVersion} until a full refresh completes.");
            }
        }

        private ScoreCollection DownloadScores(bool fullRefresh, string dataVersion)
        {
            const int requestedPageSize = 100;
            var cachedScores = fullRefresh ? new Dictionary<string, PlayerScore>() : GetScoreLookup();
            var stagedScores = fullRefresh ? cachedScores : null;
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

                    if (!fullRefresh && cachedScores.TryGetValue(song.internalID, out var cached) && cached.TimeSet == record.score.timeSet)
                    {
                        reachedCachedScore = true;
                        break;
                    }

                    var existing = stagedScores ?? cachedScores;
                    if (existing.TryGetValue(song.internalID, out var score) && score.TimeSet >= record.score.timeSet) continue;

                    if (stagedScores == null) stagedScores = new Dictionary<string, PlayerScore>(cachedScores);
                    int maxScore = ManualData.SongMaxScore(leaderboardId, record.leaderboard.maxScore);
                    stagedScores[song.internalID] = new PlayerScore
                    {
                        SongName = song.name,
                        SongID = song.internalID,
                        TimeSet = record.score.timeSet,
                        RatedScore = record.score.pp,
                        Accuracy = (double)record.score.baseScore / maxScore,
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

            if (stagedScores == null) return null;
            var staged = new ScoreCollection { PlayerScores = stagedScores.Values.ToList() };
            staged.ScoresMeta.DataVersion = dataVersion;
            staged.ScoresMeta.LastSuccessfulFullRefresh = fullRefresh ? DateTime.UtcNow : scoreCollection.ScoresMeta.LastSuccessfulFullRefresh;
            return staged;
        }

        private void Publish(ScoreCollection staged)
        {
            songSuggest.fileHandler.SaveScoreCollection(staged, cacheName);
            scoreCollection = staged;
            scoreLookup = null;
            ActivePlayer.CachedRankings.Clear();
        }

        public void Clear()
        {
            var empty = new ScoreCollection();
            empty.ScoresMeta.DataVersion = songSuggest.filesMeta.top10kVersion;
            Publish(empty);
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

        private Dictionary<string, PlayerScore> GetScoreLookup() =>
            scoreLookup ?? (scoreLookup = scoreCollection.PlayerScores.ToDictionary(score => score.SongID));

        private PlayerScore GetPlayerScore(SongID songID)
        {
            if (!ScoresCurrent) return null;
            string internalId = songID?.GetSong()?.internalID;
            return internalId != null && GetScoreLookup().TryGetValue(internalId, out var score) ? score : null;
        }

        public void ShowCache(TextWriter log)
        {

            log?.WriteLine($"ScoreSaber Score Count: {playerScores.Count()}");
        }
    }
}
