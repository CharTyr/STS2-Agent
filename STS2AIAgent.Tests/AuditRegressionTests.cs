using System.Text.Json;
using STS2AIAgent.Agent;
using STS2AIAgent.Config;
using STS2AIAgent.Llm;
using STS2AIAgent.Multiplayer;
using STS2AIAgent.Ui;

namespace STS2AIAgent.Tests;

internal static class AuditRegressionTests
{
    public static IEnumerable<(string Name, Func<Task> Body)> All()
    {
        foreach (var test in AuditStateAndPlannerTests.All()) yield return test;
        yield return ("Audit.JevFallbackSpend", AgentTurnIntegrityTests.JevFallbackKeepsSpend);
        yield return ("Audit.JevRejectedSpend", AgentTurnIntegrityTests.JevRejectionKeepsSpend);
        yield return ("Audit.JevBudgetBeforeCall", AgentTurnIntegrityTests.JevHonorsBudgetBeforeCalling);
        yield return ("Audit.JevFallbackRequestCap", AgentTurnIntegrityTests.JevFallbackHonorsRequestCap);
        yield return ("Audit.JevFallbackVisionCap", AgentTurnIntegrityTests.JevFallbackHonorsVisionCap);
        yield return ("Audit.JevCancelReceipt", AgentTurnIntegrityTests.JevCancellationRetainsAcceptedAction);
        yield return ("Audit.JevBoundaryReceipt", AgentTurnIntegrityTests.JevBoundaryRetainsAcceptedAction);
        yield return ("Audit.JevFiniteConfidence", AgentTurnIntegrityTests.JevRejectsInvalidConfidence);
        yield return ("Audit.JevFallbackStillReportsConfidence", AgentTurnIntegrityTests.JevFallbackStillReportsConfidence);
        yield return ("Audit.JevUnexpectedFailureKeepsSpend", AgentTurnIntegrityTests.JevUnexpectedFailureKeepsSpend);
        yield return ("Audit.SessionNullElements", () => Task.Run(PlaySessionStoreTests.NullElementsCannotCrashRestore));
        yield return ("Audit.SessionIdentity", () => Task.Run(PlaySessionStoreTests.WrongRunCannotBeRestored));
        yield return ("Audit.SessionStrategySecrets", () => Task.Run(PlaySessionStoreTests.StrategySecretsAreRedacted));
        yield return ("Audit.SessionFilenameCollision", () => Task.Run(PlaySessionStoreTests.OpaqueRunIdsDoNotCollide));
        yield return ("Audit.SessionTrimCount", () => Task.Run(PlaySessionStoreTests.TrimmedTurnsAreCounted));
        yield return ("Audit.SessionDeleteBackup", () => Task.Run(PlaySessionStoreTests.DeleteAlsoRemovesBackup));
        yield return ("Audit.ChatReplyHasNoErrorAndPlayProseErrors", AgentTurnIntegrityTests.ChatReplyHasNoErrorAndPlayProseErrors);
        yield return ("Audit.MaxOutputTokensNullAndTimeoutClamp", () => Task.Run(MaxOutputTokensNullAndTimeoutClamp));
        yield return ("Audit.ActIndexValidatorActionAwareUsability", () => Task.Run(ActIndexValidatorActionAwareUsability));
        yield return ("Audit.ProviderCapabilityDedupAndActJsonMultiFence", () => Task.Run(ProviderCapabilityDedupAndActJsonMultiFence));
        yield return ("Audit.GameDataFilterJevAndCompanionSettings", () => Task.Run(GameDataFilterJevAndCompanionSettings));
        yield return ("Audit.DecisionLogViewDetailParts", () => Task.Run(DecisionLogViewDetailParts));
        yield return ("Audit.CombatMathBlockableSelfDamage", () => Task.Run(CombatMathPolicyTests.ThreatAbsorbsBlockableSelfDamageWithoutDoubleCountingBlock));
        yield return ("Audit.TeamIntentCombatScopeExpiry", () => Task.Run(TeamIntentTests.CombatScopeChangeExpiresFocusFireAndTargetAnnounce));
        yield return ("Audit.McpSlimmerOutcomeUnknownReconciliation", () => Task.Run(McpStateSlimmerTests.OutcomeUnknownErrorStillSlimsReconciliationState));
        yield return ("Audit.LocalSocketFramingAndTruncation", LocalSocketTransportTests.SplitHeaderDelimiterDuplicateHeadersAndTruncatedBodyHandled);
        yield return ("Audit.LlmSseErrorsUtf8BoundaryAndRedaction", OpenAiCompatibleClientTests.SseErrorsEmojiChunkBoundaryAndKeyRedaction);
        yield return ("Audit.NativeMcpSessionChunkCapDiffAndTurnPlan", McpServiceTests.AuditRegressions_SessionIsolationChunkedCapDiffNullsAndTurnPlan);
        yield return ("Audit.Wave2RuntimeLlmRestAndUiContracts", Wave2RuntimeLlmRestAndUiContracts);
    }

