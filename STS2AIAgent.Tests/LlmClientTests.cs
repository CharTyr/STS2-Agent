using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using STS2AIAgent.Config;
using STS2AIAgent.Llm;

namespace STS2AIAgent.Tests;

internal static class ThinkingRequestBuilderTests
{
    public static void Infer(string model, string mode, string expected)
    {
        var fields = ThinkingRequestBuilder.Build(model, mode, ThinkingIntensity.Medium);
        if (expected == "reasoning_effort")
        {
            Assert.Equal("medium", fields.ReasoningEffort);
            Assert.Null(fields.DeepSeekThinking);
        }
        else if (expected == "deepseek")
        {
            Assert.Null(fields.ReasoningEffort);
            Assert.Equal("enabled", fields.DeepSeekThinking?["type"]);
        }
        else
        {
            Assert.Null(fields.ReasoningEffort);
            Assert.Null(fields.DeepSeekThinking);
        }

        Assert.False(string.IsNullOrWhiteSpace(fields.PromptSuffix));
    }

    public static void Off_DisablesDeepSeekThinking()
    {
        var fields = ThinkingRequestBuilder.Build("deepseek-r1", "auto", ThinkingIntensity.Off);
        Assert.Null(fields.ReasoningEffort);
        Assert.Equal("disabled", fields.DeepSeekThinking?["type"]);
    }
}

internal static class OpenAiCompatibleClientTests
{
    public static async Task DiscoverModels()
    {
        const string catalog = """{"data":[{"id":"z/chat"},{"id":"A"},{"id":"A"},{"id":""},null,{"id":42}]}""";
        Assert.Equal("https://host.test/api/v4/models?version=1",
            ModelCatalog.Resolve("https://host.test/api/v4/chat/completions/?version=1").AbsoluteUri);
        Assert.Equal("https://host.test/v1/models", ModelCatalog.Resolve("https://host.test/v1/models/").AbsoluteUri);
        var handler = new RecordingHandler(catalog);
        using var client = new HttpClient(handler);
        var models = await ModelCatalog.FetchAsync("https://host.test/v1/", "test", CancellationToken.None, client);
        Assert.Equal("https://host.test/v1/models", handler.LastUrl);
        Assert.Null(handler.LastBody);
        Assert.Equal("Bearer test", handler.LastAuthorization);
        try
        {
            await ModelCatalog.FetchAsync("http://host.test/v1", "test", CancellationToken.None, client);
            throw new Exception("Key sent to remote HTTP endpoint");
        }
        catch (NotSupportedException) { }
        await ModelCatalog.FetchAsync("http://127.0.0.1:1234/v1", "local", CancellationToken.None, client);
        Assert.Equal("Bearer local", handler.LastAuthorization);
        await ModelCatalog.FetchAsync("http://host.test/v1", "", CancellationToken.None, client);
        Assert.Null(handler.LastAuthorization);
        Assert.Equal("A,z/chat", string.Join(",", models));
        Assert.Equal("z/chat", ModelCatalog.Filter(models, " CHAT ").Single());
        Assert.False(ModelCatalog.Filter(models, "missing").Any());
        var local = new ScriptedHandler((HttpStatusCode.NotFound, ""), (HttpStatusCode.OK, catalog));
        using var localClient = new HttpClient(local);
        await ModelCatalog.FetchAsync("http://localhost:11434", "", CancellationToken.None, localClient);
        Assert.Equal("GET /models,GET /v1/models", string.Join(",", local.Routes));
        var denied = new ScriptedHandler((HttpStatusCode.Unauthorized, "private"));
        using var deniedClient = new HttpClient(denied);
        try
        {
            await ModelCatalog.FetchAsync("https://host.test", "test", CancellationToken.None, deniedClient);
            throw new Exception("Unauthorized response accepted");
        }
        catch (HttpRequestException ex) { Assert.True(ex.StatusCode == HttpStatusCode.Unauthorized); }
        Assert.Equal(1, denied.RequestCount);
        try { ModelCatalog.Resolve("file:///etc"); throw new Exception("Non-HTTP URL accepted"); }
        catch (ArgumentException) { }
        try { ModelCatalog.Parse("{}"u8.ToArray()); throw new Exception("Malformed catalog accepted"); }
        catch (JsonException) { }
    }

