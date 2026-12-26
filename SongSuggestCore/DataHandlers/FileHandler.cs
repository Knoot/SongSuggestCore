using System;
using SongLibraryNS;
using System.IO;
using System.Linq;
using ActivePlayerData;
using Newtonsoft.Json;
using LinkedData;
using BanLike;
using System.Collections.Generic;
using Data;
using SongSuggestNS;
using Settings;
using PlaylistJson;
using PlayerScores;
using AccSaberData;
using Newtonsoft.Json.Linq;
using Actions;

namespace FileHandling
{
    public class FileHandler
    {
        private JsonSerializerSettings serializerSettings = new JsonSerializerSettings 
        { 
            NullValueHandling = NullValueHandling.Ignore, 
            DefaultValueHandling = DefaultValueHandling.Ignore,
            Formatting = Formatting.Indented
        };

        public SongSuggest songSuggest { get; set; }
        public FilePathSettings filePathSettings { get; set; }

        public void CreatePaths()
        {
            if (filePathSettings == null) throw new Exception("No FilePathSettings given");
            foreach (var pathString in filePathSettings.GetAllPaths())
            {
                if (!Directory.Exists(pathString))
                {
                    Directory.CreateDirectory(pathString);
                }
            }
        }

        public void SaveOldAndNewRequest(OldAndNewSettings settings)
        {
            File.WriteAllText(filePathSettings.BasePath + "OldAndNewRequest.json", JsonConvert.SerializeObject(settings, serializerSettings));
        }

        public void SaveSongSuggestRequest(SongSuggestSettings settings)
        {
            File.WriteAllText(filePathSettings.BasePath + "SongSuggestRequest.json", JsonConvert.SerializeObject(settings, serializerSettings));
        }


        //Loads the primary song library from disc
        public List<Song> LoadSongLibrary()
        {
            if (!File.Exists(filePathSettings.songLibraryPath + "SongLibrary.json")) SaveSongLibrary(new List<Song>());
            String songLibraryJSON = File.ReadAllText(filePathSettings.songLibraryPath + "SongLibrary.json");
            return JsonConvert.DeserializeObject<List<Song>>(songLibraryJSON, serializerSettings);
        }

        //Save the known Songs in the Library
        public void SaveSongLibrary(List<Song> songLibrary)
        {
            BeatLeaderDataset.AtomicWrite(filePathSettings.songLibraryPath + "SongLibrary.json", JsonConvert.SerializeObject(songLibrary,serializerSettings));
        }

        //Save a Playlist to a bplist (json format)
        public void SavePlaylist(JObject jObject, String fileName)
        {
            string playlistString = JsonConvert.SerializeObject(jObject, serializerSettings);
            File.WriteAllText(filePathSettings.playlistPath + fileName, playlistString);
        }

        //Load a playlist (bplist or json), must include file extension. Path is from the Playlist Library location. (combined Folder\filename.extension)
        public JObject LoadPlaylist(String fileName)
        {
            string fullPath = Path.Combine(filePathSettings.playlistPath, fileName);
            if (!File.Exists(fullPath)) SavePlaylist(new JObject(), fileName);
            String playlistString = File.ReadAllText(fullPath);
            return JsonConvert.DeserializeObject<JObject>(playlistString, serializerSettings);
        }

        //save Playlist json
        public void SavePlaylist(Playlist playlist, String fileName)
        {
            string fullPath = Path.Combine(filePathSettings.playlistPath, fileName);

            string directoryPath = Path.GetDirectoryName(fullPath);
            if (!Directory.Exists(directoryPath))
            {
                Directory.CreateDirectory(directoryPath);
            }
            BeatLeaderDataset.AtomicWrite(fullPath, JsonConvert.SerializeObject(playlist, serializerSettings));
        }

