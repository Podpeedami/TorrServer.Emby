using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace TorrServer.Emby;

public sealed class TorrServerClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;

    public TorrServerClient(string baseUrl)
    {
        _baseUrl = baseUrl.TrimEnd('/');
        _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
    }

    public async Task<List<JsonElement>> GetTorrentsAsync(
        CancellationToken cancellationToken = default)
    {
        using var content = new StringContent(
            """{"action":"list"}""",
            Encoding.UTF8,
            "application/json");

        using var response = await _http.PostAsync(
            _baseUrl + "/torrents",
            content,
            cancellationToken);

        response.EnsureSuccessStatusCode();

        await using var stream =
            await response.Content.ReadAsStreamAsync(cancellationToken);

        using var document = await JsonDocument.ParseAsync(
            stream,
            cancellationToken: cancellationToken);

        var root = document.RootElement;

        if (root.ValueKind == JsonValueKind.Array)
            return root.EnumerateArray().Select(x => x.Clone()).ToList();

        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in new[] { "torrents", "items", "data" })
            {
                if (root.TryGetProperty(key, out var value) &&
                    value.ValueKind == JsonValueKind.Array)
                {
                    return value.EnumerateArray()
                        .Select(x => x.Clone())
                        .ToList();
                }
            }
        }

        throw new InvalidOperationException(
            "Неизвестный формат ответа TorrServer /torrents: " +
            root.ToString()[..Math.Min(root.ToString().Length, 500)]);
    }

    public async Task RemoveTorrentAsync(
        string hash,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(hash) ||
            hash.Length != 40 ||
            !hash.All(Uri.IsHexDigit))
            throw new ArgumentException("Некорректный InfoHash.", nameof(hash));

        hash = hash.ToLowerInvariant();

        var payload = JsonSerializer.Serialize(new
        {
            action = "rem",
            hash
        });

        using var content = new StringContent(
            payload, Encoding.UTF8, "application/json");

        using var response = await _http.PostAsync(
            _baseUrl + "/torrents",
            content,
            cancellationToken);

        response.EnsureSuccessStatusCode();

        var torrents = await GetTorrentsAsync(cancellationToken);

        var stillExists = torrents.Any(t =>
            string.Equals(
                GetString(t, "hash"),
                hash,
                StringComparison.OrdinalIgnoreCase));

        if (stillExists)
            throw new InvalidOperationException(
                $"TorrServer не подтвердил удаление торрента {hash}. " +
                "Возможно, включён режим ReadOnly.");
    }

    public async Task<List<(string Name, string Url)>> GetPlaylistAsync(
        string hash,
        CancellationToken cancellationToken = default)
    {
        var url = _baseUrl + "/playlist?hash=" +
                  Uri.EscapeDataString(hash);

        using var response = await _http.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();

        var raw = await response.Content.ReadAsStringAsync(cancellationToken);
        var lines = raw.Replace("\r\n", "\n").Split('\n');

        var result = new List<(string Name, string Url)>();

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();

            if (!line.StartsWith("#EXTINF:", StringComparison.Ordinal))
                continue;

            var comma = line.IndexOf(',');
            var name = comma >= 0 ? line[(comma + 1)..].Trim() : "";

            for (var j = i + 1; j < lines.Length; j++)
            {
                var candidate = lines[j].Trim();

                if (candidate.Length == 0 || candidate.StartsWith('#'))
                    continue;

                result.Add((name, candidate));
                i = j;
                break;
            }
        }

        return result;
    }

    public static string GetString(
        JsonElement element,
        params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return "";

        foreach (var name in names)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(
                    property.Name,
                    name,
                    StringComparison.OrdinalIgnoreCase))
                {
                    return property.Value.ValueKind == JsonValueKind.String
                        ? property.Value.GetString() ?? ""
                        : property.Value.ToString();
                }
            }
        }

        return "";
    }

    public void Dispose()
    {
        _http.Dispose();
    }
}