    public static async Task DeepSeekCapabilityProbesDisableThinking()
    {
        var handler = new RecordingHandler("""
            {"choices":[{"message":{"role":"assistant","content":"pong","tool_calls":[{"id":"call_1","type":"function","function":{"name":"act","arguments":"{\"action\":\"wait\"}"}}]}}]}
            """);
        var client = new OpenAiCompatibleClient(
            new LlmEndpoint { BaseUrl = "https://api.deepseek.com", ApiKey = "sk-test" }, handler);

        Assert.Equal("pong", await client.PingAsync("deepseek-flash", CancellationToken.None));
        using (var ping = JsonDocument.Parse(handler.LastBody!))
        {
            Assert.Equal("disabled", ping.RootElement.GetProperty("thinking").GetProperty("type").GetString());
        }

        Assert.True(await client.ProbeToolCallingAsync("deepseek-flash", Agent.AgentTools.Play[^1],
            "Call the tool.", CancellationToken.None));
        using (var probe = JsonDocument.Parse(handler.LastBody!))
        {
            Assert.Equal("disabled", probe.RootElement.GetProperty("thinking").GetProperty("type").GetString());
            Assert.Equal("required", probe.RootElement.GetProperty("tool_choice").GetString());
        }

        var proxy = new OpenAiCompatibleClient(new LlmEndpoint { BaseUrl = "https://proxy.test/v1", ThinkingProtocol = "deepseek" }, handler);
        await proxy.ProbeToolCallingAsync("custom-alias", Agent.AgentTools.Play[^1], "Call the tool.", CancellationToken.None);
        using (var proxyProbe = JsonDocument.Parse(handler.LastBody!))
            Assert.Equal("disabled", proxyProbe.RootElement.GetProperty("thinking").GetProperty("type").GetString());

        await client.CompleteAsync(new LlmRequest
        {
            Model = "deepseek-flash", Messages = new[] { LlmMessage.User("Play.") },
            Thinking = ThinkingIntensity.Medium, ThinkingMode = "deepseek", Stream = false
        }, CancellationToken.None);
        using var play = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("enabled", play.RootElement.GetProperty("thinking").GetProperty("type").GetString());
    }

    public static async Task OtherEndpointProbesKeepProviderDefaults()
    {
        var handler = new RecordingHandler("""{"choices":[{"message":{"role":"assistant","content":"pong"}}]}""");
        var client = new OpenAiCompatibleClient(new LlmEndpoint { BaseUrl = "https://example.test/v1" }, handler);
        await client.PingAsync("gpt-5", CancellationToken.None);
        using (var ping = JsonDocument.Parse(handler.LastBody!))
        {
            Assert.False(ping.RootElement.TryGetProperty("thinking", out _));
        }
        Assert.False(await client.ProbeToolCallingAsync("gpt-5", Agent.AgentTools.Play[^1],
            "Call the tool.", CancellationToken.None));
        using var probe = JsonDocument.Parse(handler.LastBody!);
        Assert.False(probe.RootElement.TryGetProperty("thinking", out _));
    }

    public static void ResolveCompletionsUrl_NormalizesBase()
    {
        Assert.Equal("https://api.openai.com/v1/chat/completions", OpenAiCompatibleClient.ResolveCompletionsUrl("https://api.openai.com/v1"));
        Assert.Equal("https://api.openai.com/v1/chat/completions", OpenAiCompatibleClient.ResolveCompletionsUrl("https://api.openai.com/v1/"));
        Assert.Equal("https://api.openai.com/v1/chat/completions", OpenAiCompatibleClient.ResolveCompletionsUrl("https://api.openai.com/v1/chat/completions"));
    }

    public static void ParseCompletion_ReadsToolCallsAndReasoning()
    {
        const string payload = """
        {
          "choices": [
            {
              "message": {
                "role": "assistant",
                "content": "playing",
                "reasoning_content": "need to strike",
                "tool_calls": [
                  {
                    "id": "call_1",
                    "type": "function",
                    "function": {
                      "name": "act",
                      "arguments": "{\"action\":\"play_card\",\"card_index\":0}"
                    }
                  }
                ]
              }
            }
          ]
        }
        """;

        var completion = OpenAiCompatibleClient.ParseCompletion(payload);
        Assert.Equal("playing", completion.Content);
        Assert.Equal("need to strike", completion.Reasoning);
        Assert.Single(completion.ToolCalls);
        Assert.Equal("act", completion.ToolCalls[0].Name);
        Assert.Contains("play_card", completion.ToolCalls[0].ArgumentsJson);
    }

