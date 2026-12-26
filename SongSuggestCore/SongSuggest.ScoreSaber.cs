using SongSuggestNS;
using Actions;
using Data;
using Newtonsoft.Json;
using PlayerScores;
using Settings;
using SongLibraryNS;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using WebDownloading;

namespace SongSuggestNS
{
    public partial class SongSuggest
    {
        private sealed class SuggestionCache
        {
            public int Format { get; set; }
            public string Owner { get; set; }
            public int Realm { get; set; }
            public DateTime Received { get; set; }
            public string Response { get; set; }
            [JsonIgnore] public ScoreSaberLists Lists { get; set; }
        }

        private SuggestionCache suggestions;
        private bool checkedMissing;
        private DateTime retrySuggestions;
        private string failedOwner;
        private string failure;
        private ScoreSaberPlayerScoreManager History =>
            (ScoreSaberPlayerScoreManager)activePlayer.GetScoreLocation(ScoreLocation.ScoreSaber);

        internal void WarnScoreSaber(string message)
        {
            string warning = "ScoreSaber PPv3: " + message;
            if (CoreSettings.Warning != null) CoreSettings.Warning(warning);
            else log?.WriteLine(warning);
        }

        private void RequireHistory()
        {
            if (!History.BeatLeaderScoresCurrent)
                throw new InvalidOperationException("ScoreSaber history unavailable. Retry update.");
        }

        public void RefreshScoreSaberHistory(string owner)
        {
            lock (operationLock)
            {
                try
                {
                    CheckOwner(owner);
                    CoreSettings.UserID = owner;
                    BindActivePlayer(owner);
                    activePlayer.EnsureScoreSaberHistory(true);
                    if (History.RefreshWarning != null) throw new InvalidOperationException(History.RefreshWarning);
                }
                finally { status = "Ready"; }
            }
        }

        private static void CheckOwner(string owner)
        {
            if (string.IsNullOrEmpty(owner) || owner.Length > 32 || !owner.All(char.IsLetterOrDigit))
                throw new InvalidOperationException("ScoreSaber player unavailable.");
        }

        private ScoreSaberLists LoadSuggestions(string owner, bool force, DateTime requested, out string note)
        {
            note = null;
            string path = Path.Combine(fileHandler.filePathSettings.activePlayerDataPath, $"Suggestions-v1-r2-{owner}.json");
            if (suggestions?.Owner != owner)
            {
                suggestions = null;
                checkedMissing = false;
                if (File.Exists(path))
                {
                    try
                    {
                        var saved = JsonConvert.DeserializeObject<SuggestionCache>(File.ReadAllText(path));
                        if (saved?.Owner == owner && saved.Format == 1 && saved.Realm == 2 &&
                            saved.Received.Kind == DateTimeKind.Utc && saved.Received <= DateTime.UtcNow)
                        {
                            saved.Lists = new ScoreSaberLists(saved.Response);
                            suggestions = saved;
                        }
                    }
                    catch (Exception ex) when (IsDataError(ex))
                    {
                        WarnScoreSaber($"Cannot read saved suggestions ({V2.Failure(ex)}).");
                    }
                }
            }

            // The operation lock serializes callers. A request completed while waiting also satisfies a forced refresh.
            if (suggestions != null && (suggestions.Received >= requested ||
                (!force && DateTime.UtcNow - suggestions.Received < TimeSpan.FromMinutes(30) && failedOwner != owner)))
                return suggestions.Lists;

            if (failedOwner != owner || force || DateTime.UtcNow >= retrySuggestions)
            {
                try
                {
                    status = "Loading ScoreSaber PPv3";
                    string response = webDownloader.GetSuggestions(owner);
                    var lists = new ScoreSaberLists(response);
                    suggestions = new SuggestionCache { Owner = owner, Realm = 2, Format = 1,
                        Received = DateTime.UtcNow, Response = response, Lists = lists };
                    failedOwner = null;
                    checkedMissing = false;
                    try { BeatLeaderDataset.AtomicWrite(path, JsonConvert.SerializeObject(suggestions)); }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        WarnScoreSaber($"Cannot cache suggestions ({V2.Failure(ex)}).");
                        note = "Not saved";
                    }
                    return lists;
                }
                catch (Exception ex) when (IsDataError(ex))
                {
                    failedOwner = owner;
                    retrySuggestions = DateTime.UtcNow.AddMinutes(1);
                    failure = ex is ScoreSaberRequestException ? ex.Message : "Invalid ScoreSaber PPv3 response.";
                    WarnScoreSaber($"Suggestions failed ({V2.Failure(ex)}). " +
                        (suggestions == null ? "No saved response." : "Using saved response."));
                }
            }

            if (suggestions == null) throw new InvalidOperationException(failure ?? "ScoreSaber unavailable.");
            note = $"Saved {(int)(DateTime.UtcNow - suggestions.Received).TotalMinutes}m ago";
            return suggestions.Lists;
        }

