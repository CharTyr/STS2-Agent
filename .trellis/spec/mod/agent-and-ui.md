# Agent, UI, Configuration, and LLM Boundaries

## Keep agent logic behind `IGameBridge`

[AgentLoop](../../../STS2AIAgent/Agent/AgentLoop.cs) is the pure decision/orchestration layer. It receives an `IGameBridge`, an `ILlmClientFactory`, a settings provider, and optional team/budget providers. `PlayOnceAsync` waits for an actionable state, reads compact state, asks the configured model, validates an action against the latest legal actions and indexes, and delegates through the bridge. `ChatAsync` selects read-only or play tools from `ChatOptions`; teammate conversation is explicitly read-only even if its text sounds like a play request.

[IGameBridge](../../../STS2AIAgent/Agent/IGameBridge.cs) is the seam to preserve when adding agent capabilities. Add a bridge method only for a game-facing capability that AgentLoop/MCP genuinely needs, then implement it in [GameBridge](../../../STS2AIAgent/Agent/GameBridge.cs) and in relevant test fakes. Keep JSON serialization and game-thread dispatch inside `GameBridge`, not in the decision logic. The bridge currently serializes:

- compact `agent_view` and raw state;
- available-action descriptors and names;
- game-data item/batch/relevant projections;
- actions with `action`, `status`, `stable`, `message`, and compact state; and
- bounded actionable waits and optional JPEG screenshots.

`GameBridge` already calls `GameThread.InvokeAsync` for game access. It serializes and dispatches; it does not call `AgentRuntime`. Session observation belongs to the caller that already holds the fresh frame: `Router` for `/state`, `/action`, and `/strategy`, and `AgentRuntime` for its own game-thread read. A compact frame or `CurrentRunBoundary.RunId` may confirm the same run, but only `ObserveSessionStateSnapshot` on a fresh raw frame may switch or clear the live session.

`AgentLoop` should call the interface and should not import Godot types or reach into `GameStateService` directly. The fake bridge in [McpServiceTests](../../../STS2AIAgent.Tests/McpServiceTests.cs) demonstrates the expected test seam; [AgentLoopTests](../../../STS2AIAgent.Tests/AgentLoopTests.cs) exercises state checks, action legality, pause behavior, and run boundaries without a live game.

## `AgentRuntime` owns application orchestration

[AgentRuntime](../../../STS2AIAgent/Agent/AgentRuntime.cs) owns the singleton lifecycle, current `AgentSettings`, `SettingsStore`, `AgentLoop`, autoplay session, team conversation, budget guard, status fields, and `Changed` event. Its constructor wires `AgentLoop` to a production `GameBridge`, `DefaultLlmClientFactory`, a locked settings provider, and optional team/budget providers. UI and HTTP callers should use its public operations (`SaveSettings`, `StartAutoPlay`, `StopAutoPlay`, chat/team controls, MCP toggle) instead of mutating private state.

`SaveSettings` and `ReloadSettings` keep the same `SessionBudgetGuard` instance. They call `UpdateLimits` with the new `MaxSessionTokens` / `MaxSessionRequests` so caps take effect immediately, while accumulated `ConsumedTokens` and `RequestCount` stay. `SessionBudgetGuard.Observe` records `Math.Max(0, RequestsSpent)`, so an immediate zero-request action cannot decrement the request ledger. The constructor and `TryResetSessionStats` still assign a fresh guard; reset is the path that zeroes usage.

The `Changed` event is a state notification. [AgentOverlayHost](../../../STS2AIAgent/Ui/AgentOverlayHost.cs) subscribes at install time and schedules `RefreshDynamic` through `GameThread.InvokeAsync`; this keeps Godot controls on the game thread even when a runtime operation completes asynchronously. Follow that pattern for new asynchronous status updates.

The dual-instance launch gate is claimed, never shared. `TryLaunchDualInstanceAsync` and `TryContinueDualInstanceAsync` return `null` when another attempt already owns `_dualLaunchGate`, and that null is the only reliable "this attempt is not mine" signal: the winner writes `DualLaunchOutcome` after claiming, and a failed claim is not ordered after that write, so a loser that reads the field can still observe `Idle` or the previous attempt's terminal value. Both HTTP executors answer a null launch with `pending` and classify only the task they own. A concurrent second call must never be reported as `completed`, and a second `continue_ai_teammate` while a launch is in flight must not fall through to the menu probes, which would answer with a misleading "no saved run" 409.