    public static async Task CompleteAsync_PostsOpenAiCompatibleBody()
    {
        var handler = new RecordingHandler("""
        {"choices":[{"message":{"role":"assistant","content":"pong"}}]}
        """);
        var client = new OpenAiCompatibleClient(
            new LlmEndpoint { BaseUrl = "https://example.test/v1", ApiKey = "sk-test" },
            handler);

        var completion = await client.CompleteAsync(new LlmRequest
        {
            Model = "gpt-5",
            Messages = new[] { LlmMessage.System("sys"), LlmMessage.User("hi") },
            Tools = Agent.AgentTools.ReadOnly,
            Thinking = ThinkingIntensity.High,
            ThinkingMode = "auto"
        }, CancellationToken.None);

        Assert.Equal("pong", completion.Content);
        Assert.NotNull(handler.LastBody);
        Assert.Contains("\"reasoning_effort\":\"high\"", handler.LastBody);
        Assert.Contains("\"stream\":true", handler.LastBody);
        Assert.True(handler.LastHeaders.Contains("Authorization"), "missing Authorization header");
        Assert.EndsWith("/chat/completions", handler.LastUrl);
    }

    public static async Task CompleteAsync_PostsDeepSeekThinking()
    {
        var handler = new RecordingHandler("""
        {"choices":[{"message":{"role":"assistant","content":"ok"}}]}
        """);
        var client = new OpenAiCompatibleClient(
            new LlmEndpoint { BaseUrl = "https://example.test/v1", ApiKey = "sk-test" },
            handler);

        await client.CompleteAsync(new LlmRequest
        {
            Model = "deepseek-chat",
            Messages = new[] { LlmMessage.User("hi") },
            Thinking = ThinkingIntensity.Medium,
            ThinkingMode = "deepseek",
            Stream = false
        }, CancellationToken.None);

        Assert.NotNull(handler.LastBody);
        using var document = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("enabled", document.RootElement.GetProperty("thinking").GetProperty("type").GetString());
        Assert.False(document.RootElement.TryGetProperty("extra_body", out _), "SDK-only extra_body must not be sent over raw HTTP");
    }

    public static async Task CompleteAsync_AttachesImageAsDataUrlContentParts()
    {
        var handler = new RecordingHandler("""
            {"choices":[{"message":{"role":"assistant","content":"seen"}}]}
            """);
        var client = new OpenAiCompatibleClient(
            new LlmEndpoint { BaseUrl = "https://example.test/v1", ApiKey = "sk-test" },
            handler);

        byte[] jpeg = { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 0xFF, 0xD9 };
        await client.CompleteAsync(new LlmRequest
        {
            Model = "gpt-5",
            Messages = new[] { LlmMessage.User("what is on screen?", jpeg) },
            Stream = false
        }, CancellationToken.None);

        Assert.NotNull(handler.LastBody);
        using var document = JsonDocument.Parse(handler.LastBody!);
        var content = document.RootElement.GetProperty("messages")[0].GetProperty("content");
        Assert.Equal(JsonValueKind.Array, content.ValueKind);
        Assert.Equal(2, content.GetArrayLength());

        var textPart = content[0];
        Assert.Equal("text", textPart.GetProperty("type").GetString());
        Assert.Equal("what is on screen?", textPart.GetProperty("text").GetString());

        var imagePart = content[1];
        Assert.Equal("image_url", imagePart.GetProperty("type").GetString());
        var url = imagePart.GetProperty("image_url").GetProperty("url").GetString();
        Assert.NotNull(url);
        Assert.True(url!.StartsWith("data:image/jpeg;base64,", StringComparison.Ordinal), $"unexpected data URL prefix: {url}");
        var payload = url.Substring("data:image/jpeg;base64,".Length);
        Assert.Equal(Convert.ToBase64String(jpeg), payload);
    }

    public static async Task CompleteAsync_PlainContentStaysStringWithoutImage()
    {
        var handler = new RecordingHandler("""
            {"choices":[{"message":{"role":"assistant","content":"ok"}}]}
            """);
        var client = new OpenAiCompatibleClient(
            new LlmEndpoint { BaseUrl = "https://example.test/v1", ApiKey = "sk-test" },
            handler);

        await client.CompleteAsync(new LlmRequest
        {
            Model = "gpt-5",
            Messages = new[] { LlmMessage.User("hi") },
            Stream = false
        }, CancellationToken.None);

        Assert.NotNull(handler.LastBody);
        using var document = JsonDocument.Parse(handler.LastBody!);
        var content = document.RootElement.GetProperty("messages")[0].GetProperty("content");
        Assert.Equal(JsonValueKind.String, content.ValueKind);
        Assert.Equal("hi", content.GetString());
    }