    private static void MaxOutputTokensNullAndTimeoutClamp()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sts2-audit-settings-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SettingsStore(Path.Combine(dir, "settings.json"));
            var settings = AgentSettings.CreateDefault();
            settings.MaxOutputTokens = null;
            settings.LlmRequestTimeoutSeconds = 999_999;
            settings.JevRequestTimeoutSeconds = 999_999;
            settings.JevProviderKeys["openai"] = "k1";
            settings.JevProviderKeys["OPENAI"] = "k2";
            store.Save(settings);

            var reloaded = store.Load();
            Assert.Null(reloaded.MaxOutputTokens);
            Assert.Equal(3600, reloaded.LlmRequestTimeoutSeconds);
            Assert.Equal(3600, reloaded.JevRequestTimeoutSeconds);
            Assert.Single(reloaded.JevProviderKeys);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private static void ActIndexValidatorActionAwareUsability()
    {
        // discard_potion must check 'discard' (not 'usable'), so an out-of-combat combat-only potion can still be discarded.
        const string state = """
        {
          "screen": "REWARD",
          "run": {
            "potions": [
              {"i": 0, "id": "FIRE_POTION", "usable": false, "discard": true}
            ]
          },
          "shop": {
            "blitz_entries": [
              {"i": 0, "available": false},
              {"i": 1, "available": true}
            ]
          },
          "timeline": {
            "slots": [
              {"i": 0, "actionable": false},
              {"i": 1, "actionable": true}
            ]
          }
        }
        """;

        Assert.Null(ActIndexValidator.Validate("discard_potion", null, null, 0, "[]", state));
        Assert.Equal(0, ActIndexValidator.ResolveUniqueIndex("discard_potion", state));
        Assert.Null(ActIndexValidator.ResolveUniqueIndex("use_potion", state));
        Assert.Equal(1, ActIndexValidator.ResolveUniqueIndex("buy_blitz_entry", state));
        Assert.Equal(1, ActIndexValidator.ResolveUniqueIndex("choose_timeline_epoch", state));
    }

    private static void ProviderCapabilityDedupAndActJsonMultiFence()
    {
        var settings = AgentSettings.CreateDefault();
        var model = settings.TryResolvePlayModel()!;
        var fp = ModelRoleProbe.Fingerprint(model);
        settings.ModelTests.Add(new ModelTestRecord { ModelId = model.Model.Id, Fingerprint = fp, Status = "verified" });
        settings.ModelTests.Add(new ModelTestRecord { ModelId = model.Model.Id, Fingerprint = fp, Status = "verified" });

        Assert.True(ProviderCapability.MarkToolArgsUnsupported(settings, model));
        var matching = settings.ModelTests.Where(r => string.Equals(r.ModelId, model.Model.Id, StringComparison.Ordinal)).ToList();
        Assert.Single(matching);
        Assert.True(ProviderCapability.ToolArgsUnreliable(settings, model));

        // Multi-fence prose must be rejected when wholeReplyOnly is true.
        const string multiFence = "```json\n{\"action\":\"end_turn\"}\n```\nand also\n```json\n{\"action\":\"play_card\",\"card_index\":0}\n```";
        Assert.False(ActJsonParser.TryParse(multiFence, wholeReplyOnly: true, out _));
        Assert.True(ActJsonParser.TryParse("```json\n{\"action\":\"end_turn\"}\n```", wholeReplyOnly: true, out var single));
        Assert.Contains("end_turn", single);
    }