        private static bool IsDataError(Exception ex) => ex is IOException || ex is InvalidDataException ||
            ex is UnauthorizedAccessException || ex is JsonException || ex is ArgumentException ||
            ex is InvalidCastException || ex is OverflowException || ex is FormatException || ex is TimeoutException;

        private void GenerateScoreSaber(SongSuggestSettings settings, DateTime requested)
        {
            var lists = LoadSuggestions(settings.PlayerID, settings.RefreshScoreSaber, requested, out string note);
            if (settings.PlayerID != activePlayerID) throw new OperationCanceledException("ScoreSaber player changed.");
            var rows = lists.Ranked;
            bool missing = rows.Any(row => !songLibrary.UIDStringToSong.ContainsKey("SS" + row.LeaderboardId));
            bool checkMissing = missing && !checkedMissing && CoreSettings.UpdateScoreSaberLeaderboard;
            if (missing) checkedMissing = true;
            CheckRankedCatalog(settings.RefreshScoreSaber || checkMissing);
            var result = new RankedSongSuggest { songSuggest = this, settings = settings };
            result.ScoreSaberSuggestions(rows, note);
            songSuggest = result;
            if (result.songSuggestIDs.Count != 0) lastSuggestions?.SetSuggestions(result.sortedSuggestions);
        }

        internal void LoadHistoryForFilter()
        {
            activePlayer.EnsureScoreSaberHistory(false);
            RequireHistory();
        }
    }
}

namespace Actions
{
    public partial class RankedSongSuggest
    {
        public IReadOnlyList<ScoreSaberPrediction> Predictions { get; private set; }
        public int Unmatched { get; private set; }
        public string ResultSummary { get; private set; }

        internal void ScoreSaberSuggestions(List<ScoreSaberPrediction> rows, string note)
        {
            Predictions = rows.AsReadOnly();
            var library = songSuggest.songLibrary;
            var banned = new HashSet<SongID>(songSuggest.songBanning.GetBannedIDs());
            var player = songSuggest.activePlayer;
            var filters = settings.FilterSettings ?? new FilterSettings();
            sortedSuggestions = new List<SongID>();
            filteredSuggestions = new List<SongID>();
            songSuggestIDs = new List<SongID>();
            bool checkedHistory = false;
            var cutoff = DateTime.UtcNow.AddDays(-Math.Max(0, Math.Min(ignorePlayedDays, 365000)));
            foreach (var row in rows)
            {
                if (!library.UIDStringToSong.TryGetValue("SS" + row.LeaderboardId, out var song) ||
                    song.internalID != row.Key || (song.songCategory & SongCategory.ScoreSaber) == 0)
                {
                    Unmatched++;
                    continue;
                }
                if (row.Gain <= 0) continue;
                SongID id = (InternalID)row.Key;
                sortedSuggestions.Add(id);
                if (banned.Contains(id) || (song.songCategory & SongCategory.BrokenDownloads) != 0 ||
                    !SongMatchesMetadataFilters(song, filters)) continue;

                var session = player.GetScoreLocation(ScoreLocation.SessionScores).GetScore(id);
                if (ignorePlayedAll && (row.CurrentRawPp.HasValue || session != null)) continue;
                if (!ignorePlayedAll && ignorePlayedDays > 0)
                {
                    if (session?.TimeSet >= cutoff) continue;
                    if (row.CurrentRawPp.HasValue)
                    {
                        if (!checkedHistory) songSuggest.LoadHistoryForFilter();
                        checkedHistory = true;
                        var pb = player.GetScoreLocation(ScoreLocation.ScoreSaber).GetScore(id);
                        if (pb == null || pb.TimeSet >= cutoff) continue;
                    }
                }
                filteredSuggestions.Add(id);
            }
            if (checkedHistory)
            {
                var history = (ScoreSaberPlayerScoreManager)player.GetScoreLocation(ScoreLocation.ScoreSaber);
                if (history.RefreshWarning != null) note = (note + " · Saved PBs").Trim(' ', '·');
            }
            if (settings.PlayerID != songSuggest.activePlayerID)
                throw new OperationCanceledException("ScoreSaber player changed.");
            if (filteredSuggestions.Count > 0 && playlistLength > 0) CreatePlaylist();
            ResultSummary = $"{rows.Count} received, {filteredSuggestions.Count} matched, {songSuggestIDs.Count} saved";
            if (Unmatched > 0) ResultSummary += $", {Unmatched} unmapped";
            if (note != null) ResultSummary += " · " + note;
            if (songSuggest.CatalogWarning != null) ResultSummary += " · " + songSuggest.CatalogWarning;
            if (songSuggestIDs.Count == 0)
                ResultSummary += rows.Count == 0 ? "\nEmpty server list." :
                    Unmatched == rows.Count ? "\nNo matching ranked maps." :
                    sortedSuggestions.Count == 0 ? "\nNo predicted PP gain." : "\nCheck bans or reset filters.";
            songSuggestCompletion = 1;
        }
    }
}