        //Load Players Cached Scores
        public ScoreCollection LoadScoreCollection(string filename)
        {
            bool scoreSaberCache = filename.StartsWith("SS", StringComparison.Ordinal);
            string path = filePathSettings.activePlayerDataPath + $"{filename}.json";
            if (filename.StartsWith("Local", StringComparison.Ordinal)) return ReadLocalScoreCollection(path);

            if (!File.Exists(path))
            {
                if (scoreSaberCache) return new ScoreCollection();
                SaveScoreCollection(new ScoreCollection(), filename);
            }
            String loadedString = File.ReadAllText(path);
            //Collections may be in old format, if that is the case replace them with an empty one.            
            try
            {
                if (filename.StartsWith("SS-v2-", StringComparison.Ordinal))
                {
                    var document = WebDownloading.V2.Parse(loadedString);
                    if ((string)WebDownloading.V2.Object(document["ScoresMeta"])["FormatVersion"] != "1.0")
                        throw new InvalidDataException("Unsupported score cache.");
                    var rows = WebDownloading.V2.Array(document["PlayerScores"]);
                    foreach (var row in rows)
                    {
                        WebDownloading.V2.Number(row["Accuracy"], 0, 1);
                        WebDownloading.V2.Number(row["RatedScore"], 0, float.MaxValue);
                    }
                    return document.ToObject<ScoreCollection>();
                }
                return JsonConvert.DeserializeObject<ScoreCollection>(loadedString, serializerSettings) ?? new ScoreCollection();
            }
            catch
            {
                if (scoreSaberCache)
                {
                    songSuggest.log?.WriteLine("Invalid ScoreSaber cache retained on disk; a full refresh is required.");
                    return new ScoreCollection();
                }
                if (filename.StartsWith("BL", StringComparison.Ordinal))
                {
                    songSuggest.log?.WriteLine("Invalid BeatLeader cache retained on disk; a full refresh is required.");
                    return new ScoreCollection();
                }
                songSuggest.log?.WriteLine($"Failed to convert: {filePathSettings.activePlayerDataPath}{filename}. Creating new");
                SaveScoreCollection(new ScoreCollection(), filename);
                return new ScoreCollection();
            }
        }

        private ScoreCollection ReadLocalScoreCollection(string path)
        {
            string json;
            try { json = File.ReadAllText(path); }
            catch (FileNotFoundException) { return new ScoreCollection(); }

            var document = JObject.Parse(json);
            if (!(document.GetValue(nameof(ScoreCollection.PlayerScores), StringComparison.OrdinalIgnoreCase) is JArray))
                throw new InvalidDataException("Local score history must contain a PlayerScores array.");

            return document.ToObject<ScoreCollection>(JsonSerializer.Create(serializerSettings));
        }

        //Save Players Cached Scores
        public void SaveScoreCollection(ScoreCollection playerScores, string filename)
        {
            BeatLeaderDataset.AtomicWrite(filePathSettings.activePlayerDataPath + $"{filename}.json", JsonConvert.SerializeObject(playerScores));
        }

        //Load Old Format of Local Scores
        public List<PlayerScore> LoadOldLocalScores()
        {
            String loadedString = File.ReadAllText(filePathSettings.activePlayerDataPath + "Local Scores.json");
            return JsonConvert.DeserializeObject<List<PlayerScore>>(loadedString, serializerSettings);
        }

        public void RemoveOldLocalScores()
        {
            File.Delete(filePathSettings.activePlayerDataPath + "Local Scores.json");
        }

        public List<Top10kPlayer> LoadScoreBoard(string scoreBoardName)
        {
            string fileName = GetScoreBoardPath(scoreBoardName);
            if (!File.Exists(fileName)) return new List<Top10kPlayer>();
            return JsonConvert.DeserializeObject<List<Top10kPlayer>>(File.ReadAllText(fileName), serializerSettings);
        }

        public void SaveScoreBoard(List<Top10kPlayer> players, string scoreBoardName)
        {
            string fileName = GetScoreBoardPath(scoreBoardName);
            BeatLeaderDataset.AtomicWrite(fileName, JsonConvert.SerializeObject(players));
        }

        public List<T> LoadScoreBoard<T>(string scoreBoardName) where T : Top10kPlayer, new()
        {
            string fileName = GetScoreBoardPath(scoreBoardName);

            if (!File.Exists(fileName))
            {
                SaveScoreBoard(new List<T>(), scoreBoardName);
            }

            string leaderboardJson = File.ReadAllText(fileName);
            var players = JsonConvert.DeserializeObject<List<T>>(leaderboardJson, new JsonSerializerSettings { CheckAdditionalContent = true });
            return players;
        }

        public void SaveScoreBoard<T>(List<T> scoreBoard, string scoreBoardName)
        {
            string fileName = GetScoreBoardPath(scoreBoardName);
            BeatLeaderDataset.AtomicWrite(fileName, JsonConvert.SerializeObject(scoreBoard, serializerSettings));
        }

        private string GetScoreBoardPath(string scoreBoardName)
        {
            return Path.Combine(filePathSettings.leaderboardPath, scoreBoardName + ".json");
        }