## UI boundary and reusable controls

[ModEntry](../../../STS2AIAgent/ModEntry.cs) installs the overlay only for a display-capable primary instance. [AgentOverlayHost](../../../STS2AIAgent/Ui/AgentOverlayHost.cs) owns the overlay node, its two tabs (play, settings), event wiring, dynamic labels and input harvesting; window placement and drag live in [OverlayPlacement](../../../STS2AIAgent/Ui/OverlayPlacement.cs), and the three live logs (conversation, team chat, decisions) go through [RichLog](../../../STS2AIAgent/Ui/RichLog.cs), which leaves an unchanged log untouched so the reader's scroll and selection survive the refresh. [UiFactory](../../../STS2AIAgent/Ui/UiFactory.cs) owns repeated Godot control construction and the visual system: the palette in use, the spacing and type scales, styled buttons (`Button` with a `ButtonKind`, `TabButton` with an active state), `Card`, `Heading`, `Badge`, `Gap`, `Divider`, and the layout helpers.

The colour half of that system lives in [OverlayTheme.cs](../../../STS2AIAgent/Ui/OverlayTheme.cs), which is Godot-free on purpose so the executable test project can link it. `OverlayThemeCatalog` holds the presets and resolves an unknown id to the default; `OverlayColor.ContrastRatio` is the measuring instrument the tests use. Three rules follow from that split, and each has a contract test:

- `UiFactory.UseTheme` runs before the first control is built. A Godot control keeps the colours it was created with, so applying the theme afterwards leaves the panel in the previous palette and nothing fails.
- A theme swatch calls `ApplyThemeChoice`, saves only the theme through a clone of the stored settings, repaints existing controls, and replaces only the swatch picker. It must not harvest or rebuild unfinished settings fields. `PersistHarvested` still rebuilds the overlay when a full settings save finds that the saved palette differs from the displayed palette.
- Every preset clears WCAG contrast floors against every surface it draws on. `OverlayThemeTests` fails a theme whose body text, secondary text or accent label is unreadable, which is the check a screenshot cannot make.

The visual rules (2026-10-27, after "the UI looks cheap"), each pinned in [OverlayVisualContractTests](../../../STS2AIAgent.Tests/OverlayVisualContractTests.cs):

- Depth comes from fill. Cards are one step lighter than the window with a hairline edge; wells (fields, logs, read-out tiles, help panels) are one step darker with none. Nothing inside the window casts a shadow.
- The accent marks what acts or is selected: the primary button, the selected tab's underline, focus rings and switches. Headings are bold in the text colour.
- Status lines carry their tone in colour (`UiFactory.SetTone`, pills and dots in `UiFactory.Status.cs`), never in emoji or shape glyphs, which the game draws from a fallback font at another size and baseline.
- Whatever Godot draws by itself (scroll bars, drop-down lists, tooltips, check box icons, the caret, the font) comes from [OverlayGodotTheme](../../../STS2AIAgent/Ui/OverlayGodotTheme.cs) on the overlay host, built from the palette and rebuilt on a theme switch. Without it those parts fall through to the engine's grey defaults inside a themed panel.

`ClipText` stays off on buttons sized by their natural label width. Godot's clipped button reports a minimum width that excludes its label, so a tab row laid out by natural width collapsed to six empty slivers live on 2026-09-20. Model pickers sharing a fixed-width row are an exception: give them an explicit minimum width, disable fitting to the longest item and clip the selected text; their menus still show the complete model names. Check long model names at the narrow overlay width in the game.

One-line status verdicts must wrap internally, cap the visible lines at one and reserve a line of height; clipping and ellipsis alone do not prevent a long HTTP error from inflating the minimum width. Preserve the full verdict in the tooltip and check both its visibility and width with an actual long provider error.