    public static void MaxTokensField_DetectsOnlyTheUnsupportedParameterError()
    {
        // The exact wording the official API uses when a reasoning model is handed `max_tokens`.
        Assert.True(MaxTokensField.IsUnsupportedParameterError(new LlmException(
            "LLM request failed (HTTP 400): Unsupported parameter: 'max_tokens' is not supported with this model. Use 'max_completion_tokens' instead.",
            400)));

        // An Azure-style phrasing with no mention of the replacement field.
        Assert.True(MaxTokensField.IsUnsupportedParameterError(new LlmException(
            "HTTP 400: Unrecognized request argument supplied: max_tokens", 400)));

        // A context-length 400 also mentions max_tokens and must NOT be read as a field-name problem:
        // renaming the field for it would turn one clear failure into two confusing ones.
        Assert.False(MaxTokensField.IsUnsupportedParameterError(new LlmException(
            "HTTP 400: This model's maximum context length is 8192 tokens, however you requested 9000 tokens.", 400)));

        // A failure that has nothing to do with this field.
        Assert.False(MaxTokensField.IsUnsupportedParameterError(new LlmException("HTTP 401: Incorrect API key provided.", 401)));
        Assert.False(MaxTokensField.IsUnsupportedParameterError(new LlmException("LLM request timed out.", 408)));
        Assert.False(MaxTokensField.IsUnsupportedParameterError(new LlmException("HTTP 500: internal error", 500)));
    }

    public static void MaxTokensField_RenamesOnlyWhenThereIsAValueToMove()
    {
        var body = new Dictionary<string, object?> { ["model"] = "m", [MaxTokensField.Standard] = 16 };

        Assert.True(MaxTokensField.RenameToCompletionTokens(body));
        Assert.False(body.ContainsKey(MaxTokensField.Standard));
        Assert.Equal(16, body[MaxTokensField.CompletionTokens]);
        Assert.Equal("m", body["model"]);

        // Nothing to move means the rejection was not about this field, so the caller must surface
        // the original error rather than resend an identical request.
        Assert.False(MaxTokensField.RenameToCompletionTokens(new Dictionary<string, object?> { ["model"] = "m" }));
    }

    public static async Task Ping_RetriesWithCompletionTokensWhenTheEndpointRefusesMaxTokens()
    {
        var handler = new ScriptedHandler(
            (HttpStatusCode.BadRequest, """
                {"error":{"message":"Unsupported parameter: 'max_tokens' is not supported with this model. Use 'max_completion_tokens' instead.","type":"invalid_request_error"}}
                """),
            (HttpStatusCode.OK, """{"choices":[{"message":{"role":"assistant","content":"pong"}}]}"""));
        var client = new OpenAiCompatibleClient(
            new LlmEndpoint { BaseUrl = "https://example.test/v1", ApiKey = "sk-test" },
            handler);

        var reply = await client.PingAsync("gpt-5", CancellationToken.None);

        Assert.Equal("pong", reply);
        Assert.Equal(2, handler.RequestCount);
        Assert.Contains($"\"{MaxTokensField.Standard}\":16", handler.Bodies[0]);
        Assert.Contains($"\"{MaxTokensField.CompletionTokens}\":16", handler.Bodies[1]);
        Assert.False(handler.Bodies[1].Contains($"\"{MaxTokensField.Standard}\"", StringComparison.Ordinal),
            "the retried request must not still carry the field the endpoint rejected");
    }

    public static async Task Ping_DoesNotRetryA400ThatIsNotAboutTheParameter()
    {
        var handler = new ScriptedHandler(
            (HttpStatusCode.BadRequest, """
                {"error":{"message":"This model's maximum context length is 8192 tokens.","type":"invalid_request_error"}}
                """));
        var client = new OpenAiCompatibleClient(
            new LlmEndpoint { BaseUrl = "https://example.test/v1", ApiKey = "sk-test" },
            handler);

        var failed = false;
        try
        {
            await client.PingAsync("gpt-5", CancellationToken.None);
        }
        catch (LlmException)
        {
            failed = true;
        }

        Assert.True(failed, "an unrelated 400 must surface as the provider sent it");
        Assert.Equal(1, handler.RequestCount);
    }