    private static void GameDataFilterJevAndCompanionSettings()
    {
        // GameDataFilter trims collection names and projects scene fields.
        using var cardsDoc = JsonDocument.Parse("""[{"id":"STRIKE","name":"Strike","cost":1,"unneeded":"drop"}]""");
        var projected = GameDataFilter.ProjectRelevant(" COMBAT ", " cards ", cardsDoc.RootElement, new[] { "STRIKE" });
        Assert.True(projected.ContainsKey("STRIKE") && projected["STRIKE"].HasValue);
        Assert.False(projected["STRIKE"]!.Value.TryGetProperty("unneeded", out _));

        // JevOptionEnumerator does not multiply discard_potion per enemy and names ally targets from combat.players[].
        const string snapshot = """
        {
          "state": {
            "screen": "COMBAT",
            "available_actions": ["play_card", "discard_potion"],
            "run": {
              "potions": [
                {"i": 0, "name": "Fire Potion", "usable": false, "discard": true, "targets": [0, 1]}
              ]
            },
            "combat": {
              "hand": [
                {"i": 0, "cid": 7, "line": "Inspire", "playable": true, "target_type": "AnyAlly", "target_index_space": "players", "targets": [1]}
              ],
              "players": [
                {"i": 0, "character": "Ironclad", "alive": true, "is_local": true},
                {"i": 1, "character": "Silent", "alive": true, "is_local": false}
              ],
              "enemies": [
                {"i": 0, "name": "Louse", "alive": true, "hittable": true},
                {"i": 1, "name": "Cultist", "alive": true, "hittable": true}
              ]
            }
          },
          "available_actions": [
            {"name": "play_card", "requires_index": true, "requires_target": false},
            {"name": "discard_potion", "requires_index": true, "requires_target": false}
          ]
        }
        """;
        var options = JevOptionEnumerator.Enumerate(snapshot);
        var discards = options.Where(o => o.Action == "discard_potion").ToList();
        Assert.Single(discards);
        Assert.Null(discards[0].TargetIndex);
        var allyCard = options.Single(o => o.Action == "play_card");
        Assert.Contains("Silent", allyCard.Description);

        // JevProtocol survives non-object errors[0] and throws JevException with the string message.
        JevException? jevEx = null;
        try
        {
            _ = JevProtocol.ParseResponse(JevProtocol.SystemOne, """{"success":false,"errors":["plain string error"]}""", new JsonSerializerOptions());
        }
        catch (JevException ex)
        {
            jevEx = ex;
        }
        Assert.NotNull(jevEx);
        Assert.Contains("plain string error", jevEx!.Message);

        // CompanionPlaySettings.From filters incomplete draft endpoints/models so valid play config stays valid.
        var settings = AgentSettings.CreateDefault();
        settings.Endpoints.Add(new LlmEndpoint { Id = "draft-ep", Name = "Draft", BaseUrl = "" });
        settings.Models.Add(new LlmModelConfig { Id = "draft-m", EndpointId = "draft-ep", Model = "" });
        var companion = CompanionPlaySettings.From(settings);
        Assert.True(companion.IsValid, "Companion settings should ignore incomplete draft endpoints/models.");
        Assert.Single(companion.Endpoints);
        Assert.Single(companion.Models);
    }

    private static void DecisionLogViewDetailParts()
    {
        var entry = new DecisionLogEntry(
            id: 1,
            timestamp: "2026-01-01T00:00:00Z",
            source: "llm",
            action: "play_card",
            reason: "kill",
            state_fingerprint: null,
            requests_spent: 1,
            total_tokens: 42,
            run_id: "run-1",
            jev_attempt: true,
            plan_index: 1,
            plan_size: 3);
        var parts = DecisionLogView.DetailParts(entry);
        Assert.Equal(5, parts.Count);
        Assert.Contains("2/3", parts[0]);
        Assert.True(parts[1].Length > 0);
    }

    private sealed class FixedErrorHttpHandler(System.Net.HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }

