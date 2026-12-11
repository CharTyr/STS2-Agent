namespace STS2AIAgent.Config;

internal sealed partial class AgentSettings
{
    public List<LlmEndpoint> Endpoints { get; set; } = new();

    public List<LlmModelConfig> Models { get; set; } = new();

    public string? ConversationModelId { get; set; }

    public string? PlayModelId { get; set; }

    public string? VisionModelId { get; set; }

    public string ThinkingIntensity { get; set; } = "medium";

    /// <summary>
    /// Per-request timeout for LLM completions, in seconds. Null or non-positive uses the client
    /// default (10 minutes). A provider that stalls a stream used to hold a turn for the full ten
    /// minutes with the status line frozen on "requesting the model"; a configurable cap lets a
    /// slow deployment fail visibly instead.
    /// </summary>
    public int? LlmRequestTimeoutSeconds { get; set; }

    /// <summary>Per-request timeout for Jev system-one calls, in seconds. Null or non-positive means 90.</summary>
    public int? JevRequestTimeoutSeconds { get; set; }

    public string Hotkey { get; set; } = "F8";

    /// <summary>
    /// The overlay's colour theme id. Stored as a plain string so Config does not depend on the UI
    /// assembly; the overlay normalises an unknown value to the default when it reads it, which is
    /// what keeps a hand-edited settings file from leaving the panel unthemed.
    /// </summary>
    public string OverlayTheme { get; set; } = "slate";

    public bool AttachStateInChat { get; set; } = true;

    public bool AttachScreenshotInChat { get; set; }

    public bool OverlayVisibleOnStart { get; set; }

    public bool HasSeenFirstRunGuide { get; set; }

    /// <summary>Companion picks the preselected character and readies up by itself. Set false to choose for it via the companion API.</summary>
    public string CompanionControlMode { get; set; } = "autoplay";

    public bool CompanionAutoSelectCharacter { get; set; } = true;

    public List<ModelRoleTestRecord> RoleTests { get; set; } = new();

    /// <summary>Per-model verification results, keyed by model id. Written by the per-model test.</summary>
    public List<ModelTestRecord> ModelTests { get; set; } = new();

    public float? OverlayLeft { get; set; }

    public float? OverlayTop { get; set; }

    public string McpServerPath { get; set; } = string.Empty;

    public int McpPort { get; set; } = 8765;

    public bool McpEnabled { get; set; }

    public int? MaxSessionTokens { get; set; }

    public int? MaxSessionRequests { get; set; }

    public bool ProactiveChatEnabled { get; set; }

    public string ProactiveChatTone { get; set; } = STS2AIAgent.Agent.ProactiveChatTones.Default;

    /// <summary>
    /// Which mode the overlay's play page shows: <c>"solo"</c> (single-player AI play) or
    /// <c>"coop"</c> (multiplayer AI teammate). Only one mode is active at a time; the play page
    /// switches its whole content area on this value.
    /// </summary>
    public string OverlayPlayMode { get; set; } = "solo";

    /// <summary>Whether the play-page conversation renders the model's reasoning alongside its replies.</summary>
    public bool ShowThinkingInChat { get; set; }

    /// <summary>
    /// The language the model replies in: <c>"auto"</c> (follow the player), <c>"zh"</c> or
    /// <c>"en"</c>. Injected into the system prompt for both chat and play turns.
    /// </summary>
    public string ReplyLanguage { get; set; } = "auto";

    /// <summary>Dual-layer decision mode for solo play: Jev executes each action, the LLM only plans strategy.</summary>
    public bool DualLayerSoloEnabled { get; set; }

    /// <summary>
    /// Keep automatic play active outside combat, but yield every combat frame to the player or an
    /// external controller. The default is false so existing installations keep their behaviour.
    /// </summary>
    public bool NonCombatOnlyEnabled { get; set; }

    /// <summary>Dual-layer decision mode for the multiplayer AI teammate.</summary>
    public bool DualLayerCoopEnabled { get; set; }

    /// <summary>
    /// Fast-judgment service address: a service root (<c>/v1/systemone</c> is appended) or a provider's
    /// full request URL. See <c>Llm.JevEndpoint</c>.
    /// </summary>
    public string JevBaseUrl { get; set; } = "https://api.typesafe.ai";

    /// <summary>Wire format of the fast-judgment service: <c>systemone</c> (default) or <c>openai_decisions</c>.</summary>
    public string JevProtocol { get; set; } = "systemone";

