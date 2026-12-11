using System.Reflection;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using STS2AIAgent.Agent;
using STS2AIAgent.Config;
using STS2AIAgent.Game;
using STS2AIAgent.Localization;

namespace STS2AIAgent.Multiplayer;

internal static class DualInstanceCoordinator
{
    private const string LogPrefix = "[STS2AIAgent.DualInstance]";

    public static async Task<string> HostLocalCoopAsync(CancellationToken cancellationToken, bool companionAutoPlay = true)
    {
        var result = await HostLocalCoopResultAsync(cancellationToken, companionAutoPlay);
        return result.Message;
    }

    /// <summary>
    /// Structured form of <see cref="HostLocalCoopAsync"/>: the boolean says whether the teammate
    /// instance actually started, and the message carries the unchanged user-facing text. Callers
    /// that need to distinguish success from failure must read <c>Ok</c> instead of parsing the
    /// localized message. Cancellation still propagates.
    /// </summary>
    public static async Task<(bool Ok, string Message)> HostLocalCoopResultAsync(
        CancellationToken cancellationToken,
        bool companionAutoPlay = true)
    {
        if (!await IsRootMainMenuAsync(cancellationToken))
        {
            return (false, Loc.T("请先回到主菜单，再邀请 AI 队友组队。"));
        }

        var retired = await LocalDualInstanceLauncher.PrepareForNewSessionAsync(cancellationToken);
        if (!retired.Ok) return retired;

        try
        {
            await OpenLocalFourPlayerLobbyAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn($"{LogPrefix} Local lobby failed: {ex.Message}");
            return (false, Loc.T("创建 4 人大厅失败：{0}", ex.Message));
        }

        var launch = await LocalDualInstanceLauncher.LaunchCompanionAsync(cancellationToken, companionAutoPlay);
        if (!launch.Ok)
        {
            return (false, launch.Message);
        }

        var howItPlays = companionAutoPlay
            ? Loc.T("AI 会自动加入、点开局并打另一个角色。")
            : Loc.T("AI 会自动加入并点开局，然后停在原地等待外部接管，不会自己出牌。");
        return (true, Loc.T("{0}。本机已创建 4 人大厅，请选角色后 Ready 开局。你打自己的角色；{1}", launch.Message, howItPlays));
    }

