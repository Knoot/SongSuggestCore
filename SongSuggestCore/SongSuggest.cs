using SongLibraryNS;
using ActivePlayerData;
using FileHandling;
using WebDownloading;
using BanLike;
using System;
using Actions;
using Settings;
using LinkedData;
using System.IO;
using System.Collections.Generic;
using Data;
using PlayerScores;
using System.Linq;
using System.Threading;
using PlaylistNS;
using Newtonsoft.Json.Linq;
using BeatSaverJson;
using ScoreSabersJson;

namespace SongSuggestNS
{
    public partial class SongSuggest
    {
        //Static Version Info based on a SemVer.
        private static int _semVerMajor = 2;
        private static int _semVerMinor = 5;
        private static int _semVerPatch = 5;

        //2.3.10: Fix crash when last suggest lists a song that has been deranked. (null reference return on the ID from SongLibrary)
        //2.3.11: Add AccSaberReloaded leaderboard sync.
        //2.3.12: Fixed Throttler issues with 4900+ BL scores profiles.
        //2.3.13: Fixed unknown songs in Leaderboard Data when suggesting songs. Even with filtering songs could get deranked and old leaderboard data could be present.
        //2.3.14: Auto Update of Acc Saber ranked songs via AccSaberReloaded.
        //2.3.15: Add BeatSaver njs/nps/seconds song metadata storage.
        //2.3.16: Add song metadata range filters for suggestions.
        //2.3.17: Avoid overwriting local BeatSaver metadata library with older web cache on format-only updates.
        
        //2.3.X: Include handling of modifiers for different leaderboards vs score locations

        public static Version GetCoreVersion() { return new Version(_semVerMajor, _semVerMinor, _semVerPatch); }
        public static Version MinimumUIVersion() { return new Version(2, 3, 1); }

        public double songSuggestCompletion { get => songSuggest?.songSuggestCompletion ?? 1; }
        public static SongSuggest MainInstance { get; set; }
        public static TextWriter Log { get; set; }
        private string currentStatus = "Uninitialized";
        public string status
        {
            get
            {
                string progress = currentStatus;
                var player = activePlayer;
                if (progress == "Ready" && player != null && player.PlayerID == activePlayerID &&
                    player.ActiveScoreLocations.Contains(ScoreLocation.ScoreSaber))
                    return ((ScoreSaberPlayerScoreManager)player.GetScoreLocation(ScoreLocation.ScoreSaber)).RefreshWarning ?? progress;
                return progress;
            }
            set { currentStatus = value; CoreSettings?.StatusChanged?.Invoke(status); }
        }
        public ActivePlayer activePlayer { get; set; }
        //Default as an unset player. Place ID here and next RefreshActivePlayer() updates it.
        public String activePlayerID => CoreSettings.UserID;
        public FileHandler fileHandler { get; set; }
        public SongLibraryInstance songLibrary { get; set; }
        public WebDownloader webDownloader { get; set; }
        public FilesMeta filesMeta { get; set; }
        public SongLiking songLiking { get; set; }
        public SongBanning songBanning { get; set; }
        public Top10kPlayers accSaberScoreBoard { get; set; }
        public Top10kPlayers beatLeaderScoreBoard { get; set; }
        public Top10kPlayers autoBalancerScoreBoard { get; set; }


        //Last used Song Evaluation is stored here if the UI wants to use them for further information than just creation of the playlists
        public RankedSongSuggest songSuggest { get; private set; } = null;
        public OldAndNew oldestSongs { get; private set; }

        //List of last ranked song suggestions
        public LastRankedSuggestions lastSuggestions { get; set; }

        //Log Details Target (null means it is off), else set the writer here.
        public TextWriter log => Log; //Been using non global log all over, just use global Log in rewrites.

        internal CoreSettings CoreSettings { get; }

        //Configured how the program should be run. Assigns first created as main.
        public SongSuggest(CoreSettings coreSettings)
        {
            CoreSettings = coreSettings;
            if (SongSuggest.MainInstance == null) SongSuggest.MainInstance = this;
            try { Initialize(); }
            catch
            {
                SongLibrary.ClearActiveLibrary(songLibrary);
                if (ReferenceEquals(SongSuggest.MainInstance, this)) SongSuggest.MainInstance = null;
                throw;
            }
        }