Use `UiFactory` for controls that match an existing pattern; keep tab-specific composition and event handlers in `AgentOverlayHost`. UI callbacks may collect user input, call an `AgentRuntime` method, and request refresh. They should not serialize `AgentSettings` themselves, call `GameActionService` directly, or access native game objects from a background continuation. The existing overlay calls `GameThread.InvokeAsync(RefreshDynamic)` after asynchronous team operations and in `OnRuntimeChanged`.

When adding a control, preserve the existing interaction properties: reuse the existing font/palette and per-control mouse-filter choices. Interactive controls use `MouseFilter.Stop`, while `Row` and `Column` layout containers use `Ignore`; secret fields use `LineEdit.Secret`, and text areas use bounded minimum heights. Keep player-facing copy in the overlay near the control that explains the behavior, and keep domain validation in Config/Runtime code where it can be tested.

## Configuration is typed and persisted through `SettingsStore`

[AgentSettings](../../../STS2AIAgent/Config/AgentSettings.cs) models endpoint records, model records, conversation/play/vision role bindings, overlay preferences, MCP settings, role-test fingerprints, and optional session budgets. `TryResolvePlayModel` falls back to `ConversationModelId` when no explicit play model is selected; `TryResolveRoleModel` returns null when a model or enabled endpoint cannot be resolved. Preserve this role-resolution behavior when adding another role.

`AgentSettings.CreateDefault` supplies an OpenAI-compatible endpoint and tool-capable default model. `EnsureValidShape` repairs null collections, missing IDs, thinking/hotkey defaults, invalid overlay coordinates, invalid MCP ports, and non-positive budgets. Call it before saving or after deserializing user settings; do not silently replace a valid user file with an in-memory ad-hoc object.

[SettingsStore](../../../STS2AIAgent/Config/SettingsStore.cs) is the only persistence service. It resolves an absolute `STS2_AGENT_SETTINGS_PATH` override or the platform application-data path, uses case-insensitive camel-case JSON, writes through a temporary file, maintains a `.bak`, and backs up/restores corrupt JSON. Save failures leave the original file intact and expose a `SettingsPersistenceNotice`. `AgentRuntime.SaveSettings` calls `EnsureValidShape`, persists, replaces the in-memory settings, calls `UpdateLimits` on the existing budget guard, reapplies MCP settings, and raises `Changed`. The new limits apply immediately; accumulated tokens and requests are not reset.

[SettingsBinding](../../../STS2AIAgent/Config/SettingsBinding.cs) prevents deleting an endpoint/model that is still referenced by the conversation, play, or vision role. Keep deletion and rebinding checks in this domain helper so the UI can display an accurate message and tests can cover disabled endpoints and play-role fallback. [FirstRunSetup](../../../STS2AIAgent/Config/FirstRunSetup.cs) separately decides whether the play model is configured, endpoint-valid, verified, or failed; a filled default does not imply that inviting an AI teammate is ready.

The settings tests in [SettingsStoreTests](../../../STS2AIAgent.Tests/SettingsStoreTests.cs), [SettingsExperienceRegressionTests](../../../STS2AIAgent.Tests/SettingsExperienceRegressionTests.cs), and [PlayerExperienceTests](../../../STS2AIAgent.Tests/PlayerExperienceTests.cs) are executable contract examples. They cover round trips, corrupt-file recovery, secret-safe notices, role binding, first-run gating, budget parsing, and safe reset behavior.

## LLM boundary and request behavior

[LlmTypes](../../../STS2AIAgent/Llm/LlmTypes.cs) defines `ILlmClient`, `ILlmClientFactory`, typed messages/tool calls, usage accounting, and `LlmException`. `DefaultLlmClientFactory` creates the production [OpenAiCompatibleClient](../../../STS2AIAgent/Llm/OpenAiCompatibleClient.cs) with a shared `HttpClient`. Keep provider-specific request shaping in this client or a focused builder such as `ThinkingRequestBuilder`, not in `AgentLoop` or UI code.

`OpenAiCompatibleClient.ResolveCompletionsUrl` normalizes a base endpoint and appends `/chat/completions` only when needed. `CompleteAsync` supports tool calls, streaming usage, reasoning/DeepSeek request variants, caller cancellation, and a bounded request timeout; it can retry a streaming request without streaming when the provider rejects that mode. `PingAsync` is the model-role verification path. Preserve the distinction between an `OperationCanceledException` caused by the caller and an `LlmException` caused by a provider timeout or HTTP failure.