    private static async Task Wave2RuntimeLlmRestAndUiContracts()
    {
        // 1. CompanionPlaySettings.From coalesces null ApiKey/Model so IsValid stays true.
        var settings = AgentSettings.CreateDefault();
        settings.Endpoints[0].ApiKey = null!;
        settings.Models[0].Model = null!;
        var companion = CompanionPlaySettings.From(settings);
        Assert.True(companion.IsValid, "CompanionPlaySettings.From should coalesce null ApiKey/Model.");
        Assert.Equal(string.Empty, companion.Endpoints[0].ApiKey);
        Assert.Equal(string.Empty, companion.Models[0].Model);

        // 2. SseCompletionAccumulator treats null delta.tool_calls[].index as 0 rather than dropping the call.
        const string nullIndexSse = """
        data: {"choices":[{"delta":{"tool_calls":[{"index":null,"id":"call_null","function":{"name":"act","arguments":"{\"action\":\"end_turn\"}"}}]}}]}

        data: [DONE]
        """;
        var parsedNullIdx = OpenAiCompatibleClient.ParseSsePayload(nullIndexSse);
        Assert.Single(parsedNullIdx.ToolCalls);
        Assert.Equal("act", parsedNullIdx.ToolCalls[0].Name);
        Assert.Contains("end_turn", parsedNullIdx.ToolCalls[0].ArgumentsJson);

        // 3. Both SSE errors and non-success HTTP FormatError redact a key straddling char 400;
        //    ReadErrorStatusCode prefers HTTP status/status_code over vendor code (even when code is 400..599).
        const string secret = "sk-1234567890abcdef1234567890abcdef";
        var prefix = new string('x', 390) + " ";
        LlmException? straddleEx = null;
        try
        {
            OpenAiCompatibleClient.ParseSsePayload($"data: {{\"error\":{{\"message\":\"{prefix}{secret} tail\",\"code\":500,\"status\":429}}}}\n\n");
        }
        catch (LlmException ex)
        {
            straddleEx = ex;
        }
        Assert.NotNull(straddleEx);
        Assert.Equal<int?>(429, straddleEx!.StatusCode);
        Assert.False(straddleEx.Message.Contains("sk-123456", StringComparison.Ordinal), "Secret straddling truncation boundary must be redacted before slicing.");

        // Non-success HTTP response exercises FormatError directly on a plain-text body straddling char 400.
        var httpClient = new OpenAiCompatibleClient(
            new LlmEndpoint { BaseUrl = "https://example.test/v1", ApiKey = "sk-client" },
            new FixedErrorHttpHandler(System.Net.HttpStatusCode.TooManyRequests, prefix + secret + " tail"));
        LlmException? httpEx = null;
        try
        {
            await httpClient.PingAsync("gpt-5", CancellationToken.None);
        }
        catch (LlmException ex)
        {
            httpEx = ex;
        }
        Assert.NotNull(httpEx);
        Assert.Equal<int?>(429, httpEx!.StatusCode);
        Assert.False(httpEx.Message.Contains("sk-123456", StringComparison.Ordinal), "HTTP FormatError must redact secrets before 400-char slicing.");

        LlmException? vendorOnlyEx = null;
        try
        {
            OpenAiCompatibleClient.ParseSsePayload("""data: {"error":{"message":"quota","code":10003}}""" + "\n\n");
        }
        catch (LlmException ex)
        {
            vendorOnlyEx = ex;
        }
        Assert.NotNull(vendorOnlyEx);
        Assert.Null(vendorOnlyEx!.StatusCode);

        // 4. Source contracts for Godot/game-side wave-2 fixes.
        var roomsSource = AgentSourceFixture.Read("STS2AIAgent/Game/GameActionService.Rooms.cs");
        Assert.Contains("selectedOptionId.Equals(\"COOK\", StringComparison.OrdinalIgnoreCase)", roomsSource);
        Assert.Contains("targetManager.CancelTargeting();", roomsSource);

        var gameThreadSource = AgentSourceFixture.Read("STS2AIAgent/Game/GameThread.cs");
        Assert.Contains("bool abandonOnTimeout = true", gameThreadSource);
        var invokeBody = AgentSourceFixture.DeclarationBody(
            gameThreadSource,
            "public static async Task<T> InvokeAsync<T>(Func<T> action, TimeSpan timeout, CancellationToken cancellationToken, bool abandonOnTimeout = true)");
        var cancelBeforePost = invokeBody.IndexOf("cancellationToken.ThrowIfCancellationRequested();", StringComparison.Ordinal);
        var postPos = invokeBody.IndexOf("_syncContext.Post(", StringComparison.Ordinal);
        Assert.True(cancelBeforePost > 0 && postPos > cancelBeforePost, "GameThread.InvokeAsync must validate cancellation before posting to the game thread.");

        var turboSource = AgentSourceFixture.Read("STS2AIAgent/Agent/AgentRuntime.Turbo.cs");
        Assert.Contains("abandonOnTimeout: false", turboSource);
        Assert.Contains("_turboEpoch", turboSource);

        var teamSource = AgentSourceFixture.Read("STS2AIAgent/Agent/AgentRuntime.Team.cs");
        var replyBody = AgentSourceFixture.MethodBody(teamSource, "ReplyToTeammateAsync");
        var observePos = replyBody.IndexOf("_teamConversation.ObserveCombatScope(liveScope);", StringComparison.Ordinal);
        var addPos = replyBody.IndexOf("_teamConversation.Add(\"user\", text, intent);", StringComparison.Ordinal);
        Assert.True(observePos > 0 && addPos > observePos, "ReplyToTeammateAsync must refresh live combat scope before recording the teammate message.");
        Assert.Contains("checkState: ObserveSessionState", replyBody);

        var sessionSource = AgentSourceFixture.Read("STS2AIAgent/Agent/AgentRuntime.Session.cs");
        var obsStateBody = AgentSourceFixture.MethodBody(sessionSource, "ObserveSessionState");
        var runCheckIdx = obsStateBody.IndexOf("if (_sessionRunId != runId) return;", StringComparison.Ordinal);
        var scopeUpdateIdx = obsStateBody.IndexOf("_teamConversation.ObserveCombatScope", StringComparison.Ordinal);
        Assert.True(runCheckIdx > 0 && scopeUpdateIdx > runCheckIdx, "ObserveSessionState must validate run_id against _sessionRunId before updating combat scope.");

        var modelTestSource = AgentSourceFixture.Read("STS2AIAgent/Agent/AgentRuntime.ModelTest.cs");
        var testCore = AgentSourceFixture.MethodBody(modelTestSource, "TestModelCoreAsync");
        Assert.Contains("current.HasSeenFirstRunGuide = true;", testCore);
        Assert.Contains("lock (_settingsSaveGate)", testCore);
        Assert.Contains("_store.Save(snapshotToSave!);", testCore);
        Assert.False(testCore.Contains("SaveSettings(", StringComparison.Ordinal));

        var decisionSource = AgentSourceFixture.Read("STS2AIAgent/Agent/AgentLoop.Decision.cs");
        var waitPos = decisionSource.IndexOf("WaitBeforePrimaryRequestAsync", StringComparison.Ordinal);
        var recheckPos = decisionSource.IndexOf("settings = _settings();", waitPos, StringComparison.Ordinal);
        var nonCombatPos = decisionSource.IndexOf("settings.NonCombatOnlyEnabled", recheckPos, StringComparison.Ordinal);
        Assert.True(waitPos > 0 && recheckPos > waitPos && nonCombatPos > recheckPos,
            "AgentLoop.Decision must refresh settings after pacing/Jev wait and before re-checking NonCombatOnlyEnabled.");

        var combatMathSource = AgentSourceFixture.Read("STS2AIAgent/Game/GameStateService.CombatMath.cs");
        var previewBlockBody = AgentSourceFixture.MethodBody(combatMathSource, "ReadPreviewBlock");
        var calcIdx = previewBlockBody.IndexOf("\"CalculatedBlock\"", StringComparison.Ordinal);
        var gainsIdx = previewBlockBody.IndexOf("\"CalculatedBlockGains\"", StringComparison.Ordinal);
        Assert.True(calcIdx > 0 && gainsIdx > calcIdx, "ReadPreviewBlock must apply CalculatedBlockGains to both CalculatedBlock and Block.");

        var chatCardSource = AgentSourceFixture.Read("STS2AIAgent/Ui/AgentOverlayHost.ChatCard.cs");
        Assert.Contains("_showThinking.SetPressedNoSignal(settings.ShowThinkingInChat);", chatCardSource);

        var pagesSource = AgentSourceFixture.Read("STS2AIAgent/Ui/AgentOverlayHost.Pages.cs");
        Assert.Contains("_companionMode.Select(AgentRuntime.Instance.Settings.CompanionControlMode == \"external\" ? 1 : 0);", pagesSource);

        var playControlSource = AgentSourceFixture.Read("STS2AIAgent/Ui/AgentOverlayHost.PlayControl.cs");
        var syncBody = AgentSourceFixture.MethodBody(playControlSource, "SaveSettingsAndSyncJevAsync");
        var tryIdx = syncBody.IndexOf("try", StringComparison.Ordinal);
        var refreshIdx = syncBody.IndexOf("RefreshDynamic", StringComparison.Ordinal);
        var finallyIdx = syncBody.IndexOf("finally", StringComparison.Ordinal);
        Assert.True(tryIdx > 0 && refreshIdx > tryIdx && finallyIdx > refreshIdx, "RefreshDynamic must execute inside try/finally that releases _companionSettingsGate.");
    }
}