        //Initialising based on the _coreSettings.
        private void Initialize()
        {
            var startupTimer = System.Diagnostics.Stopwatch.StartNew();
            //Enable Log
            Log = CoreSettings.Log;
            log?.WriteLine("Log Enabled in Constructor");

            fileHandler = new FileHandler { songSuggest = this, filePathSettings = CoreSettings.FilePathSettings };
            //Create any missing paths
            fileHandler.CreatePaths();
            status = "Loading local BeatLeader data";
            BeatLeaderData = new BeatLeaderDataset(this);
            if (!DeferBeatLeaderData) BeatLeaderData.Load();

            webDownloader = new WebDownloader { songSuggest = this };
            if (CoreSettings.MaxWebRequests) webDownloader.FullThrottle();

            filesMeta = fileHandler.LoadFilesMeta() ?? new FilesMeta();

            status = "Checking loaded data for new Online Files";

            //Validate file versions and checks for new data.
            if (CoreSettings.ValidateCacheFilesOnInitialize) ValidateCacheFiles(startupTimer);

            if (!DeferBeatLeaderData && CoreSettings.LoadRuntimeDataOnInitialize && CoreSettings.UseBeatLeaderLeaderboard &&
                BeatLeaderData.Manifest == null && CoreSettings.ValidateCacheFilesOnInitialize)
            {
                try { EnsureBeatLeaderCache(snapshotAlreadyChecked: true); }
                catch (IOException ex) { log?.WriteLine(ex.Message); }
            }

            //Load data from disk.

            //Load Song Library from File and make it the global lookup if this is the primary instance
            songLibrary = new SongLibraryInstance { songSuggest = this };
            if (SongSuggest.MainInstance == this) songLibrary.SetActive();
            status = "Loading song library";
            if (!LoadRankedCatalog()) songLibrary.SetLibrary(fileHandler.LoadSongLibrary());

            //Update Song Library
            if (CoreSettings.UpdateAccSaberLeaderboard) UpdateAccSaberSongLibrary();

            if (!CoreSettings.LoadRuntimeDataOnInitialize)
            {
                status = "Ready";
                return;
            }



            songLiking = new SongLiking
            {
                songSuggest = this,
                likedSongs = UpdateOldRecords(fileHandler.LoadLikedSongs())
            };

            songBanning = new SongBanning
            {
                songSuggest = this,
                bannedSongs = UpdateOldRecords(fileHandler.LoadBannedSongs())
            };

            lastSuggestions = new LastRankedSuggestions { songSuggest = this };
            lastSuggestions.Load();



            status = "Preparing Link Data";

            accSaberScoreBoard = LoadOptionalBoard("Acc Saber", "AccSaberLeaderboardData");
            autoBalancerScoreBoard = LoadOptionalBoard("Auto Balancer", "AutoBalancerLeaderboardData");

            //Load the BeatLeader leaderboard if active.
            if (!DeferBeatLeaderData && CoreSettings.UseBeatLeaderLeaderboard) PrepareBeatLeaderBoard();

            status = "Preparing Players Song History";
            activePlayer = new ActivePlayer(activePlayerID, this);
            if (activePlayerID != "-1") SetActiveLocations(activePlayer);


            status = "Ready";
        }

        private Top10kPlayers LoadOptionalBoard(string name, string file)
        {
            var board = new Top10kPlayers { songSuggest = this, FormatName = name };
            try
            {
                var players = fileHandler.LoadScoreBoard(file);
                if (players == null || players.Any(p => p?.top10kScore == null ||
                    p.top10kScore.Any(score => string.IsNullOrWhiteSpace(score?.songID))))
                    throw new InvalidDataException("Invalid player data.");
                board.LoadPlayers(players);
            }
            catch (Exception e) when (IsDataError(e))
            {
                log?.WriteLine($"{name} data unavailable: {e.GetType().Name}");
            }
            return board;
        }

        private List<SongBan> UpdateOldRecords(List<SongBan> songBans)
        {
            //Find the songID's without a hyphen and update them to internal (they are old ScoreSaber IDs)
            foreach (var songBan in songBans.Where(c => c.songID != null && !c.songID.Contains("-")))
            {
                songBan.songID = SongLibrary.StringIDToSong(songBan.songID, SongIDType.ScoreSaber)?.internalID ?? songBan.songID;
            }

            // Retain unresolved legacy IDs for a later catalog update.
            songBans = songBans.Where(c => c.songID != null).ToList();

            //Try and set missing ban names for later if missing.
            foreach (var songBan in songBans.Where(c => string.IsNullOrEmpty(c.songName)))
            {
                SongID songID = (InternalID)songBan.songID;
                songBan.songName = songID.GetSong()?.name ?? songBan.songID;
            }

            return songBans;
        }

        private List<SongLike> UpdateOldRecords(List<SongLike> songLikes)
        {
            //Find the songID's without a hyphen and update them to internal (they are old ScoreSaber IDs)
            foreach (var songLike in songLikes.Where(c => c.songID != null && !c.songID.Contains("-")))
            {
                songLike.songID = SongLibrary.StringIDToSong(songLike.songID, SongIDType.ScoreSaber)?.internalID ?? songLike.songID;
            }

            // Retain unresolved legacy IDs for a later catalog update.
            songLikes = songLikes.Where(c => c.songID != null).ToList();

            //Try and set missing ban names for later if missing.
            foreach (var songLike in songLikes.Where(c => string.IsNullOrEmpty(c.songName)))
            {
                SongID songID = (InternalID)songLike.songID;
                songLike.songName = songID.GetSong()?.name ?? songLike.songID;
            }
            return songLikes;
        }

        private void SetActiveLocations(ActivePlayer player)
        {
            player.ActiveScoreLocations.Clear();
            if (CoreSettings.UseScoreSaberLeaderboard || CoreSettings.UseAccSaberLeaderboard) player.ActiveScoreLocations.Add(ScoreLocation.ScoreSaber);
            if (CoreSettings.UseBeatLeaderLeaderboard) player.ActiveScoreLocations.Add(ScoreLocation.BeatLeader);

            //Session Scores should always be active.
            player.ActiveScoreLocations.Add(ScoreLocation.SessionScores);
        }

        //Validate CacheFiles and download new versions if available.
        private void ValidateCacheFiles(System.Diagnostics.Stopwatch startupTimer)
        {
            //Try and perform the update, if it fails, ohh well we try next time. Suggestions quality do not drop with a missed update.
            try
            {
                //Perform AccSaber Updates if active
                if (CoreSettings.UpdateAccSaberLeaderboard)
                {
                    status = "Checking AccSaber data";
                    UpdateAccSaberCacheFiles();
                }

                //Perform Beatleader Updates if active (May update the filesmeta version for its data if needed, so this is done after check with GIT data).
                if (!DeferBeatLeaderData && CoreSettings.UpdateBeatLeaderLeaderboard)
                {
                    WaitForBeatLeaderStartupCheck(startupTimer);
                    try { BeatLeaderData.Refresh(force: false, snapshotAlreadyChecked: true); }
                    catch (Exception ex) { beatLeaderStartupUpdateError = ex; throw; }
                }
            }
            catch (Exception ex)
            {
                log?.WriteLine("Dataset update failed; previous complete data retained: " + ex.Message);
            }
        }