A streamed body is read as it arrives rather than buffered whole. The SSE/JSON decision is made on the first non-blank line and then held (a provider that ignores `stream: true` is still parsed as JSON), complete lines go to [SseCompletionAccumulator](../../../STS2AIAgent/Llm/SseCompletionAccumulator.cs) -- which is also what `ParseSsePayload` feeds in one pass, so the two cannot drift -- and each reasoning delta is reported to `LlmRequest.OnReasoningDelta` before the reply finishes. Only reasoning is streamed: content, tool arguments, usage and the finish reason stay with the final completion, which is what the turn's legality checks and receipts read. The callback is display-only and a throw from it must never fail the request. [LiveThoughtBuffer](../../../STS2AIAgent/Agent/LiveThoughtBuffer.cs) is the only consumer: Godot-free, so the offline suite compiles the rules that matter (the player's switch gates storage, and a completed turn leaves nothing behind, which is what stops one turn from drawing two reasoning bubbles).

Use an injected `HttpMessageHandler` or `HttpClient` in tests rather than contacting a real provider. [LlmClientTests](../../../STS2AIAgent.Tests/LlmClientTests.cs) verifies URL normalization, request bodies, SSE parsing, usage accumulation, stalled-body timeout, and user cancellation. New provider behavior should extend this deterministic style.

## Native MCP and Python MCP remain separate

The in-process [NativeMcpServer](../../../STS2AIAgent/Server/NativeMcpServer.cs) uses `IGameBridge`, serves JSON-RPC over the mod's loopback HTTP listener, builds its tool list from `AgentTools.Mcp`, and applies session/origin policy. Its contract is covered by [McpServiceTests](../../../STS2AIAgent.Tests/McpServiceTests.cs), including disabled-service responses, initialization, tool/resource listing, action calls, and same-origin versus untrusted-origin handling.

The Python implementation uses [Sts2Client](../../../mcp_server/src/sts2_mcp/client.py) for `/health`, `/state`, `/actions/available`, `/action`, and SSE events, then registers FastMCP tools in [server.py](../../../mcp_server/src/sts2_mcp/server.py). `guided` is the compact default; `layered` adds handoff/knowledge tools; `full` adds generated legacy per-action tools. The Python sidecar also owns `wait_for_event`, which is deliberately not part of the native C# compact tool list. Keep profile gating in `_normalize_tool_profile` and `create_server` rather than conditionally hiding tools in unrelated handlers.

When a shared guided tool changes, update the C# `AgentTools.Mcp`, native dispatch, Python guided registration, and the alignment/contract tests. [test_native_tool_alignment.py](../../../mcp_server/tests/test_native_tool_alignment.py) reads the C# source contract and expects Python guided tools to match it plus exactly `wait_for_event`; this is an intentional synchronization check, not permission to merge the two implementations.

## Gameplay prompt entry points

`PlayPrompt.PlaySystem` is for `AgentLoop.PlayWithModelAsync`, which supplies fresh compact state and the current screen's playbook/strategy. Its `In-game tools:` directory must match both `AgentTools.PlayInGame` and `PlayInGameSingle`; do not advertise external state readers that these schemas omit. `NativeMcpServer.Initialize` instead returns `PlayPrompt.McpInstructions`: an external client has not received a frame and starts with `decide` when fresh context is missing. Both entry points embed the same `PlayPrompt.PlayContract` safety rules.

| Context | Correct behavior | Avoid |
| --- | --- | --- |
| Fresh injected state or action/wait result | Decide from that frame; retain known static descriptions | An obligatory new state read and metadata lookup every move |
| Missing decision-critical mechanic | Use an advertised item/batch/scene metadata tool | Guessing effects from memory or using metadata as live damage/legality |
| `then` is offered in combat | Plan at most nine known follow-ups, cards by `card_cid` | Predicting an unknown draw/choice or requiring plans in single-step mode |
| Pending, refused or unknown step | Inspect the new choice or wait for fresh state; never blindly replay | Treating the first completed action as proof the entire plan completed |
| Later plan step has unknown outcome | Inspect `plan.stop_reason` and each `plan.steps[].status`; refresh before deciding | Assuming `final_state` necessarily follows that uncertain step or that `stop_reason` alone identifies it |

