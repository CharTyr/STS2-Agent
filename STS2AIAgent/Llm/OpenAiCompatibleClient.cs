using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using STS2AIAgent.Agent;
using STS2AIAgent.Config;

namespace STS2AIAgent.Llm;

internal sealed class OpenAiCompatibleClient : ILlmClient, IStreamingToolProbe, IDispatchNotifyingLlmClient
{
    internal static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MaxRequestTimeout = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = null,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _http;
    private readonly LlmEndpoint _endpoint;

    private readonly TimeSpan _requestTimeout;

    public OpenAiCompatibleClient(LlmEndpoint endpoint, HttpMessageHandler? handler = null, HttpClient? httpClient = null, TimeSpan? requestTimeout = null)
    {
        _endpoint = endpoint;
        _requestTimeout = NormalizeRequestTimeout(requestTimeout);
        if (httpClient != null)
        {
            _http = httpClient;
        }
        else if (handler != null)
        {
            _http = new HttpClient(handler, disposeHandler: false)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
        }
        else
        {
            _http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        }
    }

    private static TimeSpan NormalizeRequestTimeout(TimeSpan? requestTimeout)
    {
        if (requestTimeout is not { } timeout || timeout <= TimeSpan.Zero)
        {
            return DefaultRequestTimeout;
        }

        return timeout > MaxRequestTimeout ? MaxRequestTimeout : timeout;
    }

    public async Task<LlmCompletion> CompleteAsync(LlmRequest request, CancellationToken cancellationToken)
    {
        var thinking = ThinkingRequestBuilder.Build(request.Model, request.ThinkingMode == "auto" ? _endpoint.ThinkingProtocol : request.ThinkingMode, request.Thinking);
        var messages = request.Messages.Select(message => ToMessageDto(message)).ToList();
        if (!string.IsNullOrWhiteSpace(thinking.PromptSuffix) && messages.Count > 0 && messages[0].Role == "system")
        {
            messages[0].Content = AppendPrompt(messages[0].Content, thinking.PromptSuffix);
        }

        var body = new Dictionary<string, object?>
        {
            ["model"] = request.Model,
            ["messages"] = messages
        };

        if (request.Tools is { Count: > 0 })
        {
            body["tools"] = request.Tools.Select(ToToolDto).ToArray();
        }

        if (!string.IsNullOrWhiteSpace(thinking.ReasoningEffort))
        {
            body["reasoning_effort"] = thinking.ReasoningEffort;
        }

        if (thinking.DeepSeekThinking != null)
        {
            body["thinking"] = thinking.DeepSeekThinking;
        }

        // The output cap a play turn carries (W7). The field name comes from the capability record
        // when the probe learnt the provider rejects max_tokens; the send loop below still renames it
        // once for a route that has not been probed yet.
        if (request.MaxTokens is > 0)
        {
            body[MaxTokensField.Normalize(request.MaxTokensParameter)] = request.MaxTokens.Value;
        }

        if (request.Stream)
        {
            body["stream"] = true;
            body["stream_options"] = new Dictionary<string, object?>
            {
                ["include_usage"] = true
            };
        }

        return await SendCompletionAsync(body, request.Stream, cancellationToken, request.OnReasoningDelta,
            request.BeforeRetry, request.OnDispatch);
    }

    public async Task<string> PingAsync(string model, CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = new[]
            {
                new ChatMessageDto { Role = "user", Content = "Reply with the single word pong." }
            },
            ["max_tokens"] = 16
        };

        DisableDeepSeekProbeThinking(body);