        public void SetUserID(string userID)
        {
            lock (operationLock) CoreSettings.UserID = userID;
        }

        public void GenerateSongSuggestions(SongSuggestSettings settings)
        {
            var requested = DateTime.UtcNow;
            lock (operationLock)
            {
                LastOperationError = null;
                try
                {
                    if (settings.Leaderboard == LeaderboardType.ScoreSaber) CheckOwner(settings.PlayerID);
                    CoreSettings.UserID = settings.PlayerID;
                    BindActivePlayer(settings.PlayerID);
                    if (settings.Leaderboard == LeaderboardType.ScoreSaber)
                    {
                        GenerateScoreSaber(settings, requested);
                        return;
                    }
                    CheckRankedCatalog(false);
                    if (settings.Leaderboard == LeaderboardType.BeatLeader) LoadRequestedBeatLeaderData();
                    var board = settings.Leaderboard == LeaderboardType.BeatLeader ? beatLeaderScoreBoard :
                        settings.Leaderboard == LeaderboardType.AccSaber ? accSaberScoreBoard : autoBalancerScoreBoard;
                    if (board == null || board.top10kPlayers.Count == 0)
                        throw new InvalidOperationException($"{settings.Leaderboard} player data unavailable.");
                    RefreshActivePlayer();
                    if (!settings.UseLocalScores && settings.Leaderboard != LeaderboardType.BeatLeader)
                    {
                        if (!activePlayer.ActiveScoreLocations.Contains(ScoreLocation.ScoreSaber))
                        {
                            activePlayer.ActiveScoreLocations.Add(ScoreLocation.ScoreSaber);
                            activePlayer.EnsureScoreSaberHistory(false);
                        }
                        RequireHistory();
                    }

                    songSuggest = new RankedSongSuggest
                    {
                        songSuggest = this,
                        settings = settings,
                    };
                    songSuggest.SuggestedSongs();

                    lastSuggestions.SetSuggestions(songSuggest.sortedSuggestions);
                }
                catch (Exception ex) { LastOperationError = ex.Message; throw; }
                finally { status = "Ready"; }
            }
        }

        public void ClearSongSuggestions()
        {
            songSuggest = null;
        }

        public void GenerateOldestSongs(OldAndNewSettings settings)
        {
            lock (operationLock)
            {
                LastOperationError = null;
                try
                {
                    //Refresh Player Data
                    CheckOwner(settings.scoreSaberID);
                    CheckRankedCatalog(false);
                    CoreSettings.UserID = settings.scoreSaberID;
                    var selected = settings.playedSongCategories | settings.unplayedSongCategories;
                    if (CoreSettings.UseBeatLeaderLeaderboard && (selected == 0 || (selected & SongCategory.BeatLeader) != 0))
                        LoadRequestedBeatLeaderData();
                    RefreshActivePlayer();

                    const SongCategory ssHistory = SongCategory.ScoreSaber | SongCategory.AccSaberTrue |
                        SongCategory.AccSaberStandard | SongCategory.AccSaberTech | SongCategory.AutoBalancer;
                    if ((selected & ssHistory) != 0 && !activePlayer.ActiveScoreLocations.Contains(ScoreLocation.ScoreSaber))
                    {
                        activePlayer.ActiveScoreLocations.Add(ScoreLocation.ScoreSaber);
                        activePlayer.EnsureScoreSaberHistory(false);
                    }
                    if (activePlayer.ActiveScoreLocations.Contains(ScoreLocation.ScoreSaber) && !History.BeatLeaderScoresCurrent)
                    {
                        LastOperationError = "ScoreSaber history unavailable. Retry update.";
                        return;
                    }
                    oldestSongs = new OldAndNew(this);
                    oldestSongs.GeneratePlaylist(settings);
                }
                catch (Exception ex) { LastOperationError = ex.Message; throw; }
                finally { status = "Ready"; }
            }
        }

        public void ClearOldestSongs()
        {
            oldestSongs = null;
        }

        //Provide an accuracy of a 0 to 1 value, Sets a local score
        //**Implement Session Score to avoid having to refresh player during session once BeatLeader scores can be calculated**
        public void AddLocalScore(string hash, string difficulty, double accuracy)
        {
            log?.WriteLine($"hash: {hash} difficulty: {difficulty} accuracy {accuracy} received");
            SongID songID = songLibrary.GetID("Standard", difficulty, hash);
            AddLocalScore(songID, accuracy, "");
        }

        LocalPlayerScoreManager localScores => (LocalPlayerScoreManager)activePlayer.GetScoreLocation(ScoreLocation.LocalScores);
        SessionScoreManager sessionScores => (SessionScoreManager)activePlayer.GetScoreLocation(ScoreLocation.SessionScores);

        public void AddLocalScore(SongID songID, double accuracy, string modifiers)
        {
            lock (operationLock) SaveLocalScore(songID, accuracy, modifiers);
        }

        private void SaveLocalScore(SongID songID, double accuracy, string modifiers)
        {
            localScores.AddScore(songID, accuracy, modifiers);
            if (localScores.updated) localScores.Save();
        }