`McpPlayerSkillTests.PlayFlowMatchesTheAdvertisedInGameTools` asserts actual directory/schema equality and shared freshness, knowledge-gap and no-replay instructions. `HealthCheckParityTests` prevents external-only imperative calls from leaking into game prompts. `McpServiceTests.Initialize_ReturnsServerInfoAndSession` checks external initialization uses `McpInstructions`, not the in-game directory. Keep raw-state and full-context recovery guidance available to external clients even though it is not an in-game tool.

## Test execution shape

The C# test project [STS2AIAgent.Tests.csproj](../../../STS2AIAgent.Tests/STS2AIAgent.Tests.csproj) targets `net9.0`, sets `OutputType` to `Exe`, links selected production source files with `Compile Include`, and runs [TestRunner.Main](../../../STS2AIAgent.Tests/TestRunner.cs). Use `dotnet run --project STS2AIAgent.Tests/STS2AIAgent.Tests.csproj`; `dotnet test` is not the local contract for this project. Tests should remain deterministic and focused on state, transport, policy, parsing, and orchestration seams. Live game startup, mod deployment, and provider calls are separate validations and should never be smuggled into the unit runner.

The runner reports passed, failed, and skipped counts separately. The two real loopback HTTP tests may skip only when `HttpListener.IsSupported` is false and an independently created listener on Windows returns native error 6 at `Start`; a product listener or HTTP assertion failure still fails. The in-memory MCP Origin policy tests always run. A runner regression verifies that a deliberate assertion failure stays a failure even when a separate test is skipped. These offline tests do not substitute for a real HTTP round trip when native listener support is unavailable.

## Regression rules from the dev audit

`SettingsClone.Clone` must copy every persisted preference, including `OverlayTheme`. Exercise a non-default value when testing a new preference; a round trip using defaults cannot reveal an omitted field. A successful save retry clears `save_failed` but does not erase a prior corrupt-file recovery notice.

`CompanionConnection.TryReadStateAsync` returns the complete HTTP envelope from the companion process. `TeammateStatus.Parse` must unwrap a successful `data` object, reject malformed or failed envelopes, and select `is_local=true`: that is the AI player in the companion's own payload. Its hand, health and energy must describe the same player. Test the actual envelope as well as a direct state object.

Caller cancellation must propagate through role probes, vision calls and read tools. Do not store an `OperationCanceledException` as a failed endpoint test when the caller's token is canceled. An independent provider timeout with a live caller token remains a reportable provider failure.

`EventStreamSubscribers` retains snapshots only while at least one subscriber exists. Apply the rule to ordinary disconnects, queue overflow, snapshot overflow and a sample that arrives after the final disconnect. Both publish paths must update polling demand after dropping subscribers. The first sample of a new subscriber lifecycle resets duplicate suppression.

## Turn receipts and budget ordering

`JevOptionEnumerator` must not offer `save_and_quit` to the fast decision model: it is an administrative escape hatch rather than a game-progress action. Keep the underlying action available to manual and external callers. `JevAgentLogicTests.Enumerate_DoesNotOfferSaveAndQuit` covers both a mixed action list and a list containing only that action; a live run observed the fast model select it during combat before this guard was added.

`AgentLoop.ExecuteActAsync` must remember a successful bridge response before any follow-up state read, wait or boundary check. Its caller receives the acceptance callback immediately. A later observation failure returns an accepted but unsettled result; it must never clear the fact that this decision already acted. An explicit bridge error still allows a corrected action. Tool arguments are parsed as an object before reading either the action or its reason.

`SessionBudgetGuard.CheckBudget(extraRequests, extraTokens)` checks committed totals plus the current turn's pending usage without recording it. `CompleteWithToolsAsync` passes accumulated known tokens and request attempts, including vision. Recording happens once on completion or interruption. Missing provider usage is not estimated.

