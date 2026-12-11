using System.Collections;
using System.Reflection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.ValueProps;

namespace STS2AIAgent.Game;

/// <summary>Public game APIs whose types, signatures, or enum values differ between the two Steam branches.</summary>
internal static class GameApiCompatibility
{
    private static readonly Assembly GameAssembly = typeof(RunState).Assembly;

    // The stable game has no Fool types or card tags.
    private static readonly Type? ArrowType = GameAssembly.GetType("MegaCrit.Sts2.Core.Entities.FoolArrows.ArrowSlot");
    private static readonly Type? ArrowCommands = GameAssembly.GetType("MegaCrit.Sts2.Core.Commands.ArrowCmd");
    private static readonly Type? MelodyCommands = GameAssembly.GetType("MegaCrit.Sts2.Core.Commands.MelodyCmd");
    private static readonly PropertyInfo? Arrows = PublicProperty(typeof(PlayerCombatState), "Arrows");
    private static readonly PropertyInfo? ArrowStatus = PublicProperty(ArrowType, "Status");
    private static readonly PropertyInfo? ArrowAvailable = PublicProperty(ArrowType, "IsAvailable");
    private static readonly PropertyInfo? BaseArrowSlots = PublicProperty(typeof(CharacterModel), "BaseArrowSlotCount");
    private static readonly Func<Player, int>? ReadArrowCount =
        TryCreateDelegate<Func<Player, int>>(Method(ArrowCommands, "GetAvailableArrowCount", true, [typeof(Player)]));
    private static readonly Func<Player, bool>? PlayedWah = ReadMelodyFlag("HasWahMelody", "PlayedWahThisTurn");
    private static readonly Func<Player, bool>? PlayedCho = ReadMelodyFlag("HasChoMelody", "PlayedChoThisTurn");
    private static readonly Func<Player, bool>? PlayedKi = ReadMelodyFlag("HasKiMelody", "PlayedKiThisTurn");
    private static readonly CardTag? ShootTag = FindTag("Shoot");
    private static readonly CardTag? WahTag = FindTag("Wah");
    private static readonly CardTag? ChoTag = FindTag("Cho");
    private static readonly CardTag? KiTag = FindTag("Ki");

    // The beta adds two lobby screens and splits the ascension cap.
    private static readonly Type? BlitzScreen = GameAssembly.GetType("MegaCrit.Sts2.Core.Nodes.Screens.Blitz.NBlitzScreen");
    private static readonly Type? DreadScreen = GameAssembly.GetType("MegaCrit.Sts2.Core.Nodes.Screens.Dread.NDreadScreen");
    private static readonly PropertyInfo? BlitzLobby = PublicProperty(BlitzScreen, "Lobby");
    private static readonly PropertyInfo? DreadLobby = PublicProperty(DreadScreen, "Lobby");
    private static readonly Type? RotatingCharacter = GameAssembly.GetType("MegaCrit.Sts2.Core.Models.Characters.RotatingCharacter");
    private static readonly FieldInfo? StandardAscension = ReflectedMemberResolver.Field(typeof(StartRunLobbyPlayer), "maxStandardAscension", false)
        ?? ReflectedMemberResolver.Field(typeof(StartRunLobbyPlayer), "maxMultiplayerAscensionUnlocked", false);
    private static readonly FieldInfo? BlitzAscension = ReflectedMemberResolver.Field(typeof(StartRunLobbyPlayer), "maxBlitzAscension", false);
    private static readonly FieldInfo? RotatingDread = ReflectedMemberResolver.Field(typeof(StartRunLobbyPlayer), "isRotatingDread", false);
    private static readonly PropertyInfo? Dominion = PublicProperty(typeof(RunState), "Dominion");
    private static readonly PropertyInfo? CustomRun = PublicProperty(typeof(RunState), "IsCustomGame");
    private static readonly PropertyInfo? PlayingRotating = PublicProperty(typeof(ExtraPlayerFields), "IsPlayingRotatingCharacter");
    private static readonly Func<int, GameMode, LocString> AscensionTitle = BindAscensionText("GetTitle");
    private static readonly Func<int, GameMode, LocString> AscensionDescription = BindAscensionText("GetDescription");
    private static readonly bool HasAscensionTitle = HasAscensionMethod("GetTitle");
    private static readonly bool HasAscensionDescription = HasAscensionMethod("GetDescription");