    /// <summary>
    /// Keys remembered per provider picked in settings (preset id, or <c>custom</c>), so switching
    /// providers brings back each one's own key instead of sending one provider's key to another.
    /// <see cref="JevApiKey"/> stays the key in use. Secret; never logged, exported or sent to a teammate.
    /// </summary>
    public Dictionary<string, string> JevProviderKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>TypeSafe API key for the Jev execution model. Secret; never logged or exported.</summary>
    public string JevApiKey { get; set; } = string.Empty;

    /// <summary>Jev model id or alias (for example <c>jev-latest</c>).</summary>
    public string JevModel { get; set; } = "jev-latest";

    /// <summary>
    /// Confidence below which a Jev decision falls back to the LLM for that turn. Clamped to 0..1.
    /// </summary>
    public double JevConfidenceThreshold { get; set; } = 0.35;

    /// <summary>True when the Jev execution model has enough configuration to be usable.</summary>
    public bool HasJevConfigured()
    {
        return !string.IsNullOrWhiteSpace(JevApiKey) && !string.IsNullOrWhiteSpace(JevBaseUrl);
    }

    public STS2AIAgent.Agent.SessionBudgetGuard CreateBudgetGuard(int initialTokens = 0, int initialRequests = 0)
    {
        return new STS2AIAgent.Agent.SessionBudgetGuard(MaxSessionTokens, MaxSessionRequests, initialTokens, initialRequests);
    }

    public LlmModelConfig? FindModel(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        return Models.FirstOrDefault(model =>
            string.Equals(model.Id, modelId, StringComparison.OrdinalIgnoreCase));
    }