        var completion = await SendCompletionAsync(body, stream: false, cancellationToken, onReasoningDelta: null);
        return string.IsNullOrWhiteSpace(completion.Content) ? "ok" : completion.Content.Trim();
    }

    /// <summary>
    /// Verifies the model actually calls tools, not just answers chat. The caller supplies the tool
    /// and the prompt: the per-model test passes the real <c>act</c> tool with a miniature game
    /// decision, so a provider that chokes on the actual play schema fails here rather than on a
    /// synthetic stand-in. tool_choice "required" is part of the probe: a provider that silently
    /// ignores the whole tools array fails even though its plain chat ping passed.
    /// </summary>
    public async Task<bool> ProbeToolCallingAsync(
        string model,
        LlmTool tool,
        string prompt,
        CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = new[]
            {
                new ChatMessageDto { Role = "user", Content = prompt }
            },
            ["tools"] = new[] { ToToolDto(tool) },
            ["tool_choice"] = "required",
            ["max_tokens"] = 256
        };

        DisableDeepSeekProbeThinking(body);

        try
        {
            var completion = await SendCompletionAsync(body, stream: false, cancellationToken, onReasoningDelta: null);
            return completion.ToolCalls.Count > 0;
        }
        catch (LlmException ex) when (IsUnsupportedToolError(ex))
        {
            // A 4xx about tools/tool_choice is the endpoint saying it cannot do tools -- a verdict,
            // not a failure. Anything transient (429, 5xx, timeout) keeps propagating so the caller
            // records an unknown capability instead of downgrading a working model on a bad day.
            throw new LlmToolProbeUnsupportedException(ex.Message, ex);
        }
    }

    /// <summary>
    /// Sends the same miniature play decision down the streaming path and reports whether the tool
    /// arguments arrived complete. The request is issued through <see cref="SendOnceAsync"/> on
    /// purpose: the normal send loop demotes a streamed 400 to a non-streamed retry, which would make
    /// a provider that cannot stream look like one that streams complete arguments.
    /// </summary>
    public async Task<StreamingToolArgsProbeResult> ProbeStreamingToolCallAsync(
        string model,
        LlmTool tool,
        string prompt,
        IReadOnlyList<string> requiredFields,
        CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = new[]
            {
                new ChatMessageDto { Role = "user", Content = prompt }
            },
            ["tools"] = new[] { ToToolDto(tool) },
            ["tool_choice"] = "required",
            ["max_tokens"] = 300,
            ["stream"] = true,
            ["stream_options"] = new Dictionary<string, object?>
            {
                ["include_usage"] = true
            }
        };

        DisableDeepSeekProbeThinking(body);

        try
        {
            var completion = await SendOnceAsync(body, stream: true, cancellationToken, onReasoningDelta: null);
            var verdict = ToolProbeArgs.Evaluate(completion, tool.Name, requiredFields ?? Array.Empty<string>());
            // The response came back through the path that carries max_tokens, so this route accepted
            // the standard field name.
            return verdict with { MaxTokensParameter = MaxTokensField.Standard };
        }
        catch (LlmException ex) when (MaxTokensField.IsUnsupportedParameterError(ex))
        {
            // The 400 names the field it wants; record it instead of paying for the rename on every
            // later request. The streaming capability itself stays unknown.
            return new StreamingToolArgsProbeResult(
                StreamingToolArgsVerdict.MaxTokensRejected,
                MaxTokensParameter: MaxTokensField.CompletionTokens,
                Error: ex.Message);
        }
        catch (LlmException ex) when (IsUnsupportedToolError(ex))
        {
            return new StreamingToolArgsProbeResult(
                StreamingToolArgsVerdict.Unsupported,
                Error: ex.Message);
        }
    }

    private void DisableDeepSeekProbeThinking(Dictionary<string, object?> body)
    {
        // DeepSeek enables thinking by default, which rejects tool_choice="required".
        // Capability probes only need a short response; actual play retains its configured thinking.
        if (string.Equals(_endpoint.ThinkingProtocol, "deepseek", StringComparison.OrdinalIgnoreCase)
            || string.Equals(_endpoint.ThinkingProtocol, "auto", StringComparison.OrdinalIgnoreCase)
                && Uri.TryCreate(_endpoint.BaseUrl, UriKind.Absolute, out var endpointUri)
                && endpointUri.Host.Equals("api.deepseek.com", StringComparison.OrdinalIgnoreCase))
        {
            body["thinking"] = new Dictionary<string, object?> { ["type"] = "disabled" };
        }
    }

    internal static bool IsUnsupportedToolError(LlmException error)
    {
        if (error.StatusCode is not (400 or 422)) return false;
        var text = error.Message;
        return (text.Contains("tools", StringComparison.OrdinalIgnoreCase) || text.Contains("tool_choice", StringComparison.OrdinalIgnoreCase)
                || text.Contains("function calling", StringComparison.OrdinalIgnoreCase))
            && (text.Contains("not supported", StringComparison.OrdinalIgnoreCase) || text.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
                || text.Contains("unknown parameter", StringComparison.OrdinalIgnoreCase));
    }

    public static string ResolveCompletionsUrl(string baseUrl)
    {
        var trimmed = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (trimmed.Length == 0)
        {
            throw new LlmException("Endpoint base URL is empty.");
        }

        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        return trimmed + "/chat/completions";
    }

    private async Task<LlmCompletion> SendCompletionAsync(
        Dictionary<string, object?> body,
        bool stream,
        CancellationToken cancellationToken,
        Action<string>? onReasoningDelta,
        Action? beforeRetry = null,
        Action? onDispatch = null)
    {
        // Each step is a documented provider difference, applied at most once, and tried in a loop
        // rather than as nested catches. `ShouldRetryWithoutStream` accepts any HTTP 400, so with
        // two separate catches a 400 about the token-cap field would be answered by demoting the
        // stream instead of by renaming the field, and the rename would never be reached. Retrying
        // from the top means the second error is classified on its own terms.
        var streamDemotionTried = !stream;
        var tokenFieldRenameTried = false;

        var retry = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (retry) beforeRetry?.Invoke();
            retry = true;
            try
            {
                return await SendOnceAsync(body, stream, cancellationToken, onReasoningDelta, onDispatch);
            }
            catch (LlmException ex) when (!streamDemotionTried && ShouldRetryWithoutStream(ex))
            {
                body["stream"] = false;
                body.Remove("stream_options");
                stream = false;
                streamDemotionTried = true;
            }
            catch (LlmException ex) when (!ex.IsContextLimit && !tokenFieldRenameTried && MaxTokensField.IsUnsupportedParameterError(ex))
            {
                if (!MaxTokensField.RenameToCompletionTokens(body))
                {
                    // The server refused something, but this request has no max_tokens to rename,
                    // so the retry would be byte-identical. Surface the original failure.
                    throw;
                }

                tokenFieldRenameTried = true;
            }
        }
    }

    private async Task<LlmCompletion> SendOnceAsync(
        Dictionary<string, object?> body,
        bool stream,
        CancellationToken cancellationToken,
        Action<string>? onReasoningDelta,
        Action? onDispatch = null)
    {
        var url = ResolveCompletionsUrl(_endpoint.BaseUrl);
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");
        if (!string.IsNullOrWhiteSpace(_endpoint.ApiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _endpoint.ApiKey.Trim());
        }

        using var timeoutCts = new CancellationTokenSource(_requestTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        var linked = linkedCts.Token;
        HttpResponseMessage response;
        try
        {
            var completionOption = stream
                ? HttpCompletionOption.ResponseHeadersRead
                : HttpCompletionOption.ResponseContentRead;
            linked.ThrowIfCancellationRequested();
            onDispatch?.Invoke();
            response = await _http.SendAsync(request, completionOption, linked);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new LlmException("LLM request timed out.", ex, 408);
        }
        catch (Exception ex) when (ex is HttpRequestException)
        {
            throw new LlmException($"LLM request failed: {SafeText(ex.Message)}", ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var errorPayload = await ReadBodyAsync(response, cancellationToken, linked);
                var safePayload = SafeText(errorPayload);
                throw new LlmException(SafeText(FormatError((int)response.StatusCode, safePayload)), (int)response.StatusCode,
                    HasContextLimitCode(errorPayload));
            }

            try
            {
                // A streamed reply is read as it arrives rather than buffered whole: that is what lets a
                // thinking model's reasoning reach the overlay while the turn is still in flight.
                return stream
                    ? await ReadStreamedCompletionAsync(response, onReasoningDelta, cancellationToken, linked)
                    : ParsePayload(await ReadBodyAsync(response, cancellationToken, linked));
            }
            catch (LlmException ex)
            {
                var safe = SafeText(ex.Message);
                if (!string.Equals(safe, ex.Message, StringComparison.Ordinal))
                {
                    throw ex.StatusCode is { } code
                        ? new LlmException(safe, code, ex.IsContextLimit)
                        : new LlmException(safe);
                }

                throw;
            }
        }
    }

    private string SafeText(string text)
    {
        var key = _endpoint.ApiKey?.Trim();
        if (!string.IsNullOrEmpty(key))
        {
            text = text.Replace(key, "[redacted]", StringComparison.Ordinal);
        }

        return DiagnosticExport.Redact(text);
    }

    /// <summary>
    /// The display preview budget per delta, in characters. It matches the live bubble's clip
    /// (<c>LiveThoughtBuffer.MaxChars</c> in the Agent layer, which this LLM layer must not reference);
    /// the buffer's own clip then reduces the preview to the same visible text, so what the player
    /// sees is unchanged while the callback stops rebuilding the whole accumulation on every delta.
    /// </summary>
    private const int ReasoningPreviewChars = 600;

    /// <summary>
    /// Reads a successful response body incrementally, reporting reasoning as it arrives.
    /// </summary>
    /// <remarks>
    /// The SSE/JSON decision is made on the first non-blank line and then held: a provider that ignores
    /// <c>stream: true</c> and answers with one JSON object is buffered and parsed exactly as before,
    /// while an SSE body is fed to <see cref="SseCompletionAccumulator"/> line by line. Only complete
    /// lines are consumed, so a chunk boundary in the middle of a line -- or of a UTF-8 character --
    /// cannot corrupt the parse.
    /// </remarks>
    private static async Task<LlmCompletion> ReadStreamedCompletionAsync(
        HttpResponseMessage response,
        Action<string>? onReasoningDelta,
        CancellationToken cancellationToken,
        CancellationToken linked)
    {
        Stream stream;
        try
        {
            stream = await response.Content.ReadAsStreamAsync(linked);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new LlmException("LLM request timed out.", ex, 408);
        }

        var accumulator = new SseCompletionAccumulator();
        var buffered = new StringBuilder();
        bool? isSse = null;
        var decoder = Encoding.UTF8.GetDecoder();
        var bytes = new byte[4096];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
        var line = new StringBuilder();

        void Consume(string raw)
        {
            if (isSse == null)
            {
                // Gateways open a stream with comment/keep-alive lines; blank separators carry nothing.
                var trimmed = raw.Trim();
                if (trimmed.Length == 0)
                {
                    return;
                }

                isSse = LooksLikeSseLine(trimmed);
            }

            if (isSse == true)
            {
                if (accumulator.AppendLine(raw))
                {
                    NotifyReasoningDelta(onReasoningDelta, accumulator.ReasoningPreview(ReasoningPreviewChars));
                }

                return;
            }

            buffered.Append(raw).Append('\n');
        }

        using (stream)
        {
            while (true)
            {
                int read;
                try
                {
                    read = await stream.ReadAsync(bytes.AsMemory(0, bytes.Length), linked);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException ex)
                {
                    throw new LlmException("LLM request timed out.", ex, 408);
                }

                if (read <= 0)
                {
                    break;
                }

                var decoded = decoder.GetChars(bytes, 0, read, chars, 0);
                for (var index = 0; index < decoded; index++)
                {
                    if (chars[index] != '\n')
                    {
                        line.Append(chars[index]);
                        continue;
                    }

                    Consume(line.ToString());
                    line.Clear();
                }
            }

            if (line.Length > 0)
            {
                Consume(line.ToString());
            }
        }

        return isSse == true ? accumulator.Build() : ParsePayload(buffered.ToString());
    }

    /// <summary>
    /// Hands the reasoning accumulated so far to the caller's display callback. A display callback must
    /// never be able to kill the provider stream, so a throw from it is swallowed here rather than
    /// surfacing as a failed turn.
    /// </summary>
    private static void NotifyReasoningDelta(Action<string>? callback, string reasoning)
    {
        if (callback == null || reasoning.Length == 0)
        {
            return;
        }

        try
        {
            callback(reasoning);
        }
        catch (Exception)
        {
        }
    }

    private static async Task<string> ReadBodyAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken,
        CancellationToken linked)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(linked);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new LlmException("LLM request timed out.", ex, 408);
        }
    }

    private static LlmCompletion ParsePayload(string payload) =>
        LooksLikeSse(payload) ? ParseSsePayload(payload) : ParseCompletion(payload);

    internal static bool LooksLikeSse(string payload)
    {
        // Gateways (OpenRouter's ": OPENROUTER PROCESSING", retry hints) open the stream with SSE
        // comment/field lines before the first data line. Sniffing only for a leading "data:" sent
        // that body to the JSON parser and killed the turn with a raw JsonException.
        foreach (var rawLine in payload.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            return LooksLikeSseLine(line);
        }

        return false;
    }

    /// <summary>Whether one non-blank line is an SSE field, so a streaming read can decide per line.</summary>
    internal static bool LooksLikeSseLine(string line) =>
        line.StartsWith("data:", StringComparison.Ordinal)
        || line.StartsWith(':')
        || line.StartsWith("event:", StringComparison.Ordinal)
        || line.StartsWith("retry:", StringComparison.Ordinal)
        || line.StartsWith("id:", StringComparison.Ordinal);

    /// <summary>
    /// Parses a complete SSE body. Kept as the whole-body entry point -- and implemented on the same
    /// accumulator the streaming read uses, so the two cannot drift.
    /// </summary>
    internal static LlmCompletion ParseSsePayload(string payload)
    {
        var accumulator = new SseCompletionAccumulator();
        foreach (var rawLine in payload.Split('\n'))
        {
            accumulator.AppendLine(rawLine);
        }

        return accumulator.Build();
    }

    private static bool ShouldRetryWithoutStream(LlmException ex)
    {
        if (ex.IsContextLimit || ex.StatusCode is not null and not 400 and not 415 and not 422) return false;
        var message = ex.Message;
        return message.Contains("HTTP 400", StringComparison.Ordinal) ||
               message.Contains("HTTP 415", StringComparison.Ordinal) ||
               message.Contains("HTTP 422", StringComparison.Ordinal) ||
               message.Contains("stream", StringComparison.OrdinalIgnoreCase);
    }

    internal static LlmCompletion ParseCompletion(string payload)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new LlmException("LLM response was not a JSON object.");
        }

        if (root.TryGetProperty("error", out var errorElement) &&
            errorElement.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
        {
            var statusCode = ReadErrorStatusCode(errorElement);
            var message = ReadErrorMessage(errorElement, payload);
            throw statusCode is >= 400 and <= 599
                ? new LlmException($"LLM HTTP {statusCode}: {message}", statusCode.Value, HasContextLimitCode(payload))
                : new LlmException(message);
        }

        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
        {
            throw new LlmException("LLM response did not contain choices.");
        }

        var choice = choices[0];
        if (choice.ValueKind != JsonValueKind.Object ||
            !choice.TryGetProperty("message", out var messageElement) ||
            messageElement.ValueKind != JsonValueKind.Object)
        {
            throw new LlmException("LLM response choice did not contain a message object.");
        }

        var content = ReadContent(messageElement);
        var reasoning = ReadOptionalString(messageElement, "reasoning_content") ?? ReadOptionalString(messageElement, "reasoning");
        var toolCalls = ReadToolCalls(messageElement);
        var finishReason = choice.TryGetProperty("finish_reason", out var finishElement) && finishElement.ValueKind == JsonValueKind.String
            ? finishElement.GetString()
            : null;
        var usage = ReadUsage(root);
        return new LlmCompletion
        {
            Content = content,
            Reasoning = reasoning,
            ToolCalls = toolCalls,
            FinishReason = finishReason,
            Usage = usage
        };
    }

    internal static object ToToolDto(LlmTool tool)
    {
        return new
        {
            type = "function",
            function = new
            {
                name = tool.Name,
                description = tool.Description,
                parameters = tool.Parameters
            }
        };
    }

    private static ChatMessageDto ToMessageDto(LlmMessage message)
    {
        var dto = new ChatMessageDto
        {
            Role = message.Role,
            ToolCallId = message.ToolCallId
        };

        if (message.ToolCalls is { Count: > 0 })
        {
            dto.ToolCalls = message.ToolCalls.Select(call => new ChatToolCallDto
            {
                Id = call.Id,
                Type = "function",
                Function = new ChatToolFunctionDto
                {
                    Name = call.Name,
                    Arguments = call.ArgumentsJson
                }
            }).ToList();

            // Only on an assistant tool-call turn, and only what the provider itself returned: thinking
            // models 400 the next tool round without it, and it is never invented for anyone else.
            if (message.Role == "assistant" && !string.IsNullOrEmpty(message.Reasoning))
            {
                dto.ReasoningContent = message.Reasoning;
            }
        }

        if (message.ImageJpeg is { Length: > 0 })
        {
            var dataUrl = "data:image/jpeg;base64," + Convert.ToBase64String(message.ImageJpeg);
            dto.Content = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["type"] = "text",
                    ["text"] = message.Content ?? string.Empty
                },
                new Dictionary<string, object?>
                {
                    ["type"] = "image_url",
                    ["image_url"] = new Dictionary<string, object?>
                    {
                        ["url"] = dataUrl
                    }
                }
            };
        }
        else
        {
            dto.Content = message.Content;
        }

        return dto;
    }

    private static object? AppendPrompt(object? content, string suffix)
    {
        if (content is string text)
        {
            return string.IsNullOrWhiteSpace(text) ? suffix : text + "\n\n" + suffix;
        }

        return content;
    }

    internal static LlmUsage? ReadUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usageElement) || usageElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var prompt = ReadUsageCount(usageElement, "prompt_tokens");
        var completion = ReadUsageCount(usageElement, "completion_tokens");
        var total = ReadUsageCount(usageElement, "total_tokens");

        // Two spellings of the same fact: OpenAI nests it, DeepSeek reports it flat. An
        // explicitly reported zero is data, whereas null or an invalid field remains unknown.
        var cached = usageElement.TryGetProperty("prompt_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object
            ? ReadUsageCount(details, "cached_tokens")
            : null;
        cached ??= ReadUsageCount(usageElement, "prompt_cache_hit_tokens");
        if (prompt == null && completion == null && total == null && cached == null) return null;

        return new LlmUsage
        {
            PromptTokens = prompt ?? 0,
            CompletionTokens = completion ?? 0,
            TotalTokens = total ?? (int)Math.Min(int.MaxValue, (long)(prompt ?? 0) + (completion ?? 0)),
            CachedPromptTokens = Math.Min(cached ?? 0, prompt ?? int.MaxValue),
            PromptTokensReported = prompt.HasValue,
            CompletionTokensReported = completion.HasValue,
            CachedPromptTokensReported = cached.HasValue
        };
    }

    private static int? ReadUsageCount(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.Number
            && prop.TryGetInt32(out var val) && val >= 0)
        {
            return val;
        }
        return null;
    }

    // FormatError intentionally shows the provider's message, not its entire JSON error. Preserve
    // recognized machine-readable codes separately so a generic message cannot trigger a retry.
    internal static bool HasContextLimitCode(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object)
                return false;
            foreach (var field in new[] { "code", "type" })
            {
                if (!error.TryGetProperty(field, out var code) || code.ValueKind != JsonValueKind.String) continue;
                var value = code.GetString();
                if (string.Equals(value, "context_length_exceeded", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(value, "context_window_exceeded", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(value, "prompt_too_long", StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        catch (JsonException) { }
        return false;
    }

    private static string FormatError(int statusCode, string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error))
            {
                return $"LLM HTTP {statusCode}: {ReadErrorMessage(error, payload)}";
            }
        }
        catch (JsonException)
        {
        }

        var redacted = DiagnosticExport.Redact(payload);
        var snippet = redacted.Length > 400 ? redacted[..400] + "..." : redacted;
        return $"LLM HTTP {statusCode}: {snippet}";
    }

    internal static int? ReadErrorStatusCode(JsonElement error)
    {
        if (error.ValueKind != JsonValueKind.Object) return null;
        foreach (var key in new[] { "status", "status_code", "code" })
            if (error.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.Number
                && el.TryGetInt32(out var code) && code is >= 400 and <= 599)
                return code;
        return null;
    }

    internal static string ReadErrorMessage(JsonElement error, string fallback)
    {
        var redactedFallback = DiagnosticExport.Redact(fallback);
        var safeFallback = redactedFallback.Length > 400 ? redactedFallback[..400] + "..." : redactedFallback;
        string raw;
        if (error.ValueKind == JsonValueKind.String)
        {
            raw = error.GetString() ?? safeFallback;
        }
        else if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var message)
            && message.ValueKind == JsonValueKind.String)
        {
            raw = message.GetString() ?? safeFallback;
        }
        else
        {
            raw = safeFallback;
        }

        return DiagnosticExport.Redact(raw);
    }

    private static string? ReadContent(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content))
        {
            return null;
        }

        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString();
        }

        if (content.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.String)
                {
                    parts.Add(part.GetString() ?? string.Empty);
                }
                else if (part.TryGetProperty("text", out var text))
                {
                    parts.Add(text.GetString() ?? string.Empty);
                }
            }

            return string.Join("\n", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
        }

        return null;
    }

    internal static string? ReadOptionalString(JsonElement message, string name)
    {
        return message.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    internal static string? ReadLooseString(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.GetRawText(),
            _ => null
        };
    }

    private static IReadOnlyList<LlmToolCall> ReadToolCalls(JsonElement message)
    {
        if (!message.TryGetProperty("tool_calls", out var toolCalls) || toolCalls.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<LlmToolCall>();
        }

        var result = new List<LlmToolCall>();
        var position = 0;
        foreach (var call in toolCalls.EnumerateArray())
        {
            position++;
            if (call.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            // Compat shims differ: a numeric id, an object-valued arguments, or no id at all. Reading
            // them with GetString() threw an unclassified InvalidOperationException that killed the
            // turn, and a missing id silently dropped the model's act call.
            var id = call.TryGetProperty("id", out var idElement) ? ReadLooseString(idElement) : null;
            var function = call.TryGetProperty("function", out var functionElement) ? functionElement : default;
            var name = function.ValueKind == JsonValueKind.Object && function.TryGetProperty("name", out var nameElement)
                ? ReadLooseString(nameElement)
                : null;
            var args = function.ValueKind == JsonValueKind.Object && function.TryGetProperty("arguments", out var argsElement)
                ? argsElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array
                    ? argsElement.GetRawText()
                    : ReadLooseString(argsElement)
                : "{}";
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(id))
            {
                id = $"call_{position}";
            }

            result.Add(new LlmToolCall
            {
                Id = id,
                Name = name,
                ArgumentsJson = string.IsNullOrWhiteSpace(args) ? "{}" : args
            });
        }

        return result;
    }

    private sealed class ChatMessageDto
    {
        [JsonPropertyName("role")]
        public string Role { get; set; } = "user";

        [JsonPropertyName("content")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public object? Content { get; set; }

        [JsonPropertyName("tool_call_id")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ToolCallId { get; set; }

        [JsonPropertyName("tool_calls")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<ChatToolCallDto>? ToolCalls { get; set; }

        [JsonPropertyName("reasoning_content")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ReasoningContent { get; set; }
    }

    private sealed class ChatToolCallDto
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("type")]
        public string Type { get; set; } = "function";

        [JsonPropertyName("function")]
        public ChatToolFunctionDto Function { get; set; } = new();
    }

    private sealed class ChatToolFunctionDto
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("arguments")]
        public string Arguments { get; set; } = "{}";
    }
}
