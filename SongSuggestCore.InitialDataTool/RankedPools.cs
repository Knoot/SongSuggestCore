using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SongLibraryNS;
using SongSuggestNS;
using WebDownloading;

internal sealed class RankedPools
{
    private readonly Func<string, Task<JToken>> read;
    public RankedPools(Func<string, Task<JToken>> read) { this.read = read; }

    private static string Required(JToken token) =>
        token?.Type == JTokenType.String && !string.IsNullOrWhiteSpace((string)token)
            ? (string)token : throw new InvalidDataException("Missing catalog text field.");

    private static Song Map(JToken hash, JToken mode, JToken difficulty, JToken name)
    {
        string characteristic = Required(mode);
        if (characteristic.StartsWith("Solo", StringComparison.Ordinal)) characteristic = characteristic.Substring(4);
        if (characteristic != "Standard" && characteristic != "OneSaber")
            throw new InvalidDataException("Unknown ranked characteristic: " + characteristic);
        string version = Required(hash).ToUpperInvariant();
        if (version.Length != 40 || !version.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid version hash.");
        string level;
        try { level = Song.GetDifficultyValue(difficulty?.ToString() ?? ""); }
        catch (Exception) { throw new InvalidDataException("Unknown ranked difficulty: " + difficulty); }
        return new Song { hash = version, characteristic = characteristic, difficulty = level, name = Required(name) };
    }

    internal async Task<Dictionary<string, Song>> Collect(bool ss)
    {
        for (int pass = 1; ; pass++)
        {
            try
            {
                var rows = ss ? await ScoreSaber() : await BeatLeader();
                var result = new Dictionary<string, Song>();
                var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var map in rows)
                    if (!result.TryAdd(map.internalID, map) || !ids.Add(ss ? map.scoreSaberID : map.beatLeaderID))
                        throw new InvalidDataException("Duplicate ranked identity: " + map.internalID);
                if (result.Count == 0) throw new InvalidDataException("Empty ranked pool.");
                return result;
            }
            catch (Exception ex) when (pass == 1 && (ex is InvalidDataException || ex is JsonException))
            { Console.Error.WriteLine("Repeating invalid ranked source: " + ex.Message); }
        }
    }

    private async Task<List<Song>> ScoreSaber()
    {
        var rows = new List<Song>();
        long total = 0;
        for (int page = 1; ; page++)
        {
            var response = await read($"https://scoresaber.com/api/v2/leaderboards?realmId=2&status=RANKED&limit=100&page={page}");
            var meta = V2.Object(response["metadata"]);
            var data = V2.Array(response["data"]);
            if (page == 1) total = V2.Integer(meta["totalItems"]);
            if (V2.Integer(meta["page"]) != page || V2.Integer(meta["itemsPerPage"]) != 100 ||
                V2.Integer(meta["totalItems"]) != total || V2.Integer(meta["totalPages"]) != (total + 99) / 100 ||
                data.Count != Math.Min(100, total - rows.Count)) throw new InvalidDataException($"Incomplete SS page {page}.");
            foreach (var item in data)
            {
                var board = V2.Object(item);
                if (!V2.Ranked(board)) throw V2.Invalid();
                string key = V2.Key(board);
                var song = Map(board["map"]["hash"], board["difficulty"]["gameMode"], board["difficulty"]["difficulty"], board["map"]["songName"]);
                if (key != song.internalID) throw V2.Invalid();
                song.scoreSaberID = V2.Integer(board["id"]).ToString(System.Globalization.CultureInfo.InvariantCulture);
                song.maxScoreSaber = checked((int)V2.Integer(board["maxScore"]));
                song.starScoreSaber = V2.Number(board["realm"]["stars"], double.Epsilon);
                rows.Add(song);
            }
            if (rows.Count == total) return rows;
        }
    }

    private async Task<List<Song>> BeatLeader()
    {
        var rows = new List<Song>();
        foreach (var raw in V2.Array(await read("https://api.beatleader.com/songsuggest/songs")))
        {
            var row = V2.Object(raw);
            var map = Map(row["hash"], row["mode"], row["difficulty"], row["name"]);
            map.beatLeaderID = Required(row.GetValue("id", StringComparison.OrdinalIgnoreCase));
            map.starBeatLeader = V2.Number(row["stars"], double.Epsilon);
            map.starAccBeatLeader = V2.Number(row["accRating"]);
            map.starPassBeatLeader = V2.Number(row["passRating"]);
            map.starTechBeatLeader = V2.Number(row["techRating"]);
            rows.Add(map);
        }
        return rows;
    }

    public async Task ConfirmRemovals(bool ss, IEnumerable<Song> previous, Dictionary<string, Song> pool)
    {
        var category = ss ? SongCategory.ScoreSaber : SongCategory.BeatLeader;
        if (!previous.Any(m => m.songCategory.HasFlag(category) && !pool.ContainsKey(m.internalID))) return;
        var second = await Collect(ss);
        if (pool.Count != second.Count || pool.Any(p => !second.TryGetValue(p.Key, out var m) ||
            (ss ? p.Value.scoreSaberID != m.scoreSaberID : p.Value.beatLeaderID != m.beatLeaderID)))
            throw new InvalidDataException("Ranked pool changed during removal confirmation.");
        if (ss) return;
        var seen = new HashSet<string>();
        for (int page = 1; ; page++)
        {
            var json = await read($"https://api.beatleader.com/leaderboards?type=ranked&count=100&page={page}");
            var batch = WebDownloader.ParseBeatLeaderMapRatingsPage(V2.Object(json));
            if (batch.Page != page || batch.ItemsPerPage != 100 || batch.Total != pool.Count ||
                batch.Ratings.Count != Math.Min(100, pool.Count - seen.Count))
                throw new InvalidDataException("Detailed and compact BL totals differ.");
            foreach (var m in batch.Ratings)
            {
                string key = Song.GetInternalID(m.Mode, m.Difficulty, m.Hash);
                if (m.Status != 3 || !seen.Add(key) || !pool.TryGetValue(key, out var entry) || entry.beatLeaderID != m.Id)
                    throw new InvalidDataException("Detailed BL identity mismatch: " + key);
            }
            if (seen.Count == pool.Count) return;
        }
    }
}