        public void AddSessionScore(SongID songID, double accuracy, string modifiers)
        {
            lock (operationLock)
            {
            //log?.WriteLine($"Session Score Modifiers: {modifiers}");
            sessionScores.AddScore(songID, accuracy, modifiers);
            }
        }

        // The game supplies the owner of the completed play. Only a Local write needs file access.
        public bool TryRecordPlayedScore(string playerID, SongID songID, double accuracy, string modifiers, bool recordLocal)
        {
            if (string.IsNullOrWhiteSpace(playerID) || playerID == "-1") return false;

            lock (operationLock)
            {
                BindActivePlayer(playerID);
                CoreSettings.UserID = playerID;

                sessionScores.AddScore(songID, accuracy, modifiers);
                if (recordLocal) SaveLocalScore(songID, accuracy, modifiers);
                return true;
            }
        }

        private void BindActivePlayer(string playerID)
        {
            if (activePlayer != null && activePlayer.PlayerID == playerID) return;

            var player = new ActivePlayer(playerID, this);
            SetActiveLocations(player);
            activePlayer = player;
            songSuggest = null;
        }

        // Loads the active player's cache and refreshes enabled score sources from the web.
        public void RefreshActivePlayer()
        {
            lock (operationLock)
            {
                if (activePlayerID == "-1") return;

                BindActivePlayer(activePlayerID);

                // Import the legacy local cache after resolving the player.
                if (localScores.EnsureLoaded() && File.Exists(fileHandler.filePathSettings.activePlayerDataPath + "Local Scores.json"))
                    localScores.ImportOldLocalScores();

                SetActiveLocations(activePlayer);
                log?.WriteLine($"Refreshing player: {activePlayerID}");
                activePlayer.Refresh();
                log?.WriteLine("Refreshed player");
                status = "Ready";
            }
        }

        //Support Functions for RankPlate

        public bool TryGetRankPlateData(SongID songID, out string rank, out string count, out string rating)
        {
            rank = count = rating = "";
            // The main thread can leave the plate hidden while a background operation owns the data.
            if (!Monitor.TryEnter(operationLock)) return false;
            try
            {
                rank = GetSongRanking(songID);
                count = GetSongRankingCount();
                if (songSuggest?.Predictions != null && songSuggest.settings.PlayerID == activePlayerID)
                {
                    var key = songID.GetSong()?.internalID;
                    var row = songSuggest.Predictions.FirstOrDefault(r => r.Key == key);
                    if (row != null && rank != "") rating = $"~{row.Gain:+0.0;-0.0;0}pp";
                }
                else rating = GetAPString(songID);
                return true;
            }
            finally
            {
                Monitor.Exit(operationLock);
            }
        }

        //Get the placement of a specific song in last RankedSongSuggest, "" if not given a rank.
        //Can be removed when 1.38+ is default.
        [Obsolete("Use SongID version, get SongID from SongLibrary")]
        public string GetSongRanking(string hash, string difficulty)
        {
            SongID songID = songLibrary.GetID("Standard", difficulty, hash);
            return GetSongRanking(songID);
        }

        //Get the placement of a specific song in last RankedSongSuggest, "" if not given a rank.
        //Can be removed when 1.38+ is default.
        [Obsolete("Use SongID version, get SongID from SongLibrary")]
        public string GetSongRanking(string characteristic, string difficulty, string hash)
        {
            SongID songID = songLibrary.GetID(characteristic, difficulty, hash);
            return GetSongRanking(songID);
        }

        //Get the placement of a specific song in last RankedSongSuggest, "" if not given a rank.
        public string GetSongRanking(SongID songID)
        {
            return lastSuggestions.GetRank(songID);
        }

        //Amount of linked songs in last RankedSongSuggest evaluation
        public string GetSongRankingCount()
        {
            return lastSuggestions.GetRankCount();
        }

        //Can be removed when 1.38+ is default.
        [Obsolete("Use SongID version, get SongID from SongLibrary")]
        public string GetAPString(string hash, string difficulty)
        {
            SongID songID = songLibrary.GetID("Standard", difficulty, hash);
            return GetAPString(songID);
        }

        public string GetAPString(SongID songID)
        {
            //Should always be active
            if (!activePlayer.ActiveScoreLocations.Contains(ScoreLocation.SessionScores)) activePlayer.ActiveScoreLocations.Add(ScoreLocation.SessionScores);

            Console.WriteLine("Checking for Alt AP string");
            //Check if we are using alternative display (Local Score mode, and/or AutoBalancer mode)
            bool localScoresPresent = false;
            if (activePlayer.ActiveScoreLocations.Contains(ScoreLocation.LocalScores)) localScoresPresent = true;
            if (activePlayer.ActiveScoreLocations.Contains(ScoreLocation.LocalScores)) Console.WriteLine("Local Score Detected");

            if (songSuggest?.settings?.Leaderboard == LeaderboardType.AutoBalancer) Console.WriteLine("AutoBalancer Request Detected");
            if (!localScoresPresent)
            { 
                if (songSuggest?.settings?.Leaderboard == LeaderboardType.AutoBalancer)
                {
                    var AB = activePlayer.GetRatedScore(songID, LeaderboardType.AutoBalancer);
                    return AB == 0 ? "" : $"{AB:0.00}AB";
                }
            }
            


            //Does not seem needed likely from before SessionScores and or Alternate Scores
            //if (!altScoresPresent) activePlayer.ActiveScoreLocations.Add(ScoreLocation.LocalScores); 
            //if (!altScoresPresent) activePlayer.ActiveScoreLocations.Remove(ScoreLocation.LocalScores);

            if (localScoresPresent) return GetLocalScores(songID);

            //Default display AP (if not other higher priority alternate was found
            var AP = activePlayer.GetRatedScore(songID, LeaderboardType.AccSaber);
            return AP == 0 ? "" : $"{AP:0.00}AP";
        }