internal static partial class AgentTurnIntegrityTests
{
    private sealed class AuditDecider : IActionDecider
    {
        public int Calls { get; private set; }
        public ExecutionDecision Decision { get; init; } = new()
        {
            Action = "play_card", CardIndex = 0, Confidence = 0.9,
            RequestsSpent = 1, Usage = new LlmUsage { TotalTokens = 7 }
        };
        public Task<ExecutionDecision> DecideAsync(string state, PlayStrategy strategy, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls++;
            return Task.FromResult(Decision);
        }
    }

    private static AgentLoop JevLoop(Bridge bridge, Client client, AuditDecider decider,
        SessionBudgetGuard? guard = null, AgentSettings? settings = null)
    {
        settings ??= AgentSettings.CreateDefault();
        settings.DualLayerSoloEnabled = true;
        return new AgentLoop(bridge, client, () => settings, budgetGuard: () => guard,
            decider: decider, strategyStore: new StrategyStore());
    }

    private static AuditDecider UncertainDecider() => new()
    {
        Decision = new ExecutionDecision { Action = "play_card", CardIndex = 0, Confidence = 0.1,
            RequestsSpent = 1, Usage = new LlmUsage { TotalTokens = 7 } }
    };

    public static async Task JevFallbackKeepsSpend()
    {
        var bridge = new Bridge();
        var client = new Client(Act());
        var result = await JevLoop(bridge, client, UncertainDecider()).PlayOnceAsync(CancellationToken.None);
        Assert.Equal(1, bridge.ActCalls);
        Assert.Equal(1, client.Calls);
        Assert.Equal(2, result.RequestsSpent);
        Assert.Equal(17, result.Usage!.TotalTokens);
    }

