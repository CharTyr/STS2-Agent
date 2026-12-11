using System.Text.Json;
using MegaCrit.Sts2.Core.Logging;
using STS2AIAgent.Game;
using STS2AIAgent.Server;
using STS2AIAgent.Vision;

namespace STS2AIAgent.Agent;

internal sealed class GameBridge : IGameBridge
{
    private static readonly HashSet<string> PassiveActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "discard_potion",
        "save_and_quit"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = null,
        WriteIndented = false
    };

    public Task<string> GetCompactStateJsonAsync(CancellationToken cancellationToken)
    {
        return GameThread.InvokeAsync(SerializeCompactState, StateReadBudget, cancellationToken);
    }

    private static string SerializeCompactState()
    {
        var state = GameStateService.BuildStatePayload();
        return JsonSerializer.Serialize(state.agent_view ?? (object)state, JsonOptions);
    }

    public Task<string> GetRawStateJsonAsync(CancellationToken cancellationToken)
    {
        return GameThread.InvokeAsync(() =>
        {
            var state = GameStateService.BuildStatePayload();
            return JsonSerializer.Serialize(state, JsonOptions);
        }, StateReadBudget, cancellationToken);
    }

    public Task<string> GetAvailableActionsJsonAsync(CancellationToken cancellationToken)
    {
        return GameThread.InvokeAsync(() =>
        {
            var payload = GameStateService.BuildAvailableActionsPayload();
            return JsonSerializer.Serialize(payload.actions, JsonOptions);
        }, StateReadBudget, cancellationToken);
    }

    /// <summary>
    /// Everything one decision needs from the game -- the compact state and the action descriptors --
    /// from one state read inside one game-thread turn.
    /// </summary>
    /// <remarks>
    /// The reads a decision used to make separately (action names, descriptors, compact state) each
    /// built the whole payload, and each was its own game-thread invocation. Between two of them the
    /// game can advance, so a screen that changed mid-request left the index validator judging the
    /// action against a payload the legality check had never seen. The names and the descriptors come
    /// from the same walk by construction (ADR 0001); <see cref="GameStateService.BuildDecisionSnapshotPayload"/>
    /// makes them come from the same build too, by retaining the descriptors that walk produced
    /// instead of enumerating the action surface a second time. It is what the `act` and `decide`
    /// tools read.
    /// </remarks>
    public Task<string> GetActionSnapshotJsonAsync(CancellationToken cancellationToken)
    {
        return GameThread.InvokeAsync(() =>
        {
            var snapshot = GameStateService.BuildDecisionSnapshotPayload();
            return JsonSerializer.Serialize(snapshot, JsonOptions);
        }, StateReadBudget, cancellationToken);
    }

    public Task<string> GetScreenAsync(CancellationToken cancellationToken)
    {
        return GameThread.InvokeAsync(() => GameStateService.CurrentScreenName(), StateReadBudget, cancellationToken);
    }

    public Task<string> ActAsync(
        string action,
        int? cardIndex,
        int? targetIndex,
        int? optionIndex,
        int? x,
        int? y,
        string? tool,
        CancellationToken cancellationToken,
        bool rawState = false,
        Action<string>? validateState = null,
        string? mode = null)
    {
        // Abandonable only while queued: a game thread that stops pumping used to leave this await
        // hanging with pause unable to break it. Once the action starts it runs under its own waits.
        return GameThread.InvokeAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var response = await GameActionService.ExecuteAsync(new ActionRequest
                {
                    action = action,
                    card_index = cardIndex,
                    target_index = targetIndex,
                    option_index = optionIndex,
                    x = x,
                    y = y,
                    tool = tool,
                    mode = mode,
                    client_context = new
                    {
                        source = "in_game_agent",
                        instance_role = Config.InstanceRole.Current
                    }
                }, beforeDispatch: validateState == null ? null : () =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var fresh = GameStateService.BuildStatePayload();
                    validateState(JsonSerializer.Serialize(fresh.agent_view ?? (object)fresh, JsonOptions));
                });

                // The action's own post-action snapshot either way; only its shape changes. The
                // compact view is the default because the raw one costs thousands of tokens and a
                // decision reads the same fields from either -- raw_state is the escape hatch for a
                // caller that has to see a field the compact projection does not carry.
                var compactState = response.state.agent_view ?? (object)response.state;
                return JsonSerializer.Serialize(new
                {
                    response.action,
                    response.status,
                    response.stable,
                    response.message,
                    state = rawState ? (object)response.state : compactState
                }, JsonOptions);
            }
            catch (ApiException ex)
            {
                // A deliberate game failure already carries the same code/details/retryable the HTTP
                // boundary would send; keep it observable in-process through the shared envelope.
                return AgentErrorEnvelope.Serialize(ex, JsonOptions);
            }
        }, GameThreadStartBudget, cancellationToken);
    }

    /// <summary>
    /// How long a posted act/screenshot may wait for the game thread to pick it up before the turn
    /// fails visibly (a normal frame starts it within milliseconds).
    /// </summary>
    private static readonly TimeSpan GameThreadStartBudget = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Deadline for a state read. These used to pass only the token, so a game thread that stopped
    /// pumping (window occluded or minimized) held the read -- and the turn -- until pause.
    /// </summary>
    private static readonly TimeSpan StateReadBudget = TimeSpan.FromSeconds(15);

    /// <summary>Deadline for read-only game-data exports; a late run is discarded harmlessly.</summary>
    private static readonly TimeSpan GameDataReadBudget = TimeSpan.FromSeconds(15);

    public Task<string> GetGameDataItemJsonAsync(string collection, string itemId, CancellationToken cancellationToken)
    {
        return GameThread.InvokeAsync(() =>
        {
            if (!TryExportCollection(collection, out var element, out var error))
            {
                return error;
            }

            var item = GameDataFilter.FindItem(element, itemId);
            return JsonSerializer.Serialize(item, JsonOptions);
        }, GameDataReadBudget, cancellationToken);
    }

    public Task<string> GetGameDataItemsJsonAsync(string collection, IReadOnlyList<string> itemIds, CancellationToken cancellationToken)
    {
        return GameThread.InvokeAsync(() =>
        {
            if (!TryExportCollection(collection, out var element, out var error))
            {
                return error;
            }

            return JsonSerializer.Serialize(GameDataFilter.FindItems(element, itemIds), JsonOptions);
        }, GameDataReadBudget, cancellationToken);
    }

    public Task<string> GetRelevantGameDataJsonAsync(string collection, IReadOnlyList<string> itemIds, CancellationToken cancellationToken)
    {
        return GameThread.InvokeAsync(() =>
        {
            if (!TryExportCollection(collection, out var element, out var error))
            {
                return error;
            }

            var state = GameStateService.BuildStatePayload();
            // An empty id list is the scene-aware call, not an empty answer: derive the ids this
            // screen is about so the tool does what its name and description promise when the
            // caller does not know them yet.
            IReadOnlyList<string> ids = itemIds;
            if (ids.Count == 0)
            {
                using var document = JsonSerializer.SerializeToDocument(state, JsonOptions);
                ids = GameDataFilter.DeriveRelevantItemIds(state.screen, collection, document.RootElement);
            }

            return JsonSerializer.Serialize(GameDataFilter.ProjectRelevant(state.screen, collection, element, ids), JsonOptions);
        }, GameDataReadBudget, cancellationToken);
    }

    /// <summary>
    /// The per-probe deadline inside <see cref="WaitUntilActionableAsync"/>: the outer loop's deadline
    /// is only checked between iterations, so each game-thread probe gets its own bound and a game
    /// thread that stops pumping fails the wait instead of hanging the turn.
    /// </summary>
    private static readonly TimeSpan ActionableProbeBudget = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Probe the shared action surface without building the full state on every waiting frame.
    /// Combat readiness and the existing stuck-action recovery remain authoritative.
    /// </summary>
    public async Task<bool> WaitUntilActionableAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var (actionable, _) = await WaitActionableCoreAsync(timeout, withState: false, cancellationToken);
        return actionable;
    }

    /// <summary>
    /// The wait and the read that follows it, merged: the frame that proves the game actionable is
    /// the frame whose compact state comes back, built once inside the same game-thread unit. A wait
    /// that times out still returns one bounded read so the caller can check run boundaries.
    /// </summary>
    public async Task<ActionableState> WaitUntilActionableWithStateAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var (actionable, stateJson) = await WaitActionableCoreAsync(timeout, withState: true, cancellationToken);
        if (stateJson == null)
        {
            stateJson = await GameThread.InvokeAsync(() =>
            {
                StateBuildTiming.Instance.CountActionableBuild();
                return SerializeCompactState();
            }, StateReadBudget, cancellationToken);
        }

        return new ActionableState(actionable, stateJson);
    }

    private async Task<(bool Actionable, string? StateJson)> WaitActionableCoreAsync(
        TimeSpan timeout,
        bool withState,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        string? stuckActionType = null;
        var stuckSince = DateTime.UtcNow;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            var clampedToDeadline = remaining < ActionableProbeBudget;
            var probeBudget = clampedToDeadline ? remaining : ActionableProbeBudget;

            (bool Actionable, string? StateJson) outcome;
            try
            {
                outcome = await GameThread.InvokeAsync<(bool, string?)>(() =>
                {
                    var probe = GameStateService.ProbeActionable();
                    var readiness = probe.Readiness;
                    var selecting = readiness?.modal_open == true
                        || readiness?.hand_in_card_selection == true
                        || readiness?.hand_in_card_play == true;
                    var runningType = readiness?.running_action_type;
                    if (probe.Screen == "COMBAT"
                        && readiness?.reason == "game_action_running"
                        && !selecting
                        && !string.IsNullOrEmpty(runningType))
                    {
                        if (!string.Equals(runningType, stuckActionType, StringComparison.Ordinal))
                        {
                            stuckActionType = runningType;
                            stuckSince = DateTime.UtcNow;
                        }
                        else if (DateTime.UtcNow - stuckSince >= TimeSpan.FromSeconds(12))
                        {
                            GameActionService.TryCancelRunningPlayerAction();
                            stuckSince = DateTime.UtcNow;
                        }
                    }
                    else
                    {
                        stuckActionType = null;
                    }

                    var ready = !(probe.Screen == "COMBAT" && readiness?.can_use_combat_actions != true)
                        && probe.AvailableActions.Any(name => !PassiveActions.Contains(name));
                    if (!ready || !withState)
                    {
                        return (ready, null);
                    }

                    // Same game-thread unit as the probe, so the state the decision reads is the frame
                    // that was judged actionable -- not one a frame later.
                    StateBuildTiming.Instance.CountActionableBuild();
                    return (true, SerializeCompactState());
                }, probeBudget, cancellationToken);
            }
            catch (TimeoutException) when (clampedToDeadline && !cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (outcome.Item1)
            {
                return outcome;
            }

            var waitRemaining = deadline - DateTime.UtcNow;
            if (waitRemaining <= TimeSpan.Zero)
            {
                break;
            }

            var stepDelay = waitRemaining < TimeSpan.FromMilliseconds(16)
                ? waitRemaining
                : TimeSpan.FromMilliseconds(16);
            await Task.Delay(stepDelay, cancellationToken);
        }

        return (false, null);
    }

    public async Task<byte[]?> CaptureScreenshotJpegAsync(CancellationToken cancellationToken)
    {
        // One gate for the whole process: hide/restore are a pair of global overlay states, so two
        // overlapping captures would interleave them and the second JPEG would carry the panel the
        // first capture had just hidden. The lease is taken HERE, on the calling thread, before the
        // game-thread post: a capture that had to wait for another one must not wait inside the game
        // thread, which would freeze the game for as long as that capture's frame wait lasts. The
        // bridge owns the lease and releases it on every path out, after the policy restores the overlay.
        using var gate = await ScreenshotGateLeaseAsync(cancellationToken);
        if (gate == null)
        {
            Log.Warn($"{ScreenshotLogPrefix} Screenshot dropped: another capture held the capture gate for the whole wait.");
            return null;
        }

        return await GameThread.InvokeAsync(
            () => ScreenshotPolicy.CaptureAsync(
                ScreenshotService.CreateCaptureHost(),
                ScreenshotCaptureDeadline,
                cancellationToken),
            GameThreadStartBudget,
            cancellationToken);
    }

    /// <summary>
    /// The process-wide capture lease, or null when another capture held it past this call's own
    /// deadline. Bounded twice over: the capture deadline, and the caller's token.
    /// </summary>
    private static async Task<ScreenshotGateLease?> ScreenshotGateLeaseAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            var acquired = await ScreenshotGate.WaitAsync(ScreenshotCaptureDeadline, timeout.Token).ConfigureAwait(true);
            return acquired ? new ScreenshotGateLease(ScreenshotGate) : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The gate wait's own deadline, not the caller giving up.
            return null;
        }
    }

    /// <summary>Holds the capture gate and releases it exactly once, on every path out.</summary>
    private sealed class ScreenshotGateLease : IDisposable
    {
        private SemaphoreSlim? _gate;

        public ScreenshotGateLease(SemaphoreSlim gate)
        {
            _gate = gate;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _gate, null)?.Release();
        }
    }

    /// <summary>
    /// Shared by every capture in the process, so overlapping screenshots queue instead of
    /// interleaving their hide/restore pairs.
    /// </summary>
    private static readonly SemaphoreSlim ScreenshotGate = new(1, 1);

    private static readonly ScreenshotCapturePolicy ScreenshotPolicy = new(
        ScreenshotGate,
        message => Log.Info($"{ScreenshotLogPrefix} {message}"),
        message => Log.Warn($"{ScreenshotLogPrefix} {message}"));

    private const string ScreenshotLogPrefix = "[STS2AIAgent.Vision]";

    /// <summary>
    /// How long the capture may wait for the renderer to draw a frame after the overlay is hidden.
    /// Bounded on purpose: a minimized or fully occluded window stops drawing frames, and the answer
    /// there is a visible <c>screenshot_unavailable</c> from the route, not a request that never
    /// returns and not a stale frame that still contains the overlay.
    /// </summary>
    private static readonly TimeSpan ScreenshotCaptureDeadline = TimeSpan.FromSeconds(3);

    private static bool TryExportCollection(string collection, out JsonElement element, out string errorJson)
    {
        try
        {
            var raw = GameDataExportService.ExportCollection(collection);
            element = JsonSerializer.SerializeToElement(raw, JsonOptions);
            errorJson = string.Empty;
            return true;
        }
        catch (KeyNotFoundException)
        {
            element = default;
            errorJson = JsonSerializer.Serialize(new
            {
                error = new
                {
                    type = "unknown_collection",
                    code = "collection_not_found",
                    status_code = 404,
                    retryable = false,
                    collection = (collection ?? string.Empty).Trim(),
                    message = $"Unknown game data collection '{(collection ?? string.Empty).Trim()}'.",
                    available_collections = GameDataFilter.KnownCollections
                }
            }, JsonOptions);
            return false;
        }
        catch (Exception ex)
        {
            element = default;
            errorJson = JsonSerializer.Serialize(new
            {
                error = new
                {
                    type = "game_data_unavailable",
                    code = "game_data_unavailable",
                    status_code = 500,
                    retryable = false,
                    collection = (collection ?? string.Empty).Trim(),
                    message = DiagnosticExport.Redact(ex.Message)
                }
            }, JsonOptions);
            return false;
        }
    }
}
