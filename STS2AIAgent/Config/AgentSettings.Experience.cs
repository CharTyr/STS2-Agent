using System.Text.Json.Serialization;

namespace STS2AIAgent.Config;

/// <summary>
/// The switches of the 2026-10-28 experience overhaul: game speed while the AI plays, forced moves
/// without a model call, whole-turn plans, combat arithmetic in the state, screenshots on demand,
/// the in-game intent layer, the pause hotkey and the run journal.
/// </summary>
/// <remarks>
/// Every switch defaults to on (the owner's decision): a file written by an older version has none
/// of these keys and therefore gets the new behaviour, and each one can be turned off in settings,
/// which restores the v0.17.0 behaviour for that part. A new switch here must also be copied by
/// <see cref="SettingsClone"/>, harvested by the settings form, and normalised below.
/// </remarks>
internal sealed partial class AgentSettings
{
    public const string TurboOff = "off";
    public const string TurboFast = "fast";
    public const string TurboInstant = "instant";

    public const string VisionOff = "off";
    public const string VisionOnDemand = "on_demand";
    public const string VisionEveryStep = "every_step";

    public const string HudOff = "off";
    public const string HudMinimal = "minimal";
    public const string HudFull = "full";

    /// <summary>
    /// Game speed while auto-play runs: <c>off</c>, <c>fast</c> (the game's own Fast Mode) or
    /// <c>instant</c> (the game's Instant mode). A multiplayer run is capped at <c>fast</c>.
    /// The player's own setting is restored when auto-play stops.
    /// </summary>
    public string TurboMode { get; set; } = TurboInstant;

    /// <summary>
    /// The game's speed setting as the player had it while our speed is applied
    /// (<c>Normal</c>/<c>Fast</c>/<c>Instant</c>/<c>None</c>), null otherwise. It is persisted so a
    /// crash while the AI played can still give the player back their setting on the next launch.
    /// Instance-local: never sent to a teammate.
    /// </summary>
    public string? TurboRestoreFastMode { get; set; }

    /// <summary>Moves with exactly one sensible answer are made without asking the model.</summary>
    public bool AutopilotEnabled { get; set; } = true;

    /// <summary>The model may plan the rest of a combat turn in one request.</summary>
    public bool TurnPlansEnabled { get; set; } = true;

    /// <summary>The compact state carries the combat arithmetic (incoming damage, per-target card damage).</summary>
    public bool CombatMathEnabled { get; set; } = true;

    /// <summary>When a play decision attaches a screenshot: <c>off</c>, <c>on_demand</c> or <c>every_step</c>.</summary>
    public string VisionMode { get; set; } = VisionOnDemand;

    /// <summary>The in-game intent layer drawn over the game: <c>off</c>, <c>minimal</c> (banner only) or <c>full</c>.</summary>
    public string HudMode { get; set; } = HudFull;

    /// <summary>The key that pauses or resumes auto-play. Empty means no key.</summary>
    public string PauseHotkey { get; set; } = "F7";

    /// <summary>Finished runs are recorded as facts and a short digest is given to the model.</summary>
    public bool RunJournalEnabled { get; set; } = true;

    /// <summary>
    /// Output-token cap sent with every play request (W7). Null or 0 sends no cap and leaves the
    /// provider's own default. It is a per-response limit, not the session spend cap
    /// (<see cref="MaxSessionTokens"/>).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public int? MaxOutputTokens { get; set; } = DefaultMaxOutputTokens;

    public const int DefaultMaxOutputTokens = 8192;
    public const int MaxMaxOutputTokens = 1_000_000;

    /// <summary>
    /// Optional minimum wall-clock interval in seconds between consecutive primary play-model requests (#234).
    /// Null or &lt;= 0 disables pacing (default). Zero-request forced moves and whole-turn plan <c>then</c>
    /// steps are never delayed.
    /// </summary>
    public double? MinDecisionIntervalSeconds { get; set; }

    public const double MaxDecisionIntervalSeconds = 300.0;

    /// <summary>
    /// Optional spectator dwell (ms) after drawing the HUD card highlight / targeting line and before
    /// executing <c>play_card</c> or <c>use_potion</c>, so players watching Instant speed can see what
    /// the AI is about to play. 0 disables dwell (default). Instance-local: never sent to a companion.
    /// </summary>
    public int SpectatorHighlightMs { get; set; }

    public const int MaxSpectatorHighlightMs = 2000;

    /// <summary>
    /// Opt-in persistent playstyle preferences (e.g. favored archetypes, route risk appetite) injected
    /// into the static run prefix so prompt caching stays warm across turns. Empty by default.
    /// </summary>
    public string PlayerPreferences { get; set; } = string.Empty;

    public const int MaxPlayerPreferencesLength = 400;

    private void NormalizeExperienceSettings()
    {
        TurboMode = NormalizeChoice(TurboMode, TurboInstant, TurboOff, TurboFast, TurboInstant);
        VisionMode = NormalizeChoice(VisionMode, VisionOnDemand, VisionOff, VisionOnDemand, VisionEveryStep);
        HudMode = NormalizeChoice(HudMode, HudFull, HudOff, HudMinimal, HudFull);
        PauseHotkey = PauseHotkey?.Trim() ?? string.Empty;
        TurboRestoreFastMode = TurboRestoreFastMode?.Trim() switch
        {
            "Normal" or "Fast" or "Instant" or "None" => TurboRestoreFastMode.Trim(),
            _ => null
        };
        if (MaxOutputTokens is <= 0)
        {
            MaxOutputTokens = null;
        }
        else if (MaxOutputTokens is > MaxMaxOutputTokens)
        {
            MaxOutputTokens = MaxMaxOutputTokens;
        }
        var roundedInterval = MinDecisionIntervalSeconds is { } interval
            && double.IsFinite(interval)
            && interval > 0
                ? Math.Round(Math.Min(interval, MaxDecisionIntervalSeconds), 2, MidpointRounding.AwayFromZero)
                : 0;
        MinDecisionIntervalSeconds = roundedInterval > 0 ? roundedInterval : null;
        SpectatorHighlightMs = Math.Clamp(SpectatorHighlightMs, 0, MaxSpectatorHighlightMs);
        PlayerPreferences = NormalizePreferences(PlayerPreferences);
    }

    internal static string NormalizePreferences(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = value.Replace("\r\n", "\n").Replace('\r', '\n');
        var cleaned = new System.Text.StringBuilder(Math.Min(normalized.Length, MaxPlayerPreferencesLength + 16));
        foreach (var ch in normalized)
        {
            if (char.IsControl(ch) && ch is not '\n' and not '\t')
            {
                continue;
            }

            cleaned.Append(ch);
        }

        var trimmed = cleaned.ToString().Trim();
        if (trimmed.Length <= MaxPlayerPreferencesLength)
        {
            return trimmed;
        }

        var cap = MaxPlayerPreferencesLength;
        // Avoid splitting a UTF-16 surrogate pair (e.g. emoji or supplementary CJK) at the cap boundary.
        if (cap > 0 && char.IsHighSurrogate(trimmed[cap - 1]))
        {
            cap--;
        }

        return trimmed[..cap].TrimEnd();
    }

    private static string NormalizeChoice(string? value, string fallback, params string[] allowed)
    {
        var trimmed = value?.Trim().ToLowerInvariant();
        return trimmed != null && allowed.Contains(trimmed, StringComparer.Ordinal) ? trimmed : fallback;
    }
}