        public string GetLocalScores(SongID songID)
        {
            var tmpScoreLocation = new List<ScoreLocation>(activePlayer.ActiveScoreLocations);

            double score = 0.0;
            string scoreType = "";

            //Try and set AutoBalancer if used as last, will update with local score later
            if (songSuggest?.settings?.Leaderboard == LeaderboardType.AutoBalancer)
            {
                score = activePlayer.GetRatedScore(songID, LeaderboardType.AutoBalancer);
                scoreType = "AB";
            }

            activePlayer.ActiveScoreLocations.Clear();
            activePlayer.ActiveScoreLocations.Add(ScoreLocation.LocalScores);

            switch (songSuggest?.settings?.Leaderboard ?? LeaderboardType.AccSaber)
            {
                case LeaderboardType.AccSaber:
                    score = activePlayer.GetRatedScore(songID, LeaderboardType.AccSaber);
                    scoreType = "AP";
                    break;

                case LeaderboardType.ScoreSaber:
                    score = activePlayer.GetRatedScore(songID, LeaderboardType.ScoreSaber);
                    scoreType = "SS";
                    break;

                case LeaderboardType.BeatLeader:
                    score = activePlayer.GetRatedScore(songID, LeaderboardType.BeatLeader);
                    scoreType = "BL";
                    break;

                case LeaderboardType.AutoBalancer:
                    score = activePlayer.GetRatedScore(songID, LeaderboardType.AutoBalancer);
                    scoreType = "AB";
                    break;
            }

            activePlayer.ActiveScoreLocations.Clear();
            activePlayer.ActiveScoreLocations.AddRange(tmpScoreLocation);

            return score == 0 ? "" : $"{score:0.00}{scoreType}";


        }

        //Clear all Banned Songs
        public void ClearBan()
        {
            songBanning = new SongBanning()
            {
                songSuggest = this
            };
            fileHandler.SaveBannedSongs(songBanning.bannedSongs);
        }

        //Clears liked Songs
        public void ClearLiked()
        {
            songLiking = new SongLiking()
            {
                songSuggest = this
            };
            fileHandler.SaveLikedSongs(songLiking.likedSongs);
        }

        //Clears the stored cache files
        public void ClearUser()
        {
            lock (operationLock) activePlayer.ClearCache();
        }

        public String SongCategoryText(String lookup)
        {
            if (!Translate.SongCategoryDictionary.ContainsKey(lookup)) return lookup;
            return Translate.SongCategoryDictionary[lookup];
        }

        public void UpdateAccSaberCacheFiles()
        {
            log?.WriteLine("Starting to load Acc Saber data");

            ////Get time of latest update to Leaderboard data.
            var lastUpdate = webDownloader.GetAccSaberReloadedLeaderboardUpdateTime();

            DateTime lastUpdateDateTime = lastUpdate.refreshTime;
            log?.WriteLine($"Acc Saber Reloaded Web Update Time. Time: {lastUpdateDateTime:d}");

            //Updates the leaderboard if needed.
            if (filesMeta.accSaberLeaderboardUpdated < lastUpdateDateTime)
            {
                log?.WriteLine("Pulling new Leaderboard data");
                RefreshAccSaberLeaderBoard();
                filesMeta.accSaberLeaderboardUpdated = lastUpdateDateTime;
                fileHandler.SaveFilesMeta(filesMeta);
            }
        }

        public void UpdateBeatLeaderCacheFiles()
        {
            BeatLeaderData.Refresh();
        }

        public void RefreshInitialData(
            bool updateScoreSaberSongs,
            bool updateBeatLeader,
            bool updateAccSaber,
            bool updateBeatSaverMetadata,
            bool onlyMissingBeatSaverMetadata = true,
            int maxBeatSaverMetadataSongs = 0)
        {
            if (updateScoreSaberSongs) UpdateScoreSaberRankedSongLibrary();

            if (updateBeatLeader)
            {
                UpdateBeatLeaderCacheFiles();
                LoadBeatLeaderLeaderBoard();
            }

            if (updateAccSaber)
            {
                UpdateAccSaberCacheFiles();
                UpdateAccSaberSongLibrary();
            }

            if (updateBeatSaverMetadata)
            {
                UpdateBeatSaverMetadata(onlyMissingBeatSaverMetadata, maxBeatSaverMetadataSongs);
            }
        }