    public LlmEndpoint? FindEndpoint(string? endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId))
        {
            return null;
        }

        return Endpoints.FirstOrDefault(endpoint =>
            string.Equals(endpoint.Id, endpointId, StringComparison.OrdinalIgnoreCase));
    }

    public ResolvedModel? TryResolveConversationModel()
    {
        return TryResolveRoleModel(ConversationModelId);
    }

    public ResolvedModel ResolveConversationModel()
    {
        return ResolveRoleModel(ConversationModelId, required: true, roleName: "conversation");
    }

    public ResolvedModel? TryResolvePlayModel()
    {
        var playId = string.IsNullOrWhiteSpace(PlayModelId) ? ConversationModelId : PlayModelId;
        return TryResolveRoleModel(playId);
    }

    public ResolvedModel? TryResolveVisionModel()
    {
        return TryResolveRoleModel(VisionModelId);
    }

    public ResolvedModel ResolvePlayModel()
    {
        return TryResolvePlayModel()
            ?? throw new InvalidOperationException("Select a conversation or play model in the agent settings.");
    }

    public static AgentSettings CreateDefault()
    {
        var endpoint = new LlmEndpoint
        {
            Id = "default",
            Name = "OpenAI Compatible",
            BaseUrl = "https://api.openai.com/v1",
            ApiKey = string.Empty,
            Enabled = true
        };
        var model = new LlmModelConfig
        {
            Id = "default-model",
            EndpointId = endpoint.Id,
            Model = "gpt-4o",
            DisplayName = "gpt-4o",
            SupportsVision = false,
            SupportsTools = true,
            ThinkingMode = "auto",
            ThinkingIntensity = "medium"
        };

        return new AgentSettings
        {
            Endpoints = { endpoint },
            Models = { model },
            ConversationModelId = model.Id,
            MaxSessionRequests = DefaultSessionRequests,
            Hotkey = "F8",
            AttachStateInChat = true,
            // Shown on every start until the player hides it (W8.1, 2026-10-28). Hidden-by-default
            // plus "any toggle marks the guide seen" left new players with only the edge tab.
            OverlayVisibleOnStart = true,
            HasSeenFirstRunGuide = false
        };
    }

    /// <summary>
    /// The request cap a new installation starts with: enough for one whole run, so the first run
    /// does not stop after its first fight.
    /// </summary>
    /// <remarks>
    /// Sized from the live samples, not guessed. The 2026-09-20 run spent 52 requests on floors 1 to 3
    /// (about 17 a floor, with short early fights), and the 2026-10-27 r4 pass spent 30 on a single
    /// fight. Three acts of roughly 15 to 17 floors, with longer elite and boss fights later, comes to
    /// about 800 to 1,300 requests; 1,500 leaves room for retries and planner refreshes. It was 30,
    /// which stopped a new player's auto-play at the end of the first fight. Released versions up to
    /// 0.16.2 had no default cap at all, so no saved setting carries the old 30.
    /// </remarks>
    public const int DefaultSessionRequests = 1500;

    public void EnsureValidShape()
    {
        if (CompanionControlMode is not ("autoplay" or "external")) CompanionControlMode = "autoplay";
        Endpoints ??= new List<LlmEndpoint>();
        Models ??= new List<LlmModelConfig>();
        RoleTests ??= new List<ModelRoleTestRecord>();
        ModelTests ??= new List<ModelTestRecord>();
        // A hand-edited or damaged file can hold `null` list entries; the serializer accepts them,
        // and every loop below would then throw instead of reaching the recovery path.
        Endpoints.RemoveAll(static endpoint => endpoint is null);
        Models.RemoveAll(static model => model is null);
        RoleTests.RemoveAll(static record => record is null);
        ModelTests.RemoveAll(static record => record is null);
        foreach (var modelTest in ModelTests)
        {
            ProviderCapability.NormalizeRecord(modelTest);
        }
        if (Endpoints.Count == 0 && Models.Count == 0)
        {
            var defaults = CreateDefault();
            Endpoints = defaults.Endpoints;
            Models = defaults.Models;
            ConversationModelId ??= defaults.ConversationModelId;
        }

        foreach (var endpoint in Endpoints)
        {
            endpoint.ApiKey ??= string.Empty;
            endpoint.ThinkingProtocol = endpoint.ThinkingProtocol?.Trim().ToLowerInvariant() ?? "auto";
            if (endpoint.ThinkingProtocol is not ("auto" or "deepseek" or "reasoning_effort" or "prompt"))
                endpoint.ThinkingProtocol = "auto";
            if (string.IsNullOrWhiteSpace(endpoint.Id))
            {
                endpoint.Id = Guid.NewGuid().ToString("N")[..8];
            }
        }

        foreach (var model in Models)
        {
            model.Model ??= string.Empty;
            if (string.IsNullOrWhiteSpace(model.Id))
            {
                model.Id = Guid.NewGuid().ToString("N")[..8];
            }

            if (string.IsNullOrWhiteSpace(model.ThinkingIntensity))
            {
                model.ThinkingIntensity = string.IsNullOrWhiteSpace(ThinkingIntensity)
                    ? "medium"
                    : ThinkingIntensity;
            }

            if (model.ContextWindow is <= 0)
            {
                model.ContextWindow = null;
            }
        }

        if (string.IsNullOrWhiteSpace(ThinkingIntensity))
        {
            ThinkingIntensity = "medium";
        }

        if (string.IsNullOrWhiteSpace(Hotkey))
        {
            Hotkey = "F8";
        }

        if (OverlayLeft is float left && (float.IsNaN(left) || float.IsInfinity(left)))
        {
            OverlayLeft = null;
        }

        if (OverlayTop is float top && (float.IsNaN(top) || float.IsInfinity(top)))
        {
            OverlayTop = null;
        }

        if (McpPort is < 1 or > 65535)
        {
            McpPort = 8765;
        }

        McpServerPath = McpServerPath?.Trim() ?? string.Empty;

        if (MaxSessionTokens is <= 0)
        {
            MaxSessionTokens = null;
        }

        if (MaxSessionRequests is <= 0)
        {
            MaxSessionRequests = null;
        }

        if (LlmRequestTimeoutSeconds is <= 0)
        {
            LlmRequestTimeoutSeconds = null;
        }
        else if (LlmRequestTimeoutSeconds is > 3600)
        {
            LlmRequestTimeoutSeconds = 3600;
        }

        if (JevRequestTimeoutSeconds is <= 0)
        {
            JevRequestTimeoutSeconds = null;
        }
        else if (JevRequestTimeoutSeconds is > 3600)
        {
            JevRequestTimeoutSeconds = 3600;
        }

        ProactiveChatTone = STS2AIAgent.Agent.ProactiveChatTones.Normalize(ProactiveChatTone);

        if (string.IsNullOrWhiteSpace(OverlayPlayMode) ||
            (OverlayPlayMode != "solo" && OverlayPlayMode != "coop"))
        {
            OverlayPlayMode = "solo";
        }

        if (ReplyLanguage is not ("auto" or "zh" or "en"))
        {
            ReplyLanguage = "auto";
        }

        JevBaseUrl = string.IsNullOrWhiteSpace(JevBaseUrl)
            ? "https://api.typesafe.ai"
            : JevBaseUrl.Trim().TrimEnd('/');
        JevApiKey = JevApiKey?.Trim() ?? string.Empty;
        JevProtocol = STS2AIAgent.Llm.JevProtocol.Normalize(JevProtocol);
        JevProviderKeys = (JevProviderKeys ?? new Dictionary<string, string>())
            .Where(pair => !string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
            .GroupBy(pair => pair.Key.Trim(), StringComparer.OrdinalIgnoreCase)
            .Take(32)
            .ToDictionary(group => group.Key, group => group.Last().Value.Trim(), StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(JevModel))
        {
            JevModel = "jev-latest";
        }

        if (double.IsNaN(JevConfidenceThreshold) || double.IsInfinity(JevConfidenceThreshold))
        {
            JevConfidenceThreshold = 0.35;
        }

        JevConfidenceThreshold = Math.Clamp(JevConfidenceThreshold, 0.0, 1.0);
        NormalizeExperienceSettings();
    }

    private ResolvedModel ResolveRoleModel(string? modelId, bool required, string roleName)
    {
        var resolved = TryResolveRoleModel(modelId);
        if (resolved != null)
        {
            return resolved;
        }

        if (!required)
        {
            throw new InvalidOperationException($"Model for role '{roleName}' is not configured.");
        }

        throw new InvalidOperationException($"Select a {roleName} model in the agent settings.");
    }

    private ResolvedModel? TryResolveRoleModel(string? modelId)
    {
        var model = FindModel(modelId);
        if (model == null)
        {
            return null;
        }

        var endpoint = FindEndpoint(model.EndpointId);
        if (endpoint == null || !endpoint.Enabled)
        {
            return null;
        }

        return new ResolvedModel(endpoint, model);
    }
}

