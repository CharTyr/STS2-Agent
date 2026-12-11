using STS2AIAgent.Config;
using STS2AIAgent.Localization;

namespace STS2AIAgent.Multiplayer;

internal readonly record struct CoopOccupancy(int Occupied, int Max, int FreeSlots)
{
    public bool KeepsFourPlayerLobby => Max == CoopLaunchPolicy.MaxLobbyPlayers && FreeSlots >= 2;
}

internal static class CoopLaunchPolicy
{
    public const int MaxLobbyPlayers = 4;
    public const int CompanionSlotCount = 1;
    public const ulong DefaultCompanionClientId = 1001;

    // The launcher sets "0" for external takeover; treat any non-empty value other than "1"/"true"
    // (such as "0" or "false") consistently with CompanionEntryAsync so bootstrap and MCP stay aligned.
    public static bool IsExternalCompanion(bool isCompanion, string? autoPlay)
    {
        if (!isCompanion || string.IsNullOrWhiteSpace(autoPlay))
        {
            return false;
        }

        var trimmed = autoPlay.Trim();
        return !string.Equals(trimmed, "1", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase);
    }

    public static string CompanionArguments(string? forceSteam, string? clientId)
    {
        _ = forceSteam;
        var id = ResolveCompanionClientId(clientId)
            .ToString(System.Globalization.CultureInfo.InvariantCulture);
        return "--windowed --force-steam off --clientId " + id + " -fastmp join";
    }

    public static ulong ResolveCompanionClientId(string? hostClientId)
    {
        if (string.IsNullOrWhiteSpace(hostClientId))
        {
            return DefaultCompanionClientId;
        }

        if (!ulong.TryParse(hostClientId, out var id))
        {
            throw new InvalidOperationException("Offline clientId must be a non-negative integer.");
        }

        if (id == ulong.MaxValue)
        {
            throw new InvalidOperationException("Offline clientId leaves no adjacent companion ID.");
        }

        return id + 1;
    }

    public static bool TryGetCompanionArguments(string? forceSteam, string? clientId, out string arguments, out string? error)
    {
        try
        {
            arguments = CompanionArguments(forceSteam, clientId);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            arguments = string.Empty;
            error = ex.Message;
            return false;
        }
    }

