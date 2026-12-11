using Godot;
using STS2AIAgent.Agent;
using STS2AIAgent.Config;
using STS2AIAgent.Localization;

namespace STS2AIAgent.Ui;

/// <summary>
/// The conversation card: what it is built from, and how the turns the runtime records are drawn.
/// </summary>
/// <remarks>
/// Split out of <c>AgentOverlayHost.Pages.cs</c> when the conversation became the decision flow: the
/// stream now carries the model's reasoning and the action each turn took beside the player's own
/// messages. The cut is by what the members touch -- the chat log, its scroll bar, and the
/// chat-side option dials all belong to this one card and to nothing else on the page.
///
/// A turn's role decides how it is drawn -- "user" and "assistant" keep the accent speaker line the
/// co-op chat uses, "action" is the accent-coloured decision record, and "thought" is muted because it
/// is the model's scratchpad and must not compete with what it actually did.
/// </remarks>
internal sealed partial class AgentOverlayHost
{
    /// <summary>
    /// How many turns the chat log draws. The runtime keeps a longer history
    /// (<see cref="AgentRuntime.ChatHistoryLimit"/>) so the session file and the model's context
    /// survive; the drawn tail is smaller because the log is re-laid-out in BBCode on every refresh
    /// and tick, and that work runs on the game thread. The omitted-count line above the log covers
    /// the difference, so nothing is hidden without saying so.
    /// </summary>
    private const int ChatTailLimit = 80;

    /// <summary>The chat card's first-run state: shown while no turn has been recorded.</summary>
    private Control? _chatEmpty;

    /// <summary>The reasoning switch: whether "thought" turns are shown and recorded at all.</summary>
    private CheckBox? _showThinking;

    /// <summary>Live option combos beside the chat box, resynced on refresh so Settings edits never drift.</summary>
    private OptionButton? _chatReplyLanguageCombo;
    private OptionButton? _chatThinkingIntensityCombo;

    /// <summary>The conversation's redraw-only-on-change wrapper. See <see cref="RichLog"/>.</summary>
    private RichLog? _chatLogView;

    /// <summary>
    /// The conversation card: the log, the empty state, and the compose row, as one card inside the
    /// play page's solo section.
    /// </summary>
    /// <remarks>
    /// The conversation used to be its own tab with a fixed footer; it is now the centre of the solo
    /// play page, because the conversation is where the model's decisions and results are read. The
    /// empty state is a card, not a line of grey text: a first-run player opening the panel got an
    /// empty box and no idea what to type. It disappears the moment a turn exists.
    ///
    /// There is no "let the AI act" switch: idle conversation is read-only unless the player
    /// explicitly asks it to take one turn (PlayIntent). During autoplay, messages guide a later
    /// decision; they never execute a second action concurrently.
    /// </remarks>
    private Control BuildChatCard()
    {
        var column = UiFactory.Column();

        _chatEmpty = UiFactory.Wrapped(Loc.T("可以问：这手牌怎么打、遗物值不值得拿。"));
        column.AddChild(_chatEmpty);

        _chatLog = UiFactory.Rich();
        _chatLog.FitContent = false;
        _chatLog.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _chatLog.CustomMinimumSize = new Vector2(0, 160);
        _chatLogView = new RichLog(_chatLog, RichLog.LogAnchor.Bottom);
        column.AddChild(_chatLog);

        var settings = AgentRuntime.Instance.Settings;
        _attachState = UiFactory.Check(Loc.T("附带局面"), settings.AttachStateInChat);
        _attachShot = UiFactory.Check(Loc.T("附带截图"), settings.AttachScreenshotInChat);
        _showThinking = UiFactory.Check(Loc.T("显示思考"), settings.ShowThinkingInChat);
        _attachState.Toggled += _ => PersistChatFlags();
        _attachShot.Toggled += _ => PersistChatFlags();
        _showThinking.Toggled += on =>
        {
            TrySaveImmediateSettings(next => next.ShowThinkingInChat = on);
            // The switch decides what the log draws, so the log redraws on the spot rather than on the
            // next turn: a player who turns reasoning on and sees nothing happen reads it as broken.
            RefreshChatLog();
        };

        column.AddChild(UiFactory.Row(_attachState, _attachShot));
        column.AddChild(_showThinking);

        // The two dials a player reaches for mid-run live with the conversation, not in the settings
        // form: how hard the model thinks, and which language it answers in. Both write through to
        // settings immediately and take effect on the next turn.
        column.AddChild(BuildChatOptionsRow(settings));
        _chatInput = UiFactory.Multiline("", 52);
        _chatInput.PlaceholderText = Loc.T("输入消息…");
        _chatInput.CustomMinimumSize = new Vector2(UiFactory.MinReflowWidth, 52);
        column.AddChild(_chatInput);
        _sendButton = UiFactory.Button(Loc.T("发送"), () => _ = SendChatAsync(), UiFactory.ButtonKind.Primary);
        var clear = UiFactory.Button(Loc.T("清空"), () => AgentRuntime.Instance.ClearChat(), UiFactory.ButtonKind.Ghost);
        column.AddChild(UiFactory.Row(_sendButton, clear));

        return HelpCard.Build(
            "play.chat",
            Loc.T("对话"),
            Loc.T("对话默认只读，提问不会出牌。想让 AI 代打一手，直接说「帮我打」。\n自动游玩时发的消息只影响之后的决策，不会同时出牌。"),
            column);
    }

