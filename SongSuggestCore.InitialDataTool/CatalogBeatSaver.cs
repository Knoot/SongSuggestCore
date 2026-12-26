using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SongLibraryNS;
using WebDownloading;

internal sealed class CatalogBeatSaver
{
    private readonly Func<string, Task<JToken>> read;
    private readonly string checkpoint;
    public List<object> Missing { get; } = new();
    public CatalogBeatSaver(Func<string, Task<JToken>> read, string checkpoint)
    {
        this.read = read;
        this.checkpoint = checkpoint;
        Directory.CreateDirectory(checkpoint);
    }

    internal static bool Incomplete(Song song) =>
        string.IsNullOrWhiteSpace(song.beatSaverID) || !(song.njs > 0 && song.nps > 0 && song.seconds > 0);

    internal async Task Enrich(IEnumerable<Song> songs, HashSet<string> added, bool full)
    {
        var groups = songs.GroupBy(s => s.hash, StringComparer.OrdinalIgnoreCase)
            .Where(g => full || g.Any(s => added.Contains(s.internalID) || Incomplete(s)))
            .ToDictionary(g => g.Key.ToLowerInvariant(), g => g.ToArray());
        foreach (var chunk in groups.Keys.OrderBy(k => k, StringComparer.Ordinal).Chunk(50))
        {
            var needed = new List<string>();
            foreach (string hash in chunk)
            {
                string file = Path.Combine(checkpoint, hash + ".json");
                if (File.Exists(file)) Apply(hash, CatalogSource.Parse(await File.ReadAllTextAsync(file)), groups[hash]);
                else needed.Add(hash);
            }
            await Fetch(needed.ToArray(), groups);
        }
    }

    private async Task Fetch(string[] hashes, Dictionary<string, Song[]> groups)
    {
        if (hashes.Length == 0) return;
        JToken response;
        try { response = await read("https://api.beatsaver.com/maps/hash/" + string.Join(",", hashes)); }
        catch (TaskCanceledException) when (hashes.Length > 1)
        {
            foreach (var half in hashes.Chunk((hashes.Length + 1) / 2)) await Fetch(half, groups);
            return;
        }
        if (hashes.Length > 1 && response is not JObject) throw new InvalidDataException("Invalid BeatSaver batch.");
        var missing = new List<string>();
        foreach (var hash in hashes)
        {
            var map = hashes.Length == 1 ? response : ((JObject)response).GetValue(hash, StringComparison.OrdinalIgnoreCase);
            if (map != null && map.Type != JTokenType.Null && map is not JObject)
                throw new InvalidDataException("Invalid BeatSaver map: " + hash);
            JToken version = null;
            if (map is JObject)
            {
                var versions = V2.Array(map["versions"]);
                version = versions.SingleOrDefault(v => string.Equals((string)v["hash"], hash, StringComparison.OrdinalIgnoreCase));
            }
            if (version == null && hashes.Length > 1) { missing.Add(hash); continue; }
            JToken verified = JValue.CreateNull();
            if (version != null)
            {
                if (map["id"]?.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)map["id"]))
                    throw new InvalidDataException("Missing BeatSaver ID: " + hash);
                verified = new JObject { ["id"] = map["id"], ["hash"] = version["hash"], ["diffs"] = V2.Array(version["diffs"]) };
            }
            Apply(hash, verified, groups[hash]);
            string file = Path.Combine(checkpoint, hash + ".json");
            await File.WriteAllTextAsync(file + ".tmp", verified.ToString(Formatting.None));
            File.Move(file + ".tmp", file, true);
        }
        foreach (var subset in missing.Chunk(Math.Max(1, hashes.Length / 2))) await Fetch(subset, groups);
    }

    private void Apply(string hash, JToken version, Song[] songs)
    {
        bool absent = version.Type == JTokenType.Null;
        if (!absent && (!string.Equals((string)version["hash"], hash, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace((string)version["id"]))) throw new InvalidDataException("Invalid BeatSaver checkpoint: " + hash);
        foreach (var song in songs)
        {
            var diff = absent ? null : V2.Array(version["diffs"]).SingleOrDefault(d =>
                string.Equals((string)d["characteristic"], song.characteristic, StringComparison.OrdinalIgnoreCase) &&
                Song.GetDifficultyValue((string)d["difficulty"]) == song.difficulty);
            if (diff == null)
            {
                Missing.Add(new { key = song.internalID, reason = absent ? "version" : "difficulty" });
                continue;
            }
            song.beatSaverID = (string)version["id"];
            var njs = V2.Number(diff["njs"]);
            var nps = V2.Number(diff["nps"]);
            var seconds = V2.Number(diff["seconds"]);
            if (njs > 0) song.njs = njs;
            if (nps > 0) song.nps = nps;
            if (seconds > 0) song.seconds = seconds;
            if (njs == 0 || nps == 0 || seconds == 0)
                Missing.Add(new { key = song.internalID, reason = "metadata", njs, nps, seconds });
        }
    }
}