        public List<SongLike> LoadLikedSongs()
        {
            if (!File.Exists(filePathSettings.likedSongsPath +"Liked Songs.json")) SaveLikedSongs(new List<SongLike>());
            String likedSongsString = File.ReadAllText(filePathSettings.likedSongsPath + "Liked Songs.json");
            return JsonConvert.DeserializeObject<List<SongLike>>(likedSongsString, serializerSettings);
        }

        public void SaveLikedSongs(List<SongLike> songLiking)
        {
            File.WriteAllText(filePathSettings.likedSongsPath + "Liked Songs.json", JsonConvert.SerializeObject(songLiking));
        }

        public List<SongBan> LoadBannedSongs()
        {
            if (!File.Exists(filePathSettings.bannedSongsPath +"Banned Songs.json")) SaveBannedSongs(new List<SongBan>());
            String bannedSongsString = File.ReadAllText(filePathSettings.bannedSongsPath + "Banned Songs.json");
            return JsonConvert.DeserializeObject<List<SongBan>>(bannedSongsString, serializerSettings);            
        }

        public void SaveBannedSongs(List<SongBan> songBans)
        {
            File.WriteAllText(filePathSettings.bannedSongsPath + "Banned Songs.json", JsonConvert.SerializeObject(songBans));
        }

        public FilesMeta LoadFilesMeta()
        {
            if (!File.Exists(filePathSettings.filesDataPath + "Files.meta")) SaveFilesMeta(new FilesMeta());
            String filesDataString = File.ReadAllText(filePathSettings.filesDataPath + "Files.meta");
            return JsonConvert.DeserializeObject<FilesMeta>(filesDataString, serializerSettings);
        }

        public void SaveFilesMeta(FilesMeta filesData)
        {
            BeatLeaderDataset.AtomicWrite(filePathSettings.filesDataPath + "Files.meta", JsonConvert.SerializeObject(filesData));
        }
        public List<String> LoadRankedSuggestions()
        {
            if (!File.Exists(filePathSettings.lastSuggestionsPath + "LastSuggestions.json")) SaveRankedSuggestions(new List<String>());
            String filesDataString = File.ReadAllText(filePathSettings.lastSuggestionsPath + "LastSuggestions.json");
            return JsonConvert.DeserializeObject<List<String>>(filesDataString, serializerSettings);
        }

        public void SaveRankedSuggestions(List<String> rankedSuggestions)
        {
            File.WriteAllText(filePathSettings.lastSuggestionsPath + "LastSuggestions.json", JsonConvert.SerializeObject(rankedSuggestions));
        }

        public List<String> LoadAllRankedSongs()
        {
            if (!File.Exists(filePathSettings.rankedData + "allrankedsongs.json")) SaveAllRankedSongs(new List<String>());
            String fileDataString = File.ReadAllText(filePathSettings.rankedData + "allrankedsongs.json");
            return JsonConvert.DeserializeObject<List<String>>(fileDataString, serializerSettings);
        }

        public void SaveAllRankedSongs(List<String> allRankedSongs)
        {
            File.WriteAllText(filePathSettings.rankedData + "allrankedsongs.json", JsonConvert.SerializeObject(allRankedSongs));
        }

        public FileFormatVersions LoadFileFormatVersions()
        {
            if (!File.Exists(filePathSettings.filesDataPath + "FileFormatVersions.json")) SaveFilesFormatVersions(new FileFormatVersions());
            String fileDataString = File.ReadAllText(filePathSettings.filesDataPath + "FileFormatVersions.json");
            return JsonConvert.DeserializeObject<FileFormatVersions>(fileDataString, serializerSettings);
        }

        public void SaveFilesFormatVersions(FileFormatVersions versions)
        {
            File.WriteAllText(filePathSettings.filesDataPath + "FileFormatVersions.json", JsonConvert.SerializeObject(versions));
        }

        internal void SaveAccSaberSongs(List<SongData> songs)
        {
            File.WriteAllText(filePathSettings.rankedData + "AccSaberRaw.json", JsonConvert.SerializeObject(songs));
        }

        public List<SongData> LoadAccSaberSongs()
        {
            if (!File.Exists(filePathSettings.rankedData + "AccSaberRaw.json")) SaveAccSaberSongs(new List<SongData>());
            String fileDataString = File.ReadAllText(filePathSettings.rankedData + "AccSaberRaw.json");
            return JsonConvert.DeserializeObject<List<SongData>>(fileDataString, serializerSettings);
        }
    }
}
