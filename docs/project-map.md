# Project map

> **Read this first.** This is the orientation document for any session working in this repo: what
> each file is for, how the pieces talk, the invariants that bite, and where to go for a given task.
> It replaces "send explorers to re-learn the project". Go to the source only for the files your
> task touches.
>
> **Keep it current, in the same change.** Add, rename or delete a source file, or change a flow or
> invariant listed here, and you update this file in that commit. `ProjectMap.EverySourceMapped` and
> `ProjectMap.NoDanglingPaths` (C# suite, `STS2AIAgent.Tests/ProjectMapFreshnessTests.cs`) fail when
> a mod source or MCP module is missing from this map, or when the map names a path that no longer
> exists. They don't catch outdated prose, so skim the sections you touched.
>
> Snapshot: 2026-12-11, `dev` on v0.20.0 (game v0.111.1 stable + v0.115.0 public beta). Deeper references: [api.md](api.md) (HTTP contract),
> [ADR 0001](adr/0001-single-action-surface.md) (one action surface),
> [ADR 0002](adr/0002-two-mcp-surfaces.md) (two MCP surfaces), `.trellis/spec/` (coding specs),
> `AGENTS.md` (build/test/release commands; local, gitignored), `.trellis/spec/index.md`.

## 1. The system in one screen

```
Slay the Spire 2 (Godot 4, .NET 9)
└─ STS2AIAgent.dll (mod)                       ModEntry.Initialize
   ├─ GameThread            captures the game SynchronizationContext; ALL game/Godot access goes through it
   ├─ GameStateService      /state builder (raw + compact agent_view) + the ONE action enumeration
   ├─ GameActionService     /action executor (validate → game thread → bounded wait → ActionResponsePayload)
   ├─ HttpServer/Router     127.0.0.1:8080 (auto-increments if busy, unless STS2_API_PORT pins it)
   │    ├─ NativeMcpServer  POST /mcp (off by default) — same tool face as the Python sidecar
   │    └─ GameEventService SSE /events/stream (polls state, emits typed events)
   ├─ AgentRuntime (singleton) — lifecycle: settings, auto-play session, chat, budget, co-op, persistence
   │    └─ AgentLoop        one decision turn: state → LLM (tools) or Jev → act → receipt
   │         └─ GameBridge  the seam from the agent to GameStateService/GameActionService (via GameThread)
   ├─ AgentOverlayHost      in-game overlay (Play / Settings tabs), only on the host, never on the companion
   └─ Multiplayer/*         local dual-instance co-op: launches a 2nd game as the AI "companion"
mcp_server/ (Python, optional)  FastMCP sidecar wrapping the HTTP API for external AI clients
```

Two ways to drive the game:
1. **In-game agent.** The player configures an OpenAI-compatible endpoint and model in the overlay
   and presses Start. `AgentRuntime` → `AgentLoop` → `GameBridge` → game.
2. **External agent.** An MCP client uses the Python sidecar or the native `/mcp`, both over the
   HTTP API.

Both paths end in the same `GameActionService.ExecuteAsync` behind `ActionExecutionGate`, so only
one action runs at a time.

## 2. Cross-cutting invariants (read before any change)

- **Game thread.** Game objects and Godot nodes may only be touched on the game thread:
  `GameThread.InvokeAsync(...)`. From an agent turn, always use the overloads that take the
  turn's `CancellationToken`, plus a deadline where the turn cannot wait forever:
  `InvokeAsync(Func<T>, timeout, token)`, or `InvokeAsync(Func<Task<T>>, startTimeout, token)`
  for async work. The async overload can abandon work only while it is still queued, so an
  abandoned act never runs later. The token-less overloads only check cancellation inside the
  callback. When the game thread stops pumping (window occluded or backgrounded), the callback
  never runs and pause can't land. Guarded by `AgentTurn.GameThreadPostsCarryToken`.
- **No unbounded awaits in game paths.** Every await in `GameActionService*`, the overlay and the
  co-op coordinators is bounded (`GameTaskBoundingContractTests`). Wait for transitions with
  `WaitForNextFrameAsync` in a polling loop with a deadline.
- **One action surface (ADR 0001).** `EnumerateAvailableActions` (`GameStateService.cs`) is the only
  place an action becomes available. `/state.available_actions` and the `/actions/available`
  descriptors both come from it. A payload list and its action handler must index the **same
  helper** (see §5 index table).
- **Two MCP surfaces (ADR 0002).** A tool is added to both the native `NativeMcpServer*` + `AgentTools`
  and the Python `server.py`. `mcp_server/tests/test_native_tool_alignment.py` compares them in both
  directions with an empty exemption list.
- **Backward-compatible API.** New fields are additive and old fields are never removed. Every new
  payload field needs a row in `docs/api.md`, or the `api-facts` gate
  (`scripts/check_verification_gates.py`) fails.
- **Actions are never auto-replayed.** A lost action response is `outcome_unknown`, followed by at
  most one `/state` reconciliation, never a retry. The only exception is the mod's `action_in_flight`
  refusal, which is retryable.
- **One request = one accounting.** Every model or Jev request is counted exactly once, including
  failed, canceled or interrupted ones (`AgentTurnCanceledException.Receipt`). The budget is checked
  **before** dispatch (`SessionBudgetGuard.CheckBudget`).
- **Source-text contract tests.** Many offline tests pin literal source text, method-body hashes
  (`GameStateServiceRelocationContractTests`, `PredicateRelocationContractTests`), file placement in
  partial classes, file line-count budgets (`SourceShapeContractTests`, and `test_source_shape.py`
  for Python: `client.py` ≤ 700 lines) and the list of files the tests don't compile
  (`SourceCoverageTests.KnownUncompiledSources`: every new game-dependent `.cs` goes there). If you
  change a pinned body on purpose, regenerate its hash and say why in the test's remarks.
- **Localization.** The Chinese string is the key: `Loc.T("中文")`. Every call site needs an English
  entry in `Localization/Loc.Strings.*.cs` (`LocalizationTests`). Never freeze `Loc.T` at
  construction time.
- **Secrets.** API keys are never logged, exported or persisted outside the settings file:
  `DiagnosticExport.Redact`, and session files redact chat.
- **Reasoning is display-only.** A provider's `reasoning_content` reaches the player only through
  `LiveThoughtBuffer`, and only while `ShowThinkingInChat` is on: with the switch off (the default) it is
  not stored at all. Either way it is never persisted, logged, exported or replayed to a provider -- the
  tool-call echo is the provider's own field, not this buffer. The buffer empties when a turn records its
  reasoning, when a turn ends without one, and when a request starts, so a partial can neither double a
  completed bubble nor outlive its turn.

## 3. Mod entry, overlay UI, configuration

### Files
- `STS2AIAgent/Multiplayer/CompanionSettingsSynchronizer.cs` — serialized settings acknowledgement with current connection/fingerprint validation, latest queued snapshots and duplicate suppression.
- `STS2AIAgent/Config/ThinkingChoices.cs` — the thinking drop-downs' stored values with readable labels (endpoint format, the model's override, intensity).
- `STS2AIAgent/Config/QuickSetup.cs` — provider presets and one-model quick setup, preserving advanced configuration.
- `STS2AIAgent/Llm/ModelCatalog.cs` — on-demand model discovery for quick setup and advanced model cards. Reads the draft endpoint and optional key, lists OpenAI-compatible model IDs and filters locally. Only picking a result edits the model.
- `STS2AIAgent/Ui/AgentOverlayHost.Setup.cs` — quick setup card and bounded, cancellable model verification; the per-model test badges (updated in place when the form has unsaved edits).
- `STS2AIAgent/Multiplayer/CompanionPlaySettings.cs` — live play configuration allowlist; preserves instance-local settings.
- `STS2AIAgent/Game/NativeCoopLoadGuard.cs` — intercepts unsafe native loading of identified local co-op saves.
- `STS2AIAgent/Game/TurboController.cs` — the game's own Fast Mode (`PrefsSave.FastMode`) while the AI plays: `Engage`/`Release`/`CapForMultiplayer`/`RecoverAtStartup` (game thread), a Harmony prefix+finalizer on `PrefsSaveManager.SavePrefs` (`STS2AIAgent.turbo-prefs-guard`) so a boosted value never reaches `prefs.save`, and `/health.turbo`. Never calls the game's save itself; release only restores when the value is still ours. Decisions in `Agent/TurboPolicy.cs`.
- `STS2AIAgent/ModEntry.cs` — `[ModInitializer]`. Order: LocSource → GameThread → GameEventService → HttpServer → AgentRuntime → `ReflectedGameMembers.ProbeAtStartup` → overlay (skipped on the companion or headless). Shutdown runs on ProcessExit/DomainUnload.
- `STS2AIAgent/Ui/AgentOverlayHost.cs` — overlay chrome and lifecycle: CanvasLayer install and retry until `NGame.Instance`, header, hotkey poll (ignored while a text box has focus), the 800 ms `OnProcessFrame` tick, `ToggleVisible`, `RebuildInPlace` (keeps tab, visibility, position and message drafts), `WarnOnce`.
- `STS2AIAgent/Ui/AgentOverlayHost.SettingsSave.cs` — committing the settings form: save, add/remove endpoint and model, the dirty flag, the settings notice line.
- `STS2AIAgent/Ui/AgentOverlayHost.JevSettings.cs` — the settings page's fast-judgment section: provider picker with logos, address, format, key remembered per provider, model with the preset's alternatives, get-key/docs links, threshold, timeout and the connection test.
- `STS2AIAgent/Ui/AgentOverlayHost.FormHelpers.cs` — shared form helpers (`Labeled`, combo selection, `FillModelCombo`, `MatchById`) and the editor records.
- `STS2AIAgent/Ui/OverlayPlacement.cs` — window size for the viewport, title-bar drag, on-screen clamp, edge tab, saved position.
- `STS2AIAgent/Ui/OverlayOverflowSentinel.cs` — logs `[STS2AIAgent.Wide]` when a visible control asks for more width than the panel.
- `STS2AIAgent/Ui/OverlayHotkey.cs` — hotkey setting → Godot `Key` (F1-F12 or a key name; numbers rejected), and which keys count as typing.
- `STS2AIAgent/Ui/RichLog.cs` — rich-text log fed a list of BBCode entries: untouched when unchanged, appended when grown, redrawn otherwise; follows the newest entry only when the reader is already at that edge.
- `STS2AIAgent/Ui/RichLogDiff.cs` — Godot-free None/Append/Replace decision behind `RichLog`.
- `STS2AIAgent/Ui/BbText.cs` — Godot-free BBCode escaping (`[lb]`/`[rb]`) and colour spans.
- `STS2AIAgent/Ui/SettingsInput.cs` — Godot-free, locale-independent parsing of the Jev threshold and optional minimum decision interval.
- `STS2AIAgent/Ui/AgentOverlayHost.Tabs.cs` — `_pages`, `BuildPages`, `ShowTab` (flushes dirty settings when leaving Settings), tab row.
- `STS2AIAgent/Ui/AgentOverlayHost.Pages.cs` — Play and co-op page bodies plus the `RefreshDynamic` pass, split into guarded sections (`RefreshHeader`, `RefreshSoloSection`, `RefreshCoopSection`, `RefreshSettingsLive`, `RefreshConnectSection`, then mode controls and the Jev reading).
- `STS2AIAgent/Ui/AgentOverlayHost.Session.cs` — the session card both play modes show: session and run spend, the decision log (`RefreshDecisionPage`), and the counter reset and diagnostics buttons with their confirmation line.
- `STS2AIAgent/Ui/AgentOverlayHost.ChatCard.cs` — conversation card, `RefreshChatLog` (draws the recorded turns, then the in-flight `AgentRuntime.LiveThought` partial when the reasoning switch is on), `ChatTailLimit = 80`.
- `STS2AIAgent/Ui/AgentOverlayHost.Settings.cs` — settings form: `BuildSettingsPage`, jump bar (shows only sections on the form), `RebuildSettingsForm`, `HarvestSettings` (the only reader of form fields, matching editors by id), model cards and the per-model Test button, the Jev section, advanced options, theme picker and repaint.
- `STS2AIAgent/Ui/AgentOverlayHost.Experience.cs` — the 「游玩体验」 card: game speed, forced moves, whole-turn plans, combat math, screenshots, on-screen hints, pause key, run journal. Saves on the spot (`PersistExperience`, clone + `SaveSettings`) like the theme; `HarvestSettings` clones persisted settings first, so a later form save keeps these.
- `STS2AIAgent/Ui/AgentOverlayHost.PlayControl.cs` — solo/co-op mode switch (`ChangePlayModeAsync`: pause first, then commit), companion Jev settings sync, invite/continue launch and their availability (`RefreshContinueAvailability`), and the single writer of the play/teammate buttons' enabled state (`RefreshModeControls`).
- `STS2AIAgent/Ui/UiFactory.cs` — every control and palette→StyleBox. `Label` does **not** wrap (reports its full text as min width); `Wrapped` does, with a 120 px floor. `Row` stretches its children, `TightRow` doesn't. Tabs carry their selected state as metadata so a theme repaint keeps it. Depth comes from fill: cards one step lighter than the window with a hairline, wells (fields, logs, tiles, help) one step darker; the accent is for the primary action, the selected tab's underline, focus and switches.
- `STS2AIAgent/Ui/UiFactory.Status.cs` — tones (`ToneStyle`, `SetTone`), pills, status dots, `Retone`, and the tinted `Callout`.
- `STS2AIAgent/Ui/UiFactory.Inputs.cs` — fields, check boxes, drop-downs, multi-line editors (one shared well style), and the theme swatch picker.
- `STS2AIAgent/Ui/OverlayGodotTheme.cs` — the Godot `Theme` on the overlay host: system UI font (regular and bold), scroll bars, drop-down lists, tooltips, caret and selection colours, and check boxes drawn as palette-coloured switches. Rebuilt on theme switch.
- `STS2AIAgent/Ui/HelpCard.cs` — a card with a "?" button in its title bar that opens a help panel under the title; closed by default, open state kept by key across page rebuilds. All usage notes in the overlay go here instead of into the page body.
- `STS2AIAgent/Ui/JevProviderIcons.cs` — decodes the provider logos embedded from `STS2AIAgent/Assets/jev/<preset id>.png` (48×48; origins in `Assets/jev/SOURCES.md`) for the fast-judgment provider picker; a missing logo means no icon, never an error.
- `STS2AIAgent/Ui/OverlayTheme.cs` — Godot-free palettes plus contrast math (test-enforced contrast floors).
- `STS2AIAgent/Ui/OverlaySwatch.cs` — theme preview tile.
- `STS2AIAgent/Ui/OverlayTabCatalog.cs` — tabs as data (`Play`, `Settings`).
- `STS2AIAgent/Ui/SegmentedSwitch.cs` — exclusive segment control (`SetSelected` without a callback, `Select` with one).
- `STS2AIAgent/Ui/PlayModeSwitchPolicy.cs` — pure gate `ShouldCommit(current, requested, pauseConfirmed)`.
- `STS2AIAgent/Ui/DecisionLogView.cs` — Godot-free decision line text (`RecentLimit = 50`); rows marked `jev_attempt` read "快速判断未提交，LLM 接手" so fallback is visible at a glance.
- `STS2AIAgent/Agent/PlanningSummary.cs` — JSON-aware trim of the compact state for the planner's prompt: glossary/deck/piles go first, combat facts last, always parseable, and an extreme frame degrades to a minimal skeleton (screen/turn/session + combat numbers), never `{}`.
- `STS2AIAgent/Config/AgentSettings.cs` — the settings model: endpoints, models, bindings, Jev, budgets, co-op, `ModelTests`, `RoleTests`. `EnsureValidShape` repairs without replacing. `TryResolvePlayModel` (play = conversation model), `TryResolveRoleModel`, `HasJevConfigured`.
- `STS2AIAgent/Config/SettingsStore.cs` — the only persistence path: atomic temp file + `File.Replace` with a `.bak`, corrupt-file recovery, `LastNotice`. `STS2_AGENT_SETTINGS_PATH` overrides the location.
- `STS2AIAgent/Config/SettingsClone.cs` — deep copy of **every** persisted field. A new setting must be added here too.
- `STS2AIAgent/Config/AgentSettings.Experience.cs` — the 2026-10-28 overhaul switches, all on by default: `TurboMode` (off/fast/instant), `TurboRestoreFastMode` (the player's game speed while ours is applied; instance-local), `AutopilotEnabled`, `TurnPlansEnabled`, `CombatMathEnabled`, `VisionMode` (off/on_demand/every_step), `HudMode` (off/minimal/full), `SpectatorHighlightMs` (optional bounded pre-play HUD dwell, instance-local), `PauseHotkey`, `RunJournalEnabled`, `PlayerPreferences` (opt-in static-prefix playstyle notes), and their normalisation. The play switches and preferences also travel to the teammate through `CompanionPlaySettings`.
- `STS2AIAgent/Config/PlayStylePresetPolicy.cs` — pure 3-tier one-click play style presets (`economy` / `balanced` / `push`), applied without touching endpoints, models or keys.
- `STS2AIAgent/Config/SettingsBinding.cs` — blocks deleting an endpoint or model that a role still uses.
- `STS2AIAgent/Config/FirstRunSetup.cs` — first-run and invite gate verdict from the play **role** record (`missing`/`failed`/`filled_unverified`/`verified`).
- `STS2AIAgent/Config/ModelRoleProbe.cs` — role records (conversation/play/vision), `Fingerprint` (url+model+key SHA-256), `Current`, `Upsert`, `InvalidateMismatched`, error `Classify`.
- `STS2AIAgent/Config/SessionBudgetLimits.cs` — budget input parsing and reset gating.
- `STS2AIAgent/Config/InstanceRole.cs` — host vs companion identity (from the environment).
- `STS2AIAgent/Config/ThinkingIntensity.cs` — thinking-level parsing and mapping.
- `STS2AIAgent/Localization/Loc.cs` — `Loc.T`, the language switch, the `LanguageChanged` event.
- `STS2AIAgent/Localization/LocSource.cs` — resolves the player's language (settings file first, then the game's manager).
- `STS2AIAgent/Localization/Loc.Strings.Ui.cs` / `STS2AIAgent/Localization/Loc.Strings.Runtime.cs` / `STS2AIAgent/Localization/Loc.Strings.Facing.cs` / `STS2AIAgent/Localization/Loc.Strings.Game.cs` / `STS2AIAgent/Localization/Loc.Strings.Support.cs` / `STS2AIAgent/Localization/Loc.Strings.Overhaul.cs` — the zh→en tables, split by area (`Overhaul` holds the 2026-10 experience overhaul's copy: turbo, autopilot, plans, combat math, cost meters, HUD, run report).
- `STS2AIAgent/Vision/ScreenshotService.cs` — JPEG readback of the game viewport; the Godot capture host hides/restores the overlay and waits for `RenderingServer.FramePostDraw`, not `SceneTree.ProcessFrame` (which still shows the old frame). The capture gate and deadline policy are in `ScreenshotCapturePolicy`.

### Flows
- **Install → tick:** `Install` → `TryBuildOrRetry` → `Build` (`UiFactory.UseTheme` **before** the first control) → pages → `ShowTab` → the 800 ms tick (`RefreshDynamic`, screen label via `GameStateService.CurrentScreenName()`, never a full state build). `AgentRuntime.Changed` → `GameThread.InvokeAsync(RefreshDynamic)`.
- **Save settings:** `SaveSettingsFromUi` → `HarvestSettings` (clone + read editors) → `ModelRoleProbe.InvalidateMismatched` → `AgentRuntime.SaveSettings` → `RebuildSettingsForm`. The rebuild **destroys every editor and label**, so set any status text *after* the rebuild.
- **Model test:** the card's Test runs `AgentRuntime.TestModelAsync` (ping plus a real `act` tool probe). It writes `ModelTests` (the badge) **and** the role records of every role resolving to that model (`RoleTests`, which the invite gate, teammate resume and first-run read). The footer "test connection" runs `TestConfiguredRolesAsync` (ping only, writes role records only).
- **Mode switch:** `ChangePlayModeAsync` pauses the active loop or companion and waits for confirmation. It commits `OverlayPlayMode` only if the pause was confirmed and never auto-starts the other mode.

### Traps
- Post-await UI writes: wrap them in `GameThread.InvokeAsync`. That call throws `InvalidOperationException` during shutdown races, so catch it.
- Any label that can hold a sentence or a path must use `UiFactory.Wrapped`, not `Label`, including a deletion error that starts empty and later becomes long. Three horizontally adjacent metric tiles also clip an expanding Token value; put that metric on its own full-width row. `Wrapped` has a 120 px floor, so a row with two `Wrapped` labels plus two drop-downs (the chat options row, measured 457 px on 2026-09-24) overflows by itself: one label/control pair per row. After a layout change, read the `[STS2AIAgent.Wide]` line in the game log (`offenders=0` per tab). Clipping at the 440 px panel has been re-found in live passes.
- `_settingsDirty` is set only by `WatchLine/WatchCheck/WatchCombo`. Toggles that save immediately (theme, language, companion choice, dual-layer) bypass it on purpose.
- A new setting touches `AgentSettings`, `SettingsClone`, `HarvestSettings` and `EnsureValidShape`.

## 4. In-game agent: loop, runtime, dual-layer, persistence

### Files — AgentLoop (one decision turn; owns no lifecycle)
- `STS2AIAgent/Agent/AgentLoop.cs` — `ChatAsync`, `PlayOnceAsync` (check state → `WaitUntilActionableAsync(20 s)` → Jev or LLM), `CompleteWithToolsAsync` (bounded tool rounds, `MaxToolRounds = 8`), `ExecuteActAsync`, `ExecuteReadToolAsync`. At its 1,000-line budget: new turn seams go into their own partials.
- `STS2AIAgent/Agent/AgentLoop.Decision.cs` — `TryDecideWithJevAsync` (budget pre-check → snapshot → decide → execute) and `PlayWithModelAsync` (prompt assembly; **the prompt cache order is load-bearing**: stable prefix first, live state last).
- `STS2AIAgent/Agent/AgentLoop.Sandpit.cs` — execute one native-playable Frantic Escape before model dispatch at a lethal local Sandpit countdown.
- `STS2AIAgent/Agent/SandpitSafetyPolicy.cs` — pure compact-state emergency policy and action rejection; the live snapshot is rechecked before dispatch.
- `STS2AIAgent/Agent/NonCombatOnlyPolicy.cs` — parses compact state or a decision snapshot for the opt-in combat ownership boundary; malformed input fails closed before any action can reach combat.
- `STS2AIAgent/Agent/AgentLoop.Arguments.cs` — pure tool-argument parsers.
- `STS2AIAgent/Agent/ToolTimeout.cs` — the shared `timeout_seconds` argument reader (finite, invariant-culture, clamped 1–120).
- `STS2AIAgent/Agent/AgentLoop.Probes.cs` — `CreateClient` (per-request timeout from live settings), run-id and planning-state probes.
- `STS2AIAgent/Agent/AgentLoop.RoleProbes.cs` — the footer "test connection": `TestConnectionAsync`, `TestConfiguredRolesAsync` (one ping per configured role → role test records), `CopyForRole`. Not part of a play turn.

### Files — AgentRuntime (singleton; one partial per concern)
- `STS2AIAgent/Agent/AgentRuntime.cs` — `_gate` (state lock), `_turnGate` (semaphore: turn, chat, step and teammate reply are mutually exclusive), `StartAutoPlay`/`StopAutoPlay`, `AutoPlayLoopAsync` (the turn body), `TryCompanionImmediateAsync` (companion follows the host's map vote, confirms FTUE modals), dual-launch core, `ClassifyStop`.
- `STS2AIAgent/Agent/AgentRuntime.Chat.cs` — idle chat turns, including budget accounting and graceful non-combat-only yields when combat begins before dispatch.
- `STS2AIAgent/Agent/AgentRuntime.PlayControl.cs` — `PauseForModeSwitchAsync` (bounded 30 s pause confirmation).
- `STS2AIAgent/Agent/AutopilotPolicy.cs` — pure forced-move rules (W2): FTUE/confirm-only modal (reuses `CompanionPlayPolicy.DecideBlockingModal`), game over continue, combat with nothing playable/usable → `end_turn` (never when `end_turn_will_kill_player`), single map path, reward collect-all / gold-relic claim, single event/rest/capstone/chest option, last non-admin action standing. Never a trade-off (cards, shop, potions, multi-option, lobby, a dialog with cancel).
- `STS2AIAgent/Agent/AgentLoop.Autopilot.cs` — `TryAutopilotAsync` (in `PlayOnceAsync` after the Sandpit escape, before Jev; off with `autopilotEnabled`, yields to queued player guidance): runs the forced move through `ExecuteActAsync`, `RequestsSpent = 0`, `Source = "autopilot"`; a refused move's frame fingerprint goes to the model instead. `ReasonFor` holds the localized reasons.
- `STS2AIAgent/Agent/AgentLoop.Capabilities.cs` — the act-channel ladder and per-session provider learning (W7): `ActChannel` is streamed tools → tools → reply JSON; a turn whose act arrives cut short (or a silent stream) is re-sent one channel down (`Demote`, which adds `PlayPrompt.JsonActFallback` on reaching reply JSON), and after `StreamTruncationsBeforeDemotion` (2) truncations on a channel the route's act turns start below it and the verdict is persisted; chat turns keep their tools; `CanFillMissingIndex` skips the demotion when the frame leaves exactly one usable choice (`ActIndexValidator.ResolveUniqueIndex`).
- `STS2AIAgent/Agent/TurnPlanPolicy.cs` — pure whole-turn plan rules (W3): `Parse` (act fields + `then` ≤ 9, numeric strings, warnings), `Resolve` (card by `card_cid` → today's hand position; standing target; unique target filled), `Diverged` (pending choice / screen / turn / new cards / took damage / newly summoned or revived enemies `enemies_changed` / hostile intent shifts or damage scaling `intent_changed`), `FindCardIndex`, `TurnPlanStopReasons`. Shared vectors `mcp_server/tests/fixtures/turn_plan_vectors.json` keep the Python copy equal.
- `STS2AIAgent/Agent/AgentLoop.TurnPlan.cs` — `ContinuePlanAsync`: after the model's first act succeeds (`CompleteWithToolsAsync`, `planStateJson` from `PlayWithModelAsync`), runs `then` step by step through `ExecuteActAsync` with a fresh read, divergence check and player-guidance yield before each; stops on the first non-completed step, never retries; receipt = last step + `PlanSteps`/`PlanStopReason`/`TurnId`; `turnPlansEnabled=false` → first act only (`PlayInGameSingle` offers no `then`).
- `STS2AIAgent/Agent/PromptStateDiet.cs` — prompt-only projection of the compact state (W6): no map graph off MAP, solo `run.players` slimmed, `run.piles` dropped in combat, readiness trimmed to 10 keys, `card_value_note` moved to `PlayPrompt.PlaySystem`, null/empty hand-card keys and null top-level sections dropped. Never changes the API's compact view; bad input passes through.
- `STS2AIAgent/Agent/PlayStateSplit.cs` — prefix-cache state splitter (#234): hoists unchanging run inventory (`deck`, `relics`, `relic_ids`, `relic_descriptions`, `ascension_effects`) and cached per-`(run_id, screen, inventory)` baseline `glossary` out of the volatile user-state message into a deterministic `System` prefix message before `ContextCompaction`, keeping mid-fight combat keywords as a small dynamic delta.
- `STS2AIAgent/Agent/DecisionPacingGate.cs` — monotonic minimum-interval gate (`MinDecisionIntervalSeconds`, default off) between consecutive primary play-model requests (#234); measures elapsed time from the previous primary dispatch, refreshes state after waiting, respects cancellation, and never delays zero-request `Autopilot` moves or `TurnPlan` `then` follow-ups.
- `STS2AIAgent/Agent/TurboPolicy.cs` — pure game-speed rules (`TurboLevel`, `Decide`: off / multiplayer cap at Fast / never slow a faster player; `ShouldRestore` only when the value is still ours; `Format`/`Parse` for the persisted marker).
- `STS2AIAgent/Agent/VisionPolicy.cs` — pure screenshot rule (`off` / `on_demand` default / `every_step`; on demand = unknown screen, last turn failed or took no action, ≥2 unsettled in a row).
- `STS2AIAgent/Agent/StallHintPolicy.cs` — pure: which second status line a long stage earns (main-menu idle, waiting for the player, slow model, game not responding).
- `STS2AIAgent/Agent/AgentRuntime.Turbo.cs` — game speed while the AI plays: `EngageTurboAsync` (start of `AutoPlayLoopAsync`), `ReleaseTurboAsync` (its outer `finally`, own 5 s deadline, not the ended token), `ScheduleTurboRecovery` (mod start: repairs a boost a crashed session left), and the persisted marker `TurboRestoreFastMode`.
- `STS2AIAgent/Agent/AgentRuntime.ModeControl.cs` — solo/co-op mutual exclusion: `TryBeginPlayModeSwitch`/`EndPlayModeSwitch`, start gates.
- `STS2AIAgent/Agent/AgentRuntime.Accounting.cs` — `AccountTurn`, `RecordTurnReceipt`, `ApplyPlayResult`, bounded numeric context diagnostics, the chat history buffer, Jev panel readings, `DescribeActResult`.
- `STS2AIAgent/Agent/AgentRuntime.Session.cs` — run-scoped session: `ObserveSessionStateSnapshot` (only a fresh **raw** game-thread frame may switch or clear the session), `FlushSessionIfDirty`, `RecordDecision`.
- `STS2AIAgent/Agent/AgentRuntime.Status.cs` — status line: `SetStatus`, `SetPlayPhase` (phase plus elapsed seconds), `SetRequestingModelStatus` (also drops the previous request's streamed reasoning).
- `STS2AIAgent/Agent/AgentRuntime.PlayInstructions.cs` — messages sent during solo auto-play become bounded, one-shot, run-scoped guidance for the next decision.
- `STS2AIAgent/Agent/LiveThoughtBuffer.cs` — the reasoning a model is still producing, streamed so the conversation can show it before the turn completes. Display-only (never persisted, never replayed); the player's "show reasoning" switch gates storage, and `Reset` is what stops a completed turn from drawing a second thought bubble.
- `STS2AIAgent/Agent/AgentRuntime.Jev.cs` — `StrategyStore`, `StrategyPlanner` wiring, `BuildJevDecider` (re-resolved from live settings every turn), `TestJevConnectionAsync`.
- `STS2AIAgent/Agent/AgentRuntime.Team.cs` — AI teammate chat and status (`SendTeamMessageAsync`, `ReplyToTeammateAsync`, live status throttle).
- `STS2AIAgent/Agent/AgentRuntime.ModelTest.cs` — `TestModelAsync`, `ModelTestFor`, `IsModelVerified` (fingerprint match); compiled directly in the offline runtime harness.
- `STS2AIAgent/Agent/AgentRuntime.CompanionSettings.cs` — authenticated play/Jev settings pause/apply/resume and companion start/pause control; compiled directly in the offline runtime harness. Explicit pause intent wins over settings auto-resume.
- `STS2AIAgent/Agent/AgentRuntime.CompanionLifetime.cs` — game-dependent host-process watcher; stops and quits an orphan companion.

### Files — policies and pure logic (offline-tested; must stay free of Godot/game types)
- `STS2AIAgent/Agent/AutoPlayRecovery.cs` — the turn driver (`RunAsync`: turn gate → turn → commit/receipt → `Observe` → backoff or stop) and the retry/no-progress policy. Waits on the **player** (companion map vote) or an intentionally disabled combat never run the 150 s stuck clock.
- `STS2AIAgent/Agent/AutoPlaySession.cs` — one loop task: `TryStart`, `RequestPause`, `Phase` (`running`/`stopping`/`paused`).
- `STS2AIAgent/Agent/NoProgressPolicy.cs` — limits (`WaitingForGameLimit = 150 s`, `UnsettledLimit`, repeat limit) and the state `Fingerprint`.
- `STS2AIAgent/Agent/StopKindPolicy.cs` — stop message → `budget`/`run_end`/`config`/`network`/`failed`.
- `STS2AIAgent/Agent/SessionBudgetGuard.cs` — token and request caps; `CheckBudget(extraRequests, extraTokens)` runs before every dispatch.
- `STS2AIAgent/Agent/CurrentRunBoundary.cs` — leaving the run, or a new run identity → `AutoPlayStoppedException(RunEnd)`.
- `STS2AIAgent/Agent/AgentTurnCanceledException.cs` — cancellation that carries the partial turn receipt.
- `STS2AIAgent/Agent/ContextCompaction.cs` — fixed-size memory of at most six recent decisions, independent of prior usage.
- `STS2AIAgent/Agent/ContextBudget.cs` — pure per-request local estimate, protected-message/history trimming and numeric diagnostics; checks configured window, output reserve, safety margin, schemas, tool exchanges and images.
- `STS2AIAgent/Agent/PlayPrompt.cs` — system prompts (play, chat, teammate), guidance slices, reply-language rule, JSON act fallback. The play prompt names the actual in-game tool set; the loop injects a fresh state and current-screen guidance before each model decision.
- `STS2AIAgent/Agent/PlaybookSections.cs` — screen → embedded playbook slice (≤2400 chars; mirrors `mcp_server/src/sts2_mcp/scene_guidance.py`).
- `STS2AIAgent/Agent/PlanningSummary.cs` — JSON-aware trim of the compact state for the planner's prompt: glossary/deck/piles go first, combat facts last, and the result is always parseable (a character cut used to produce invalid JSON, which left plan scope empty).
- `STS2AIAgent/Agent/PlayPhases.cs` — the five status phases.
- `STS2AIAgent/Agent/PlayIntent.cs` — the explicit phrases that let a chat message play one move.
- `STS2AIAgent/Agent/ProactiveChatPolicy.cs` — opt-in teammate small talk (bounded count and interval).
- `STS2AIAgent/Agent/CompletionErrors.cs` — empty-completion and reasoning-budget diagnostics.
- `STS2AIAgent/Agent/AgentErrorEnvelope.cs` — in-process action failure → the same error envelope HTTP would send.
- `STS2AIAgent/Agent/ActIndexValidator.cs` — rejects a stale index before acting (409 plus valid indices; `OptionPaths`), and `IsUnsettled`.
- `STS2AIAgent/Agent/ActJsonParser.cs` — parses the no-tools JSON act fallback.
- `STS2AIAgent/Agent/AgentTools.cs` — tool schemas for `ReadOnly`, `Play` (last = `act`), `Chat`, vision, and the MCP subset. In-game play omits state readers and offers metadata lookups for decision-critical gaps; external MCP retains its read tools.
- `STS2AIAgent/Agent/IGameBridge.cs` — the seam interface plus `AgentTurnResult`/`ChatTurn` records (test fakes implement it).
- `STS2AIAgent/Agent/GameBridge.cs` — the implementation: every call is a bounded, token-carrying `GameThread` post. `ActAsync` → `GameActionService.ExecuteAsync`, compact or raw state reads, `WaitUntilActionableAsync` (5 s per probe), game-data lookups, screenshots.
- `STS2AIAgent/Agent/IScreenshotCaptureHost.cs` — the game-side half of a screenshot: overlay visibility, hide/restore, one bounded wait for a frame the renderer actually drew, and the JPEG read-back. Implemented by `ScreenshotService`'s Godot host, faked by the offline tests.
- `STS2AIAgent/Agent/ScreenshotCapturePolicy.cs` — sequences a screenshot *after `GameBridge` acquires the shared lease off the game thread*: remember visibility → hide → wait for two drawn frames → read back → restore in a `finally`. `GameBridge` releases the lease afterward, including on a canceled/failed post; no stale frame is returned after a timeout.
- `STS2AIAgent/Agent/StateViews.cs` — run summary and state diff (mirrors `mcp_server/src/sts2_mcp/state_views.py`).
- `STS2AIAgent/Agent/GameDataFilter.cs` — scene-aware field projections for game data (mirrors `mcp_server/src/sts2_mcp/game_data.py`).
- `STS2AIAgent/Agent/GameDataExportSchema.cs` — field inventory of `/data/{collection}` (two-way test against the export code).
- `STS2AIAgent/Agent/DecisionContext.cs` — reads `client_context.decision_reason` from `POST /action`.
- `STS2AIAgent/Agent/DecisionLog.cs` — bounded, redacted accepted-decision log (`/decisions`). Dual-layer rows carry the per-turn Jev trace (`option_ids`, `probabilities`, `danger`, `strategy_updated_at`); an LLM fallback after a failed Jev attempt is marked `jev_attempt`.
- `STS2AIAgent/Agent/PlayerLabels.cs` — the words the overlay shows for API screen, action and decision-source identifiers (display only; the API and the model keep the identifiers).
- `STS2AIAgent/Agent/PlayerFacingSession.cs` — the player-facing session summary the overlay renders (headline, next step, waiting-for-player).
- `STS2AIAgent/Agent/DiagnosticExport.cs` — "export diagnostics" text, numeric context estimates and available provider usage (no prompt bodies), and `Redact` (masks keys and bearer tokens).
- `STS2AIAgent/Agent/McpProcessLauncher.cs` — optional launch of the Python MCP sidecar.
- `STS2AIAgent/Agent/DualLaunchOutcome.cs` — typed result of a co-op launch attempt.
- `STS2AIAgent/Agent/DualLaunchBlockReason.cs` — why a launch may not start (solo mode, autoplay running, genuine concurrency) before the gate is claimed, so `TryLaunchDualInstanceAsync` can record `Rejected` with a readable reason instead of returning the silent "pending" a solo-mode invite used to hang on.

### Files — dual-layer (Jev) and per-run persistence
- `STS2AIAgent/Agent/IActionDecider.cs` — the execution-decider seam.
- `STS2AIAgent/Agent/JevExecutionDecider.cs` — asks the Jev fast model to pick one enumerated option, forwards a bounded planner goal plus strategy scope and aligns option hints to live criterion IDs; low confidence or failure falls back to the LLM.
- `STS2AIAgent/Agent/JevOptionEnumerator.cs` — turns the current `/state` into concrete Jev options (action + params), reads frame scope and re-keys type-level planner hints onto concrete option IDs. **Its index paths must match `ActIndexValidator.OptionPaths` and the handlers.** Reward cards expand into one option per card plus an explicit skip.
- `STS2AIAgent/Agent/ExecutionDecision.cs` — Jev decision record (choice, confidence, probabilities, danger score, latency).
- `STS2AIAgent/Agent/StrategyPlanner.cs` — background LLM strategy refresh (context switch, low-confidence streak, every N moves); requests a short macro goal and option-kind hints, and records the source screen/round. Budget-reserved, cancelable, version-guarded.
- `STS2AIAgent/Agent/StrategyStore.cs` — the current play strategy (immutable snapshots).
- `STS2AIAgent/Agent/PlayStrategy.cs` — backward-compatible strategy record: existing instructions plus bounded macro goal, source screen/round and kind-level hints. `PlayStrategyUpdate` is the one partial-update merge (omitted fields keep their values, empty update rejected) shared by `POST /strategy` and native MCP `update_play_strategy`; a new externally writable field goes there, not into either writer.
- `STS2AIAgent/Agent/PlannerBriefingProjection.cs` — the run-scoped briefing shared by HTTP and both MCP `get_planner_briefing` surfaces.
- `STS2AIAgent/Agent/PlaySessionStore.cs` — per-run session files under `sessions/`: atomic writes with a last-good backup, run-identity validation, legacy migration, safe delete. Normalize/redact every persisted strategy text field, including newly added goals and source screen, before writing.
- `STS2AIAgent/Agent/PlaySessionRecord.cs` — persisted shape (chat, decisions, strategy; redacted).
- `STS2AIAgent/Agent/PlaySessionMemory.cs` — bounded recent-decision memory for the active run.
- `STS2AIAgent/Llm/IJevClient.cs` / `STS2AIAgent/Llm/JevClient.cs` / `STS2AIAgent/Llm/JevTypes.cs` — TypeSafe Jev HTTP client (pooled connection, URL validation, a 429 retried at most once within the turn budget, each attempt billed separately, credentials redacted from errors).
- `STS2AIAgent/Llm/JevEndpoint.cs` — Godot-free fast-judgment address rules and the provider preset table (URL, format, models, docs/key links): a service root still gets `/v1/systemone` appended; an address ending in `/systemone` or `/decisions`, or a Cloudflare `/ai/run/` URL, is used as written; an unfilled `{placeholder}` is a configuration error.
- `STS2AIAgent/Llm/JevProtocol.cs` — the two fast-judgment wire formats: `systemone` (sent as is; Cloudflare's `{result, success, errors}` wrapper unwrapped) and `openai_decisions` (named question/answer lists, `predicate` ↔ `noul`), both read back into the System One `JevResponse`.

### Flows
- **Turn:** `StartAutoPlay` → `AutoPlaySession.TryStart(AutoPlayLoopAsync)` → `AutoPlayRecovery.RunAsync` takes `_turnGate` → snapshot (bounded game-thread read) → `CurrentRunBoundary.Check` → session observe → `TryCompanionImmediateAsync` → `AgentLoop.PlayOnceAsync` → (dual-layer on and no pending instruction) `TryDecideWithJevAsync`, otherwise `PlayWithModelAsync` → `CompleteWithToolsAsync` → model calls `act` → `ExecuteActAsync` → `ActIndexValidator` against a fresh decision snapshot → `GameBridge.ActAsync` → `GameActionService.ExecuteAsync` → `AgentTurnResult` → commit (budget `Observe`, `ApplyPlayResult`, `RecordTurnReceipt`, decision log and session) → `Observe` (stop or backoff) → `afterTurn` (proactive chat, same gate). While the model request is in flight, `LlmRequest.OnReasoningDelta` → `AgentRuntime.ReportReasoningDelta` fills `LiveThoughtBuffer` (only when the player's switch is on), the overlay's 800 ms tick draws it, and the turn's own `finally` plus `AppendTurnTraces` clear it — so the streamed bubble yields to the recorded one and never outlives the turn.
- **Pause:** `StopAutoPlay` → `RequestPause` cancels the CTS → every dispatch boundary and game-thread post observes it → the interrupted receipt is committed → `Phase = paused`.
- **Context:** before each `CompleteWithToolsAsync` play/chat dispatch and transport compatibility retry, `ContextBudget` estimates messages, schemas, images, output reserve and margin; it removes only explicitly tagged historical messages, preserves live facts and complete tool/reasoning exchanges, and refuses if required material still exceeds the estimate. Only actual dispatch acknowledges pending guidance and advances the receipt. Diagnostics retain the latest 40 numeric snapshots and session peak; provider usage remains separate and may be unknown. Estimates are not a tokenizer or an overflow guarantee. Independent planner, vision-caption, Jev and role-probe requests do not use this guard.
- **Chat:** `SendChatCoreAsync`. While auto-play runs, a message becomes a queued play instruction. Otherwise: budget check → `_turnGate` → `AgentLoop.ChatAsync` (read-only tools unless `PlayIntent` matches).
- **Stops:** budget → `budget`; left the run or a new run → `run_end`; 401/403 → `config`; 3 consecutive failures, repeats, unsettled streaks or a 150 s game-driven wait → `failed`, with a visible reason.
- **Jev turn** (dual-layer on for this mode, Jev configured, no queued play instruction): decision snapshot → `JevOptionEnumerator.Enumerate` (≤255 options; card plays first; ids like `play_card:0->1`, `choose_map_node:2`, `resolve_rewards:skip`) → `JevExecutionDecider` → `/v1/systemone` (a 429 is retried at most once within the turn deadline; each attempt is billed) → confidence below the threshold (default 0.35), an unknown id or an error → empty receipt → **LLM fallback** (`PlayWithModelAsync`). An executed act returns early; a rejected act also falls back (the cost is doubled work, not a stall).
- **Planner:** `ObserveStrategyContext` → `ShouldRefresh` (context key `runId|screen|act` changed, 3 low-confidence turns in a row, or every 10 turns) → background `Task.Run` (one in flight) → reserves one request under `_turnGate` → `StrategyStore.TryUpdate(expectedRevision)`. A plan has a macro goal, original instructions and option-*kind* hints. On each Jev request `AlignHints` maps hints to current concrete IDs, drops stale ones and marks cross-encounter scope. Pause, run change and settings change cancel or supersede a refresh.
- **Session across runs:** a fresh raw frame (`/state`, `/action`, `/strategy`, the turn snapshot) → `ObserveSessionStateSnapshot` → at a new run: flush the old run, `Load(newRunId)`, restore chat, `PlaySessionMemory` and strategy. Continue game re-adopts a retired run id. A late decision for a retired run is appended to *that* run's file and never to the live session. Files: `sessions/<runId>.json` (reserved or overlong seeds are hashed, prefixed `@`), `.tmp` → `File.Replace` → `.bak`, corrupt files are kept as `.corrupt-<stamp>`, `run_unknown` is never persisted, and every string is redacted.

### Traps
- **Jev option availability.** `JevOptionEnumerator` must drop items the executor rejects. `locked`
  is checked for everything, plus per-action flags in `AvailabilityFlags` (`claim_reward→claimable`,
  `choose_rest_option→enabled`, `choose_timeline_epoch→actionable`, `buy_*→affordable/stocked`),
  potions→`usable`/`discard`, cards→`playable`. `ActIndexValidator` accepts any in-list index, so a new
  indexed action without its flag lets Jev pick an option that 409s *after* the Jev request was paid for.
- Session persistence currently runs inside the game-thread read at a run boundary (one frame hitch
  per boundary, not per frame). If it grows, move the flush and load off the game thread.

## 5. Game state (`/state`, `agent_view`, `/data`)

### Files
- `STS2AIAgent/Game/GameStateService.cs` — base partial: `BuildStatePayload` (about 19 guarded builders in a fixed order), `ResolveScreen`/`ResolveNonModalScreen`, `CurrentScreenName` (cheap), `EnumerateAvailableActions` (**the** action surface), `BuildAvailableActionNames(out descriptors)`, `BuildDecisionSnapshotPayload`, `GetLocalPlayer`, `FindDescendants<T>`, shared helpers.
- `STS2AIAgent/Game/GameStateService.FaultIsolation.cs` — per-section fault isolation wrapper (`GuardStateSection`) for `BuildStatePayload`: catches unexpected sub-builder exceptions, logs deduplicated warnings, and records faults in `SectionFaults` (surfaced in `/health.compatibility.state_builder_faults`).
- `STS2AIAgent/Game/StateSectionFaultTracker.cs` — pure bounded tracker behind `GameStateService.SectionFaults` (deduplicated log throttling, active/recovered state, and `/health` snapshots).
- `STS2AIAgent/Game/GameStateService.Predicates.cs` — every `Can*` gate and action-level `Is*` helper.
- `STS2AIAgent/Game/GameApiCompatibility.cs` — cached public API bindings for Steam stable and public beta. Resolves optional Fool resources (`MelodyCmd.Has*Melody` on v0.115+ / `Played*ThisTurn` on v0.113–v0.114) and run modes, native merchant actions and reward transitions, `Hook.ModifyHpLost` (10-arg with `DamagePreviewTiming` on v0.115+ / 9-arg legacy), and the loaded values of moved combat enum members.
- `STS2AIAgent/Game/GameStateService.Combat.cs` — the `CombatActionGate` (evaluated once per build; 200 ms stability sampler), hand cards (`playable`, `valid_target_indices`), target index helpers, intents. The hand snapshot marks a `Shoot` card unavailable when its owner has no ready arrow. Explicit plays still use the native action checks. The Fool's melody-card count reads finished plays for the current player and turn. The legacy arrow break flag is optional since v0.114.0.
- `STS2AIAgent/Game/GameStateService.Probe.cs` — cheap reads for the auto-play hot paths: `ProbeActionable()` (combat gate + action names + readiness, no payload; what `GameBridge`'s actionable wait calls every frame) and `BuildTurnProbe()` (screen / phase / run id / in-combat / act for `AutoPlayLoopAsync`). Same sources and order as `BuildStatePayload`; pinned by `ActionabilityProbeContractTests`.
- `STS2AIAgent/Game/GameStateService.CombatMath.cs` — combat arithmetic for compact view v13: `TryGetCombatCardId` (`NetCombatCardDb`, stable per combat → `hand[].cid`), `FormatCardType` (→ `type`), per-target damage previews (`UpdateDynamicVarPreview` against each enemy on a cloned var set; hits from `CalculatedHits`/`HitCount`/`Repeat`/a literal two-hit list, unknown → null), multi-instance block via `CalculatedBlockGains` (v0.115 `HarmonicShield`), `combat.threat` (incoming / block needed / hp after / lethal, `kill_options`, `max_block`) via `CombatMathPolicy`; cached only within one process frame + combat identity + complete combat payload (HP, intent, targets, values included); unknown hit counts and random/self-target totals are omitted rather than guessed; off with `combatMathEnabled`.
- `STS2AIAgent/Game/CombatMathPolicy.cs` — pure threat summary, per-cell after-block/kill, knapsack kill options and max block (estimates: ignore draw and mid-turn buffs).
- `STS2AIAgent/Game/GameStateService.CombatRisks.cs` — `end_turn_will_kill_player` and related flags from Doom, Poison, Constrict, Magic Bomb and Sandpit. In a solo standard fight, a single lightning passive that can kill the last enemy through native damage checks takes precedence over Doom.
- `STS2AIAgent/Game/GameStateService.Rooms.cs` — event, rest, crystal sphere, game over, chest and capstone payloads.
- `STS2AIAgent/Game/GameStateService.Rewards.cs` — reward, card reward, bundle and deck-selection payloads, plus the `GetRewardButtons`/`GetProceedButton` helpers.
- `STS2AIAgent/Game/GameStateService.Shop.cs` — shop payload and the merchant entry helpers.
- `STS2AIAgent/Game/GameStateService.Potions.cs` — potion usability, targeting and `PotionRequiresTarget`.
- `STS2AIAgent/Game/GameStateService.Run.cs` — run, deck and potions payloads.
- `STS2AIAgent/Game/GameStateService.Map.cs` — map payload plus `GetAvailableMapNodes` and `IsMapNodeClickable` (the game's own travelability rule).
- `STS2AIAgent/Game/GameStateService.Menus.cs` — session phase, main menu, character select, lobby and timeline payloads.
- `STS2AIAgent/Game/GameStateService.AgentView.cs` — the compact `agent_view` rewrite (`AgentViewVersion`), one `BuildAgent<Screen>Payload` per screen. MCP `get_game_state` returns this view by default.
- `STS2AIAgent/Game/GameStateService.Payloads.cs` — every payload record. A new state field goes here first, then into `docs/api.md`.
- `STS2AIAgent/Game/CombatPowerPayload.cs` — combat-scoped payloads shared with offline serialization tests: `CombatPowerPayload` (`amount` is the native stack value, nullable `display_amount` preserves the native UI counter without inferring a remaining value) and `CombatArrowPayload` (the Fool's arrow slots, v0.113.0).
- `STS2AIAgent/Game/StateBuildTiming.cs` — slow-build ring buffer (100 ms threshold), reported in `/health`.
- `STS2AIAgent/Game/GameDataExportService.cs` — `/data/{cards,relics,monsters,potions,events,powers,characters}`. Monster `damage_values`/`block_values` are always null (there are no static numbers; live damage is in `combat.enemies[].intents`), so projections omit them.
- `STS2AIAgent/Game/CardUpgradePreviewPolicy.cs` — distinguishes a fully upgraded card (`null`) from a failed metadata preview (`status: unavailable`) without leaking exception details. The exporter upgrades a detached copy through the native signature supported by the loaded game.
- `STS2AIAgent/Game/EventOptionLocalization.cs` — null-safe event option text formatting.
- `STS2AIAgent/Game/ProgressSaveVerification.cs` — compares the on-disk progress save for `game_over.save_verified`.

### Index spaces (payload list ⇄ handler; both sides call the same helper)
| Action | Index refers to | Shared helper |
|---|---|---|
| `play_card` `card_index` | `combat.hand[]` (all cards, including unplayable) | local player's `Hand.Cards` |
| `play_card`/potion `target_index` (enemy) | `combat.enemies[]` (includes dead) | `GetTargetableEnemyIndices` / `ResolveEnemyTarget` |
| `target_index` (player/ally) | `combat.players[]` (slot order) | `GetTargetablePlayerIndices` / `ResolvePlayerTarget` |
| `use_potion` / `discard_potion` | `run.potions[]` | local player's `PotionSlots` |
| `choose_map_node` | `map.available_nodes[]` | `GetAvailableMapNodes` |
| `claim_reward` / `resolve_rewards` | `reward.rewards[]` | `GetRewardButtons` |
| `choose_reward_card` / `skip_reward_cards` | `reward.card_options[]` / `reward.alternatives[]` | `GetCardRewardOptions` / `GetCardRewardAlternativeButtons` |
| `select_deck_card` | `selection.cards[]` (the card grid's whole list, off-screen cards included) | `GetDeckSelectionCards` (`GetDeckSelectionOptions` stays the availability probe) |
| `choose_rest_option` (+MEND target) | `rest.options[]` (+ `run.players[]`) | `GetRestOptionTargetIndices` |
| `choose_event_option` | `event.options[]` (locked options included; a finished event has PROCEED at 0) | `eventModel.CurrentOptions` |
| `buy_card` / `buy_relic` / `buy_potion` | `shop.cards[]` / `relics[]` / `potions[]` | `GetMerchant*Entries` |
| `buy_blitz_entry` | `shop.blitz_entries[]` | `GetMerchantBlitzEntries` |
| `choose_capstone_option` | `capstone.options[]` | `GetCapstoneButtons` |

### Traps
- **Stale Godot caches.** `NMapPoint.IsEnabled` is refreshed only on point state changes, never when
  travel is toggled. Gate on the live screen flags (`IsMapNodeClickable`). Suspect the same pattern
  for any other `IsEnabled`/`Visible` cache.
- **State vs predicate drift.** A field a client acts on should come from the action's own
  predicate. Known exception: `reward.can_proceed` reports the reward screen's button, while
  `proceed` is never offered there; use `collect_rewards_and_proceed`.
- **Re-derived state drifts** between the state build and execution (for example, alive-player
  count for `AnyPlayer` potions). The executor must re-validate, and fail visibly rather than
  retarget.
- Verify game types in `extraction/decompiled/` (grep) before trusting them.

## 6. Game actions (`POST /action`)

### Files
- `STS2AIAgent/Game/GameActionService.cs` — **the dispatch table** (`ExecuteAsync` switch: the only thing kept in the base file), `ActionExecutionGate` lease, shared wait helpers.
- `STS2AIAgent/Game/GameActionService.Combat.cs` — `play_card`, `end_turn`, `use_potion`/`discard_potion` (+ `ResolvePotionTarget`), in-combat card selection, `TryCancelRunningPlayerAction`.
- `STS2AIAgent/Game/GameActionService.CardGrid.cs` — `select_deck_card` on a card the grid has not drawn: scrolls it into view (mouse wheel, then scroll controls), else a hidden holder or the screen's click handler, else 409 `card_not_reachable` (#218).
- `STS2AIAgent/Game/GameActionService.Rewards.cs` — `claim_reward`, `resolve_rewards` / `collect_rewards_and_proceed` (stops at a card choice unless given an explicit `option_index`), `choose_reward_card`, `skip_reward_cards` (optional `option_index` into unfiltered alternatives, otherwise first enabled), bundles, deck selection.
- `STS2AIAgent/Game/GameActionService.Rooms.cs` — events, rest site, chest and treasure relics, crystal sphere, capstone screens, `proceed`.
- `STS2AIAgent/Game/GameActionService.Shop.cs` — open/close the shop, buy card/relic/potion, card removal.
- `STS2AIAgent/Game/GameActionService.Run.cs` — `choose_map_node` (single-player `ForceClick`; co-op `OnMapPointSelectedLocally` plus vote wait), deck view, game over / `continue_game_over`.
- `STS2AIAgent/Game/GameActionService.Menus.cs` — main menu, FTUE and modal confirm/dismiss, settings and abandon flows.
- `STS2AIAgent/Game/GameActionService.Embark.cs` — new run: character select (standard/blitz/dread/custom via `open_character_select`'s `mode`), ascension, embark, continue run. Dread rotation settles when its button is selected and the lobby marks an actual character as rotating.
- `STS2AIAgent/Game/GameActionService.Timeline.cs` — timeline epochs, overlays and unlock confirm, split out of Embark on 2026-11-13.
- `STS2AIAgent/Game/GameActionService.Coop.cs` — multiplayer lobby host/join/load, local four-player host for the companion, ready and start.
- `STS2AIAgent/Game/ActionExecutionGate.cs` — process-wide single-action lease (`action_in_flight` 409 on overlap; released on throw or cancel).
- `STS2AIAgent/Game/GameThread.cs` — the game thread's SynchronizationContext: `InvokeAsync` overloads (see §2), `WaitForNextFrameAsync` (bounded at 50 ms when frames stop).
- `STS2AIAgent/Game/GameTaskWaitPolicy.cs` — bounded waiting on game `Task`s (`GameTaskBounding`).
- `STS2AIAgent/Game/BackgroundTaskOutcome.cs` — outcome of an observed background game task.
- `STS2AIAgent/Game/MenuTransitionPolicy.cs` — main-menu transition settle rules.
- `STS2AIAgent/Game/RewardChoicePolicy.cs` — which reward is auto-claimable versus a real decision (cards are never auto-picked).
- `STS2AIAgent/Game/RewardSkipScope.cs` — scope of a reward skip.
- `STS2AIAgent/Game/CardPlayCounterPolicy.cs` — confirms that a card play actually happened (play counters).
- `STS2AIAgent/Game/PartyInventoryReader.cs` — reads one part of a player's inventory for `run.players[]`: null on a failed read, throttled warning.
- `STS2AIAgent/Game/CombatTurnReadinessPolicy.cs` — when the player's combat turn is ready for input.
- `STS2AIAgent/Game/CrystalSphereSettlePolicy.cs` — crystal sphere reveal settle rule.
- `STS2AIAgent/Game/CardGridCandidatePolicy.cs` — recovers a card grid's whole card list from its on-screen window and picks the scroll direction and click handler for an off-screen card (#218).
- `STS2AIAgent/Game/CardGridSelectionPolicy.cs` — card-grid selection counts and confirmation eligibility, including the nonempty deck-enchantment minimum.
- `STS2AIAgent/Game/FtueModalPolicy.cs` — first-time-user modals that block actions and how to clear them.
- `STS2AIAgent/Game/UnlockConfirmResolutionPolicy.cs` — unlock-confirm screen resolution.
- `STS2AIAgent/Game/ReflectedGameMembers.cs` — every private game member the mod reads by reflection, probed and logged at startup.
- `STS2AIAgent/Game/ReflectedMemberResolver.cs` / `STS2AIAgent/Game/ReflectionMemberAccessor.cs` — reflection lookup and cached accessors. The resolver also dispatches the public standard `FastHost` exactly once: prefer `(GameMode, bool)` with `isCustom=false`, then the legacy `(GameMode)` signature.

### Partial → actions
| Partial | Actions |
|---|---|
| Combat | `end_turn`, `play_card`, `use_potion`, `discard_potion` |
| Rewards | `resolve_rewards`, `collect_rewards_and_proceed`, `claim_reward`, `choose_reward_card`, `skip_reward_cards`, `select_deck_card`, `close_cards_view`, `confirm_selection` |
| Rooms | `proceed`, `open_chest`, `choose_treasure_relic`, `choose_event_option`, `crystal_set_tool`, `crystal_clear_cell`, `choose_capstone_option`, `choose_bundle`, `confirm_bundle`, `choose_rest_option` |
| Shop | `open_shop_inventory`, `close_shop_inventory`, `buy_card`, `buy_relic`, `buy_potion`, `remove_card_at_shop`, `buy_blitz_entry` |
| Run | `continue_run`, `abandon_run`, `save_and_quit`, `choose_map_node`, `return_to_main_menu`, `dismiss_game_over_wait`, `continue_game_over` |
| Menus | `switch_profile`, `confirm_modal`, `dismiss_modal`, `close_main_menu_submenu`, `run_console_command`*, `inject_event_churn`* (*debug-gated) |
| Embark | `open_character_select` (`mode`: standard/blitz/dread/custom), `select_character`, `embark`, `unready`, `increase_ascension`, `decrease_ascension` |
| Timeline | `open_timeline`, `choose_timeline_epoch`, `confirm_timeline_overlay`, `confirm_unlock` |
| Coop | `host_multiplayer_lobby`, `join_multiplayer_lobby`, `ready_multiplayer_lobby`, `disconnect_multiplayer_lobby`, `invite_ai_teammate`, `continue_ai_teammate` |

### Wait budgets (bounded; tighter than the game's own AutoSlay 10 s/30 s; don't widen casually)
Reward drain 20 s for the whole flow · single reward/card/deck step 10 s · `play_card` 12 s · potion 10 s ·
end-turn transition 5 s · map/proceed/chest/relic/event/rest/crystal/capstone/bundle 10 s · shop 10 s ·
return to main menu 15 s · game-over exit 30 s, summary ready 60 s · modal 2 s + 8 s FTUE-stuck retry ·
embark/character select 5–10 s (epoch, tutorial and profile switch 15 s).

### Reward flow (`DrainRewardFlowAsync`)
Loop until the deadline: advance an open modal → on `NCardRewardSelectionScreen` → `TryResolveCardRewardAsync`
(settle ≥24 frames; no explicit choice → **stop on purpose** with `reward.pending_card_choice = true` and a
"this is your decision" message; `-1` → click the first *enabled* alternative; index → press that card) → left the
rewards screen → done → claim the next claimable button (skips a potion with a full belt, and a skipped card set) →
proceed → empty-screen escape ladder.

### Handler shape (every `Execute<X>Async`)
Resolve the screen → `Can<X>` (409 `invalid_action`) → validate parameters (400 `invalid_request` /
409 `invalid_target`) → act on the game thread → **bounded** transition wait → `ActionResponsePayload`
`{status: completed|pending, stable, message, state}`. `pending` means the game accepted the action
but hasn't settled; the agent treats a run of these as a stall (`NoProgressPolicy.UnsettledLimit`).

### Traps (game facts worth knowing)
- `ForceClick()` = `OnRelease(); EmitSignal(Released)`. It bypasses the button's own guards, so never
  click a node whose usability you haven't proven from **live** state. A click is not evidence of an
  effect: `NMapPoint.OnRelease` ignores clicks while traveling, `NRewardButton` re-enables itself when a
  potion belt is full, and `NEndTurnButton.CallReleaseLogic` no-ops when the turn can't end. Every
  handler must verify its own transition.
- In co-op, choices go through the game's synchronizers (`ActionQueueSynchronizer.RequestEnqueue`,
  `*Synchronizer.ChooseLocalOption`, `OnMapPointSelectedLocally`), not UI clicks. Shop purchases go
  through `MerchantSynchronizer.PurchaseLocalEntry` (v0.113.0 renamed the old wrapper to warn that
  calling the unsynchronized path diverges multiplayer).
- **Run-lobby screens (v0.113.0).** `NCharacterSelectScreen`, `NBlitzScreen`, `NDreadScreen` and
  `NCustomRunScreen` are structural clones (lobby + character buttons + ConfirmButton/UnreadyButton).
  `GameStateService.GetRunLobbyScreen`/`GetRunLobby` resolve any of them; `NDailyRunScreen` stays out
  (no public Lobby). They all resolve to `CHARACTER_SELECT`; `character_select.mode` says which one.
  `NDreadScreen` adds an extra rotating-streak `NCharacterSelectButton` that stays uninitialized
  (`Character == null`) in multiplayer / before the rotating pick resolves —
  `GetCharacterSelectButtons` filters `Character != null` so every enumerated index is selectable.
- Predicate and executor must filter the same way (for example, the card-reward alternatives
  `[Skip, Reroll]` are sorted by position; filter `IsEnabled` on both sides).
- `NEventRoom.Proceed()` dereferences `NMapScreen.Instance` synchronously, so guard it (503 retryable).
- FTUE modals: `NFtue.CloseFtue` is protected, so the escape is `NModalContainer.Clear()` via
  `GameStateService.TryCloseOpenFtue`. `NCombatRulesFtue` has several pages.
- `ActiveScreenContext.GetCurrentScreen()` precedence decides what every `Can*` sees: feedback → modal →
  inspect → logo → main menu/submenu → capstone → map → overlay stack → rooms.
- `Player.PotionSlots` is fixed-length with null entries; `NMapScreen` holds exactly one `NMapPoint` per coord.
- Private game members are only accessed through `ReflectedGameMembers` (lookups never throw; a miss
  shows as `degraded` in `/health`).

## 7. HTTP server, native MCP, LLM client, co-op

### Files
- `STS2AIAgent/Server/HttpServer.cs` — the loopback API host: HTTP.sys first, a socket fallback on Windows error 6, and `IsListening` for the features that need it. The port increments when busy unless `STS2_API_PORT` pins it (`STS2_API_ALLOW_FALLBACK`).
- `STS2AIAgent/Server/LoopbackListener.cs` — listener binding and port-fallback rules.
- `STS2AIAgent/Server/HttpRequestContext.cs` — the transport-neutral request/response contract every route reads, plus the HTTP.sys adapter.
- `STS2AIAgent/Server/LocalSocketHttpServer.cs` — the loopback socket fallback used when HTTP.sys refuses to create its request queue (Windows error 6): one request per connection, capped headers and body, chunked streaming for SSE.
- `STS2AIAgent/Server/LocalRequestGuard.cs` — Host/Origin rules that keep web pages (cross-site POST, DNS rebinding) away from the REST routes; `Router` applies it to every request.
- `STS2AIAgent/Server/Router.cs` — every route (`/health`, `/state`, `/actions/available`, `/decision-snapshot`, `/action`, `/data/*`, `/decisions`, `/strategy`, `/planner-briefing`, `/session/control`, `/teammate/control`, `/companion/*`, `/screenshot`, `/mcp`), the error envelope, and `ModVersion` (one of the five version files).
- `STS2AIAgent/Server/ApiException.cs` — typed API error (status, code, details, retryable).
- `STS2AIAgent/Server/JsonHelper.cs` — shared JSON options and writing.
- `STS2AIAgent/Server/HealthRoleData.cs` — role, play and companion fields reported by `/health`.
- `STS2AIAgent/Server/CompanionPortFile.cs` — the companion writes its port so the host can find it.
- `STS2AIAgent/Server/NativeMcpServer.cs` — Streamable-HTTP MCP endpoint (JSON-RPC, sessions); initialize uses external-client instructions rather than the in-game tool directory. Off by default, except for the companion process launched for external takeover.
- `STS2AIAgent/Server/NativeMcpServer.TurnPlan.cs` — native MCP opt-in `then` orchestration: shared `TurnPlanPolicy`, 9-step cap, 30 s cancellation budget, combat-only follow-ups through `ActOnceAsync`; strips intermediate per-step `state` copies when `raw_state=false` and exposes one deduplicated `final_state`; pending and unknown are terminal.
- `STS2AIAgent/Server/NativeMcpServer.Tools.cs` — `ExecuteToolAsync`: native tool implementations, kept in parity with Python `server.py`.
- `STS2AIAgent/Server/McpStateSlimmer.cs` — stateless compact intra-frame slimming (`McpStateSlimmer`) and bounded session-scoped static deduplication (`McpSessionDedup`: unchanged `run.deck` / `relic_descriptions` / `ascension_effects`, delta `glossary`, `card_value_note`, and repeated `decide()` `scene_guidance`; `get_game_state(full_state=true)` refreshes; mirrors `mcp_server/src/sts2_mcp/state_diet.py`).
- `STS2AIAgent/Server/GameEventService.cs` — SSE event production (polls state on the game thread, diffs, emits typed events).
- `STS2AIAgent/Server/EventPollingCoordinator.cs` — polling cadence and fallback.
- `STS2AIAgent/Server/EventPollingCadence.cs` — adaptive SSE poll delay, wired through `GameEventService`'s digest signature and the coordinator's optional interval callback: 120 ms, one step slower (250/500/1000) after every 8 unchanged polls, reset on new subscriber or accepted decision; polling reads have a 5 s game-thread deadline.
- `STS2AIAgent/Server/EventStreamSubscribers.cs` / `STS2AIAgent/Server/GameEventSubscriberHub.cs` — SSE subscriber registry and fan-out.
- `STS2AIAgent/Server/EventChurnPolicy.cs` / `STS2AIAgent/Server/ConsecutiveRepeatSuppressor.cs` — suppress event churn and repeated events.
- `STS2AIAgent/Llm/OpenAiCompatibleClient.cs` — chat completions with tools, reasoning content, ping, and the tool-calling probe (`ProbeToolCallingAsync`). A successful streamed body is read incrementally: the SSE/JSON decision is made on the first non-blank line, complete lines go to `SseCompletionAccumulator`, and each reasoning delta is reported through `LlmRequest.OnReasoningDelta` while the reply is still arriving.
- `STS2AIAgent/Llm/SseCompletionAccumulator.cs` — the SSE state of one completion, fed one line at a time: delta/content/reasoning accumulation, whole-`message` tolerance, synthetic tool-call ids. `ParseSsePayload` is this accumulator fed in one pass, so a streamed read and a buffered read cannot disagree.
- `STS2AIAgent/Llm/LlmTypes.cs` — request and response DTOs, `ResolvedModel`, `LlmException`.
- `STS2AIAgent/Llm/MaxTokensField.cs` — `max_tokens` vs `max_completion_tokens` per provider.
- `STS2AIAgent/Llm/ThinkingRequestBuilder.cs` — provider-specific thinking/reasoning request fields.
- `STS2AIAgent/Multiplayer/LocalDualInstanceLauncher.cs` — launches the second game process as the companion (isolated profile, env vars, single-instance guard); on an explicit new root-menu invite/continue, closes and waits for its own old child before starting another.
- `STS2AIAgent/Multiplayer/CompanionRetirement.cs` — Godot-free setup/control visibility and bounded retirement sequencing using the launch gate; a failed or timed-out close never clears the child.
- `STS2AIAgent/Multiplayer/DualInstanceCoordinator.cs` — host side of local co-op: host the lobby, wait for the companion, start or continue the run.
- `STS2AIAgent/Multiplayer/CoopLaunchPolicy.cs` — whether an invite may launch, and whether the companion auto-plays (requires a verified play role).
- `STS2AIAgent/Multiplayer/CoopSavePrecheckPolicy.cs` / `STS2AIAgent/Multiplayer/CoopSaveProbe.cs` — whether a saved co-op run can be continued.
- `STS2AIAgent/Multiplayer/CompanionConnection.cs` — host → companion HTTP (token header `X-STS2-Companion-Session`) and the companion's native MCP URL built from its confirmed listener port.
- `STS2AIAgent/Multiplayer/CompanionHealth.cs` — companion liveness.
- `STS2AIAgent/Multiplayer/CompanionProfileBootstrap.cs` — seeds the companion's isolated settings and profile.
- `STS2AIAgent/Multiplayer/CompanionSettingsPatch.cs` — the Jev settings patch pushed to a running companion.
- `STS2AIAgent/Multiplayer/CompanionJevSnapshot.cs` — the companion's non-secret Jev readings shown on the host.
- `STS2AIAgent/Multiplayer/CompanionPlayPolicy.cs` — the companion's immediate decisions (follow the host's map vote, confirm FTUE modals, or wait).
- `STS2AIAgent/Multiplayer/CompanionActPolicy.cs` — which actions the companion may take by itself.
- `STS2AIAgent/Multiplayer/TeamConversation.cs` / `STS2AIAgent/Multiplayer/TeamIntent.cs` / `STS2AIAgent/Multiplayer/TeamQuickCommands.cs` — host ↔ teammate chat, structured intent parsing, and one-click tactical command presets targeting the first standing hittable enemy.
- `STS2AIAgent/Multiplayer/TeammateStatus.cs` — the teammate's live status shown on the host.
- `STS2AIAgent/Multiplayer/CompanionHostWatch.cs` — the companion's host watchdog. The launcher passes `STS2_AGENT_HOST_PID`, and the companion (`AgentRuntime.WatchHostAsync`) quits once the host exits, crashes or is force-killed, so an invisible AI teammate never keeps playing and spending. The host also sends `CloseMainWindow` on a normal shutdown (`LocalDualInstanceLauncher.TryCloseCompanion`).

### Flows
- **HTTP:** `HttpServer` listen loop → `Router.HandleAsync` (every route in one try/catch/finally, so a bad request never kills the listener) → `GameThread.InvokeAsync(...)` → envelope `{ok, request_id, data | error{code,message,retryable,details}}`. `/action` binds the decision to the pre-action `run_id`, and session observation happens on that same game-thread read.
- **SSE:** `GameEventService` polls state on the game thread, diffs it, and publishes typed events. Each `/events/stream` subscription is disposed via `using` when the client disconnects.
- **LLM request:** `OpenAiCompatibleClient.CompleteAsync` → stream by default, and a streamed body is read
  as it arrives: `LooksLikeSse` decides per first non-blank line (so gateway keep-alive comments are fine,
  and a provider that ignores `stream: true` is buffered and parsed as JSON), complete lines feed
  `SseCompletionAccumulator`, and every reasoning delta is handed to `LlmRequest.OnReasoningDelta` before
  the reply finishes. A 400/415/422 while streaming → one non-stream retry (deliberate trade-off). Tool
  calls tolerate numeric ids, object `arguments` and missing ids (an id is synthesized, never dropped).
  The assistant tool-call turn echoes the provider's `reasoning_content` (DeepSeek and Kimi thinking modes
  return 400 without it; nothing is sent to providers that never returned it).
- **Co-op invite:** overlay `LaunchDualAsync` → runtime's dual-launch gate and `CoopLaunchPolicy` (verified play role → the companion auto-plays) → on an explicit root-menu invite/continue, `CompanionRetirement` closes the previously launched child and waits for its exit under the launcher's gate; root menu is rechecked before opening the lobby or loading. `LocalDualInstanceLauncher.LaunchCompanionAsync` starts the isolated child (role, port, token, host PID, autoplay), then waits for `/health` from its expected PID (90 s). A failed close stops the attempt; an active session may reconnect a live unconnected child without retiring it. UI/state reads never retire a child. Host HTTP uses `X-STS2-Companion-Session`. An externally controlled child remains paused, enables native MCP for that process only, and the host overlay displays the verified child's `/mcp` address; external `decide`/`act` do not use `/teammate/control`.

### Provider quirks the client handles
| Provider | Handling |
|---|---|
| DeepSeek / Kimi (thinking) | `reasoning_content` is streamed to the thought view as it arrives (`LlmRequest.OnReasoningDelta`) and echoed on tool-call turns |
| OpenRouter / gateways | leading SSE comments (`: OPENROUTER PROCESSING`) accepted |
| Ollama / LM Studio / local | empty API key allowed; object `arguments` and missing tool-call ids tolerated |
| Providers rejecting `max_tokens` / thinking fields | `MaxTokensField` and `ThinkingRequestBuilder` choose per provider |
| Any 4xx during streaming | one non-stream retry, then the error surfaces with its HTTP status |

## 8. Python MCP sidecar (`mcp_server/`)

- `mcp_server/src/sts2_mcp/client.py` — sync `urllib` transport. Reads retry (`max_retries=2`); `POST /action` is **never** replayed (`outcome_unknown` plus one reconciliation). Timeouts: read 10 s, action 75 s (the mod's longest wait is 60 s). SSE `iter_events`/`wait_for_event`. Non-action read transport errors keep their raw exception types (pinned by `test_action_replay_safety.py`). Line budget 700.
- `mcp_server/src/sts2_mcp/envelope.py` — `Sts2ApiError`; `parse` is lenient (reads), `parse_strict` is strict (`POST /action`).
- `mcp_server/src/sts2_mcp/client_actions.py` — one wrapper per mod action → `execute_action(name, **fields)`.
- `mcp_server/src/sts2_mcp/server.py` — FastMCP registration and profiles (`guided` default, `layered`, `full`; debug tools only with `STS2_ENABLE_DEBUG_ACTIONS=1`), `act`, `wait_until_actionable`.
- `mcp_server/src/sts2_mcp/action_results.py` — post-action result shaping (`compact_action_result`, index details, reconciliation semantics).
- `mcp_server/src/sts2_mcp/payloads.py` — typed parsing of `/actions/available` and `/decisions`.
- `mcp_server/src/sts2_mcp/decision.py` — the `decide` tool via `/decision-snapshot` (404 fallback to `/state` + `/actions/available`).
- `mcp_server/src/sts2_mcp/state_views.py` — `run_summary`, `diff_state` (mirrors `StateViews.cs`).
- `mcp_server/src/sts2_mcp/game_data.py` — `/data` cache, scene detection, field projection (mirrors `GameDataFilter.cs`).
- `mcp_server/src/sts2_mcp/scene_guidance.py` — strategy and playbook slices (mirrors `PlaybookSections.cs`).
- `mcp_server/src/sts2_mcp/play_tools.py` — Python MCP `act` orchestration over the existing HTTP action seam; resolves optional `card_cid`, checks fresh state before combat-only `then` steps using `turn_plan.py`, stops on pending/unknown/refusal without replay; plain calls retain their old path.
- `mcp_server/src/sts2_mcp/turn_plan.py` — Python port of `TurnPlanPolicy.cs` (`parse`/`resolve`/`diverged`/`find_card_index`, `STOP_*`); pinned to the C# copy by the shared `tests/fixtures/turn_plan_vectors.json` (`tests/test_turn_plan_vectors.py`).
- `mcp_server/src/sts2_mcp/legacy_tools.py` — per-action tools for the `full` profile.
- `mcp_server/src/sts2_mcp/handoff.py` — planner, combat and event handoff packets (`layered`+).
- `mcp_server/src/sts2_mcp/knowledge.py` — on-disk knowledge base (`agent_knowledge/`, `STS2_AGENT_KNOWLEDGE_DIR`).
- `mcp_server/src/sts2_mcp/file_locks.py` — re-entrant cross-instance/cross-process root lock and atomic text writes used by `knowledge.py`.
- `mcp_server/src/sts2_mcp/network_server.py` — HTTP transport (uvicorn); defaults are env-backed (`STS2_API_BASE_URL`).
- `mcp_server/src/sts2_mcp/__main__.py` — `python -m sts2_mcp` → stdio server.
- `mcp_server/src/sts2_mcp/__init__.py` — package marker.

Tools are **synchronous**; don't make them async. Wire keys stay spelled the way the mod spells them.

The shared gameplay contract in `skills/sts2-mcp-player/SKILL.md` starts an external client with
`decide` when it lacks fresh context, then reuses current `act.state`, plan `final_state` or wait `state`.
The sidecar prioritizes `outcome_unknown` over a generic `error` when classifying a plan stop.
Check both `plan.stop_reason` and each step status; on an unknown result, refresh before relying
on `final_state`, which may belong to an earlier completed step.
The in-game model instead uses its injected fresh frame and per-screen guidance. Both query static
metadata only for a decision-critical gap, keep current legality and numbers from live state, and
stop without blind replay on pending, rejected or unknown actions. Combat `then` plans contain at
most nine follow-ups and stop before unknown draw/choice outcomes.

## 9. Scripts, tests, gates

- **Build:** `scripts/build-mod.ps1` / `build-mod.sh` (dotnet build → headless Godot PCK with `mod_manifest.json` inside → copies dll/pck/`mod_id.json` to `<game>/mods`). **Close the game first** (the DLL is locked while it runs).
- **Cloud / headless dev:** `scripts/pack-game-assemblies.ps1` (packs `sts2.dll`/`GodotSharp.dll`/`0Harmony.dll` + optional `sts2.xml` & game metadata with SHA-256 manifest), `scripts/unpack-game-assemblies.sh` (verifies, unpacks primary or `--as-min` baseline, optional `--decompile`), `scripts/check-game-abi.ps1`/`.sh` (offline ECMA-335 ABI/reflection/capability auditor), `scripts/run_decision_benchmark_eval.py` (opt-in OpenAI evaluator & multi-model comparator), `scripts/setup-cloud-dev.sh` (L0 toolchain + optional `--with-ilspy`/`--with-godot`), `scripts/check-cloud-dev.sh` (3-layer report + CI-aligned offline/build checks), and `.devcontainer/`; guide in `docs/cloud-dev.md`.
- **Paths:** only `scripts/lib-sts2-paths.ps1` / `.sh` know the install layout (arg → env → detect → default). `lib-sts2.sh` holds the runtime helpers.
- **Run:** `start-game-session.ps1`/`.sh` (pins `STS2_API_PORT`, fails if the old listener doesn't release the port, `--clientId` for an isolated profile), `start-mcp-stdio.*`, `start-mcp-network.*` / `serve-sts2-network-mcp.ps1` (all honor `STS2_API_BASE_URL`).
- **Release:** `package-release.ps1` and `package-steam-workshop.ps1` run `test-release-compatibility.ps1` on the packaged DLL with two actual game versions before generating the ZIP or upload configuration. See also `check_release_package.py`, `check_release_metadata.py`, and static `preflight-release.ps1`.
- **Gates:** `python scripts/check_verification_gates.py` (api-facts, doc marks, docs tracked, links, script encoding — `.ps1` with non-ASCII needs a UTF-8 BOM, ps1/sh syntax, architecture facts, api schema, lockfile).
- **Live validation** (game running): `python scripts/run_sts2_validation.py <mod-load|state-summary|state-invariants|main-menu-active-run|…>`, `scripts/test-*.ps1|.sh`, and `scripts/test-in-game-autoplay.ps1` / `scripts/in_game_autoplay_probe.py` (isolated windowed/headless built-in `AgentRuntime` + Overlay/HUD end-to-end probe with zero-cost Mock OpenAI SSE or opt-in `--live-base-url`). These never count as offline evidence, and offline tests never count as live acceptance.

| Command | Covers |
|---|---|
| `dotnet build STS2AIAgent/STS2AIAgent.csproj -c Release` | mod compiles (0 warnings expected) |
| `dotnet run --project STS2AIAgent.Tests/STS2AIAgent.Tests.csproj -c Release` | 1,190+ offline tests: pure policies (compiled in), source contracts (Roslyn/text) for game-dependent files, this map's freshness. Tests are registered by hand in `STS2AIAgent.Tests/TestRunner.cs` |
| `cd mcp_server; uv run --locked python -m unittest discover -s tests` | 466 Python tests (stdlib unittest only, no pytest) |
| `python scripts/check_verification_gates.py` | static doc/code gates |
| `powershell -File scripts/preflight-release.ps1` | everything above plus packaging checks |

## 10. Where to change X

| Task | Start at | Also touch |
|---|---|---|
| New game action | `GameStateService.cs` `EnumerateAvailableActions` + `Can<X>` in `.Predicates.cs` | `Execute<X>Async` in `GameActionService.<Room>.cs`, dispatch arm in `GameActionService.cs`, payload + `docs/api.md`, agent view, native MCP + Python `client_actions.py`/`legacy_tools.py`, `ActIndexValidator.OptionPaths` + `JevOptionEnumerator` if indexed |
| New state field | `GameStateService.Payloads.cs` → `GameStateService.<Screen>.cs` | `GameStateService.AgentView.cs`, `docs/api.md` |
| Auto-play retry/stop behavior | `AutoPlayRecovery.cs`, `NoProgressPolicy.cs` | `AutoPlayRecoveryTests.cs` |
| Pause/start/mode switch | `AutoPlaySession.cs`, `AgentRuntime.PlayControl.cs`, `AgentRuntime.ModeControl.cs` | `Ui/AgentOverlayHost.PlayControl.cs` |
| Prompt / playbook | `PlayPrompt.cs`, `PlaybookSections.cs`, `skills/sts2-mcp-player/` (embedded resources) | `scene_guidance.py` |
| LLM provider compatibility | `Llm/OpenAiCompatibleClient.cs`, `MaxTokensField.cs`, `ThinkingRequestBuilder.cs` | `docs/model-compatibility-matrix.md` |
| Jev / planner | `JevExecutionDecider.cs`, `JevOptionEnumerator.cs`, `StrategyPlanner.cs`, `AgentRuntime.Jev.cs` | `Llm/JevClient.cs` |
| Session persistence | `AgentRuntime.Session.cs`, `PlaySessionStore.cs` | `PlaySessionRecord.cs` |
| New setting | `Config/AgentSettings.cs` | `SettingsClone.cs`, `HarvestSettings`, `EnsureValidShape` |
| Overlay control/page | `Ui/AgentOverlayHost.Pages.cs` / `.Settings.cs` | `Loc.Strings.Ui.cs`, layout contract tests |
| Co-op | `Multiplayer/DualInstanceCoordinator.cs`, `LocalDualInstanceLauncher.cs`, `CoopLaunchPolicy.cs` | `GameActionService.Coop.cs`, `AgentRuntime.cs` dual-launch core |
| HTTP route | `Server/Router.cs` | `docs/api.md`, `docs/openapi.json`, `mcp_server/src/sts2_mcp/client.py` |
| Version bump | the five files in AGENTS.md | `CHANGELOG.md`, `docs/api.md` version example, and `python scripts/api_schema.py` |

## 11. Known open items (not bugs to rediscover)

- Live acceptance still pending for: dual-window co-op with a real Jev service, and the mode-switch
  and companion Jev sync (see `CHANGELOG.md` Unreleased and `docs/live-validation-checklist.md`).
- `reward.can_proceed` describes the reward screen's button, not the `proceed` action (see §5).
- The per-model Test and the footer "test connection" both exist. The card test is the one the
  first-run guide names, and it now settles role records too.
- Known and deliberately not changed in the 2026-09-23 sweep (low frequency or design trade-offs):
  session file I/O runs inside the game-thread read at run boundaries (a one-frame hitch per boundary);
  `TryAdvanceRewardModalAsync` keeps waiting on a modal it can't advance until the 20 s drain budget
  ends (this also covers modals still animating in); a 400/415/422 on a streamed LLM request (except a recognized context-limit error) is retried
  once without streaming (one extra request on a permanent misconfiguration); non-action MCP reads keep
  raw transport exception types (pinned by `test_action_replay_safety.py`); `start-game-session.ps1
  -ExtraArguments` splits on whitespace (no quoted arguments).

### Companion startup and instance discovery

- `STS2AIAgent/Multiplayer/CompanionModStager.cs` — validate the loaded mod's complete artifact set and stage it atomically; preserve conflicting local installations.
- `STS2AIAgent/Multiplayer/CompanionDiscovery.cs` — bound every companion HTTP probe by one cancellation-aware deadline.
- `STS2AIAgent/Server/CompanionStartupFile.cs` — publish initialization, listener or failure state to the host-selected session path.
- `STS2AIAgent/Server/InstanceEndpointFile.cs` — publish and remove PID/role/port hints for local MCP discovery.
- `mcp_server/src/sts2_mcp/discovery.py` — validate local endpoint hints against /health and resolve a role or PID without guessing an ambiguous instance.

## 12. Experience overhaul (compact v13, released in v0.18.0)

The turn first uses the cheap actionable probe, then a fresh compact frame. Sandpit safety runs before Autopilot; queued player guidance yields to the model. The model can name a first `act` plus nine `then` steps. Each step checks fresh state, stable card identity, divergence and cancellation through the existing single-action lease. Only the first decision row carries the request cost. Unknown outcomes are terminal and never replayed. Live intent is display-only and does not enter saved prompts or logs.

- `STS2AIAgent/Config/ProviderCapability.cs` — fingerprint-scoped tool-argument verdicts (streamed `StreamToolArgs` from the probe or live; non-streamed `ToolArgs` learnt live only) and output-token field selection; cloned and invalidated with model verification.
- `STS2AIAgent/Llm/ToolProbeArgs.cs` — pure completeness validation for the one additional streamed card-action probe.
- `STS2AIAgent/Agent/LiveIntent.cs` — immutable fresh-frame action/card/target/reason snapshot and pure `HudModel` expiry/visibility rules.
- `STS2AIAgent/Agent/AgentRuntime.Intent.cs` — current display intent, spectator dwell intercept state (`InSpectatorDwell` / `InterceptAndPause`), plan preview and actionable long-stage hints.
- `STS2AIAgent/Game/HudAnchors.cs` — game-thread card/creature anchors, using verified public nodes; missing nodes produce no decoration.
- `STS2AIAgent/Ui/AgentHud.cs` — mouse-ignoring game-screen banner, card outline, target line and bounded reason.
- `STS2AIAgent/Ui/AgentOverlayHost.Hud.cs` — HUD CanvasLayer 120 lifecycle; the main overlay remains at 128. Capture hides both plus the edge tab and restores their prior visibility.
- `STS2AIAgent/Agent/RunSummary.cs` — pure GAME_OVER facts, source counts, bounded highlights and factual per-character digest (600 characters).
- `STS2AIAgent/Agent/RunJournalStore.cs` — atomic, redacted journal beside the settings file; at most 50 runs, deduplicated by run id.
- `STS2AIAgent/Agent/AgentRuntime.RunSummary.cs` — fresh GAME_OVER capture, run report, journal switch/clear and prompt digest cache; menu exits do not create a result.
- `STS2AIAgent/Ui/AgentOverlayHost.RunSummary.cs` — live report card, copy and journal-clear controls on the play page.
- `STS2AIAgent/Game/DeckStatsPolicy.cs` — pure deck type/cost/starter counts for card choices; unknown and X costs are not guessed.
- `STS2AIAgent/Game/MapRoutePolicy.cs` — bounded graph traversal for per-option room-count ranges and advisory score.
- `STS2AIAgent/Game/GameStateService.Strategy.cs` — screen-scoped compact deck statistics and route-advice projection.
- `STS2AIAgent/Agent/JevOptionEnumerator.Numbers.cs` — numeric option descriptions from the same frame's threat and damage previews.

Provider learning persists per `ModelRoleProbe.Fingerprint`, including after two live stream truncations. Model verification sends one additional streaming probe. `maxOutputTokens` defaults to 8192 (null/0 disables the cap) and is synchronized to the companion. HTTP `play_card` optionally carries `card_cid` together with `card_index`; the handler checks the live hand under the lease and refuses a stale identity without retargeting. Python forwards both fields. Co-op message progress uses the pure `TeamMessageProgress` in `Multiplayer/TeamConversation.cs`.

The report's request/token values describe the retained rows of that run; `counts_are_lower_bounds` marks a full decision window. Cache hit and observed time are explicitly labelled as session cache and time watched here. A completed run -> fresh GAME_OVER verification -> in-memory report -> optional journal write -> cached factual digest in the next play prompt.

| Change | Start here |
| --- | --- |
| Turbo / forced moves / whole-turn planning | `STS2AIAgent/Game/TurboController.cs`, `STS2AIAgent/Agent/AutopilotPolicy.cs`, `STS2AIAgent/Agent/TurnPlanPolicy.cs` |
| HUD and capture | `STS2AIAgent/Ui/AgentHud.cs`, `STS2AIAgent/Ui/AgentOverlayHost.Hud.cs`, `STS2AIAgent/Game/HudAnchors.cs` |
| Run report and factual journal | `STS2AIAgent/Agent/AgentRuntime.RunSummary.cs`, `STS2AIAgent/Agent/RunJournalStore.cs` |
| Prompt projection / capabilities | `STS2AIAgent/Agent/PromptStateDiet.cs`, `STS2AIAgent/Config/ProviderCapability.cs` |
