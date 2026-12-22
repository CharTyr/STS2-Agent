# Game State and Action Contracts

## Build state once, expose two views

[GameStateService.BuildStatePayload](../../../STS2AIAgent/Game/GameStateService.cs) is the raw state entry point. It reads the current `IScreenContext`, combat state, and run state, resolves a canonical `screen`, derives `available_actions`, and builds the screen-specific sections (`combat`, `run`, `map`, selection/reward/shop/modal/game-over sections, and multiplayer data). The returned `GameStatePayload` contains a `state_version`, nullable section payloads, and an `agent_view`.

`agent_view` is produced during the same build by `BuildAgentViewPayload`. It is the compact agent-facing projection with its own version, the same screen/run/session identity, compact combat/run data, and both `actions` and `available_actions` aliases. `GameBridge.GetCompactStateJsonAsync` serializes `state.agent_view ?? state`; `GetRawStateJsonAsync` serializes the complete payload. Preserve this relationship: adding a raw field that agents need usually also requires adding a deliberately compact representation, and the two views must describe the same snapshot.

Do not rebuild state in a caller by reaching into native managers. Use `BuildStatePayload` so all screen guards, local-player selection, and payload conventions remain centralized. If a new screen or modal is introduced, update its screen resolution, payload builder, availability predicates, and compact projection together.

The hand snapshot marks a `CardTag.Shoot` card as `playable: false` when its owner has no available arrow. Raw and compact views preserve the native `can_play_result` and target indexes. Keep the arrow check in the hand projection so an explicit `play_card` can still use a zero-arrow shot for its on-play effects when the game allows it.

A shooting replay spends an arrow each time. When only one arrow remains, use the opening shot's hit count for combat arithmetic. With multiple arrows and a replay, leave totals unknown because later shots can have different modifiers.

For Dread, the selected option is the native button's state. The lobby's character is the resolved character and its rotation flag confirms selection of the rotating option.

## Available actions are the legal action source

`EnumerateAvailableActions` is the single walk that decides what the executor would accept right now. `GET /state` reports its names as `available_actions` and `GET /actions/available` reports its descriptors (`requires_index`, `requires_target`, ...), so the two endpoints cannot disagree about what is offered. They used to be two hand-written implementations of that decision -- 301 and 609 lines consulting the same 50 `Can*` predicates to emit the same 55 names -- until [ADR 0001](../../../docs/adr/0001-single-action-surface.md) collapsed them, with a live replay across all twelve baseline screens confirming nothing changed. `ActionSurface.*` keeps it that way: neither surface may name an action or consult a predicate of its own.

Agent and MCP callers must select an action from the latest `available_actions` and recompute indexes from that same state. This is encoded in [AgentTools](../../../STS2AIAgent/Agent/AgentTools.cs), [AgentLoop.ExecuteActAsync](../../../STS2AIAgent/Agent/AgentLoop.cs), and the native/Python `act` implementations. A screen name alone is not permission to act; stale or guessed action names must be rejected.

When adding an action, make the whole path explicit:

1. Add the name, its `CanX` condition and its descriptor to `EnumerateAvailableActions` -- one place, and both endpoints follow. `ActionDescriptor` contains only `name`, `requires_index`, `requires_target`, `requires_coordinates` and `requires_tool`; anything else belongs in the action request schema and handler validation.
3. Add the normalized action name to the `GameActionService.ExecuteAsync` switch.
4. Implement an `ExecuteXxxAsync` method that checks current availability first, validates request fields next, invokes native controls, waits for a stable condition, and returns `ActionResponsePayload` with a fresh `GameStatePayload`.
5. Add or update the compact/raw payload only when the action needs state that is not already represented.
6. Register meaningful deterministic coverage in [TestRunner](../../../STS2AIAgent.Tests/TestRunner.cs) and, when the public tool surface changes, align `AgentTools`, `NativeMcpServer`, and Python `server.py`.

The source-level [UnlockScreenContractTests](../../../STS2AIAgent.Tests/UnlockScreenContractTests.cs) is an example of protecting both action names and screen-specific availability. It is better to assert the observable contract than to duplicate private implementation details in a new test.

## Action-handler shape

[GameActionService.ExecutePlayCardAsync](../../../STS2AIAgent/Game/GameActionService.cs) is the representative handler:

```text
check CanPlayAnyCard for the current screen/state
  -> require card_index
  -> resolve local player and hand
  -> validate card_index against the current hand
  -> validate supported target type and target_index
  -> call card.TryManualPlay(target)
  -> wait for a bounded transition
  -> return action/status/stable/message/fresh state
```

The ordering matters. Availability errors should not be reported as malformed parameters; missing fields should not cause a native lookup; and indexes must be checked against the current collection before indexing it. `TryManualPlay` and similar native methods are the final game-rule gate, so a false result becomes an action failure rather than a fabricated success.

Handlers are invoked inside the Router/GameBridge game-thread boundary described in [architecture.md](architecture.md). They should use `GameThread.WaitForNextFrameAsync` and native calls directly from that context, without adding another `GameThread.InvokeAsync` around the whole handler.

One mutating action runs at a time. `ExecuteAsync` takes the process-wide lease from `ActionExecutionGate` (`STS2AIAgent/Game/ActionExecutionGate.cs`) before dispatching and releases it in `finally` after the handler's task completes, so the lease covers every transition wait; a concurrent caller is refused with 409 `action_in_flight` (retryable) instead of being queued, because a queued caller would act on the snapshot it read before the first action started. The gate sits at `ExecuteAsync` rather than at any single transport because that is the only place `POST /action`, the in-game agent, the native MCP `act` tool and the teammate coordinator converge. Do not add a second guard at a call site, and never await the lease: a lease that blocks the game thread deadlocks the transition it is waiting for.