    // The older game uses the native entry wrapper. The beta synchronizes purchases explicitly.
    private static readonly PropertyInfo? MerchantSynchronizer = PublicProperty(typeof(RunManager), "MerchantSynchronizer");
    private static readonly MethodInfo? SynchronizedPurchase = Method(
        MerchantSynchronizer?.PropertyType, "PurchaseLocalEntry", false, [typeof(MerchantEntry)]);
    private static readonly MethodInfo? LegacyPurchase = Method(
        typeof(MerchantEntry), "OnTryPurchaseWrapper", false, [typeof(MerchantInventory), typeof(bool)]);
    private static readonly Type? BlitzEntryType = GameAssembly.GetType("MegaCrit.Sts2.Core.Entities.Merchant.BlitzMerchantEntry");
    private static readonly PropertyInfo? BlitzShop = PublicProperty(typeof(MerchantInventory), "IsBlitzShop");
    private static readonly PropertyInfo? BlitzChoices = PublicProperty(typeof(MerchantInventory), "BlitzChoicesRemaining");
    private static readonly PropertyInfo? BlitzEntries = PublicProperty(typeof(MerchantInventory), "BlitzEntries");
    private static readonly PropertyInfo? BlitzEntryKind = PublicProperty(BlitzEntryType, "MerchantEntryType");
    private static readonly PropertyInfo? BlitzEntryTitle = PublicProperty(BlitzEntryType, "Title");
    private static readonly PropertyInfo? BlitzEntryDescription = PublicProperty(BlitzEntryType, "Description");
    private static readonly PropertyInfo? BlitzEntryStatus = PublicProperty(BlitzEntryType, "Status");
    private static readonly PropertyInfo? BlitzEntryCursed = PublicProperty(BlitzEntryType, "IsCursed");
    private static readonly PropertyInfo? BlitzEntryRare = PublicProperty(BlitzEntryType, "IsRare");

    private static readonly MethodInfo? ProceedRewards = Method(typeof(RunManager), "ProceedFromTerminalRewardsScreen", false, Type.EmptyTypes);
    private static readonly Func<ICombatState, Creature, decimal, ValueProp, Creature, Creature?>? PreBlockTarget =
        TryCreateDelegate<Func<ICombatState, Creature, decimal, ValueProp, Creature, Creature?>>(
            Method(typeof(Hook), "ModifyPreBlockDamageTarget", true,
                [typeof(ICombatState), typeof(Creature), typeof(decimal), typeof(ValueProp), typeof(Creature)]));
    // v0.115.0 inserts DamagePreviewTiming before HpLossHookPhase on Hook.ModifyHpLost.
    private static readonly Type? DamagePreviewTimingType =
        GameAssembly.GetType("MegaCrit.Sts2.Core.Entities.Creatures.DamagePreviewTiming");
    private static readonly object? ImmediateDamagePreviewTiming =
        DamagePreviewTimingType is { IsEnum: true }
            ? (Enum.TryParse(DamagePreviewTimingType, "Immediate", out var immediate)
                ? immediate
                : Enum.ToObject(DamagePreviewTimingType, 0))
            : null;
    private static readonly MethodInfo? ModifyHpLostWithTiming = DamagePreviewTimingType == null
        ? null
        : Method(typeof(Hook), "ModifyHpLost", true, [
            typeof(IRunState), typeof(ICombatState), typeof(Creature), typeof(decimal), typeof(ValueProp),
            typeof(Creature), typeof(CardModel), DamagePreviewTimingType, typeof(HpLossHookPhase),
            typeof(IEnumerable<AbstractModel>).MakeByRefType()]);
    private static readonly MethodInfo? LegacyModifyHpLost = Method(typeof(Hook), "ModifyHpLost", true, [
        typeof(IRunState), typeof(ICombatState), typeof(Creature), typeof(decimal), typeof(ValueProp),
        typeof(Creature), typeof(CardModel), typeof(HpLossHookPhase),
        typeof(IEnumerable<AbstractModel>).MakeByRefType()]);

    // C# inlines enum values. Resolve the names on the loaded game for the phases that moved.
    public static readonly HpLossHookPhase BeforeOsty = ParseHookPhase(nameof(HpLossHookPhase.BeforeOsty), HpLossHookPhase.BeforeOsty);
    public static readonly HpLossHookPhase AfterOsty = ParseHookPhase(nameof(HpLossHookPhase.AfterOsty), HpLossHookPhase.AfterOsty);

    public static CombatArrowPayload[] BuildArrows(PlayerCombatState combat)
    {
        if (Arrows?.GetValue(combat) is not IEnumerable arrows)
        {
            return [];
        }
        return arrows.Cast<object>().Select((arrow, index) => new CombatArrowPayload
        {
            index = index,
            status = ArrowStatus?.GetValue(arrow)?.ToString()?.ToLowerInvariant() ?? string.Empty,
            available = ArrowAvailable?.GetValue(arrow) is true,
            destroy_after_impaled = false
        }).ToArray();
    }