`AgentTurnCanceledException` remains an `OperationCanceledException` and carries the turn's partial receipt. Run-boundary stops can also carry a receipt. `AutoPlayRecovery.RunAsync` commits that receipt before honoring cancellation. Runtime callers for step, chat, teammate replies and proactive chat consume interrupted receipts in their existing turn gate. `RecordTurnReceipt` records usage and accepted decisions; `ApplyPlayResult` additionally updates active-play UI fields. Interrupted autoplay uses only the receipt path.

Recovery's optional `turnGate` spans model/game work and receipt commit; the gate is released in a `finally` block. A queued caller must not see the old budget after the previous call has already spent it. Recovery's optional `afterTurn` runs only after play accounting and budget/recovery checks. The runtime puts proactive chat there, acquires the same gate for that chat, and rechecks the budget afterward.

`AgentTurnIntegrityTests` covers accepted-action observation faults, JSON fallback, explicit rejection, token/vision budgets, malformed arguments, cancellation at multiple boundaries, proactive accounting and a queued caller blocked until commit. Source-wiring contracts verify the game-dependent runtime connects those tested components. These tests do not establish live Godot rendering or full-game behavior.

## Experience overhaul contracts

Autopilot handles forced moves only and yields to player guidance; no card picks, shopping or potion trade-offs. Turn plans validate each step with fresh state and stable card ids, stop on divergence (including Boss mid-turn summons/revives `enemies_changed` and hostile move shifts or damage scaling `intent_changed`, while allowing Weak/Strength-down damage reductions on the same move) or unknown results, and count request spend once (first decision row only). Provider capabilities are keyed by ModelRoleProbe.Fingerprint; verification adds one streaming probe and repeated live truncation persists the same verdict once. PromptStateDiet and PlayStateSplitCache change model input only, never the public API: static run inventory and baseline glossary are hoisted into the system prefix before ContextCompaction so combat prefix caches stay warm. Optional MinDecisionIntervalSeconds paces consecutive primary model requests via DecisionPacingGate without delaying zero-request Autopilot or turn-plan follow-ups.

The HUD ignores mouse input; screenshot capture hides the HUD, panel and edge tab and restores only their prior visibility. Turbo uses native Fast Mode, guards preference writes and restores on every auto-play exit. Run reports require fresh GAME_OVER evidence, label bounded decision counts and session cache honestly, and retain at most 50 factual journal rows. Disabling the journal prevents writing and prompt injection.

## Explicit root-menu companion replacement (2026-11-17)

### Scope / trigger
After a run, a child process or connection can survive while the host returns to its menu. Neither proves an active team. UI refresh and state reads must never close a process.

### Signatures
`GameStateService.IsRootMainMenu(IScreenContext?)` checks a valid visible in-tree `NMainMenu`, no open submenu and no modal. `LocalDualInstanceLauncher.PrepareForNewSessionAsync(CancellationToken)` returns `(bool Ok, string Message)`. `CompanionRetirement.TryRetireAsync` serializes close/wait/cleanup through the launcher's `LaunchGate`.

### Contracts
An explicit invite/continue from the root menu may normally close only the child handle owned by this mod, never the host. Root-menu validation and `CloseMainWindow` run in the same game-thread callback; wait for exit has a 15-second deadline. Clear process, connection and startup metadata only after confirmed exit. Runtime's dual-launch gate covers the overall replacement/host/launch sequence. Recheck the real root before host/load and before debug-lobby fallback. API signatures and settings are unchanged. A non-root reconnect of a live child with no established connection retains the existing path.

### Validation / error matrix
- Busy launch gate: return Busy without closing or clearing anything.
- Not at root: reject before signaling the process; never fall back into a debug lobby.
- Close refused or timed out: stop the new attempt, retain the child handle, allow later retry.
- Child exited: the public connection getter exposes null; stale connections cannot hide setup.
- Caller cancellation: propagate and release the gate, without clearing a live child.

### Good / base / bad cases
Good: return to root after a run, click invite, close the old child, confirm exit, host and launch again. Base: no old child, proceed after root validation. Bad: a submenu is labeled MAIN_MENU, or a failed close is followed by another launch.