    public static void ParseSse_AccumulatesContentAndToolCalls()
    {
        const string payload = """
        data: {"choices":[{"delta":{"content":"play "}}]}

        data: {"choices":[{"delta":{"content":"strike","tool_calls":[{"index":0,"id":"call_1","function":{"name":"act","arguments":"{\"action\""}}]}}]}

        data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":":\"play_card\"}"}}]}}]}

        data: [DONE]
        """;

        var completion = OpenAiCompatibleClient.ParseSsePayload(payload);
        Assert.Equal("play strike", completion.Content);
        Assert.Single(completion.ToolCalls);
        Assert.Equal("act", completion.ToolCalls[0].Name);
        Assert.Contains("play_card", completion.ToolCalls[0].ArgumentsJson);
    }

    public static void ParseCompletion_ReadsUsage()
    {
        const string payload = """
        {
          "choices": [
            {
              "message": {
                "role": "assistant",
                "content": "ok"
              }
            }
          ],
          "usage": {
            "prompt_tokens": 120,
            "completion_tokens": 30,
            "total_tokens": 150
          }
        }
        """;

        var completion = OpenAiCompatibleClient.ParseCompletion(payload);
        Assert.NotNull(completion.Usage);
        Assert.Equal(120, completion.Usage!.PromptTokens);
        Assert.Equal(30, completion.Usage.CompletionTokens);
        Assert.Equal(150, completion.Usage.TotalTokens);
    }

    public static void ParseSse_ReadsUsageFromEndChunk()
    {
        const string payload = """
        data: {"choices":[{"delta":{"content":"hello"}}]}

        data: {"choices":[],"usage":{"prompt_tokens":50,"completion_tokens":10,"total_tokens":60}}

        data: [DONE]
        """;

        var completion = OpenAiCompatibleClient.ParseSsePayload(payload);
        Assert.Equal("hello", completion.Content);
        Assert.NotNull(completion.Usage);
        Assert.Equal(50, completion.Usage!.PromptTokens);
        Assert.Equal(10, completion.Usage.CompletionTokens);
        Assert.Equal(60, completion.Usage.TotalTokens);
    }

    public static void ParseCompletion_ReadsFinishReason()
    {
        const string payload = """
        {
          "choices": [
            {
              "message": {
                "role": "assistant",
                "content": "",
                "reasoning": "thinking out loud"
              },
              "finish_reason": "length"
            }
          ]
        }
        """;

        var completion = OpenAiCompatibleClient.ParseCompletion(payload);
        Assert.Equal("", completion.Content);
        Assert.Equal("thinking out loud", completion.Reasoning);
        Assert.Equal("length", completion.FinishReason);
    }

    public static void ParseSsePayload_ReadsFinishReasonFromMessageChoice()
    {
        const string payload = """
        data: {"choices":[{"delta":{"content":""},"index":0}]}
        data: {"choices":[{"message":{"role":"assistant","content":"","reasoning":"deep thought"},"finish_reason":"length","index":0}]}
        data: [DONE]
        """;

        var completion = OpenAiCompatibleClient.ParseSsePayload(payload);
        Assert.True(completion.Content is null or "", "SSE empty assistant message was not passed through");
        Assert.Equal("deep thought", completion.Reasoning);
        Assert.Equal("length", completion.FinishReason);
    }

    public static void ParseSsePayload_ReadsFinishReasonFromDeltaChoice()
    {
        const string payload = """
        data: {"choices":[{"delta":{"reasoning_content":"deep thought"},"finish_reason":"length","index":0}]}
        data: [DONE]
        """;

        var completion = OpenAiCompatibleClient.ParseSsePayload(payload);
        Assert.Equal("deep thought", completion.Reasoning);
        Assert.Equal("length", completion.FinishReason);
    }