    public static CombatMelodyPayload BuildMelody(Player player, CombatState combat)
    {
        if (MelodyCommands == null)
        {
            return new();
        }
        var wah = PlayedWah?.Invoke(player) == true;
        var cho = PlayedCho?.Invoke(player) == true;
        var ki = PlayedKi?.Invoke(player) == true;
        return new CombatMelodyPayload
        {
            wah_played = wah,
            cho_played = cho,
            ki_played = ki,
            melodies_this_turn = (wah ? 1 : 0) + (cho ? 1 : 0) + (ki ? 1 : 0),
            melody_cards_this_turn = CombatManager.Instance.History.CardPlaysFinished.Count(entry =>
                entry.CardPlay.Player == player && entry.HappenedThisTurn(combat) &&
                entry.CardPlay.Card.Tags.Any(IsMelodyTag))
        };
    }

    public static bool ShootsArrow(CardModel card) => ShootTag is CardTag tag && card.Tags.Contains(tag);
    private static bool IsMelodyTag(CardTag tag) => tag == WahTag || tag == ChoTag || tag == KiTag;
    public static int AvailableArrows(Player player) => ReadArrowCount?.Invoke(player) ?? 0;
    public static int InitialArrows(CharacterModel character) => (int?)BaseArrowSlots?.GetValue(character) ?? 0;

    public static string? ExtraRunMode(IScreenContext? screen) =>
        BlitzScreen?.IsInstanceOfType(screen) == true ? "blitz" :
        DreadScreen?.IsInstanceOfType(screen) == true ? "dread" : null;

    public static StartRunLobby? ExtraRunLobby(IScreenContext? screen) => ExtraRunMode(screen) switch
    {
        "blitz" => BlitzLobby?.GetValue(screen) as StartRunLobby,
        "dread" => DreadLobby?.GetValue(screen) as StartRunLobby,
        _ => null
    };

    public static bool IsRotatingCharacter(CharacterModel? character) => RotatingCharacter?.IsInstanceOfType(character) == true;
    public static bool IsPlayingRotatingCharacter(ExtraPlayerFields fields) => PlayingRotating?.GetValue(fields) is true;
    public static int MaxStandardAscension(StartRunLobbyPlayer player) => (int?)StandardAscension?.GetValue(player) ?? 0;
    public static int MaxBlitzAscension(StartRunLobbyPlayer player) => (int?)BlitzAscension?.GetValue(player) ?? 0;
    public static bool IsRotatingDread(StartRunLobbyPlayer player) => RotatingDread?.GetValue(player) is true;
    public static string? DominionId(RunState run) => (Dominion?.GetValue(run) as AbstractModel)?.Id.Entry;
    public static bool IsCustomGame(RunState run) => (bool?)CustomRun?.GetValue(run) ?? run.GameMode.ToString() == "Custom";
    public static LocString GetAscensionTitle(int level, GameMode mode) => AscensionTitle(level, mode);
    public static LocString GetAscensionDescription(int level, GameMode mode) => AscensionDescription(level, mode);

    public static bool IsBlitzShop(MerchantInventory inventory) => BlitzShop?.GetValue(inventory) is true;
    public static int RemainingBlitzChoices(MerchantInventory inventory) => (int?)BlitzChoices?.GetValue(inventory) ?? 0;
    public static IReadOnlyList<MerchantEntry> ReadBlitzEntries(MerchantInventory? inventory) =>
        inventory != null && BlitzEntries?.GetValue(inventory) is IReadOnlyList<MerchantEntry> entries ? entries : [];

    public static ShopBlitzEntryPayload BuildBlitzEntry(MerchantEntry entry, int index) => new()
    {
        index = index,
        entry_type = BlitzEntryKind?.GetValue(entry)?.ToString() ?? string.Empty,
        name = (BlitzEntryTitle?.GetValue(entry) as LocString)?.GetFormattedText() ?? string.Empty,
        description = (BlitzEntryDescription?.GetValue(entry) as LocString)?.GetFormattedText() ?? string.Empty,
        status = BlitzEntryStatus?.GetValue(entry)?.ToString()?.ToLowerInvariant() ?? string.Empty,
        is_stocked = entry.IsStocked,
        is_cursed = BlitzEntryCursed?.GetValue(entry) is true,
        is_rare = BlitzEntryRare?.GetValue(entry) is true
    };

