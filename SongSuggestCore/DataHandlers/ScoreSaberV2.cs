using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SongLibraryNS;

namespace WebDownloading
{
    public partial class WebDownloader
    {
        private DateTime scoreRetry, suggestionRetry;
        private readonly Queue<DateTime> suggestionCalls = new Queue<DateTime>();

        internal virtual string GetSuggestions(string owner) => GetV2(owner, "suggestions", true);

        internal virtual JObject GetPersonalBests(string owner, int page) =>
            V2.Parse(GetV2(owner, $"scores?realmId=2&personalBest=true&sort=recent&limit=100&page={page}", false));

        private string GetV2(string owner, string route, bool suggestions)
        {
            if (!ulong.TryParse(owner, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0)
                throw new InvalidDataException("ScoreSaber player unavailable.");
            var now = DateTime.UtcNow;
            if (now < (suggestions ? suggestionRetry : scoreRetry))
                throw new ScoreSaberRequestException("ScoreSaber rate limit. Retry later.", "retry delay");
            if (suggestions)
            {
                while (suggestionCalls.Count > 0 && now - suggestionCalls.Peek() >= TimeSpan.FromHours(1))
                    suggestionCalls.Dequeue();
                if (suggestionCalls.Count >= 60 || suggestionCalls.Count(t => now - t < TimeSpan.FromMinutes(1)) >= 10 ||
                    suggestionCalls.Count(t => now - t < TimeSpan.FromSeconds(10)) >= 3)
                    throw new ScoreSaberRequestException("ScoreSaber rate limit. Retry later.", "local rate limit");
                suggestionCalls.Enqueue(now);
            }
            _ScoreSaberThrottler.Call();
            try
            {
                using (var request = new RequestClient { Encoding = Encoding.UTF8 })
                    return request.DownloadString($"https://scoresaber.com/api/v2/players/{id}/{route}");
            }
            catch (WebException ex)
            {
                using (var response = ex.Response as HttpWebResponse)
                {
                    var retry = response != null && ApplyRetry((int)response.StatusCode, response.Headers["Retry-After"], suggestions);
                    throw new ScoreSaberRequestException(retry ? "ScoreSaber rate limit. Retry later." :
                        ex.Status == WebExceptionStatus.Timeout ? "ScoreSaber timeout." : "ScoreSaber unavailable.",
                        response != null ? $"HTTP {(int)response.StatusCode}" : ex.Status.ToString());
                }
            }
        }

        internal bool ApplyRetry(int status, string header, bool suggestions)
        {
            if (status != 429 && header == null) return false;
            var until = RetryAfter(header, DateTime.UtcNow);
            if (suggestions) suggestionRetry = until;
            else scoreRetry = until;
            return true;
        }

        internal static DateTime RetryAfter(string value, DateTime now)
        {
            if (int.TryParse(value, out var seconds) && seconds > 0) return now.AddSeconds(seconds);
            if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) &&
                date.UtcDateTime > now) return date.UtcDateTime;
            return now.AddMinutes(1);
        }
    }

    internal sealed class ScoreSaberRequestException : IOException
    {
        internal string Reason { get; }
        internal ScoreSaberRequestException(string message, string reason) : base(message) => Reason = reason;
    }

    internal static class V2
    {
        // Exception messages may include player IDs, paths, URLs or response bodies.
        internal static string Failure(Exception ex) =>
            ex is ScoreSaberRequestException request ? request.Reason : ex.GetType().Name;

        internal static JObject Parse(string json)
        {
            if (string.IsNullOrEmpty(json) || json.IndexOf('\0') >= 0) throw Invalid();
            using (var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None })
            {
                var result = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                if (reader.Read()) throw Invalid();
                return result;
            }
        }

        internal static InvalidDataException Invalid() => new InvalidDataException("Invalid ScoreSaber PPv3 response.");
        internal static JObject Object(JToken value) => value as JObject ?? throw Invalid();
        internal static JArray Array(JToken value) => value as JArray ?? throw Invalid();
        internal static long Integer(JToken value, long min = 1)
        {
            if (value?.Type != JTokenType.Integer || !long.TryParse(value.ToString(), out var n) || n < min) throw Invalid();
            return n;
        }

        internal static double Number(JToken value, double min = 0, double max = double.MaxValue)
        {
            if (value?.Type != JTokenType.Integer && value?.Type != JTokenType.Float) throw Invalid();
            double n = (double)value;
            if (!(n >= min && n <= max)) throw Invalid();
            return n;
        }

        internal static string Key(JObject board, bool allowNonSha1 = false)
        {
            var token = Object(board["map"])["hash"];
            if (token?.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)token)) throw Invalid();
            var hash = (string)token;
            var diff = Object(board["difficulty"]);
            var mode = (string)diff["gameMode"];
            if (mode?.StartsWith("Solo", StringComparison.Ordinal) == true) mode = mode.Substring(4);
            long level = Integer(diff["difficulty"]);
            if (string.IsNullOrWhiteSpace(mode) ||
                !mode.All(char.IsLetterOrDigit) || level > 9 || level % 2 == 0 ||
                Integer(diff["id"]) != Integer(board["id"])) throw Invalid();
            if (hash.Length != 40 || !hash.All(Uri.IsHexDigit))
            {
                if (allowNonSha1) return null;
                throw Invalid();
            }
            return Song.GetInternalID(mode, level.ToString(), hash);
        }

        internal static bool Ranked(JObject board)
        {
            var realm = Object(board["realm"]);
            var id = Integer(realm["realmId"]);
            string status = (string)realm["leaderboardStatus"];
            if (id == 2 && status == "RANKED") return true;
            if (id == 1 && (status == "UNRANKED" || status == "LOVED")) return false;
            throw Invalid();
        }
    }

    public sealed class ScoreSaberPrediction
    {
        public string LeaderboardId { get; }
        public string Key { get; }
        public double Accuracy { get; }
        public double RawPp { get; }
        public double Gain { get; }
        public double? CurrentAccuracy { get; }
        public double? CurrentRawPp { get; }

        internal ScoreSaberPrediction(JObject row)
        {
            var board = V2.Object(row["leaderboard"]);
            if (!V2.Ranked(board)) throw V2.Invalid();
            LeaderboardId = V2.Integer(board["id"]).ToString();
            Key = V2.Key(board);
            Accuracy = V2.Number(row["accuracy"], 0, 1);
            RawPp = V2.Number(row["pp"]);
            Gain = V2.Number(row["gain"], double.MinValue);
            if (row["current"] != null && row["current"].Type != JTokenType.Null)
            {
                var current = V2.Object(row["current"]);
                CurrentAccuracy = V2.Number(current["accuracy"], 0, 1);
                CurrentRawPp = V2.Number(current["pp"]);
            }
        }
    }

    internal sealed class ScoreSaberLists
    {
        public List<ScoreSaberPrediction> Ranked { get; }

        internal ScoreSaberLists(string response)
        {
            var data = V2.Parse(response);
            Ranked = Read(data["playNext"]).Concat(Read(data["improve"]))
                .GroupBy(row => new { row.LeaderboardId, row.Key })
                // Keep the PB on overlap so played-map filters still apply.
                .Select(group => group.FirstOrDefault(row => row.CurrentRawPp.HasValue) ?? group.First())
                .OrderByDescending(row => row.Gain)
                .ToList();
        }

        private static List<ScoreSaberPrediction> Read(JToken array)
        {
            var ids = new HashSet<string>();
            var keys = new HashSet<string>();
            var rows = new List<ScoreSaberPrediction>();
            foreach (var item in V2.Array(array))
            {
                var row = new ScoreSaberPrediction(V2.Object(item));
                if (!ids.Add(row.LeaderboardId) || !keys.Add(row.Key)) throw V2.Invalid();
                rows.Add(row);
            }
            return rows;
        }
    }
}
