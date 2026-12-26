using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SongLibraryNS;
using SongSuggestNS;

internal static class CatalogExportTests
{
    private static Song Map(int id) => new() { hash = id.ToString("X40"), difficulty = "7", characteristic = "Standard", name = "Map " + id };
    private static JObject Saver(string hash) => JObject.FromObject(new {
        id = "abc", versions = new[] { new { hash = new string('f', 40), diffs = Array.Empty<object>() },
            new { hash, diffs = new object[] { new { characteristic = "Standard", difficulty = "Expert", njs = 15, nps = 4, seconds = 99 },
                new { characteristic = "OneSaber", difficulty = "Expert+", njs = 14, nps = 3, seconds = 95 } } } } });

    internal static async Task Run(Action<bool, string> check, Action<Action, string> throws)
    {
        var root = Directory.CreateTempSubdirectory("export-tests-");
        try
        {
            foreach (int count in new[] { 1, 49, 50, 51 })
            {
                var maps = Enumerable.Range(1, count).Select(Map).ToList();
                maps.Add(new Song { hash = maps[0].hash, characteristic = "OneSaber", difficulty = "9" });
                int calls = 0;
                Task<JToken> Read(string url)
                {
                    calls++;
                    var ids = new Uri(url).Segments.Last().Split(',');
                    return Task.FromResult<JToken>(ids.Length == 1 ? Saver(ids[0]) : new JObject(ids.Select(h => new JProperty(h, Saver(h)))));
                }
                var enricher = new CatalogBeatSaver(Read, Path.Combine(root.FullName, "batch" + count));
                await enricher.Enrich(maps, new(), true);
                check(calls == (count + 49) / 50 && maps[0].seconds == 99 && maps.Last().seconds == 95 && maps.All(s => s.beatSaverID == "abc"),
                    $"Wrong batch count or version/difficulty mapping at {count}");
                await enricher.Enrich(maps, new(), false);
                check(calls == (count + 49) / 50, "Complete incremental input requested BeatSaver");
            }
            var partial = new[] { Map(1), Map(2) };
            var pending = new List<string>();
            bool interrupted = true;
            Task<JToken> ReadPartial(string url)
            {
                var ids = new Uri(url).Segments.Last().Split(',');
                pending.Add(string.Join(",", ids));
                if (ids.Length == 2) return Task.FromResult<JToken>(new JObject(new JProperty(ids[0], Saver(ids[0]))));
                if (interrupted) throw new IOException("interrupted");
                return Task.FromResult<JToken>(Saver(ids.Single()));
            }
            var resume = new CatalogBeatSaver(ReadPartial, Path.Combine(root.FullName, "resume"));
            throws(() => resume.Enrich(partial, new(), true).GetAwaiter().GetResult(), "Partial network failure accepted");
            interrupted = false;
            await resume.Enrich(partial, new(), true);
            check(pending.Count == 3 && pending[1] == pending[2] && pending[2] == partial[1].hash.ToLowerInvariant(), "Resume retried resolved hashes");

            var handler = new Throttle();
            using var source = new CatalogSource(root.FullName, false, handler);
            await source.Read("https://api.beatsaver.com/maps/hash/fixture");
            check(handler.Calls == 2 && source.Requests.First().Status == 429, "429 did not retry or record status");

            var a = Map(1);
            var b = Map(2);
            string ss = "https://scoresaber.com/api/v2/leaderboards?realmId=2&status=RANKED&limit=100&page=1";
            string bl = "https://api.beatleader.com/songsuggest/songs";
            var row = JObject.FromObject(new { id = 2, map = new { b.hash, songName = b.name },
                difficulty = new { id = 2, difficulty = 7, gameMode = "SoloStandard" }, maxScore = 1000,
                realm = new { realmId = 2, leaderboardStatus = "RANKED", stars = 2 } });
            var page = JObject.FromObject(new { data = new[] { row }, metadata = new { page = 1, totalItems = 1, totalPages = 1, itemsPerPage = 100 } });
            var compact = new JArray(JObject.FromObject(new { ID = "bl1", a.name, a.hash, mode = "Standard", difficulty = "Expert",
                stars = 2, accRating = 1, passRating = 2, techRating = 3 }));
            var capture = root.CreateSubdirectory("capture");
            void Save(string url, JToken token, string suffix = "")
            {
                string key = new Uri(url).Host + "-" + CatalogSource.Digest(Encoding.UTF8.GetBytes(url)) + suffix;
                File.WriteAllText(Path.Combine(capture.FullName, key + ".json"), token.ToString());
            }
            Save(ss, page);
            Save(ss, page, "-1");
            Save(bl, compact);
            var hashes = new[] { a.hash.ToLowerInvariant(), b.hash.ToLowerInvariant() };
            Save("https://api.beatsaver.com/maps/hash/" + string.Join(",", hashes), new JObject(hashes.Select(h => new JProperty(h, Saver(h)))));
            a.scoreSaberID = "1";
            a.beatLeaderID = "bl1";
            a.songCategory = SongCategory.ScoreSaber | SongCategory.BeatLeader | SongCategory.AccSaberTrue;
            var seed = root.CreateSubdirectory("seed");
            string baseline = JsonConvert.SerializeObject(new[] { a });
            File.WriteAllText(Path.Combine(seed.FullName, "SongLibrary.json"), baseline);
            string output = Path.Combine(root.FullName, "candidate");
            await CatalogExport.Run(["full", seed.FullName, output, "--legacy-input", "--replay", capture.FullName]);
            var meta = RankedCatalog.Parse(File.ReadAllText(Path.Combine(output, "SongLibrary.meta")));
            var result = meta.Validate(File.ReadAllBytes(Path.Combine(output, "SongLibrary.json")));
            var retained = result.Single(s => s.beatLeaderID == "bl1");
            check(result.Count == 2 && retained.scoreSaberID == "1" && retained.starScoreSaber == 0 &&
                retained.songCategory == (SongCategory.BeatLeader | SongCategory.AccSaberTrue), "SS removal lost other categories or historical ID");
            var unchanged = Path.Combine(root.FullName, "unchanged");
            await CatalogExport.Run(["incremental", output, unchanged, "--replay", capture.FullName]);
            check(meta.Revision == RankedCatalog.Parse(File.ReadAllText(Path.Combine(unchanged, "SongLibrary.meta"))).Revision, "Unchanged export created revision");
            void Reject(string why)
            {
                string failed = Path.Combine(root.FullName, "rejected");
                throws(() => CatalogExport.Run(["full", seed.FullName, failed, "--legacy-input", "--replay", capture.FullName]).GetAwaiter().GetResult(), why);
                check(!Directory.Exists(failed) && File.ReadAllText(Path.Combine(seed.FullName, "SongLibrary.json")) == baseline, why + " damaged previous generation");
            }
            var bad = (JObject)page.DeepClone();
            bad["metadata"]!["totalItems"] = 101;
            Save(ss, bad); Save(ss, bad, "-1");
            Reject("Incomplete SS pagination accepted");
            bad["metadata"]!["totalItems"] = 2;
            ((JArray)bad["data"]!).Add(row.DeepClone());
            Save(ss, bad); Save(ss, bad, "-1");
            Reject("Duplicate SS identity accepted");
            Save(ss, page); Save(ss, page, "-1");
            compact[0]!["ID"] = "different";
            Save(bl, compact);
            Reject("Conflicting BL ID accepted");
            compact[0]!["ID"] = "bl2";
            compact[0]!["hash"] = b.hash;
            Save(bl, compact); Save(bl, compact, "-1");
            Save("https://api.beatleader.com/leaderboards?type=ranked&count=100&page=1",
                JObject.FromObject(new { metadata = new { page = 1, itemsPerPage = 100, total = 2 }, data = new JArray() }));
            Reject("Truncated compact BL accepted");
        }
        finally { root.Delete(true); }
    }

    private sealed class Throttle : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = new HttpResponseMessage(++Calls == 1 ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK)
            { Content = new StringContent("{}") };
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
            return Task.FromResult(response);
        }
    }
}