        public void UpdateScoreSaberRankedSongLibrary()
        {
            log?.WriteLine("Starting ScoreSaber ranked song library update");

            LeaderboardInfoCollection firstPage = webDownloader.GetLeaderBoardCollection(1);
            if (firstPage?.leaderboards == null || firstPage.metadata == null || firstPage.metadata.itemsPerPage <= 0)
            {
                log?.WriteLine("ScoreSaber ranked song library update skipped: no leaderboard data received.");
                return;
            }

            int pages = (int)Math.Ceiling((double)firstPage.metadata.total / firstPage.metadata.itemsPerPage);
            List<LeaderboardInfo> leaderboards = new List<LeaderboardInfo>();
            leaderboards.AddRange(firstPage.leaderboards.Where(leaderboard => leaderboard != null));

            for (int page = 2; page <= pages; page++)
            {
                LeaderboardInfoCollection pageData = webDownloader.GetLeaderBoardCollection(page);
                if (pageData?.leaderboards != null)
                {
                    leaderboards.AddRange(pageData.leaderboards.Where(leaderboard => leaderboard != null));
                }

                if (page % 25 == 0 || page == pages)
                {
                    log?.WriteLine($"ScoreSaber ranked song library update page {page} / {pages}. Entries: {leaderboards.Count} / {firstPage.metadata.total}");
                }
            }

            HashSet<string> rankedScoreSaberIDs = new HashSet<string>(leaderboards.Select(leaderboard => $"{leaderboard.id}"));

            List<Song> existingScoreSaberSongs = songLibrary.UIDStringToSong.Values
                .Distinct()
                .Where(song => !string.IsNullOrEmpty(song.scoreSaberID))
                .ToList();

            foreach (Song song in existingScoreSaberSongs.Where(song => !rankedScoreSaberIDs.Contains(song.scoreSaberID)))
            {
                LeaderboardInfo leaderboard = webDownloader.GetLeaderboardInfo(song.scoreSaberID);
                if (leaderboard?.id > 0 && leaderboard.ranked)
                {
                    leaderboards.Add(leaderboard);
                    rankedScoreSaberIDs.Add($"{leaderboard.id}");
                }
            }

            foreach (LeaderboardInfo leaderboard in leaderboards)
            {
                if (leaderboard?.difficulty?.gameMode == null || string.IsNullOrEmpty(leaderboard.songHash)) continue;
                songLibrary.UpsertSong(leaderboard);
            }

            foreach (Song song in existingScoreSaberSongs.Where(song => !rankedScoreSaberIDs.Contains(song.scoreSaberID)))
            {
                songLibrary.RemoveSongCategory(song, SongCategory.ScoreSaber);
                song.starScoreSaber = 0;
            }

            songLibrary.Save();
            log?.WriteLine($"ScoreSaber ranked song library update done. Ranked entries: {rankedScoreSaberIDs.Count}");
        }

        public int UpdateBeatSaverMetadata(bool onlyMissing = true, int maxSongs = 0)
        {
            log?.WriteLine($"Starting BeatSaver metadata update. Only missing: {onlyMissing}. Max songs: {maxSongs}");

            List<Song> songs = songLibrary.UIDStringToSong.Values
                .Distinct()
                .Where(song => song.songCategory != 0 && !string.IsNullOrEmpty(song.hash))
                .Where(song => !onlyMissing || string.IsNullOrEmpty(song.beatSaverID) || song.njs <= 0 || song.nps <= 0 || song.seconds <= 0)
                .ToList();

            if (maxSongs > 0) songs = songs.Take(maxSongs).ToList();

            int updated = 0;
            int processed = 0;

            foreach (IGrouping<string, Song> hashGroup in songs.GroupBy(song => song.hash.ToUpperInvariant()))
            {
                BeatSaverSongInfo beatSaverInfo = webDownloader.GetBeatSaverSongInfo(hashGroup.Key);
                if (beatSaverInfo?.versions == null) continue;

                foreach (Song song in hashGroup)
                {
                    BeatSaverDiff diff = beatSaverInfo.versions
                        .Where(version => string.Equals(version.hash, song.hash, StringComparison.OrdinalIgnoreCase))
                        .SelectMany(version => version.diffs ?? new BeatSaverDiff[0])
                        .FirstOrDefault(candidate =>
                            string.Equals(candidate.characteristic, song.characteristic, StringComparison.OrdinalIgnoreCase) &&
                            Song.GetDifficultyValue(candidate.difficulty) == song.difficulty);

                    if (diff == null) continue;

                    bool changed = false;

                    if (song.beatSaverID != beatSaverInfo.id)
                    {
                        song.beatSaverID = beatSaverInfo.id;
                        changed = true;
                    }

                    if (song.njs != diff.njs)
                    {
                        song.njs = diff.njs;
                        changed = true;
                    }

                    if (song.nps != diff.nps)
                    {
                        song.nps = diff.nps;
                        changed = true;
                    }

                    if (song.seconds != diff.seconds)
                    {
                        song.seconds = diff.seconds;
                        changed = true;
                    }

                    if (changed) updated++;
                    processed++;
                }

                if (processed > 0 && processed % 500 == 0)
                {
                    log?.WriteLine($"BeatSaver metadata update processed {processed} / {songs.Count}. Updated: {updated}");
                }
            }

            if (updated > 0) songLibrary.Save();
            log?.WriteLine($"BeatSaver metadata update done. Processed: {processed}. Updated: {updated}");
            return updated;
        }

        private void LoadBeatLeaderLeaderBoard()
        {
            ApplyBeatLeaderDataset();
        }