    public static async Task SseErrorsEmojiChunkBoundaryAndKeyRedaction()
    {
        // 1. Empty "name": "" chunk must not erase an earlier tool name, and non-object delta/index must not throw.
        const string messySse = """
        data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"c1","function":{"name":"act","arguments":"{\"action\":"}}]}}]}
        data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"name":"","arguments":"\"end_turn\"}"}},{"index":"bad","function":{"name":"ignored"}}]}}]}
        data: {"choices":[null,{"delta":null}]}
        data: [DONE]
        """;
        var parsed = OpenAiCompatibleClient.ParseSsePayload(messySse);
        Assert.Single(parsed.ToolCalls);
        Assert.Equal("act", parsed.ToolCalls[0].Name);
        Assert.Equal("""{"action":"end_turn"}""", parsed.ToolCalls[0].ArgumentsJson);

        // 2. In-band SSE error payload throws LlmException with structured HTTP status when present.
        const string sseError = """
        data: {"error":{"message":"rate limited","status":429}}
        """;
        LlmException? sseEx = null;
        try { _ = OpenAiCompatibleClient.ParseSsePayload(sseError); }
        catch (LlmException ex) { sseEx = ex; }
        Assert.NotNull(sseEx);
        Assert.Equal(429, sseEx!.StatusCode);
        Assert.Contains("rate limited", sseEx.Message);

        // 3. Streaming UTF-8 4-byte emoji split across 4096-byte buffer boundary decodes cleanly without corruption.
        var emoji = "\U0001F525"; // 🔥 (4 UTF-8 bytes)
        var filler = new string('a', 4094);
        var sseBytes = Encoding.UTF8.GetBytes($"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{filler}{emoji}end\"}}}}]}}\n\ndata: [DONE]\n\n");
        var streamHandler = new ByteChunkHandler(sseBytes, "text/event-stream");
        var streamClient = new OpenAiCompatibleClient(
            new LlmEndpoint { BaseUrl = "https://example.test/v1", ApiKey = "sk-secret-key-99999" },
            streamHandler);
        var streamed = await streamClient.CompleteAsync(new LlmRequest
        {
            Model = "test-model",
            Stream = true,
            Messages = new[] { new LlmMessage { Role = "user", Content = "hi" } }
        }, CancellationToken.None);
        Assert.Equal(filler + emoji + "end", streamed.Content);

        // 4. HTTP error messages redact both the configured endpoint API key and token patterns.
        const string secret = "custom-token-abc123456";
        var errHandler = new ScriptedHandler((HttpStatusCode.Unauthorized, $"{{\"error\":{{\"message\":\"bad key {secret} and sk-abcdefghijklmnop\"}}}}"));
        var errClient = new OpenAiCompatibleClient(
            new LlmEndpoint { BaseUrl = "https://example.test/v1", ApiKey = secret },
            errHandler);
        LlmException? authEx = null;
        try { await errClient.PingAsync("test-model", CancellationToken.None); }
        catch (LlmException ex) { authEx = ex; }
        Assert.NotNull(authEx);
        Assert.False(authEx!.Message.Contains(secret, StringComparison.Ordinal), "Configured API key must be redacted from LlmException.");
        Assert.False(authEx.Message.Contains("sk-abcdefghijklmnop", StringComparison.Ordinal), "Standard API key pattern must be redacted.");
    }