### Tests required
`CompanionRetirementTests` covers visibility, concurrent attempts, exit-before-cleanup, timeout, refusal, retry, owned-process protection and root checks at the host/fallback sites. C# offline tests do not prove native window close or port release: consecutive-run replacement still requires a live observation.

### Wrong vs correct
Wrong: `Connection != null || CompanionProcessAlive` hides invite indefinitely, or `screen == "MAIN_MENU"` authorizes replacement. Correct: setup is available at the true root; explicit replacement uses bounded retirement, with fresh root checks. Character playbooks honor explicit requests without silent substitution, otherwise retain a valid selected unlocked character; do not force the first unlocked character. This does not change companion bootstrap preselection.

## Primary tool-loop context budget and usage (2026-11-17)

### Scope / trigger
Applies to built-in play/chat `CompleteWithToolsAsync`, including tool follow-ups and HTTP compatibility retries. Separate planner, vision-caption, Jev, model probes and external MCP histories are outside this check. No claim of exact provider tokenization or measured run savings.

### Signatures
`ContextBudget.Prepare(List<LlmMessage>, IReadOnlyList<LlmTool>?, int window, int? maxOutput, int round, ...)` returns `ContextRequestStats`; `ContextBudget.Fits(stats)` gates dispatch. `LlmMessage.ContextPart` tags local categories without changing provider payloads. `LlmRequest.OnDispatch` and `BeforeRetry` preserve physical-attempt accounting.

### Contracts
Estimate includes messages, reasoning/tool exchanges, schemas, thinking suffix and images. Text uses rounded UTF-8 bytes / 2; images use a local conservative approximation. Resolve configured model window, otherwise 256000. Reserve configured positive output cap, otherwise assume 8192; margin is max(128, window/10). Only History-tagged messages without tool calls/replies may be removed. Current state, player guidance, team coordination and protocol exchanges remain intact. `ContextCompaction.Format` keeps at most six recent decisions within 1800 characters, independent of previous usage; original logs stay unchanged. Stable inventory and baseline glossary remain ahead of changing memory to preserve prefix-cache opportunities.

### Validation / error matrix
- Still over estimate after removable history: return context failure, no HTTP dispatch or instruction acknowledgement.
- Invalid endpoint/request construction: zero physical sends, guidance stays queued.
- Compatibility retry: check request/spend budgets again; count each HTTP submission, including cancellation receipts, once.
- Provider structured context_length_exceeded / recognized input-too-long: context failure, no generic compatibility retry.
- Missing/null/invalid usage field: unknown; explicitly reported zero remains known zero.

### Good / base / bad cases
Good: large optional history is removed while state and complete tool pairs remain; request fits and dispatches. Base: request fits unchanged. Bad: truncate a tool reply, drop player guidance, or treat cached input as absent from the context window. HTTP submission is evidence of an attempt, not proof that a provider received or billed it.

### Tests required
ContextCompactionTests and AgentLoopTests cover memory bounds, small windows, schema/image estimates, multi-round growth refusal, protected tool pairs and guidance, no dispatch on local refusal/invalid URL, structured provider errors, retry/cancellation counts and usage presence. PlayStateSplitTests preserve byte-identical inventory prefixes across volatile combat changes. C# final suite: 1161 pass, 0 fail, 2 HttpListener environment skips.

### Wrong vs correct
Wrong: wait for last prompt to reach 80%, then append memory and call that compaction. Correct: fixed memory budget plus a fresh check before each submission. Diagnostics expose at most 40 numeric request rows and the session estimated-input peak; actual input/output/cache values are nullable, not inferred from estimates. No prompt bodies/keys are recorded there. Existing /health and run-level aggregate unknown/cache semantics are coarser and not repaired by this change; use the new per-request rows for field presence. Cache hits may affect provider cost, but cached content remains counted in input/context estimates.

## Endpoint model discovery

Quick setup and advanced model cards share `BuildModelBrowser`. Fetch only on explicit request from the current draft. Invalidate outstanding requests on address, provider or credential changes and on form teardown. Pass the key only on the individual GET, never follow redirects or show response bodies. Search locally and preserve manual entry and static presets. A listed ID is not a successful model probe. Picking a result must use the existing dirty/save workflow.