    public static async Task JevRejectionKeepsSpend()
    {
        var result = await JevLoop(new Bridge { RejectFirstAction = true }, new Client(Act()), new AuditDecider())
            .PlayOnceAsync(CancellationToken.None);
        Assert.Equal("play_card", result.Acted);
        Assert.Equal(2, result.RequestsSpent);
        Assert.Equal(17, result.Usage!.TotalTokens);
    }

    public static async Task JevHonorsBudgetBeforeCalling()
    {
        var decider = new AuditDecider();
        var result = await JevLoop(new Bridge(), new Client(Act()), decider,
            new SessionBudgetGuard(maxRequests: 1, initialRequests: 1)).PlayOnceAsync(CancellationToken.None);
        Assert.Equal(0, decider.Calls);
        Assert.NotNull(result.Error);
        Assert.Equal(0, result.RequestsSpent);
    }

    public static async Task JevFallbackHonorsRequestCap()
    {
        var client = new Client(Act());
        var result = await JevLoop(new Bridge(), client, UncertainDecider(), new SessionBudgetGuard(maxRequests: 1))
            .PlayOnceAsync(CancellationToken.None);
        Assert.Equal(0, client.Calls);
        Assert.Equal(1, result.RequestsSpent);
        Assert.Equal(7, result.Usage!.TotalTokens);
        Assert.NotNull(result.Error);
    }