    private sealed class ByteChunkHandler(byte[] bytes, string mediaType) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new MemoryStream(bytes))
            };
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType);
            return Task.FromResult(resp);
        }
    }

    public static void LlmUsage_CombineAndAdd()
    {
        var u1 = new LlmUsage { PromptTokens = 10, CompletionTokens = 5, TotalTokens = 15 };
        var u2 = new LlmUsage { PromptTokens = 20, CompletionTokens = 8, TotalTokens = 28 };

        var sum = u1 + u2;
        Assert.Equal(30, sum.PromptTokens);
        Assert.Equal(13, sum.CompletionTokens);
        Assert.Equal(43, sum.TotalTokens);

        var combinedWithNull = LlmUsage.Combine(u1, null);
        Assert.Equal(15, combinedWithNull!.TotalTokens);

        var combinedBoth = LlmUsage.Combine(u1, u2);
        Assert.Equal(43, combinedBoth!.TotalTokens);
    }

    public static async Task CompleteAsync_HeadersThenStalledBodyTimesOut()
    {
        using var stall = new StallingHeaderServer();
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        http.DefaultRequestHeaders.ExpectContinue = false;
        var client = new OpenAiCompatibleClient(
            new LlmEndpoint { BaseUrl = stall.BaseUrl },
            httpClient: http,
            requestTimeout: TimeSpan.FromMilliseconds(400));

        var elapsed = Stopwatch.StartNew();
        try
        {
            await client.CompleteAsync(new LlmRequest
            {
                Model = "test",
                Messages = new[] { LlmMessage.User("hi") },
                Stream = true
            }, CancellationToken.None);
            throw new Exception("Expected a timeout after ResponseHeadersRead stall.");
        }
        catch (LlmException ex)
        {
            Assert.Equal<int?>(408, ex.StatusCode);
            Assert.Contains("timed out", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        elapsed.Stop();
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(8), $"stall timeout took {elapsed.Elapsed}, expected a short injected timeout");
        Assert.True(elapsed.Elapsed >= TimeSpan.FromMilliseconds(200), $"stall timeout returned too quickly: {elapsed.Elapsed}");
    }

    public static async Task CompleteAsync_HeadersThenStalledBodyUserCancel()
    {
        using var stall = new StallingHeaderServer();
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        http.DefaultRequestHeaders.ExpectContinue = false;
        var client = new OpenAiCompatibleClient(
            new LlmEndpoint { BaseUrl = stall.BaseUrl },
            httpClient: http,
            requestTimeout: TimeSpan.FromSeconds(5));

        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var elapsed = Stopwatch.StartNew();
        var canceled = false;
        try
        {
            await client.CompleteAsync(new LlmRequest
            {
                Model = "test",
                Messages = new[] { LlmMessage.User("hi") },
                Stream = true
            }, cancel.Token);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            canceled = true;
        }

        elapsed.Stop();
        Assert.True(canceled, "user cancellation must surface as OperationCanceledException, not a timeout LlmException");
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(3), $"user cancel took {elapsed.Elapsed}");
    }

    /// <summary>
    /// A thinking model's reasoning reaches the caller while the reply is still arriving, which is the
    /// whole point of the incremental read: the overlay shows the model thinking instead of a blank
    /// panel until the turn completes.
    /// </summary>
    /// <remarks>
    /// The body is delivered in two pieces with the test owning the gate between them, so "before
    /// completion" is measured rather than assumed: the first thought is asserted while the request is
    /// still open, and only then is the rest of the stream allowed to exist. A buffered
    /// <c>ReadAsStringAsync</c> cannot pass this, which is exactly what it is here to catch.
    /// </remarks>
    public static async Task CompleteAsync_StreamsReasoningBeforeCompletion()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstPartial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var partials = new List<string>();
        var client = new OpenAiCompatibleClient(
            new LlmEndpoint { BaseUrl = "https://example.test/v1" },
            new FixedResponseHandler(new GatedSseContent(
                "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"count the hand\"},\"index\":0}]}\n\n",
                release.Task,
                "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\" then end the turn\"},\"index\":0}]}\n\n"
                + "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\",\"index\":0}]}\n\n"
                + "data: [DONE]\n\n")));

        var completionTask = client.CompleteAsync(new LlmRequest
        {
            Model = "deepseek-chat",
            Messages = new[] { LlmMessage.User("hi") },
            OnReasoningDelta = partial =>
            {
                partials.Add(partial);
                firstPartial.TrySetResult();
            }
        }, CancellationToken.None);

        await firstPartial.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(
            completionTask.IsCompleted,
            "the first reasoning partial only arrived together with the completed reply, so the body was buffered whole");
        Assert.Equal("count the hand", partials[0]);

        release.SetResult();
        var completion = await completionTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("count the hand then end the turn", completion.Reasoning);
        Assert.Equal("stop", completion.FinishReason);
        Assert.Equal(2, partials.Count);
        // The last partial is the completed reasoning: the streamed text is the same text, not a teaser.
        Assert.Equal(completion.Reasoning, partials[^1]);
    }

    /// <summary>
    /// A provider that ignores <c>stream: true</c> and answers with one JSON object is still parsed: the
    /// streaming read decides per first line and buffers the rest when the body is not SSE.
    /// </summary>
    public static async Task CompleteAsync_StreamFlagIgnoredStillParsesJson()
    {
        var handler = new RecordingHandler("""
        {"choices":[{"message":{"role":"assistant","content":"pong","reasoning_content":"quietly"}}]}
        """);
        var client = new OpenAiCompatibleClient(
            new LlmEndpoint { BaseUrl = "https://example.test/v1" },
            handler);

        var partials = new List<string>();
        var completion = await client.CompleteAsync(new LlmRequest
        {
            Model = "local-model",
            Messages = new[] { LlmMessage.User("hi") },
            OnReasoningDelta = partials.Add
        }, CancellationToken.None);

        Assert.Equal("pong", completion.Content);
        Assert.Equal("quietly", completion.Reasoning);
        Assert.True(partials.Count == 0, "a non-SSE body has no partials to report");
    }

    private sealed class FixedResponseHandler : HttpMessageHandler
    {
        private readonly HttpContent _content;

        public FixedResponseHandler(HttpContent content)
        {
            _content = content;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = _content });
    }

    /// <summary>
    /// A response body in two pieces, the second of which does not exist until the test releases its
    /// gate. Reading it as a stream is what makes the partial-before-completion assertion meaningful.
    /// </summary>
    private sealed class GatedSseContent : HttpContent
    {
        private readonly byte[] _first;
        private readonly byte[] _second;
        private readonly Task _gate;

        public GatedSseContent(string first, Task gate, string second)
        {
            _first = Encoding.UTF8.GetBytes(first);
            _second = Encoding.UTF8.GetBytes(second);
            _gate = gate;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new NotSupportedException("This body is only ever read as a stream.");

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new GatedSseStream(_first, _gate, _second));
    }

    private sealed class GatedSseStream : Stream
    {
        private readonly byte[][] _chunks;
        private readonly Task _gate;
        private int _chunk;
        private int _offset;
        private bool _gateAwaited;

        public GatedSseStream(byte[] first, Task gate, byte[] second)
        {
            _chunks = new[] { first, second };
            _gate = gate;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_chunk == 1 && !_gateAwaited)
            {
                _gateAwaited = true;
                await _gate.WaitAsync(cancellationToken);
            }

            if (_chunk >= _chunks.Length)
            {
                return 0;
            }

            var chunk = _chunks[_chunk];
            var count = Math.Min(buffer.Length, chunk.Length - _offset);
            chunk.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            if (_offset >= chunk.Length)
            {
                _chunk++;
                _offset = 0;
            }

            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _script;

        public ScriptedHandler(params (HttpStatusCode Status, string Body)[] script)
        {
            _script = new Queue<(HttpStatusCode, string)>(script);
        }

        /// <summary>Every request body, in order, so a retry can be compared with what it replaced.</summary>
        public List<string> Bodies { get; } = new();

        public int RequestCount => Bodies.Count;

        public List<string> Routes { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Routes.Add(request.Method + " " + request.RequestUri!.AbsolutePath);
            Bodies.Add(request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
            if (_script.Count == 0)
            {
                throw new InvalidOperationException("The client sent more requests than the test scripted.");
            }

            var (status, body) = _script.Dequeue();
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly string _response;

        public RecordingHandler(string response)
        {
            _response = response;
        }

        public string? LastBody { get; private set; }

        public string LastUrl { get; private set; } = string.Empty;

        public List<string> LastHeaders { get; } = new();
        public string? LastAuthorization { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUrl = request.RequestUri?.ToString() ?? string.Empty;
            LastBody = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            LastHeaders.AddRange(request.Headers.Select(header => header.Key));
            LastAuthorization = request.Headers.Authorization?.ToString();
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(_response)
            };
        }
    }

    private sealed class StallingHeaderServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _lifetime = new();
        private readonly Task _loop;

        public string BaseUrl { get; }

        public StallingHeaderServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}/v1";
            _loop = AcceptLoopAsync();
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_lifetime.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_lifetime.Token);
                    _ = ServeAsync(client);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            try
            {
                using (client)
                await using (var stream = client.GetStream())
                {
                    var buffer = new byte[8192];
                    var total = 0;
                    while (total < buffer.Length)
                    {
                        var read = await stream.ReadAsync(buffer.AsMemory(total), _lifetime.Token);
                        if (read == 0)
                        {
                            return;
                        }

                        total += read;
                        if (HasHeaderDelimiter(buffer, total))
                        {
                            break;
                        }
                    }

                    var headers = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 1048576\r\nConnection: keep-alive\r\n\r\n");
                    await stream.WriteAsync(headers, _lifetime.Token);
                    await stream.FlushAsync(_lifetime.Token);
                    await Task.Delay(Timeout.InfiniteTimeSpan, _lifetime.Token);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or SocketException)
            {
            }
        }

        private static bool HasHeaderDelimiter(byte[] buffer, int length)
        {
            for (var i = 0; i + 3 < length; i++)
            {
                if (buffer[i] == (byte)'\r' && buffer[i + 1] == (byte)'\n' &&
                    buffer[i + 2] == (byte)'\r' && buffer[i + 3] == (byte)'\n')
                {
                    return true;
                }
            }

            return false;
        }

        public void Dispose()
        {
            _lifetime.Cancel();
            try { _listener.Stop(); } catch (Exception) { }
            try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch (Exception) { }
            _lifetime.Dispose();
        }
    }
}