    public static Task<bool> Purchase(MerchantInventory inventory, MerchantEntry entry)
    {
        if (MerchantSynchronizer?.GetValue(RunManager.Instance) is { } synchronizer)
        {
            return SynchronizedPurchase?.Invoke(synchronizer, [entry]) as Task<bool>
                ?? Task.FromException<bool>(new MissingMethodException("PurchaseLocalEntry"));
        }
        if (MerchantSynchronizer == null && LegacyPurchase?.Invoke(entry, [inventory, false]) is Task<bool> legacy)
        {
            return legacy;
        }
        return Task.FromException<bool>(new InvalidOperationException("No compatible merchant purchase entry point."));
    }

    public static Task? ProceedTerminalRewards(RunManager manager) =>
        (ProceedRewards ?? throw new MissingMethodException("ProceedFromTerminalRewardsScreen")).Invoke(manager, null) as Task;

    public static bool RedirectsPreBlockDamage(ICombatState combat, Creature target, decimal amount, ValueProp props, Creature source) =>
        PreBlockTarget?.Invoke(combat, target, amount, props, source) != null;

    public static decimal ModifyHpLost(
        IRunState run,
        ICombatState? combat,
        Creature target,
        decimal amount,
        ValueProp props,
        Creature? dealer,
        CardModel? cardSource,
        HpLossHookPhase phases)
    {
        if (ModifyHpLostWithTiming != null && ImmediateDamagePreviewTiming != null)
        {
            object?[] args = [run, combat, target, amount, props, dealer, cardSource, ImmediateDamagePreviewTiming, phases, null];
            return (decimal)ModifyHpLostWithTiming.Invoke(null, args)!;
        }
        if (LegacyModifyHpLost != null)
        {
            object?[] args = [run, combat, target, amount, props, dealer, cardSource, phases, null];
            return (decimal)LegacyModifyHpLost.Invoke(null, args)!;
        }
        throw new MissingMethodException(typeof(Hook).Name, "ModifyHpLost");
    }

    internal sealed record CapabilityStatus(string capability, string status, string? binding, string? detail);

    /// <summary>
    /// Binding status for every cross-branch public API group, surfaced on <c>GET /health.compatibility</c>.
    /// Branch-optional features report <c>not_in_branch</c> when their root type is absent (e.g. Fool/Blitz on
    /// stable), and <c>missing</c> only when a required capability has no working path or a branch feature is
    /// partially broken.
    /// </summary>
    internal static IReadOnlyList<CapabilityStatus> BuildHealthBindings()
    {
        var merchant = MerchantSynchronizer != null && SynchronizedPurchase != null
            ? new CapabilityStatus("merchant_purchase", "available", "MerchantSynchronizer.PurchaseLocalEntry", null)
            : MerchantSynchronizer == null && LegacyPurchase != null
                ? new CapabilityStatus("merchant_purchase", "fallback", "MerchantEntry.OnTryPurchaseWrapper", null)
                : new CapabilityStatus("merchant_purchase", "missing", null, "Neither MerchantSynchronizer.PurchaseLocalEntry nor LegacyPurchase resolved.");

        var rewards = ProceedRewards != null
            ? new CapabilityStatus("terminal_rewards_proceed", "available", "RunManager.ProceedFromTerminalRewardsScreen", null)
            : new CapabilityStatus("terminal_rewards_proceed", "missing", null, "RunManager.ProceedFromTerminalRewardsScreen not found.");

        var ascension = StandardAscension != null && HasAscensionTitle && HasAscensionDescription
            ? new CapabilityStatus("ascension_metadata", "available", StandardAscension.Name, null)
            : new CapabilityStatus("ascension_metadata", "missing", null, "StartRunLobbyPlayer ascension field or AscensionHelper text method missing.");

        var arrows = ArrowType == null
            ? new CapabilityStatus("fool_arrows", "not_in_branch", null, null)
            : Arrows != null && ArrowStatus != null && ArrowAvailable != null && BaseArrowSlots != null
                && ReadArrowCount != null && ShootTag != null
                ? new CapabilityStatus("fool_arrows", "available", "PlayerCombatState.Arrows", null)
                : new CapabilityStatus("fool_arrows", "missing", "ArrowSlot", "Fool ArrowSlot type exists, but one or more arrow members failed to bind.");

        var melody = MelodyCommands == null
            ? new CapabilityStatus("fool_melody", "not_in_branch", null, null)
            : PlayedWah != null && PlayedCho != null && PlayedKi != null && WahTag != null && ChoTag != null && KiTag != null
                ? new CapabilityStatus("fool_melody", "available", "MelodyCmd", null)
                : new CapabilityStatus("fool_melody", "missing", "MelodyCmd", "MelodyCmd type exists, but one or more melody flags or tags failed to bind.");

        var blitzDread = BlitzScreen == null && DreadScreen == null
            ? new CapabilityStatus("blitz_dread_modes", "not_in_branch", null, null)
            : BlitzScreen != null && DreadScreen != null && BlitzLobby != null && DreadLobby != null
                && BlitzShop != null && BlitzChoices != null && BlitzEntries != null
                && BlitzEntryType != null && BlitzEntryKind != null && BlitzEntryTitle != null
                && BlitzEntryDescription != null && BlitzEntryStatus != null
                && BlitzEntryCursed != null && BlitzEntryRare != null
                && RotatingCharacter != null && BlitzAscension != null && RotatingDread != null
                && Dominion != null && CustomRun != null && PlayingRotating != null
                ? new CapabilityStatus("blitz_dread_modes", "available", "NBlitzScreen/NDreadScreen", null)
                : new CapabilityStatus("blitz_dread_modes", "missing", "NBlitzScreen/NDreadScreen", "Blitz/Dread screens partially present, but lobby, Dread, or Blitz shop members failed to bind.");

        var preBlock = PreBlockTarget != null
            ? new CapabilityStatus("pre_block_damage_redirect", "available", "Hook.ModifyPreBlockDamageTarget", null)
            : new CapabilityStatus("pre_block_damage_redirect", "not_in_branch", null, null);

        var hpLoss = ModifyHpLostWithTiming != null && ImmediateDamagePreviewTiming != null
            ? new CapabilityStatus("hp_loss_hook", "available", "Hook.ModifyHpLost(with DamagePreviewTiming)", null)
            : LegacyModifyHpLost != null
                ? new CapabilityStatus("hp_loss_hook", "fallback", "Hook.ModifyHpLost(legacy)", null)
                : new CapabilityStatus("hp_loss_hook", "missing", null, "No compatible Hook.ModifyHpLost overload resolved.");

        return [merchant, rewards, ascension, arrows, melody, blitzDread, preBlock, hpLoss];
    }