    /// <summary>
    /// Host side: inject fastmp so the saved multiplayer run is hosted over local ENet, load it, then launch the companion to rejoin.
    /// </summary>
    public static async Task<(bool Ok, string Message)> ContinueLocalCoopResultAsync(
        CancellationToken cancellationToken,
        bool companionAutoPlay = true)
    {
        if (!await IsRootMainMenuAsync(cancellationToken))
        {
            return (false, Loc.T("请先回到主菜单，再继续联机对局。"));
        }

        // Backstop for callers that do not go through the HTTP executor: the game renames the
        // multiplayer save to *.VAL.corrupt when the save does not contain the local player id, so
        // both ids have to be checked before EnableFastMpENetHost/StartLocalLoadAsync can fire.
        CoopSaveProbe.TryReadMultiplayerSaveNetIds(out var saveNetIds, out _);
        var localPlayerId = CoopSaveProbe.ResolveLoadLocalPlayerId();
        var hostMismatch = CoopSavePrecheckPolicy.DescribeHostMismatch(saveNetIds, localPlayerId);
        if (hostMismatch != null)
        {
            return (false, hostMismatch);
        }

        if (!CoopSaveProbe.TryResolveCompanionClientId(out var companionClientId, out var companionIdError))
        {
            return (false, companionIdError!);
        }

        var companionMismatch = CoopSavePrecheckPolicy.DescribeCompanionMismatch(saveNetIds, companionClientId);
        if (companionMismatch != null)
        {
            return (false, companionMismatch);
        }

        var retired = await LocalDualInstanceLauncher.PrepareForNewSessionAsync(cancellationToken);
        if (!retired.Ok) return retired;

        try
        {
            EnableFastMpENetHost();
            await GameThread.InvokeAsync(async () =>
            {
                RequireRootMainMenu();
                return await GameActionService.StartLocalLoadAsync(cancellationToken);
            }, TimeSpan.FromSeconds(5), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn($"{LogPrefix} Continue local coop failed: {ex.Message}");
            return (false, Loc.T("读档开房失败：{0}", ex.Message));
        }

        var launch = await LocalDualInstanceLauncher.LaunchCompanionAsync(cancellationToken, companionAutoPlay);
        if (!launch.Ok)
        {
            return (false, launch.Message);
        }

        var howItPlays = companionAutoPlay
            ? Loc.T("队友连回来后会自己出牌。")
            : Loc.T("队友连回来后停在原地等待外部接管，不会自己出牌。");
        return (true, Loc.T("{0}。已按存档开好本地房，等队友窗口连回来后两边各点一次出发；{1}", launch.Message, howItPlays));
    }

    public static async Task<bool> RunCompanionBootstrapAsync(
        CancellationToken cancellationToken,
        bool externalCompanion = false,
        Func<bool>? stopAtRunChoice = null)
    {
        if (!InstanceRole.IsCompanion)
        {
            return false;
        }

        try
        {
            Log.Info($"{LogPrefix} Companion bootstrap starting");
            var budget = TimeSpan.FromMinutes(5);
            var deadline = DateTime.UtcNow + budget;
            string? lastLog = null;
            while (DateTime.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await GameThread.InvokeAsync(() =>
                {
                    GameStateService.EnsureFourPlayerLobby();
                    return true;
                });
                var snapshot = await GetBootstrapSnapshotAsync();
                var autoSelectCharacter = AgentRuntime.Instance?.Settings?.CompanionAutoSelectCharacter ?? true;
                var yieldAtRunChoice = externalCompanion || stopAtRunChoice?.Invoke() == true;
                var next = CoopLaunchPolicy.NextCompanionBootstrapAction(
                    snapshot.Screen,
                    snapshot.Actions,
                    snapshot.HasLobby,
                    autoSelectCharacter,
                    yieldAtRunChoice);
                if (CoopLaunchPolicy.WaitsForHumanChoice(snapshot.Screen, snapshot.Actions, snapshot.HasLobby, autoSelectCharacter))
                {
                    // The five-minute budget covers machine steps only. While a person is choosing
                    // the character the clock is held, so the companion never times itself out.
                    deadline = DateTime.UtcNow + budget;
                }
                var log = snapshot.Screen + "|" + (next ?? "-") + "|" + string.Join(",", snapshot.Actions);
                if (!string.Equals(log, lastLog, StringComparison.Ordinal))
                {
                    Log.Info($"{LogPrefix} Companion bootstrap {log}");
                    lastLog = log;
                }

                if (next != null)
                {
                    // Re-check pause suppression immediately before dispatching a bootstrap action so
                    // pausing right after the snapshot cannot still consume an in-run choice.
                    if (!yieldAtRunChoice && stopAtRunChoice?.Invoke() == true
                        && CoopLaunchPolicy.CompanionHasJoinedRun(snapshot.Screen, snapshot.Actions, externalCompanion: true))
                    {
                        Log.Info($"{LogPrefix} Companion reached {snapshot.Screen}; paused before run choice");
                        return true;
                    }

                    try
                    {
                        var option = CoopLaunchPolicy.NeedsOptionIndex(next) ? 0 : (int?)null;
                        await ExecuteActionAsync(next, cancellationToken, option);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log.Warn($"{LogPrefix} Companion bootstrap action {next} failed: {ex.Message}");
                        await GameThread.WaitForNextFrameAsync();
                    }

                    continue;
                }

                if (CoopLaunchPolicy.CompanionHasJoinedRun(snapshot.Screen, snapshot.Actions, yieldAtRunChoice))
                {
                    Log.Info(yieldAtRunChoice
                        ? $"{LogPrefix} Companion reached {snapshot.Screen}; ready for external control"
                        : $"{LogPrefix} Companion reached {snapshot.Screen}; auto-play can start");
                    return true;
                }

                await GameThread.WaitForNextFrameAsync();
            }

            throw new TimeoutException("Timed out joining the local room.");
        }
        catch (Exception ex)
        {
            Log.Error($"{LogPrefix} Companion bootstrap failed: {ex}");
            return false;
        }
    }

    private static async Task OpenLocalFourPlayerLobbyAsync(CancellationToken cancellationToken)
    {
        EnableFastMpENetHost();
        var hostStarted = false;
        try
        {
            await GameThread.InvokeAsync(async () =>
            {
                RequireRootMainMenu();
                hostStarted = true;
                return await GameActionService.StartLocalFourPlayerHostAsync();
            }, TimeSpan.FromSeconds(5), cancellationToken);
            await GameThread.InvokeAsync(() =>
            {
                GameStateService.EnsureFourPlayerLobby();
                return true;
            });
            return;
        }
        catch (Exception ex) when (hostStarted && ex is not OperationCanceledException)
        {
            Log.Warn($"{LogPrefix} FastHost ENet lobby failed, falling back to debug lobby: {ex.Message}");
        }

        await OpenMultiplayerTestAsync(cancellationToken);
        await ExecuteActionAsync("host_multiplayer_lobby", cancellationToken);
        await GameThread.InvokeAsync(() =>
        {
            GameStateService.EnsureFourPlayerLobby();
            return true;
        });
    }

    private static void EnableFastMpENetHost()
    {
        var field = ReflectedGameMembers.Field(typeof(CommandLineHelper), "_args")
            ?? typeof(CommandLineHelper).GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
                .FirstOrDefault(candidate => candidate.FieldType.Name.Contains("Dictionary", StringComparison.Ordinal));
        var args = field?.GetValue(null)
            ?? throw new InvalidOperationException(Loc.T("找不到 FastHost 命令行参数表。"));

        if (args is Godot.Collections.Dictionary<string, string?> typedNullable)
        {
            typedNullable["fastmp"] = "host_standard";
        }
        else if (args is Godot.Collections.Dictionary<string, string> typed)
        {
            typed["fastmp"] = "host_standard";
        }
        else
        {
            var indexer = args.GetType().GetProperty("Item")
                ?? throw new InvalidOperationException(Loc.T("FastHost 命令行参数表类型无法写入：{0}", args.GetType().FullName));
            indexer.SetValue(args, "host_standard", new object[] { "fastmp" });
        }

        if (!CommandLineHelper.HasArg("fastmp"))
        {
            throw new InvalidOperationException(Loc.T("写入 -fastmp 后 HasArg 仍为 false。type={0}", args.GetType().FullName));
        }

        Log.Info($"{LogPrefix} Injected -fastmp host_standard so Steam host uses ENet:33771 max=4");
    }

    private static async Task OpenMultiplayerTestAsync(CancellationToken cancellationToken)
    {
        await GameThread.InvokeAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            // MAIN_MENU also describes nested menu screens. The player may have opened one
            // while the first host attempt was failing, so recheck the actual root here.
            RequireRootMainMenu();

            return GameActionService.ExecuteInternalConsoleCommandAsync("multiplayer test");
        });
        await WaitForScreenAsync(new[] { "MULTIPLAYER_LOBBY" }, TimeSpan.FromSeconds(20), cancellationToken);
    }

    private static Task<ActionResponsePayload> ExecuteActionAsync(
        string action,
        CancellationToken cancellationToken,
        int? optionIndex = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return GameThread.InvokeAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await GameActionService.ExecuteAsync(new ActionRequest
            {
                action = action,
                option_index = optionIndex,
                client_context = new { source = "dual_instance", instance_role = InstanceRole.Current }
            });
        });
    }

    private static Task<string> GetScreenAsync()
    {
        return GameThread.InvokeAsync(() => GameStateService.BuildStatePayload().screen);
    }

    private static Task<bool> IsRootMainMenuAsync(CancellationToken cancellationToken) =>
        GameThread.InvokeAsync(() => GameStateService.IsRootMainMenu(ActiveScreenContext.Instance.GetCurrentScreen()),
            TimeSpan.FromSeconds(5), cancellationToken);

    private static void RequireRootMainMenu()
    {
        if (!GameStateService.IsRootMainMenu(ActiveScreenContext.Instance.GetCurrentScreen()))
            throw new InvalidOperationException(Loc.T("请先回到主菜单，再邀请 AI 队友组队。"));
    }

    private static Task<CompanionBootstrapSnapshot> GetBootstrapSnapshotAsync()
    {
        return GameThread.InvokeAsync(() =>
        {
            var payload = GameStateService.BuildStatePayload();
            var hasLobby = payload.multiplayer_lobby?.has_lobby == true
                || string.Equals(payload.multiplayer?.net_game_type, "Client", StringComparison.OrdinalIgnoreCase)
                || string.Equals(payload.multiplayer?.net_game_type, "Host", StringComparison.OrdinalIgnoreCase)
                || (payload.character_select?.player_count ?? 0) >= 2;
            return new CompanionBootstrapSnapshot(
                payload.screen,
                payload.available_actions ?? Array.Empty<string>(),
                hasLobby);
        });
    }

    private readonly record struct CompanionBootstrapSnapshot(
        string Screen,
        IReadOnlyList<string> Actions,
        bool HasLobby);

    private static async Task WaitForScreenAsync(IReadOnlyList<string> screens, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var screen = await GetScreenAsync();
            if (screens.Contains(screen, StringComparer.OrdinalIgnoreCase))
            {
                return;
            }

            await GameThread.WaitForNextFrameAsync();
        }

        throw new TimeoutException($"Timed out waiting for screen {string.Join("/", screens)}.");
    }
}