    public static async Task JevFallbackHonorsVisionCap()
    {
        var settings = AgentSettings.CreateDefault();
        settings.Models[0].SupportsVision = false;
        var vision = new LlmModelConfig { EndpointId = settings.Endpoints[0].Id, Model = "vision", SupportsVision = true };
        settings.Models.Add(vision);
        settings.VisionModelId = vision.Id;
        var client = new Client(new LlmCompletion { Content = "screen" }, Act());
        var result = await JevLoop(new Bridge { Screenshot = new byte[] { 1 } }, client, UncertainDecider(),
            new SessionBudgetGuard(maxTokens: 7), settings).PlayOnceAsync(CancellationToken.None);
        Assert.Equal(0, client.Calls);
        Assert.Equal(1, result.RequestsSpent);
        Assert.NotNull(result.Error);
    }

    public static async Task JevCancellationRetainsAcceptedAction()
    {
        using var cancellation = new CancellationTokenSource();
        var bridge = new Bridge { AfterAct = cancellation.Cancel };
        try
        {
            await JevLoop(bridge, new Client(), new AuditDecider()).PlayOnceAsync(cancellation.Token);
            throw new Exception("Expected cancellation");
        }
        catch (AgentTurnCanceledException ex)
        {
            Assert.Equal("play_card", ex.Receipt.Acted);
            Assert.True(ex.Receipt.ExecutedUnsettled);
            Assert.Equal(1, ex.Receipt.RequestsSpent);
            Assert.Equal(7, ex.Receipt.Usage!.TotalTokens);
        }
        Assert.Equal(1, bridge.ActCalls);
    }

    public static async Task JevBoundaryRetainsAcceptedAction()
    {
        var bridge = new Bridge();
        try
        {
            await JevLoop(bridge, new Client(), new AuditDecider()).PlayOnceAsync(CancellationToken.None,
                _ => { if (bridge.ActCalls > 0) throw new AutoPlayStoppedException("run ended", "run_ended"); });
            throw new Exception("Expected run boundary");
        }
        catch (AutoPlayStoppedException ex)
        {
            Assert.NotNull(ex.Receipt);
            Assert.Equal("play_card", ex.Receipt!.Acted);
            Assert.Equal(1, ex.Receipt.RequestsSpent);
        }
    }

    public static async Task JevRejectsInvalidConfidence()
    {
        foreach (var confidence in new[] { double.NaN, double.PositiveInfinity, 1.1 })
        {
            var decider = new AuditDecider { Decision = new ExecutionDecision
                { Action = "play_card", CardIndex = 0, Confidence = confidence, RequestsSpent = 1 } };
            var client = new Client(Act());
            var result = await JevLoop(new Bridge(), client, decider).PlayOnceAsync(CancellationToken.None);
            Assert.Equal(1, client.Calls);
            Assert.Null(result.Confidence);
        }
    }

    public static async Task JevFallbackStillReportsConfidence()
    {
        double? observed = null;
        var result = await JevLoop(new Bridge(), new Client(Act()), UncertainDecider())
            .PlayOnceAsync(CancellationToken.None, observeDecider: value => observed = value);
        Assert.Equal(0.1, observed);
        Assert.Null(result.Confidence);
    }

    public static async Task JevUnexpectedFailureKeepsSpend()
    {
        foreach (var fallback in new[] { false, true })
        {
            var bridge = new Bridge();
            var client = new Client();
            var result = await JevLoop(bridge, client, fallback ? UncertainDecider() : new AuditDecider())
                .PlayOnceAsync(CancellationToken.None, reportPhase: phase =>
                {
                    if (phase == (fallback ? PlayPhases.RequestingModel : PlayPhases.ExecutingAction))
                        throw new InvalidOperationException("test phase failure");
                });
            Assert.Contains("InvalidOperationException", result.Error!);
            Assert.Equal(1, result.RequestsSpent);
            Assert.Equal(7, result.Usage!.TotalTokens);
            Assert.Equal(0, bridge.ActCalls);
            Assert.Equal(0, client.Calls);
        }
    }