        //Update SongCategories and Complexity rating on Acc Saber songs in the SongLibrary.
        private void UpdateAccSaberSongLibrary()
        {
            //Return if Library is already matching the Leaderboard File
            log?.WriteLine($"Acc Saber Song Library from: {filesMeta.accSaberSongsUpdated}   Leaderboard From: {filesMeta.accSaberLeaderboardUpdated}");
            if (filesMeta.accSaberSongsUpdated == filesMeta.accSaberLeaderboardUpdated) return;

            log?.WriteLine($"Updating Acc Saber Song Library");
            //Get the songs from the web.
            //var songs = songSuggest.webDownloader.GetAccSaberSongInfo();
            var songs = webDownloader.GetAccSaberReloadedRankedSongs();

            //Skip update if web is unavailable, or returns an empty list.
            log?.WriteLine($"Received Ranked AccSaber Songs: {songs.Count}");
            if (songs.Count == 0) return;

            //Remove all current categories
            SongCategory allAccCategories = SongCategory.AccSaberStandard | SongCategory.AccSaberTrue | SongCategory.AccSaberTech;

            List<SongID> librarySongIDs = SongLibrary.GetAllRankedSongIDs(allAccCategories).ToList();

            //Remove complexity rating and acc saber ranked from all library songs.
            foreach (var songID in librarySongIDs)
            {
                Song song = songID.GetSong();

                song.complexityAccSaber = 0;
                songLibrary.RemoveSongCategory(song, allAccCategories);
            }

            foreach (var song in songs)
            {
                string characteristic = "Standard";
                string difficulty = song.difficulty;
                string hash = song.songHash;

                song.internalID = songLibrary.GetID(characteristic, difficulty, hash);
                var songObject = song.internalID.GetSong();

                //Find Category type
                SongCategory category;

                switch (song.categoryCode)
                {
                    case "true_acc":
                        category = SongCategory.AccSaberTrue;
                        break;
                    case "tech_acc":
                        category = SongCategory.AccSaberTech;
                        break;
                    case "standard_acc":
                        category = SongCategory.AccSaberStandard;
                        break;

                    default:
                        // Do Nothing
                        category = 0;
                        break;
                }

                songLibrary.AddSongCategory(songObject, category);
                songObject.complexityAccSaber = song.complexity;
                songObject.name = song.songName;
                if (string.IsNullOrEmpty(songObject.scoreSaberID)) songObject.scoreSaberID = song.ssLeaderboardId;
                if (string.IsNullOrEmpty(songObject.beatLeaderID)) songObject.beatLeaderID = song.blLeaderboardId;
            }

            // Keep the versioned catalog and legacy library separate.
            if (catalog == null) songLibrary.Save();
            songLibrary.ResetLibraryLinks();
            filesMeta.accSaberSongsUpdated = filesMeta.accSaberLeaderboardUpdated;
            fileHandler.SaveFilesMeta(filesMeta);
        }


        //Downloads newest Leaderboard
        private void RefreshAccSaberLeaderBoard()
        {
            //var beatLeaderPlayerList = webDownloader.GetBeatLeaderLeaderboard();
            var accSaberPlayerList = webDownloader.GetAccSaberReloadedLeaderboard();

            //Verify Received Data
            //Removal of mismatching players

            var toRemove = new List<Top10kPlayer>();
            log?.WriteLine($"Starting Players: {accSaberPlayerList.Count()}");

            //Check for players with less than 30 scores starting
            log?.WriteLine($"--- Check For too Few Scores ---");
            int fewScores = 0;
            foreach (var player in accSaberPlayerList)
            {
                if (player.top10kScore.Count < 30)
                {
                    fewScores++;
                    Console.WriteLine($"Player:{player.name}({player.id}) Rank: {player.rank} Scores: {player.top10kScore.Count}");
                    toRemove.Add(player);
                }
            }
            log?.WriteLine($"Few Scores: {fewScores}");

            //Check for players with too large spread between 6th and last score
            log?.WriteLine($"--- Check For too Large Spread ---");
            int totalSpread = 0;
            foreach (var player in accSaberPlayerList)
            {
                double diff = player.top10kScore[5].pp / player.top10kScore.Last().pp;
                if (diff < 0.88)
                {
                    totalSpread++;
                    Console.WriteLine($"Player:{player.name}({player.id}) Rank: {player.rank} Diff: {diff}");
                    toRemove.Add(player);
                }
            }

            log?.WriteLine($"Large Spread: {totalSpread}");
            log?.WriteLine();

            accSaberPlayerList = accSaberPlayerList.Except(toRemove).ToList();

            //Save the pruned file
            CreateComparativeBestLeaderboardEvenMapDistribution(accSaberPlayerList, "AccSaberLeaderboardData");
        }


        //Goes through a list of downloaded playerscores with their best 30 scores, and reduce it to the top 20 comparative best scores in the batch, and saves them on disk.
        //This should make searching these scores provide more maps (any map played in top 30 will be in the list, as it the 100% best score on that map), and the data
        //Will highlight what a player does best, allowing for selections better find niche skillsets.
        public void CreateComparativeBestLeaderboard(List<Top10kPlayer> top10kPlayers, string fileName)
        {
            log?.WriteLine($"Comparative Best: {top10kPlayers.Count()} Players, {top10kPlayers.First().top10kScore.Count()}songs");
            Top10kPlayers best30 = new Top10kPlayers()
            {
                songSuggest = this,
            };
            best30.top10kPlayers = top10kPlayers;
            //Generate meta data on top 30 scores, which allows for lookup of what the max score is on a map by the string ID of the map. (No Song Library needed)
            best30.GenerateTop10kSongMeta();

            //Reduce each players scores from 30 to 20 (could be any other number than 30, 20 could be softcoded as a parameter if it proves useful
            foreach (var person in best30.top10kPlayers)
            {

                //Order by their comparative best scores, and reduce their selection to 20 songs
                person.top10kScore = person.top10kScore
                    .OrderByDescending(c => ComparativeBest(c.songID, c.pp))
                    .Take(20)
                    .OrderByDescending(c => c.pp)
                    .ToList();

                //Ranks are still in top 30, so the stored value needs updated to their new top 20 value. Could be considered moved to the load function instead to maintain correct ranks
                //and at the same time avoid having to save this value (derived from PP value).
                person.top10kScore = person.top10kScore
                    //Transform current object into a new with an updated rank by its index.
                    .Select((c, index) =>
                    {
                        c.rank = index + 1; //Ranks starts at 1, index value is 0 indexed.
                        return c;
                    })
                    .ToList();
            }
            log?.WriteLine($"Comparative Best: {top10kPlayers.Count()} Players, {top10kPlayers.First().top10kScore.Count()}songs");

            //Saves the updated top 20's with the provided name (for later loading in setup).
            best30.Save(fileName);

            //Looks at a players score vs best score in the batch, and returns the %'age of that.
            double ComparativeBest(string songID, double playersScore)
            {
                double bestScore = best30.top10kSongMeta[songID].maxScore;
                double comparativeValue = playersScore / bestScore;
                return comparativeValue;
            }
        }        
        
