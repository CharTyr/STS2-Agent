using System.Net.Http.Headers;
using System.Text;

namespace STS2AIAgent.Llm;

internal sealed partial class OpenAiCompatibleClient
{
    /// <summary>
    /// The most redirects one completion request follows, all within the endpoint's origin.
    /// </summary>
    internal const int MaxSameOriginRedirects = 5;

    /// <summary>
    /// The transport for completion requests. Automatic redirects are off: the request body carries
    /// the conversation and game state, so <see cref="SendOnceAsync"/> follows a redirect itself and
    /// only when it stays on the endpoint's scheme, host and port.
    /// </summary>
    internal static SocketsHttpHandler CreateHttpHandler() => new() { AllowAutoRedirect = false };

    /// <summary>
    /// Posts the completion body and follows a 307/308 redirect only while it stays on the same scheme,
    /// host and port as the request. A redirect to any other origin is refused before the body or the
    /// key is sent there; the caller owns the returned response and its request message.
    /// </summary>
    private async Task<HttpResponseMessage> SendWithinOriginAsync(
        string url,
        string json,
        HttpCompletionOption completionOption,
        CancellationToken cancellationToken)
    {
        var target = new Uri(url);
        for (var hop = 0; ; hop++)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, target)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrWhiteSpace(_endpoint.ApiKey))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _endpoint.ApiKey.Trim());
            }

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, completionOption, cancellationToken);
            }
            catch
            {
                request.Dispose();
                throw;
            }

            var status = (int)response.StatusCode;
            if (status is not (307 or 308) || response.Headers.Location is not { } location)
            {
                response.RequestMessage ??= request;
                return response;
            }

            response.Dispose();
            request.Dispose();
            var next = location.IsAbsoluteUri ? location : new Uri(target, location);
            if (!IsSameOrigin(target, next))
            {
                throw new LlmException(
                    $"LLM HTTP {status}: the endpoint redirected to {next.Scheme}://{next.Authority}, a different host. "
                    + "The request was not sent there; update the base URL if the provider has moved.", status);
            }

            if (hop >= MaxSameOriginRedirects)
            {
                throw new LlmException($"LLM HTTP {status}: too many redirects.", status);
            }

            target = next;
        }
    }

    private static bool IsSameOrigin(Uri from, Uri to) =>
        string.Equals(from.Scheme, to.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(from.IdnHost, to.IdnHost, StringComparison.OrdinalIgnoreCase)
        && from.Port == to.Port;
}