## Error categories

Use the existing [ApiException](../../../STS2AIAgent/Server/ApiException.cs) fields and categories. The current action code demonstrates these mappings:

| Situation | HTTP | Code | Retryable | Local example |
| --- | ---: | --- | :---: | --- |
| Action is not currently legal or not supported | 409 | `invalid_action` | no | `CanPlayAnyCard` is false; `TryManualPlay` returns false; unsupported target type |
| Ordinary request shape is invalid | 400 | `invalid_request` | no | `play_card` without `card_index`; missing required option/coordinate |
| Required action target is missing, or index/target is invalid for current state | 409 | `invalid_target` | no | missing `target_index` for a targeted card; card, enemy, player, option, or reward index out of range |
| Native state needed to perform an otherwise legal action is missing | 503 | `state_unavailable` | usually yes | local player, hand, combat room, or button cannot be resolved |
| Another mutating action still owns the one-action lease | 409 | `action_in_flight` | yes | `ActionExecutionGate` refusal in `ExecuteAsync` while a `play_card` transition is still waiting |
| Companion requests an actor it does not own | 403 | `forbidden_actor` | no | `CompanionActPolicy` rejection in `ExecuteAsync` |

`retryable: true` is a statement about safe recovery after state availability changes, not a generic flag for every failure. Include action/screen/index details in `Details` when they help a caller diagnose a stale snapshot, but keep secrets and arbitrary native object dumps out of the response. Router serializes `details` and `retryable` consistently through `WriteErrorAsync`.

## Transition and response semantics

Actions that span frames need finite waiting logic, using a `DateTime.UtcNow` deadline or equivalent explicit timeout. Existing code uses both `WaitFor*TransitionAsync` helpers and inline deadline/frame loops, for example `ExecuteChooseCapstoneOptionAsync` and bundle handlers. Existing examples include five seconds for end-turn, twelve seconds for card play, ten seconds for many screen/button transitions, and twenty seconds for some save/reward flows. The exact timeout should reflect the operation, but it must be finite and visible at the call site.

`ActionResponsePayload` has four required user-facing fields plus state: `action`, `status`, `stable`, `message`, and `state`. A stable transition returns `status = "completed"`, `stable = true`, and a fresh state. If the native action was accepted but the post-action condition did not settle before the deadline, return `status = "pending"`, `stable = false`, a truthful transition message, and the freshest available state. Do not claim completion because the click or method call returned.

`GameBridge.ActAsync` preserves `action`, `status`, `stable`, and `message` while replacing `state` with the compact `agent_view` when available. The Python client may reconcile an uncertain HTTP response with a fresh `/state`; this behavior is covered by [test_action_replay_safety.py](../../../mcp_server/tests/test_action_replay_safety.py). Never blindly replay a side-effecting action after a response-read timeout when a state reconciliation is possible.

## Waiting and frame safety

[GameThread.WaitForNextFrameAsync](../../../STS2AIAgent/Game/GameThread.cs) bounds a missing `ProcessFrame` signal at 50 ms, which keeps outer action deadlines effective when the window is occluded. It is a frame primitive, not proof that a transition happened. A transition waiter should:

- capture the relevant pre-action identity or count when necessary;
- await frames while checking a concrete screen/button/state predicate;
- stop at a finite deadline;
- return the best honest settled/pending result; and
- preserve the game-thread context after each await.

`WaitForNextFrameAsync` is not a deadline for a *task* the game hands back. A handler that calls a native async method (`CloseToMenu`, `JoinToHost`, `CellClicked`, `NEventRoom.Proceed`, `OnTryPurchaseWrapper`, `StartHost`, a console command task, `ChooseLocalOption`, or a FastHost reflection result) must route that task through `GameActionService.WaitForGameTaskAsync` instead of awaiting it bare. The helper returns the task when it finished before the deadline and `null` when the deadline passed while it was still running; a task that already finished is always reported as finished, even when the `Task.WhenAny` delay won the race, so the call sites can never dereference a null completed task. Classify the result with `GameTaskWaitOutcome` (`Completed` / `TimedOut` / `Failed`): a timeout hands the task to `ObserveBackgroundTask` and reports `pending` with `GameTaskWaitPolicy.DescribeTimeout`, and a faulted task becomes the established `409 invalid_action`. `GameTaskBoundingContractTests` scans the whole file for an `await <expr>;` shape and fails any handler that reintroduces an unbounded wait; the two fire-and-forget observers and the `WaitForTaskResultAsync` wrapper are the only intended exemptions.

The existing card-play fallback illustrates the recovery pattern: after a twelve-second wait, it attempts bounded cancellation/recheck cycles and still returns `pending` if the state is not stable. Copy that shape only when the operation is safe to probe; do not add broad cancellation that could interrupt a native action with irreversible effects.

## Stable card identity

HTTP play_card may carry optional card_cid together with card_index. The handler checks that identity against the same live hand under the existing action lease, before TryManualPlay. A mismatch is 409 invalid_target with stale=true and actual_card_cid, never a retarget or replay. Position-only requests are unchanged; cid without index is 400. In-game/native MCP dispatch uses the same lease-time guard.

## Reward alternative indices

For `skip_reward_cards`, use the optional `option_index` directly against `GetCardRewardAlternativeButtons`. An explicit index refers to `reward.alternatives` in visible order, including disabled entries. Reject a disabled or out-of-range target before clicking. Only omission selects the first enabled alternative. Keep the C# validator and Python action error paths aligned.