        //ComparativeBest Alternative (Tries to maximize share scores evenly among maps)
        public void CreateComparativeBestLeaderboardEvenMapDistribution(List<Top10kPlayer> top10kPlayers, string fileName)
        {
            BuildComparativeBestLeaderboard(top10kPlayers).Save(fileName);
        }

        private Top10kPlayers BuildComparativeBestLeaderboard(List<Top10kPlayer> top10kPlayers)
        {
            log?.WriteLine($"Comparative Best: {top10kPlayers.Count()} Players, {top10kPlayers.First().top10kScore.Count()}songs");
            Top10kPlayers best30 = new Top10kPlayers()
            {
                songSuggest = this,
            };
            best30.top10kPlayers = top10kPlayers;
            //Generate meta data on top 30 scores, which allows for lookup of what the max score is on a map by the string ID of the map. (No Song Library needed)
            best30.GenerateTop10kSongMeta();

            //Store each scores comparative best values, as well as link them to the songs
            Dictionary<string, List<Top10kScore>> songScores = new Dictionary<string, List<Top10kScore>>();
            Dictionary<Top10kPlayer, int> usedPlayerScores = new Dictionary<Top10kPlayer, int>();

            foreach (var person in best30.top10kPlayers)
            {
                foreach (var score in person.top10kScore)
                {
                    if (!songScores.ContainsKey(score.songID)) songScores[score.songID] = new List<Top10kScore>();
                    songScores[score.songID].Add(score);
                    score.parent = person;
                }
                usedPlayerScores[person] = 0;
                //Remove current person assignment, we restore these from those used from songs
                person.top10kScore.Clear();
            }

            //Order each songs scores from largest to smallest PP (we work with last element as we plan on remove checked elements from the end (better list removal))
            //So order by smallest to largest, so largest is last, and is what is used.
            foreach (var key in songScores.Keys.ToList())
            {
                songScores[key] = songScores[key]
                    .OrderBy(s => s.pp)
                    .ToList();
            }

            //Get the assignment order, we want to assign scores with a priority to those with few entries, in case of a tie, strongest scores is used first.
            var songs = songScores
                .OrderBy(c => c.Value.Count())
                .ThenByDescending(c => c.Value.Last().pp)
                .Select(c => c.Key)
                .ToList();

            //Loop assignment until all scores are used up
            while(songs.Count > 0)
            {
                //Loop each remaining song until its candidates are check, if empty we remove it from songs.
                foreach (var song in songs.ToList())
                {
                    var entries = songScores[song];

                    //Remove exhausted players
                    while (entries.Count > 0 && usedPlayerScores[entries.Last().parent] >= 20)
                    {
                        entries.RemoveAt(entries.Count - 1);
                    }

                    // assign next player if any left
                    if (entries.Count > 0)
                    {
                        var lastIndex = entries.Count - 1;
                        var entry = entries[lastIndex];
                        usedPlayerScores[entry.parent]++;
                        entry.parent.top10kScore.Add(entry);
                        entries.RemoveAt(lastIndex);
                    }

                    // remove song if exhausted
                    if (entries.Count == 0)
                    {
                        songs.Remove(song);
                    }
                }
            }

            //Refix Index on scores from 30 to 20.
            foreach (var person in best30.top10kPlayers)
            {
                person.top10kScore = person.top10kScore
                    .OrderByDescending(c => c.pp)
                    //Transform current object into a new with an updated rank by its index.
                    .Select((c, index) =>
                    {
                        c.rank = index + 1; //Ranks starts at 1, index value is 0 indexed.
                        return c;
                    })
                    .ToList();
            }
            log?.WriteLine($"Comparative Best: {top10kPlayers.Count()} Players, {top10kPlayers.First().top10kScore.Count()}songs");

            return best30;
        }

        public void FilterSyncURL(PlaylistPath loadPath, PlaylistPath savePath)
        {
            var playlistManager = new PlaylistManager(loadPath);
            PlaylistSyncURL url = new PlaylistSyncURL() { SyncURL = playlistManager.syncURL };
            status = "Dowloading Songs";
            playlistManager.LoadSyncURL(url);

            status = "Filtering Songs";
            log?.WriteLine($"Songs Before Filtering: {playlistManager.GetSongs().Count}");

            var bannedSongs = playlistManager.GetSongs()
                .Where(c => songBanning.IsBanned(c))
                .ToList();

            foreach (var song in bannedSongs) playlistManager.RemoveSong(song);

            log?.WriteLine($"Songs After Filtering: {playlistManager.GetSongs().Count}");

            playlistManager.SetFilePath(savePath);
            playlistManager.Generate();

            status = "Ready";
        }

    }
}
