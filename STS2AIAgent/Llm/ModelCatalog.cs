using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace STS2AIAgent.Llm;

/// <summary>Read-only catalog requests. Never forward endpoint credentials through redirects.</summary>
internal static class ModelCatalog
{
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = 8 * 1024 * 1024
    };

    internal static Uri Resolve(string address)
    {
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 || uri.Host.Length == 0)
            throw new ArgumentException("Invalid endpoint.");
        var path = uri.AbsolutePath.TrimEnd('/');
        const string chat = "/chat/completions";
        if (path.EndsWith(chat, StringComparison.OrdinalIgnoreCase)) path = path[..^chat.Length];
        if (!path.EndsWith("/models", StringComparison.OrdinalIgnoreCase)) path += "/models";
        return new UriBuilder(uri) { Path = path, Fragment = "" }.Uri;
    }

    internal static async Task<string[]> FetchAsync(string address, string key, CancellationToken token,
        HttpClient? client = null)
    {
        var uri = Resolve(address);
        var bearer = key.Trim();
        if (bearer.Any(char.IsControl)) throw new ArgumentException("Invalid key.");
        if (bearer.Length > 0 && uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
            throw new NotSupportedException("Remote API keys require HTTPS.");
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (bearer.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var response = await (client ?? Http).SendAsync(request, token).ConfigureAwait(false);
            // Some root endpoints (notably local servers) expose only the versioned route.
            if (attempt == 0 && uri.AbsolutePath == "/models" &&
                response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
                uri = new UriBuilder(uri) { Path = "/v1/models" }.Uri;
                continue;
            }
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            return Parse(bytes);
        }
    }

    internal static string[] Parse(ReadOnlyMemory<byte> bytes)
    {
        using var doc = JsonDocument.Parse(bytes);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            throw new JsonException("Missing model data.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in data.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("id", out var id) ||
                id.ValueKind != JsonValueKind.String) continue;
            var value = id.GetString()!.Trim();
            if (value.Length is > 0 and <= 512 && !value.Any(char.IsControl)) ids.Add(value);
        }
        return ids.OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static IEnumerable<string> Filter(string[] models, string search)
    {
        var query = search.Trim();
        return models.Where(model => model.Contains(query, StringComparison.OrdinalIgnoreCase));
    }
}