internal sealed class LlmEndpoint
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

    public string Name { get; set; } = "Endpoint";

    public string BaseUrl { get; set; } = "https://api.openai.com/v1";

    /// <summary>auto | deepseek | reasoning_effort | prompt. Applies to probes and auto-mode play.</summary>
    public string ThinkingProtocol { get; set; } = "auto";

    public string ApiKey { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;
}

internal sealed class LlmModelConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

    public string EndpointId { get; set; } = string.Empty;

    public string Model { get; set; } = "gpt-4o";

    public string DisplayName { get; set; } = string.Empty;

    public bool SupportsVision { get; set; }

    public bool SupportsTools { get; set; } = true;

    public string ThinkingMode { get; set; } = "auto";

    public string ThinkingIntensity { get; set; } = string.Empty;

    /// <summary>
    /// This model's input context window, in tokens. Null or a non-positive value means the default
    /// 256,000. It is a model capability, not a spend cap.
    /// </summary>
    public int? ContextWindow { get; set; }

    public string Label => string.IsNullOrWhiteSpace(DisplayName) ? Model : DisplayName;

    public ThinkingIntensity GetThinkingIntensity()
    {
        return ThinkingIntensityMap.Parse(ThinkingIntensity);
    }
}

internal sealed record ResolvedModel(LlmEndpoint Endpoint, LlmModelConfig Model);

/// <summary>
/// The per-model verification record: connectivity plus a real tool-calling probe. Keyed by model
/// id with a fingerprint of endpoint/model/key, so editing any of those invalidates the badge.
/// </summary>
internal sealed class ModelTestRecord
{
    public string ModelId { get; set; } = string.Empty;

    /// <summary>unverified | verified | failed</summary>
    public string Status { get; set; } = "unverified";

    /// <summary>unknown | supported | unsupported — the tool-calling probe's answer.</summary>
    public string Tools { get; set; } = "unknown";

    /// <summary>
    /// unknown | supported | unsupported — whether a <em>streamed</em> act arrives with complete
    /// arguments. A gateway that truncates the tool-call JSON only on its stream path passes the
    /// non-streaming tools probe; this verdict is what lets the play loop skip streaming from the first
    /// request instead of paying for one broken stream every turn.
    /// </summary>
    public string StreamToolArgs { get; set; } = ProviderCapability.Unknown;

    /// <summary>
    /// unknown | unsupported — whether a <em>non-streamed</em> act arrives with complete arguments.
    /// Some gateways cut the tool-call JSON after the action name on both paths (measured live
    /// 2026-10-28); only play shows it, since the probe's <c>end_turn</c> needs no index. Unsupported
    /// sends the route's act turns without tools, as JSON in the reply text. Learnt live, never by the
    /// probe, so a fresh model test (a new record) gives a fixed gateway its tools back.
    /// </summary>
    public string ToolArgs { get; set; } = ProviderCapability.Unknown;

    /// <summary>
    /// The output-cap field the route accepted in the probe: <c>max_tokens</c> or
    /// <c>max_completion_tokens</c>. Null means it was never established.
    /// </summary>
    public string? MaxTokensField { get; set; }

    /// <summary>Version of the capability probe that produced <see cref="StreamToolArgs"/> (0 = never probed).</summary>
    public int ProbeVersion { get; set; }

    public string? Fingerprint { get; set; }

    public string? Error { get; set; }

    public string? TestedAt { get; set; }
}