    public static async Task ChatReplyHasNoErrorAndPlayProseErrors()
    {
        // 1. Non-empty chat reply must complete with Error == null.
        var chatClient = new Client(new LlmCompletion { Content = "打左边的敌人更好。", Usage = new LlmUsage { TotalTokens = 5 } });
        var chatResult = await Loop(new Bridge(), chatClient).ChatAsync(
            "这回合打哪个？",
            Array.Empty<ChatTurn>(),
            new ChatOptions { ReadOnly = true },
            CancellationToken.None);
        Assert.Null(chatResult.Error);
        Assert.Contains("左边", chatResult.AssistantText);

        // 2. Empty chat reply still reports an error.
        var emptyChat = await Loop(new Bridge(), new Client(new LlmCompletion { Content = "" })).ChatAsync(
            "你好",
            Array.Empty<ChatTurn>(),
            new ChatOptions { ReadOnly = true },
            CancellationToken.None);
        Assert.NotNull(emptyChat.Error);

        // 3. PlayOnceAsync receiving non-acting prose still fails with an error after retries/nudge.
        var playClient = new Client(
            new LlmCompletion { Content = "I think Strike is good.", Usage = new LlmUsage { TotalTokens = 5 } },
            new LlmCompletion { Content = "Still just talking.", Usage = new LlmUsage { TotalTokens = 5 } },
            new LlmCompletion { Content = "No tool call here either.", Usage = new LlmUsage { TotalTokens = 5 } });
        var playResult = await Loop(new Bridge(), playClient).PlayOnceAsync(CancellationToken.None);
        Assert.Null(playResult.Acted);
        Assert.NotNull(playResult.Error);
    }
}

internal static partial class PlaySessionStoreTests
{
    public static void NullElementsCannotCrashRestore() => WithStore(store =>
    {
        Directory.CreateDirectory(store.Directory);
        File.WriteAllText(Path.Combine(store.Directory, "null-items.json"),
            """{"run_id":"null-items","chat":[null],"decisions":[null],"strategy":{"optionHints":null}}""");
        var loaded = store.Load("null-items");
        Assert.NotNull(loaded);
        Assert.Equal(0, loaded!.Chat!.Count);
        Assert.Equal(0, loaded.Decisions!.Count);
        Assert.NotNull(loaded.Strategy!.OptionHints);
    });

    public static void WrongRunCannotBeRestored() => WithStore(store =>
    {
        Directory.CreateDirectory(store.Directory);
        File.WriteAllText(Path.Combine(store.Directory, "wanted.json"), """{"run_id":"other"}""");
        Assert.Null(store.Load("wanted"));
    });

    public static void StrategySecretsAreRedacted() => WithStore(store =>
    {
        const string secret = "sk-abcdefghijklmnopqrstuvwxyz0123456789";
        store.Save(new PlaySessionRecord { RunId = "secret-plan", Strategy = new PlayStrategy
        {
            Instructions = "my key is " + secret,
            OptionHints = new Dictionary<string, string> { ["play_card"] = secret }
        }});
        Assert.False(File.ReadAllText(Path.Combine(store.Directory, "secret-plan.json")).Contains(secret));
    });

    public static void OpaqueRunIdsDoNotCollide() => WithStore(store =>
    {
        foreach (var id in new[] { "one/two", "one:two", "one_two" })
            store.Save(new PlaySessionRecord { RunId = id });
        foreach (var id in new[] { "one/two", "one:two", "one_two" })
            Assert.Equal(id, store.Load(id)!.RunId);
    });

    public static void TrimmedTurnsAreCounted() => WithStore(store =>
    {
        store.Save(new PlaySessionRecord { RunId = "trim", ChatTrimmed = 3,
            Chat = Enumerable.Range(0, PlaySessionStore.MaxChatTurns + 4)
                .Select(i => new ChatTurn { Role = "user", Text = i.ToString() }).ToList() });
        Assert.Equal(7, store.Load("trim")!.ChatTrimmed);
    });

    public static void DeleteAlsoRemovesBackup() => WithStore(store =>
    {
        store.Save(new PlaySessionRecord { RunId = "deleted" });
        store.Save(new PlaySessionRecord { RunId = "deleted" });
        store.Delete("deleted");
        Assert.Equal(0, Directory.GetFiles(store.Directory).Length);
    });
}