    public static string CompanionSettingsPath(string mainSettingsPath, string? explicitCompanionPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitCompanionPath))
        {
            if (!System.IO.Path.IsPathFullyQualified(explicitCompanionPath))
                throw new InvalidOperationException("Companion settings path must be an absolute file path.");
            return System.IO.Path.GetFullPath(explicitCompanionPath);
        }

        if (string.IsNullOrWhiteSpace(mainSettingsPath))
            throw new ArgumentException("Main settings path must not be empty.", nameof(mainSettingsPath));

        var fullMain = System.IO.Path.GetFullPath(mainSettingsPath);
        var dir = System.IO.Path.GetDirectoryName(fullMain) ?? string.Empty;
        var nameWithoutExt = System.IO.Path.GetFileNameWithoutExtension(fullMain);
        var ext = System.IO.Path.GetExtension(fullMain);
        return System.IO.Path.Combine(dir, $"{nameWithoutExt}.companion{ext}");
    }

    public static void SeedCompanionSettings(string mainSettingsPath, string companionSettingsPath)
    {
        if (string.IsNullOrWhiteSpace(mainSettingsPath) || string.IsNullOrWhiteSpace(companionSettingsPath))
            return;

        if (string.Equals(System.IO.Path.GetFullPath(mainSettingsPath), System.IO.Path.GetFullPath(companionSettingsPath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Companion settings path must be different from the host settings path.");

        var dir = System.IO.Path.GetDirectoryName(companionSettingsPath);
        if (!string.IsNullOrEmpty(dir))
            System.IO.Directory.CreateDirectory(dir);

        if (System.IO.File.Exists(mainSettingsPath))
            System.IO.File.Copy(mainSettingsPath, companionSettingsPath, overwrite: true);
    }

    public static CoopOccupancy FromRoomState(
        int playerCount,
        int maxPlayers,
        IReadOnlyList<string>? connectedPlayerIds = null)
    {
        var occupied = connectedPlayerIds is { Count: > 0 } ? connectedPlayerIds.Count : playerCount;
        if (occupied < 1)
        {
            throw new InvalidOperationException("Local co-op needs the human host.");
        }

        var companionSlots = 0;
        if (connectedPlayerIds != null)
        {
            for (var i = 0; i < connectedPlayerIds.Count; i++)
            {
                if (!string.Equals(connectedPlayerIds[i], "1", StringComparison.Ordinal))
                {
                    companionSlots++;
                }
            }
        }
        else if (occupied >= 2)
        {
            companionSlots = occupied - 1;
        }

        if (companionSlots != CompanionSlotCount)
        {
            throw new InvalidOperationException("The AI teammate occupies exactly one player slot.");
        }

        if (maxPlayers != MaxLobbyPlayers || occupied > maxPlayers || maxPlayers - occupied < 2)
        {
            throw new InvalidOperationException("Local 1 human + 1 AI must leave room for online players.");
        }

        return new CoopOccupancy(occupied, maxPlayers, maxPlayers - occupied);
    }

    public static string? GetError(bool isCompanion, bool autoPlayRunning, string screen, ResolvedModel? model)
    {
        var structural = GetStructuralError(isCompanion, autoPlayRunning, screen);
        return structural ?? GetModelError(model);
    }

    public static string? GetError(bool isCompanion, bool autoPlayRunning, string screen, AgentSettings settings)
    {
        return GetError(isCompanion, autoPlayRunning, screen, settings, requireVerifiedPlayModel: true);
    }

    /// <summary>
    /// The preconditions a launch request must meet. <paramref name="requireVerifiedPlayModel"/> is
    /// the switch between the two supported routes: auto-play needs a play model that passed
    /// 测试连接, while handing the window to an external agent never calls the model at all, so only
    /// the structural conditions apply and the teammate comes up paused.
    /// </summary>
    public static string? GetError(
        bool isCompanion,
        bool autoPlayRunning,
        string screen,
        AgentSettings settings,
        bool requireVerifiedPlayModel)
    {
        var structural = GetStructuralError(isCompanion, autoPlayRunning, screen);
        if (structural != null) return structural;
        if (!requireVerifiedPlayModel) return null;

        var model = GetModelError(settings.TryResolvePlayModel());
        if (model != null) return model;
        var firstRun = FirstRunSetup.Evaluate(settings);
        if (!firstRun.ReadyToInvite) return firstRun.Hint;
        return null;
    }

    /// <summary>Conditions that hold for both routes: who is asking, from where, and into what.</summary>
    public static string? GetStructuralError(bool isCompanion, bool autoPlayRunning, string screen)
    {
        if (isCompanion) return Loc.T("当前窗口已是 AI 队友。请在你的主窗口邀请队友。");
        if (autoPlayRunning) return Loc.T("请先暂停当前角色的自动游玩，再邀请 AI 队友。");
        if (screen != "MAIN_MENU") return Loc.T("请先回到主菜单，再邀请 AI 队友组队。");
        return null;
    }

    private static string? GetModelError(ResolvedModel? model)
    {
        if (model == null || string.IsNullOrWhiteSpace(model.Model.Model)) return FirstRunSetup.SettingsHint;
        if (!Uri.TryCreate(model.Endpoint.BaseUrl, UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme is not ("http" or "https"))
        {
            return Loc.T("接口地址无效，请填写完整的 HTTP(S) 地址。");
        }

        return null;
    }

    /// <summary>
    /// True while the bootstrap is idle only because a human (or an external agent) has to pick
    /// the character: the flag is off and the companion sits on a screen where that choice is
    /// made. The bootstrap deadline must not run during this wait; it was sized for machine
    /// steps, and the person may be away from the companion window for a while.
    /// </summary>
    public static bool WaitsForHumanChoice(
        string screen,
        IReadOnlyList<string> availableActions,
        bool hasLobby,
        bool autoSelectCharacter)
    {
        if (autoSelectCharacter)
        {
            return false;
        }

        if (string.Equals(screen, "CHARACTER_SELECT", StringComparison.OrdinalIgnoreCase))
        {
            return Contains(availableActions, "select_character")
                || Contains(availableActions, "ready_multiplayer_lobby")
                || Contains(availableActions, "embark");
        }

        if (string.Equals(screen, "MULTIPLAYER_LOBBY", StringComparison.OrdinalIgnoreCase))
        {
            return hasLobby
                && (Contains(availableActions, "select_character") || Contains(availableActions, "ready_multiplayer_lobby"));
        }

        return false;
    }

    public static string? NextCompanionBootstrapAction(
        string screen,
        IReadOnlyList<string> availableActions,
        bool hasLobby,
        bool autoSelectCharacter = true,
        bool externalCompanion = false)
    {
        var actions = availableActions ?? Array.Empty<string>();
        if (string.Equals(screen, "MODAL", StringComparison.OrdinalIgnoreCase))
        {
            if (Contains(actions, "dismiss_modal")) return "dismiss_modal";
            if (Contains(actions, "confirm_modal")) return "confirm_modal";
            return null;
        }

        if (string.Equals(screen, "MULTIPLAYER_LOAD", StringComparison.OrdinalIgnoreCase))
        {
            if (Contains(actions, "embark")) return "embark";
            return null;
        }

        if (string.Equals(screen, "CHARACTER_SELECT", StringComparison.OrdinalIgnoreCase))
        {
            // The lobby preselects the first character, so auto-ready locks it in. With
            // CompanionAutoSelectCharacter=false the choice and Ready are left to a human or
            // the external agent (select_character + embark on the companion API).
            if (!autoSelectCharacter) return null;
            if (Contains(actions, "embark")) return "embark";
            if (Contains(actions, "ready_multiplayer_lobby")) return "ready_multiplayer_lobby";
            if (Contains(actions, "select_character")) return "select_character";
            return null;
        }

        // External-agent companions only need bootstrap to reach the run; once an in-run choice
        // screen appears (Neow/events on a new run, or a saved event/reward/card pick on continue),
        // bootstrap must not pick index 0 on the external controller's behalf.
        if (externalCompanion && IsRunChoiceScreen(screen))
        {
            return null;
        }

        if (string.Equals(screen, "BUNDLE_SELECTION", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screen, "BUNDLES", StringComparison.OrdinalIgnoreCase))
        {
            if (Contains(actions, "confirm_bundle")) return "confirm_bundle";
            if (Contains(actions, "choose_bundle")) return "choose_bundle";
            return null;
        }

        if (string.Equals(screen, "CARD_SELECTION", StringComparison.OrdinalIgnoreCase))
        {
            if (Contains(actions, "confirm_selection")) return "confirm_selection";
            if (Contains(actions, "select_deck_card")) return "select_deck_card";
            return null;
        }

        if (string.Equals(screen, "CAPSTONE_SELECTION", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screen, "CAPSTONE", StringComparison.OrdinalIgnoreCase))
        {
            if (Contains(actions, "choose_capstone_option")) return "choose_capstone_option";
            return null;
        }

        if (string.Equals(screen, "EVENT", StringComparison.OrdinalIgnoreCase))
        {
            if (Contains(actions, "choose_event_option")) return "choose_event_option";
            if (Contains(actions, "proceed")) return "proceed";
            return null;
        }

        if (string.Equals(screen, "REWARD", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screen, "CARD_REWARD", StringComparison.OrdinalIgnoreCase))
        {
            if (Contains(actions, "claim_reward")) return "claim_reward";
            if (Contains(actions, "choose_reward_card")) return "choose_reward_card";
            if (Contains(actions, "skip_reward_cards")) return "skip_reward_cards";
            if (Contains(actions, "proceed")) return "proceed";
            return null;
        }

        if (string.Equals(screen, "MULTIPLAYER_LOBBY", StringComparison.OrdinalIgnoreCase))
        {
            // Joining is machine work and always happens; picking and readying are the same
            // human decision as on CHARACTER_SELECT and follow the same flag.
            if (!hasLobby && Contains(actions, "join_multiplayer_lobby")) return "join_multiplayer_lobby";
            if (!autoSelectCharacter) return null;
            if (Contains(actions, "ready_multiplayer_lobby")) return "ready_multiplayer_lobby";
            if (Contains(actions, "select_character")) return "select_character";
            return null;
        }

        if (string.Equals(screen, "MAIN_MENU", StringComparison.OrdinalIgnoreCase))
        {
            if (Contains(actions, "dismiss_modal")) return "dismiss_modal";
            if (Contains(actions, "confirm_modal")) return "confirm_modal";
            // -fastmp join opens the friends submenu and connects in the background.
            // Closing that submenu cancels JoinFlow; do not host from the companion.
            return null;
        }

        return null;
    }

    public static bool NeedsOptionIndex(string action)
    {
        return action is "select_character"
            or "choose_bundle"
            or "select_deck_card"
            or "choose_event_option"
            or "choose_capstone_option"
            or "claim_reward"
            or "choose_reward_card";
    }

    public static bool CompanionHasJoinedRun(
        string screen,
        IReadOnlyList<string> availableActions,
        bool externalCompanion = false)
    {
        _ = availableActions;
        if (externalCompanion && IsRunChoiceScreen(screen))
        {
            return true;
        }

        // Personal setup screens (Neow, bundles, cards) still need bootstrap
        // clicks during built-in auto-play so both players reach the map
        // together instead of stalling on EVENT. External-agent companions hand
        // off immediately on any in-run choice screen above.
        return screen is "MAP" or "COMBAT" or "MAP_WAIT" or "REST" or "SHOP" or "FAKE_MERCHANT"
            or "TREASURE" or "CHEST" or "GAME_OVER" or "CRYSTAL_SPHERE";
    }

    private static bool IsRunChoiceScreen(string screen)
    {
        return string.Equals(screen, "EVENT", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screen, "REWARD", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screen, "CARD_REWARD", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screen, "BUNDLE_SELECTION", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screen, "BUNDLES", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screen, "CARD_SELECTION", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screen, "CAPSTONE_SELECTION", StringComparison.OrdinalIgnoreCase)
            || string.Equals(screen, "CAPSTONE", StringComparison.OrdinalIgnoreCase);
    }

    private static bool Contains(IReadOnlyList<string> actions, string name)
    {
        for (var i = 0; i < actions.Count; i++)
        {
            if (string.Equals(actions[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
