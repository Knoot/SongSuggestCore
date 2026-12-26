using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

internal sealed class CatalogSource : IDisposable
{
    private readonly HttpClient client;
    private readonly string directory;
    private readonly bool replay;
    private readonly Dictionary<string, int> occurrences = new();
    internal sealed record Request(string Service, string Path, int Attempt, int Status, int Bytes, long Ms);
    public List<Request> Requests { get; } = new();
    internal CatalogSource(string directory, bool replay, HttpMessageHandler handler = null)
    {
        this.directory = directory;
        this.replay = replay;
        client = new HttpClient(handler ?? new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
        { Timeout = TimeSpan.FromSeconds(45) };
        if (!replay) Directory.CreateDirectory(directory);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SongSuggestCore-Catalog/1.0");
    }

    internal static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    internal static JToken Parse(string body)
    {
        using var reader = new JsonTextReader(new StringReader(body)) { DateParseHandling = DateParseHandling.None };
        var value = JToken.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
        if (reader.Read()) throw new InvalidDataException("Trailing data in response.");
        return value;
    }

    internal async Task<JToken> Read(string url)
    {
        var uri = new Uri(url);
        int occurrence = occurrences.GetValueOrDefault(url);
        occurrences[url] = occurrence + 1;
        string suffix = occurrence == 0 ? "" : "-" + occurrence;
        string path = Path.Combine(directory, uri.Host + "-" + Digest(Encoding.UTF8.GetBytes(url)) + suffix + ".json");
        if (replay)
        {
            if (File.Exists(path + ".timeout")) throw new TaskCanceledException("Captured batch timed out.");
            return Parse(await File.ReadAllTextAsync(path));
        }
        for (int attempt = 1; ; attempt++)
        {
            var watch = Stopwatch.StartNew();
            int status = 0, bytes = 0;
            TimeSpan delay = TimeSpan.FromSeconds(attempt * 2);
            try
            {
                using var response = await client.GetAsync(uri);
                status = (int)response.StatusCode;
                if (status == 429)
                {
                    var retry = response.Headers.RetryAfter;
                    delay = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow) ?? delay;
                }
                string body;
                if (status == 404 && uri.Host == "api.beatsaver.com" && !uri.AbsolutePath.Contains(','))
                    body = "null";
                else
                {
                    response.EnsureSuccessStatusCode();
                    var data = await response.Content.ReadAsByteArrayAsync();
                    bytes = data.Length;
                    body = Encoding.UTF8.GetString(data);
                }
                var parsed = Parse(body);
                await File.WriteAllTextAsync(path + ".tmp", body);
                File.Move(path + ".tmp", path, true);
                File.Delete(path + ".timeout");
                return parsed;
            }
            catch (HttpRequestException) when (attempt < 3 && (status == 0 || status == 408 || status == 429 || status >= 500) &&
                delay <= TimeSpan.FromMinutes(2)) { }
            catch (TaskCanceledException) when (attempt < 3 && !uri.AbsolutePath.Contains(',')) { }
            catch (TaskCanceledException) when (uri.AbsolutePath.Contains(','))
            {
                await File.WriteAllTextAsync(path + ".timeout", "");
                throw;
            }
            finally
            {
                Requests.Add(new Request(uri.Host, uri.PathAndQuery, attempt, status, bytes, watch.ElapsedMilliseconds));
            }
            await Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.Zero);
        }
    }
    public void Dispose() => client.Dispose();
}