    internal static bool HasMissingBindings => BuildHealthBindings().Any(item => item.status == "missing");

    private static bool HasAscensionMethod(string name) =>
        TryCreateDelegate<Func<int, GameMode, LocString>>(Method(typeof(AscensionHelper), name, true, [typeof(int), typeof(GameMode)])) != null
        || TryCreateDelegate<Func<int, LocString>>(Method(typeof(AscensionHelper), name, true, [typeof(int)])) != null;

    private static CardTag? FindTag(string name) => Enum.TryParse<CardTag>(name, out var tag) ? tag : null;

    private static HpLossHookPhase ParseHookPhase(string name, HpLossHookPhase fallback) =>
        Enum.TryParse<HpLossHookPhase>(name, out var parsed) ? parsed : fallback;

    private static TDelegate? TryCreateDelegate<TDelegate>(MethodInfo? method) where TDelegate : Delegate
    {
        if (method == null)
        {
            return null;
        }

        try
        {
            return method.CreateDelegate<TDelegate>();
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static Func<Player, bool>? ReadMelodyFlag(params string[] names)
    {
        foreach (var name in names)
        {
            if (TryCreateDelegate<Func<Player, bool>>(Method(MelodyCommands, name, true, [typeof(Player)])) is { } found)
            {
                return found;
            }
        }
        return null;
    }

    private static Func<int, GameMode, LocString> BindAscensionText(string name)
    {
        var type = typeof(AscensionHelper);
        if (TryCreateDelegate<Func<int, GameMode, LocString>>(Method(type, name, true, [typeof(int), typeof(GameMode)])) is { } current)
        {
            return current;
        }
        var legacy = TryCreateDelegate<Func<int, LocString>>(Method(type, name, true, [typeof(int)]));
        return (level, _) => (legacy ?? throw new MissingMethodException(type.Name, name))(level);
    }

    private static PropertyInfo? PublicProperty(Type? type, string name) =>
        type != null && ReflectedMemberResolver.Property(type, name, isStatic: false) is { GetMethod.IsPublic: true } property
            ? property : null;

    private static MethodInfo? Method(Type? type, string name, bool isStatic, Type[] parameters) =>
        type != null && ReflectedMemberResolver.Method(type, name, isStatic, parameters) is { IsPublic: true } method
            ? method : null;
}