    /// <summary>
    /// The chat card's option row: reply language and thinking intensity. Both are per-turn settings
    /// the player tunes while watching the model play, so they live beside the conversation rather
    /// than behind the settings form's advanced toggle.
    /// </summary>
    private Control BuildChatOptionsRow(STS2AIAgent.Config.AgentSettings settings)
    {
        var language = UiFactory.Combo();
        foreach (var (id, label) in new[]
        {
            ("auto", Loc.T("自动")),
            ("zh", "中文"),
            ("en", "English")
        })
        {
            language.AddItem(label);
            language.SetItemMetadata(language.ItemCount - 1, id);
        }

        SelectComboByMetadata(language, settings.ReplyLanguage);
        language.ItemSelected += index =>
        {
            var chosen = language.GetItemMetadata((int)index).AsString();
            TrySaveImmediateSettings(next => next.ReplyLanguage = chosen, syncCompanion: true);
        };
        _chatReplyLanguageCombo = language;

        // Thinking intensity belongs to the main model now that one model chats and plays; the combo
        // edits that model's own field, which is what the loop reads on the next request.
        var mainModel = settings.FindModel(settings.ConversationModelId);
        var intensity = ChoiceCombo(ThinkingChoices.Intensities(), mainModel?.ThinkingIntensity ?? settings.ThinkingIntensity);
        intensity.ItemSelected += index =>
        {
            var chosen = intensity.GetItemMetadata((int)index).AsString();
            var saved = TrySaveImmediateSettings(next =>
            {
                next.ThinkingIntensity = chosen;
                var target = next.FindModel(next.ConversationModelId);
                if (target != null)
                {
                    target.ThinkingIntensity = chosen;
                }
            }, syncCompanion: true);
            if (saved)
            {
                SyncModelEditorThinkingIntensity(AgentRuntime.Instance.Settings.ConversationModelId, chosen);
            }
        };
        _chatThinkingIntensityCombo = intensity;

        // One label/drop-down pair per row. All four in one row measured a 457 px minimum inside the
        // 440 px panel (two Wrapped labels floor at 120 px each), which widened the whole play page and
        // clipped the right edge of every control on it.
        var rows = UiFactory.Column();
        rows.SizeFlagsVertical = Control.SizeFlags.ShrinkBegin;
        rows.AddChild(UiFactory.Row(UiFactory.Wrapped(Loc.T("回复语言"), 12), language));
        rows.AddChild(UiFactory.Row(UiFactory.Wrapped(Loc.T("思考强度"), 12), intensity));
        return rows;
    }

    private bool TrySaveImmediateSettings(Action<AgentSettings> mutate, bool syncCompanion = false)
    {
        try
        {
            var next = CloneSettings(AgentRuntime.Instance.Settings);
            mutate(next);
            AgentRuntime.Instance.SaveSettings(next);
            if (syncCompanion) _ = SaveSettingsAndSyncJevAsync();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            WarnOnce("immediate settings save failed", ex);
            if (_saveStatus != null) _saveStatus.Text = FormatSettingsNotice();
            RefreshDynamic();
            return false;
        }
    }

