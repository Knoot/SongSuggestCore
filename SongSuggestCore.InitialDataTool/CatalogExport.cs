using System.Diagnostics;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using SongLibraryNS;
using SongSuggestNS;

internal static class CatalogExport
{
    private static readonly JsonSerializerSettings Compact = new() { DefaultValueHandling = DefaultValueHandling.Ignore };
    private static readonly JsonSerializerSettings ManifestFormat = new() { ContractResolver = new CamelCasePropertyNamesContractResolver() };
    private static string Canonical(IEnumerable<Song> maps) => "[" + string.Join(",\n",
        maps.OrderBy(s => s.hash, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.characteristic, StringComparer.Ordinal)
            .ThenBy(s => s.difficulty, StringComparer.Ordinal).Select(s => JsonConvert.SerializeObject(s, Compact))) + "]\n";

    internal static async Task<int> Run(string[] args)
    {
        if (args.Length < 3 || args[0] is not ("full" or "incremental"))
            throw new ArgumentException("catalog <full|incremental> <input-directory> <new-output-directory> [--legacy-input] [--replay <capture-directory>]");
        string input = Path.GetFullPath(args[1]), output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[2]));
        string work = output + ".work", replay = null;
        bool legacy = false;
        for (int i = 3; i < args.Length; i++)
        {
            if (args[i] == "--legacy-input") legacy = true;
            else if (args[i] == "--replay" && i + 1 < args.Length) replay = Path.GetFullPath(args[++i]);
            else throw new ArgumentException("Unknown or incomplete option " + args[i]);
        }
        if (Directory.Exists(output) || File.Exists(output)) throw new IOException("Output must be a new directory.");
        var original = await File.ReadAllBytesAsync(Path.Combine(input, "SongLibrary.json"));
        string baseHash = CatalogSource.Digest(original);
        RankedCatalog previous = null;
        List<Song> maps;
        if (legacy && !File.Exists(Path.Combine(input, "SongLibrary.meta")))
            maps = JsonConvert.DeserializeObject<List<Song>>(Encoding.UTF8.GetString(original));
        else
        {
            previous = RankedCatalog.Parse(await File.ReadAllTextAsync(Path.Combine(input, "SongLibrary.meta")));
            maps = previous.Validate(original);
        }
        if (maps == null || maps.Count == 0 || maps.Any(s => s?.hash?.Length != 40 || !s.hash.All(Uri.IsHexDigit)))
            throw new InvalidDataException("Invalid input library.");
        var index = maps.ToDictionary(s => s.internalID);
        var previousGaps = maps.Where(CatalogBeatSaver.Incomplete).Select(s => s.internalID).ToHashSet();
        var canonicalInput = Canonical(maps);
        var watch = Stopwatch.StartNew();
        Directory.CreateDirectory(work);
        using var exclusive = new FileStream(Path.Combine(work, "export.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        string capture = replay ?? Path.Combine(work, "capture");
        if (replay == null && Directory.Exists(capture)) capture += "-" + Guid.NewGuid().ToString("N");
        using var source = new CatalogSource(capture, replay != null);
        var pools = new RankedPools(source.Read);
        string binaryHash = CatalogSource.Digest(File.ReadAllBytes(typeof(CatalogExport).Assembly.Location));
        var changes = new List<object>();
        var added = new HashSet<string>();
        try
        {
            Console.WriteLine("Reading ranked pools");
            var ss = await pools.Collect(true);
            var bl = await pools.Collect(false);
            await pools.ConfirmRemovals(true, maps, ss);
            await pools.ConfirmRemovals(false, maps, bl);
            foreach (var key in ss.Keys.Concat(bl.Keys).Distinct())
            {
                if (index.ContainsKey(key)) continue;
                var src = ss.GetValueOrDefault(key) ?? bl[key];
                var song = new Song { hash = src.hash, difficulty = src.difficulty, characteristic = src.characteristic, name = src.name };
                index.Add(key, song);
                added.Add(key);
            }
            foreach (var song in index.Values)
            {
                ss.TryGetValue(song.internalID, out var s);
                bl.TryGetValue(song.internalID, out var b);
                Merge(song, s, b, changes);
            }
            // A resumed full export reads fresh ranked pools. Only exact BeatSaver versions are reused.
            string checkpoint = args[0] == "full" && replay == null ? "full-" + baseHash + "-" + binaryHash : Guid.NewGuid().ToString("N");
            string resumed = Path.Combine(capture, "resumed-" + baseHash);
            string checkpointDir = Path.Combine(work, checkpoint);
            if (replay == null && Directory.Exists(checkpointDir))
            {
                // Preserve the inputs skipped by this attempt, so its capture replays independently.
                Directory.CreateDirectory(resumed);
                foreach (string file in Directory.EnumerateFiles(checkpointDir, "*.json"))
                    File.Copy(file, Path.Combine(resumed, Path.GetFileName(file)));
            }
            else if (replay != null && Directory.Exists(resumed))
            {
                Directory.CreateDirectory(checkpointDir);
                foreach (string file in Directory.EnumerateFiles(resumed, "*.json"))
                    File.Copy(file, Path.Combine(checkpointDir, Path.GetFileName(file)));
            }
            var saver = new CatalogBeatSaver(source.Read, checkpointDir);
            Console.WriteLine($"Checking BeatSaver metadata for {index.Count} difficulties ({args[0]})");
            await saver.Enrich(index.Values, added, args[0] == "full");
            var result = Canonical(index.Values);
            byte[] bytes = previous != null && canonicalInput == result ? original : Encoding.UTF8.GetBytes(result);
            string hash = CatalogSource.Digest(bytes);
            var meta = new RankedCatalog
            {
                SchemaVersion = 1, Revision = hash, Sha256 = hash,
                GeneratedAtUtc = hash == previous?.Revision ? previous.GeneratedAtUtc : DateTime.UtcNow,
                ScoreSaberRealmId = 2, Size = bytes.LongLength, ScoreSaber = ss.Count, BeatLeader = bl.Count,
                Shared = ss.Keys.Intersect(bl.Keys).Count(), Total = index.Count
            };
            string manifest = JsonConvert.SerializeObject(meta, Formatting.Indented, ManifestFormat);
            RankedCatalog.Parse(manifest).Validate(bytes);
            var groups = index.Values.GroupBy(s => (s.songCategory & (SongCategory.ScoreSaber | SongCategory.BeatLeader)).ToString())
                .ToDictionary(g => g.Key, g => new { difficulties = g.Count(), hashes = g.Select(s => s.hash).Distinct(StringComparer.OrdinalIgnoreCase).Count() });
            var incomplete = index.Values.Where(CatalogBeatSaver.Incomplete).Select(s => new { key = s.internalID,
                id = string.IsNullOrWhiteSpace(s.beatSaverID), njs = s.njs <= 0, nps = s.nps <= 0, seconds = s.seconds <= 0 }).ToList();
            var report = new { checkedAtUtc = DateTime.UtcNow, input = baseHash, exporter = binaryHash, mode = args[0],
                capture = Path.GetFileName(capture), replay = replay != null, meta.Revision, groups, added, changes, incomplete, newIncomplete = incomplete.Where(x => !previousGaps.Contains(x.key)),
                unresolved = saver.Missing, services = source.Requests.GroupBy(r => r.Service).ToDictionary(g => g.Key, g => new {
                    requests = g.Count(), retries = g.Count(r => r.Attempt > 1), bytes = g.Sum(r => (long)r.Bytes),
                    ms = g.Sum(r => r.Ms), statuses = g.GroupBy(r => r.Status).ToDictionary(s => s.Key, s => s.Count()) }),
                source.Requests, elapsedMs = watch.ElapsedMilliseconds };
            var stage = Directory.CreateDirectory(Path.Combine(work, "candidate")).FullName;
            await File.WriteAllBytesAsync(Path.Combine(stage, "SongLibrary.json"), bytes);
            await File.WriteAllTextAsync(Path.Combine(stage, "SongLibrary.meta"), manifest);
            await File.WriteAllTextAsync(Path.Combine(stage, "report.json"), JsonConvert.SerializeObject(report, Formatting.Indented));
            Directory.Move(stage, output);
            Console.WriteLine($"Validated {hash}. SS {ss.Count}, BL {bl.Count}, shared {meta.Shared}, total {meta.Total}, incomplete {incomplete.Count}.");
            return 0;
        }
        catch (Exception ex)
        {
            await File.WriteAllTextAsync(Path.Combine(work, "failure.json"), JsonConvert.SerializeObject(new {
                input = baseHash, exporter = binaryHash, reason = ex.Message, source.Requests }, Formatting.Indented));
            throw;
        }
    }

    private static void Merge(Song map, Song ss, Song bl, List<object> changes)
    {
        void Record(string service, SongCategory category, bool ranked, double oldStars, double newStars, bool componentsChanged = false)
        {
            bool wasRanked = map.songCategory.HasFlag(category);
            if (ranked != wasRanked || oldStars != newStars || componentsChanged)
                changes.Add(new { service, key = map.internalID, change = ranked == wasRanked ? "rating" : ranked ? "added" : "removed", oldStars, newStars });
            if (ranked) map.songCategory |= category;
            else map.songCategory &= ~category;
        }
        if ((ss != null && !string.IsNullOrEmpty(map.scoreSaberID) && map.scoreSaberID != ss.scoreSaberID) ||
            (bl != null && !string.IsNullOrEmpty(map.beatLeaderID) && !string.Equals(map.beatLeaderID, bl.beatLeaderID, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Conflicting historical ID: " + map.internalID);
        Record("SS", SongCategory.ScoreSaber, ss != null, map.starScoreSaber, ss?.starScoreSaber ?? 0);
        Record("BL", SongCategory.BeatLeader, bl != null, map.starBeatLeader, bl?.starBeatLeader ?? 0,
            bl != null && (map.starAccBeatLeader != bl.starAccBeatLeader || map.starPassBeatLeader != bl.starPassBeatLeader || map.starTechBeatLeader != bl.starTechBeatLeader));
        map.name = ss?.name ?? bl?.name ?? map.name;
        if (ss != null) map.scoreSaberID = ss.scoreSaberID;
        if (bl != null) map.beatLeaderID = bl.beatLeaderID;
        map.starScoreSaber = ss?.starScoreSaber ?? 0;
        map.maxScoreSaber = ss?.maxScoreSaber ?? 0;
        map.starBeatLeader = bl?.starBeatLeader ?? 0;
        map.starAccBeatLeader = bl?.starAccBeatLeader ?? 0;
        map.starPassBeatLeader = bl?.starPassBeatLeader ?? 0;
        map.starTechBeatLeader = bl?.starTechBeatLeader ?? 0;
    }
}