    private void SyncModelEditorThinkingIntensity(string? modelId, string intensity)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return;
        var editor = _modelEditors.FirstOrDefault(e => string.Equals(e.Id, modelId, StringComparison.OrdinalIgnoreCase));
        if (editor == null || !GodotObject.IsInstanceValid(editor.ThinkingIntensity)) return;
        var wasRebuilding = _rebuildingSettings;
        _rebuildingSettings = true;
        try { SelectComboByMetadata(editor.ThinkingIntensity, intensity); }
        finally { _rebuildingSettings = wasRebuilding; }
    }

    private void RefreshChatOptions()
    {
        var settings = AgentRuntime.Instance.Settings;
        if (_chatReplyLanguageCombo != null && GodotObject.IsInstanceValid(_chatReplyLanguageCombo))
        {
            SelectComboByMetadata(_chatReplyLanguageCombo, settings.ReplyLanguage);
        }

        if (_chatThinkingIntensityCombo != null && GodotObject.IsInstanceValid(_chatThinkingIntensityCombo))
        {
            var mainModel = settings.FindModel(settings.ConversationModelId);
            SelectComboByMetadata(_chatThinkingIntensityCombo, mainModel?.ThinkingIntensity ?? settings.ThinkingIntensity);
        }

        if (_showThinking != null && GodotObject.IsInstanceValid(_showThinking))
        {
            _showThinking.SetPressedNoSignal(settings.ShowThinkingInChat);
        }
    }

    /// <summary>
    /// Draws the conversation from the runtime's snapshot.
    /// </summary>
    /// <remarks>
    /// Its own method rather than a block inside the refresh pass: the 800ms panel tick redraws the
    /// conversation too, and the two callers would otherwise be two copies of this loop. The entries
    /// go through <see cref="RichLog"/>, which leaves the label alone when nothing changed and follows
    /// the newest turn only while the reader is already at the bottom -- the old version cleared,
    /// redrew and forced the scroll down several times a second, so an earlier turn could not be read.
    /// </remarks>
    private void RefreshChatLog()
    {
        RefreshChatOptions();
        if (_chatLogView == null)
        {
            return;
        }

        var history = AgentRuntime.Instance.History;
        var showThinking = AgentRuntime.Instance.Settings.ShowThinkingInChat;
        if (_chatEmpty != null)
        {
            _chatEmpty.Visible = history.Count == 0;
        }

        var entries = new List<string>(ChatTailLimit + 2);

        // Two windows hide earlier turns: the runtime's history cap, and this log's smaller drawn
        // tail. Saying so is the difference between a log that starts mid-sentence and one the
        // player knows is a window.
        var trimmed = AgentRuntime.Instance.HistoryTrimmedCount;
        var start = Math.Max(0, history.Count - ChatTailLimit);
        var omitted = trimmed + start;
        if (omitted > 0)
        {
            entries.Add(Muted(Loc.T("已折叠更早的 {0} 条", omitted)) + "\n\n");
        }

        for (var index = start; index < history.Count; index++)
        {
            var turn = history[index];
            if (turn.Role == "thought")
            {
                if (showThinking)
                {
                    entries.Add(FormatChatBubble(Loc.T("思考"), UiFactory.Muted, turn.Text, mutedBody: true));
                }

                continue;
            }

            if (turn.Role == "action")
            {
                entries.Add(FormatChatBubble(Loc.T("动作"), UiFactory.Accent, turn.Text, mutedBody: false));
                continue;
            }

            entries.Add(FormatTurn(turn.Role == "user" ? Loc.T("你") : Loc.T("助手"), turn.Text));
        }

        // The reasoning of the request in flight, drawn after the recorded turns so it reads as what the
        // model is doing right now. It is not a history entry: the runtime drops it when the completed
        // turn records its own reasoning bubble, which is why this can never double the same thought.
        // Gated on the same switch as the recorded bubble -- the runtime already refuses to store one
        // while the switch is off, and a log that keeps a stale partial hidden is not a display either.
        var liveThought = AgentRuntime.Instance.LiveThought;
        if (showThinking && liveThought.Length > 0)
        {
            entries.Add(FormatChatBubble(Loc.T("思考中"), UiFactory.Muted, liveThought, mutedBody: true));
        }

        _chatLogView.Show(entries);
    }

    /// <summary>
    /// One non-conversational turn as the log draws it: a coloured role line, then the body, with any
    /// BBCode in either neutralised.
    /// </summary>
    private static string FormatChatBubble(string speaker, Color tone, string text, bool mutedBody)
    {
        var body = mutedBody ? Muted(text) : BbText.Escape(text);
        return BbText.Colored(tone.ToHtml(false), speaker, bold: true) + "\n" + body + "\n\n";
    }
}
