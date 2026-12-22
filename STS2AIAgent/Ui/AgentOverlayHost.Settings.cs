using Godot;
using STS2AIAgent.Agent;
using STS2AIAgent.Config;
using STS2AIAgent.Game;
using STS2AIAgent.Llm;
using STS2AIAgent.Localization;
using STS2AIAgent.Server;

namespace STS2AIAgent.Ui;

/// <summary>
/// The settings page's form: the endpoint and model editors, the role bindings, the budget fields and
/// the appearance selector, plus the harvest records that read them back.
/// </summary>
/// <remarks>
/// Split out of <c>AgentOverlayHost.Pages.cs</c> for the same reason that file was split out of the
/// host: the settings form is a third of the pages by line count and changes for its own reasons.
/// Keeping it beside the live pages meant a change to the budget hint and a change to the dashboard
/// arrived in the same diff. The harvest records live here because this file is the only thing that
/// constructs them.
/// </remarks>
internal sealed partial class AgentOverlayHost
{
    /// <summary>
    /// The settings page's scrollable form and, per section, the heading a jump button scrolls to.
    /// </summary>
    /// <remarks>
    /// The anchors exist because this is the longest page in the panel and it grows with the number of
    /// endpoints and models: a player who wants to change the play model is two screens below a player
    /// who wants to change the theme, and nothing on the page said so. The map is filled as the form
    /// is built, so a section exists in exactly one place -- the heading that is added and the entry
    /// that names it are the same call site.
    /// </remarks>
    private ScrollContainer? _settingsScroll;
    private readonly Dictionary<string, Control> _settingsAnchors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Button> _settingsJumpButtons = new(StringComparer.Ordinal);
    private bool _settingsJumpPending;

    /// <summary>Each model card's test badge, so a finished test can update it without a rebuild.</summary>
    private readonly Dictionary<string, Label> _modelTestBadges = new(StringComparer.Ordinal);

    /// <summary>
    /// The theme the swatch grid shows as selected. The player's choice, not a cache of the file.
    /// </summary>
    /// <remarks>
    /// This field is the single source of truth for the selection, and <see cref="RebuildSettingsForm"/>
    /// seeds it from settings only once. Reading it back from the runtime on every rebuild looks
    /// harmless and is not: the theme change reaches the runtime through a save that rebuilds this page,
    /// so the rebuild could observe the pre-save value and write the default back over the choice the
    /// player just made. Observed live on 2026-09-21 -- pick ivory, press Save, get slate -- and the
    /// only durable fix is to stop treating a persisted copy as the authority.
    /// </remarks>
    private string? _themeSelectedId;
    private Control? _themePicker;


    /// <summary>The selection, seeded from settings the first time this page is built.</summary>
    private string SelectedTheme => _themeSelectedId ??= OverlayThemeCatalog.DefaultId;

    /// <summary>
    /// The settings page: jump bar, scrollable form, and a footer that never scrolls away.
    /// </summary>
    /// <remarks>
    /// The footer is the point of this layout. Save used to sit at the bottom of the scrolling column,
    /// which meant that after changing anything in the top half of a long form the player had to scroll
    /// past every endpoint and model to reach the button that commits it -- and the two halves of that
    /// gesture are exactly where a change gets lost to a tab switch. Add and Test stay with it, because
    /// all three act on the form as a whole.
    /// </remarks>
    private Control BuildSettingsPage()
    {
        var page = UiFactory.Column();
        page.AddChild(BuildSettingsJumpBar());

        _settingsBody = UiFactory.PageColumn();
        _settingsScroll = UiFactory.Scroll(_settingsBody, 80);
        page.AddChild(_settingsScroll);

        // The footer is one status line and one row. The status line used to sit at the top of the
        // scrolling form, so pressing Test at the bottom put its result off screen; save and test
        // share a row, and the test button turns into its own cancel while a test runs.
        _saveStatus = UiFactory.Wrapped(_settingsDirty ? Loc.T("未保存") : Loc.T("已保存"), 12);
        // Adding is secondary to saving, so these are ghost buttons: the footer had three rows of
        // filled buttons, and Save was one bright block among them.
        var addEndpoint = UiFactory.Button(Loc.T("添加端点"), AddEndpoint, UiFactory.ButtonKind.Ghost);
        var addModel = UiFactory.Button(Loc.T("添加模型"), AddModel, UiFactory.ButtonKind.Ghost);
        var save = UiFactory.Button(Loc.T("保存设置"), SaveSettingsFromFooter, UiFactory.ButtonKind.Primary);
        var test = UiFactory.Button(Loc.T("测试主模型"), ToggleFooterModelTest);
        _footerModelTest = test;
        _goPlayButton = UiFactory.Button(Loc.T("去游玩"), () => ShowTab(OverlayTabCatalog.Play), UiFactory.ButtonKind.Primary);
        _goPlayButton.Visible = false;
        _addEndpointButton = addEndpoint;
        _addModelButton = addModel;
        page.AddChild(UiFactory.Divider());
        page.AddChild(_saveStatus);
        page.AddChild(UiFactory.Row(addEndpoint, addModel));
        page.AddChild(UiFactory.Row(save, test));
        page.AddChild(_goPlayButton);
        RebuildSettingsForm();
        return page;
    }

    /// <summary>
    /// The jump bar: one button per section, scrolling that section's heading into view.
    /// </summary>
    /// <remarks>
    /// A flow container rather than a row, for the same reason the tab row is one: five Chinese labels
    /// fit on a line and their English translations do not, and a clipped jump button is worse than a
    /// wrapped one. They are ghost buttons because they navigate rather than act -- the page's one
    /// primary action is Save, and a second filled button beside it would compete with it.
    /// </remarks>
    private Control BuildSettingsJumpBar()
    {
        var bar = new HFlowContainer
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        bar.AddThemeConstantOverride("h_separation", UiFactory.SpaceXs);
        bar.AddThemeConstantOverride("v_separation", UiFactory.SpaceXs);
        _settingsJumpButtons.Clear();
        foreach (var (id, label) in SettingsSections())
        {
            var button = UiFactory.Button(label, () => JumpToSettingsSection(id), UiFactory.ButtonKind.Ghost);
            button.SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin;
            // The section is named in the tooltip so the label can stay short enough to fit the bar.
            button.TooltipText = Loc.T("跳到「{0}」", label);
            bar.AddChild(button);
            _settingsJumpButtons[id] = button;
        }

        return bar;
    }

    /// <summary>
    /// Shows a jump button only while its section is on the form.
    /// </summary>
    /// <remarks>
    /// The endpoint, model and binding sections only exist with the advanced options shown. Their
    /// buttons used to stay on the bar regardless, so in the default view three of the seven did
    /// nothing when pressed.
    /// </remarks>
    private void RefreshSettingsJumpBar()
    {
        foreach (var (id, button) in _settingsJumpButtons)
        {
            if (GodotObject.IsInstanceValid(button))
            {
                button.Visible = _settingsAnchors.ContainsKey(id);
            }
        }
    }

    /// <summary>
    /// The page's sections, in the order the form builds them, as (anchor id, heading label).
    /// </summary>
    /// <remarks>
    /// A method rather than a field: the labels are translated, and a field would freeze them at the
    /// language the overlay was built in.
    /// </remarks>
    private static IReadOnlyList<(string Id, string Label)> SettingsSections() => new[]
    {
        ("first-run", Loc.T("快速开始")),
        ("appearance", Loc.T("外观")),
        ("experience", Loc.T("游玩体验")),
        ("endpoints", Loc.T("端点")),
        ("models", Loc.T("模型")),
        ("bindings", Loc.T("模型绑定")),
        ("jev", Loc.T("快速判断")),
        ("connect", Loc.T("MCP"))
    };

    /// <summary>
    /// Adds a section heading to the form and registers it as the anchor its jump button scrolls to.
    /// </summary>
    private void AddSettingsSection(string id, string label)
    {
        // A small group label over the cards, not a second heading beside each card's own.
        var heading = UiFactory.SectionLabel(label);
        _settingsAnchors[id] = heading;
        _settingsBody!.AddChild(heading);
    }

    /// <summary>
    /// Scrolls the named section to the top of the form.
    /// </summary>
    /// <remarks>
    /// The offset is computed and assigned rather than delegated to <c>EnsureControlVisible</c>, whose
    /// contract is "scroll the least amount that makes this visible": jumping downwards that puts the
    /// heading exactly against the bottom edge of the viewport with all of its content below the fold --
    /// reported live on 2026-09-21 as "it only pulls the heading into view". A jump has to land the
    /// heading at the top, which is what a reader means by going to a section.
    ///
    /// The scroll is handed to the next idle frame rather than done here. A control's position is only
    /// meaningful after the container that lays it out has run, and a jump from a button press happens
    /// before that -- scrolling immediately would use last frame's offsets and land short, which looks
    /// like a button that half works. The pending flag keeps a burst of clicks from queueing a scroll
    /// per click.
    /// </remarks>
    private void JumpToSettingsSection(string id)
    {
        if (_settingsScroll == null || !_settingsAnchors.TryGetValue(id, out var anchor))
        {
            return;
        }

        if (_settingsJumpPending)
        {
            return;
        }

        _settingsJumpPending = true;
        Callable.From(() =>
        {
            _settingsJumpPending = false;
            var scroll = _settingsScroll;
            if (scroll == null || !anchor.IsInsideTree())
            {
                return;
            }

            // Position within the scrolled column, then clamped so the last section cannot ask for more
            // scroll than exists -- an unclamped assignment is silently pinned by Godot, which would
            // leave a jump to the final section looking like it stopped early.
            var target = anchor.Position.Y;
            var maximum = MathF.Max(0f, scroll.GetChild<Control>(0).Size.Y - scroll.Size.Y);
            scroll.ScrollVertical = (int)Math.Clamp(target, 0f, maximum);
        }).CallDeferred();
    }

    /// <summary>
    /// The theme tiles, marking the stored selection and applying a click straight away.
    /// </summary>
    /// <remarks>
    /// The theme saves immediately. Replacing its swatches leaves the rest of the form's controls,
    /// dirty flag and unfinished input intact.
    /// </remarks>
    private Control BuildThemePicker()
    {
        return _themePicker = UiFactory.ThemeSwatchPicker(OverlayThemeCatalog.All, SelectedTheme, ApplyThemeChoice);
    }

    /// <summary>
    /// Selects a theme, repaints the window in it immediately, and writes it to the settings file.
    /// </summary>
    /// <remarks>
    /// The choice is saved on the spot rather than waiting for the page's Save. It is the one setting
    /// here that gives immediate, whole-window feedback -- press a tile and the panel changes colour --
    /// so a player who likes what they see has no reason to look for a Save button, and one who closes
    /// the game without pressing it loses the choice. Reported live on 2026-09-21 as "the theme jumps
    /// back to the default after saving", which was the player discovering that the preview was never
    /// persisted at all.
    ///
    /// <see cref="RepaintForPalette"/> is what makes the change reach controls that already exist; a
    /// palette is read when a control is built, so switching it alone would leave every visible
    /// stylebox in the previous theme.
    /// </remarks>
    private void ApplyThemeChoice(string id)
    {
        var themeId = OverlayThemeCatalog.Normalize(id);
        if (!PersistThemeChoice(themeId)) return;
        _themeSelectedId = themeId;
        UiFactory.UseTheme(SelectedTheme);
        // The host's Godot theme carries the scroll bars, popups, tooltips and switch icons; it is
        // built from the palette, so it is rebuilt with it.
        if (_host != null) _host.Theme = OverlayGodotTheme.Build();
        // From the host, not the panel: the chat footer is a sibling of the panel rather than a child
        // of it, so a walk rooted at the panel left its buttons painted in the previous palette --
        // observed live on 2026-09-21 as a grey-on-grey Hide button under the light theme.
        RepaintForPalette(_host);
        // Replace only the swatches. Rebuilding the whole form loses partial numeric input,
        // focus and scroll state, even if a typed settings draft is copied first.
        var previous = _themePicker;
        var parent = previous?.GetParent();
        if (parent != null && previous != null)
        {
            var index = previous.GetIndex();
            parent.RemoveChild(previous);
            previous.QueueFree();
            var replacement = BuildThemePicker();
            parent.AddChild(replacement);
            parent.MoveChild(replacement, index);
        }
    }

    /// <summary>
    /// Writes the chosen theme to the settings file, leaving every other field alone.
    /// </summary>
    /// <remarks>
    /// Copy persisted settings rather than harvesting the form. Unfinished endpoint, model and
    /// budget edits remain in their controls until the player saves the form.
    /// </remarks>
    private bool PersistThemeChoice(string themeId)
    {
        var settings = CloneSettings(AgentRuntime.Instance.Settings);
        settings.OverlayTheme = themeId;
        try
        {
            AgentRuntime.Instance.SaveSettings(settings);
            if (_saveStatus != null) _saveStatus.Text = Loc.T(_settingsDirty ? "未保存" : "已保存");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (_saveStatus != null) _saveStatus.Text = FormatSettingsNotice();
            return false;
        }
    }

    /// <summary>
    /// Re-applies the active palette to controls that were built under the previous one.
    /// </summary>
    /// <remarks>
    /// Walks the built tree rather than tracking a list of controls: every control already knows which
    /// kind it is, and a registry would be a second thing to keep in step with the builders. Labels
    /// take the theme's text or muted colour according to how they were created, which is the only
    /// property that tells a heading from a hint.
    ///
    /// The tree walk is necessary because a palette is read when a control is built. Switching it
    /// alone would leave every visible stylebox in the previous theme, which is what made the first
    /// version of the live switch look like it did nothing.
    /// </remarks>
    private static void RepaintForPalette(Node? root)
    {
        if (root == null)
        {
            return;
        }

        foreach (var child in root.GetChildren())
        {
            // The derived kinds are matched before Button: CheckBox and OptionButton both inherit from
            // it, so a Button arm written first would swallow them and repaint them as plain buttons.
            switch (child)
            {
                case Godot.CheckBox check:
                    UiFactory.ReapplyCheckTheme(check);
                    break;
                case Godot.OptionButton combo:
                    UiFactory.ReapplyComboTheme(combo);
                    break;
                case Godot.LineEdit line:
                    UiFactory.ReapplyLineTheme(line);
                    break;
                case Godot.TextEdit multiline:
                    UiFactory.ReapplyMultilineTheme(multiline);
                    break;
                case Godot.Button button:
                    UiFactory.ReapplyButtonTheme(button);
                    break;
                case Godot.Label label:
                    UiFactory.ReapplyLabelTheme(label);
                    break;
                case Godot.RichTextLabel rich:
                    UiFactory.ReapplyRichTheme(rich);
                    break;
                case Godot.Panel panel:
                    UiFactory.ReapplyPanelTheme(panel);
                    break;
                case Godot.PanelContainer container:
                    UiFactory.ReapplySurfaceTheme(container);
                    break;
            }

            RepaintForPalette(child);
        }
    }

    private void RebuildSettingsForm()
    {
        if (_settingsBody == null)
        {
            return;
        }

        _rebuildingSettings = true;
        try
        {
        foreach (var child in _settingsBody.GetChildren().ToArray())
        {
            _settingsBody.RemoveChild(child);
            child.QueueFree();
        }

        _quickProvider = null;
        _quickDirty = false;
        _conversationCombo = null;
        _visionCombo = null;
        _maxTokensEdit = _maxRequestsEdit = _maxOutputTokensEdit = _llmTimeoutEdit = _minDecisionIntervalEdit = _hotkeyEdit = null;
        _experienceCard = null;
        _playerPreferencesEdit = null;
        _playerPreferencesCounter = null;
        _economyPresetButton = _balancedPresetButton = _pushPresetButton = null;
        _modelTestButtons.Clear();
        _modelTestBadges.Clear();
        _endpointEditors.Clear();
        _modelEditors.Clear();
        _settingsAnchors.Clear();
        var settings = CloneSettings(AgentRuntime.Instance.Settings);
        var firstRun = FirstRunSetup.Evaluate(settings);

        // The save status lives in the footer (see BuildSettingsPage), so a rebuild only resets its text.
        if (_saveStatus != null) _saveStatus.Text = _settingsDirty ? Loc.T("未保存") : Loc.T("已保存");
        _settingsLoadNotice = UiFactory.Wrapped(FormatSettingsNotice(), 12);
        _settingsLoadNotice.Visible = _settingsLoadNotice.Text.Length > 0;
        _settingsBody.AddChild(_settingsLoadNotice);
        AddSettingsSection("first-run", Loc.T("快速开始"));
        var nextStep = firstRun.Play.Status == "failed" && !string.IsNullOrWhiteSpace(firstRun.Play.NextStep)
            ? UiFactory.Wrapped(Loc.T("下一步：{0}", firstRun.Play.NextStep), 12)
            : null;
        if (!_showAdvancedValue)
        {
            // Quick setup binds one model to every role, so the card carries a single verdict line
            // instead of a separate status card listing the same model three times.
            _conversationTest = _playTest = _visionTest = null;
            _settingsBody.AddChild(BuildQuickSetupCard(settings, nextStep));
        }
        else
        {
            _quickTestBadge = null;
            _conversationTest = UiFactory.Wrapped(ModelRoleProbe.FormatLine(firstRun.Conversation), 12);
            _playTest = UiFactory.Wrapped(ModelRoleProbe.FormatLine(firstRun.Play), 12);
            _visionTest = UiFactory.Wrapped(ModelRoleProbe.FormatLine(firstRun.Vision), 12);
            var modelStatus = new List<Control> { _conversationTest, _playTest, _visionTest };
            if (nextStep != null) modelStatus.Add(nextStep);
            var statusHelp = Loc.T("「测试」会真实调用该模型：先测连通，再测工具调用。不支持工具调用的模型无法自动游玩。\n「测试主模型」测的是当前主模型。")
                + "\n" + Loc.T("四步：① 在「端点」填地址和 Key（本地服务可留空 Key）② 在「模型」添加模型并绑定端点 ③ 点模型卡片上的「测试」，通过会显示「已验证」④ 在「模型绑定」选主模型并保存。\n然后到「游玩」页开始自动游玩。双人游玩：把游玩页顶部切到「多人」再邀请 AI 队友。");
            _settingsBody.AddChild(HelpCard.Build("settings.status", Loc.T("模型状态"), statusHelp, modelStatus.ToArray()));
        }

        // Removing a bound model reports all affected roles. That sentence must reflow instead of
        // stretching the settings column and clipping the controls on every other page.
        _deleteWarning = UiFactory.Wrapped("", 12);
        // Hidden while empty: an empty label still takes a line, plus the page's gap on each side.
        _deleteWarning.Visible = false;
        _settingsBody.AddChild(_deleteWarning);

        // Appearance sits above the endpoint forms on purpose: it is the one setting on this page a
        // player changes for fun rather than to make the agent work, and it should not be behind the
        // advanced toggle that hides the budget knobs.
        //
        // Drawn as swatches rather than a drop-down: "Crimson" and "Emerald" are words, and the thing
        // being chosen is a colour scheme. The tiles are rebuilt on click rather than restyled, which
        // is why the selection lives in a field -- the control that was clicked is freed by the
        // rebuild that follows it.
        // Seeded once, from the file. A rebuild must not overwrite the player's own selection with the
        // last persisted value: the theme change reaches the runtime through a save that rebuilds this
        // page, so a rebuild that re-reads it can write the default back over the choice it just
        // handled. See the field's remarks.
        _themeSelectedId ??= OverlayThemeCatalog.Normalize(settings.OverlayTheme);
        AddSettingsSection("appearance", Loc.T("外观"));
        // The section label already says 外观; the card names what it holds.
        var appearanceCard = UiFactory.Card(Loc.T("主题"), BuildThemePicker());
        _settingsBody.AddChild(appearanceCard);
        AddSettingsSection("experience", Loc.T("游玩体验"));
        _settingsBody.AddChild(BuildExperienceCard(settings));

        if (_showAdvancedValue)
        {
        AddSettingsSection("endpoints", Loc.T("端点"));
        for (var i = 0; i < settings.Endpoints.Count; i++)
        {
            _settingsBody.AddChild(BuildEndpointCard(settings.Endpoints[i], i));
        }

        AddSettingsSection("models", Loc.T("模型"));
        for (var i = 0; i < settings.Models.Count; i++)
        {
            _settingsBody.AddChild(BuildModelCard(settings.Models[i], i, settings));
        }

        AddSettingsSection("bindings", Loc.T("模型绑定"));
        _conversationCombo = FillModelCombo(settings, settings.ConversationModelId, includeEmpty: false);
        _settingsBody.AddChild(Labeled(Loc.T("主模型"), _conversationCombo));
        WatchCombo(_conversationCombo);
        }
        _showAdvanced = UiFactory.Check(Loc.T("显示高级选项"), _showAdvancedValue);
        _showAdvanced.Toggled += on =>
        {
            FlushSettingsIfDirty();
            if (_settingsDirty) { _showAdvanced.SetPressedNoSignal(_showAdvancedValue); return; }
            _showAdvancedValue = on;
            RebuildSettingsForm();
        };
        _settingsBody.AddChild(_showAdvanced);
        if (_showAdvancedValue)
        {
            var advanced = new List<Control>();
            _visionCombo = FillModelCombo(settings, settings.VisionModelId, includeEmpty: true);
            advanced.Add(Labeled(Loc.T("视觉模型（可选）"), _visionCombo));
            WatchCombo(_visionCombo);
            _hotkeyEdit = UiFactory.Line(settings.Hotkey, "F8");
            WatchLine(_hotkeyEdit);
            advanced.Add(Labeled(Loc.T("显示/隐藏热键"), _hotkeyEdit));
            _maxTokensEdit = UiFactory.Line(settings.MaxSessionTokens?.ToString() ?? "", Loc.T("不限（留空或0）"));
            _maxRequestsEdit = UiFactory.Line(settings.MaxSessionRequests?.ToString() ?? "", Loc.T("不限（留空或0）"));
            WatchLine(_maxTokensEdit);
            WatchLine(_maxRequestsEdit);
            advanced.Add(Labeled(Loc.T("Token 上限"), _maxTokensEdit));
            advanced.Add(Labeled(Loc.T("请求上限"), _maxRequestsEdit));
            _maxOutputTokensEdit = UiFactory.Line(settings.MaxOutputTokens?.ToString() ?? "", Loc.T("默认 8192（留空或0不限）"));
            WatchLine(_maxOutputTokensEdit);
            advanced.Add(Labeled(Loc.T("单次输出上限"), _maxOutputTokensEdit));
            _llmTimeoutEdit = UiFactory.Line(settings.LlmRequestTimeoutSeconds?.ToString() ?? "", Loc.T("默认 600 秒"));
            WatchLine(_llmTimeoutEdit);
            advanced.Add(Labeled(Loc.T("请求超时（秒）"), _llmTimeoutEdit));
            _minDecisionIntervalEdit = UiFactory.Line(SettingsInput.FormatOptionalIntervalSeconds(settings.MinDecisionIntervalSeconds), Loc.T("不限（留空或0）"));
            WatchLine(_minDecisionIntervalEdit);
            advanced.Add(Labeled(Loc.T("最小决策间隔（秒）"), _minDecisionIntervalEdit));
            _budgetHint = UiFactory.Wrapped(_budgetInputError ?? "", 11);
            _budgetHint.Visible = !string.IsNullOrWhiteSpace(_budgetInputError);
            advanced.Add(_budgetHint);
            _settingsResetStatsButton = UiFactory.Button(Loc.T(SessionBudgetLimits.ResetStatsActionLabel), ResetSessionStatsFromUi);
            advanced.Add(_settingsResetStatsButton);
            _proactiveChatToggle = UiFactory.Check(Loc.T("AI 主动发言"), settings.ProactiveChatEnabled);
            WatchCheck(_proactiveChatToggle);
            advanced.Add(_proactiveChatToggle);
            _proactiveToneCombo = UiFactory.Combo();
            foreach (var option in ProactiveChatTones.Options)
            {
                _proactiveToneCombo.AddItem(option.Label);
                _proactiveToneCombo.SetItemMetadata(_proactiveToneCombo.ItemCount - 1, option.Id);
            }

            SelectByText(_proactiveToneCombo, ProactiveChatTones.Label(settings.ProactiveChatTone));
            WatchCombo(_proactiveToneCombo);
            advanced.Add(Labeled(Loc.T("发言风格"), _proactiveToneCombo));
            advanced.Add(UiFactory.Button(Loc.T("重置窗口位置"), ResetPlacement));
            // Wrapped: a Windows profile path is one long word wider than the panel.
            advanced.Add(UiFactory.Wrapped(Loc.T("配置文件：{0}", AgentRuntime.Instance.SettingsPath), 11));
            _settingsBody.AddChild(HelpCard.Build(
                "settings.advanced",
                Loc.T("高级"),
                Loc.T("视觉：不勾选模型的「视觉」、也不配视觉模型时，仍可用精简状态和工具打完全部流程。\n预算：达到上限会自动停止游玩并提示；填错会保留原上限，不会变成不限。\n请求超时：服务商长时间没有响应时，按此时长报错。\nAI 主动发言：默认关闭；开启后只在战斗开始和结束各说一句，每次自动游玩最多 6 句，间隔至少 75 秒，不会代打，也受预算限制。\n窗口位置：拖动标题栏移动，位置会保存。"),
                advanced.ToArray()));
        }
        else
        {
            _visionCombo = null;
            _hotkeyEdit = null;
            _maxTokensEdit = null;
            _maxRequestsEdit = null;
            _maxOutputTokensEdit = null;
            _llmTimeoutEdit = null;
            _minDecisionIntervalEdit = null;
            _budgetHint = null;
            _settingsResetStatsButton = null;
            _proactiveChatToggle = null;
            _proactiveToneCombo = null;
        }

        AddSettingsSection("jev", Loc.T("快速判断"));
        _settingsBody.AddChild(BuildJevSection(settings));

        AddSettingsSection("connect", Loc.T("MCP"));
        _settingsBody.AddChild(BuildConnectSection());
        }
        finally
        {
            _rebuildingSettings = false;
        if (_addEndpointButton != null) _addEndpointButton.Visible = _showAdvancedValue;
        if (_addModelButton != null) _addModelButton.Visible = _showAdvancedValue;
        RefreshSettingsJumpBar();
        RefreshModelTestControls();
        }
    }

    /// <summary>
    /// The connect section: the MCP service switch and the client configuration to paste into an
    /// external client. Moved into settings from its own tab; the settings page's scroll carries it.
    /// </summary>
    private Control BuildConnectSection()
    {
        var page = UiFactory.PageColumn();
        _mcpToggle = UiFactory.Check(Loc.T("启用 MCP"), AgentRuntime.Instance.McpRunning);
        _mcpToggle.Toggled += on => AgentRuntime.Instance.SetMcpEnabled(on);
        _mcpStatus = UiFactory.Wrapped(AgentRuntime.Instance.McpStatus, UiFactory.FontBody);
        _apiAddressLabel = UiFactory.Wrapped(Loc.T("本机 API：{0}", HttpServer.Instance.Prefix), UiFactory.FontCaption);

        _mcpInfoBox = UiFactory.Column();
        _mcpUrlLabel = UiFactory.Label("", UiFactory.FontBody);
        _mcpInfoBox.AddChild(_mcpUrlLabel);
        // One switch per client: each wants the same address in its own format (a CLI command, a JSON
        // block, a TOML table), and the generic JSON left Claude Code and Codex users to translate it.
        var clientNames = new List<string>();
        var selectedClient = 0;
        for (var i = 0; i < NativeMcpServer.ConfigClients.Length; i++)
        {
            clientNames.Add(NativeMcpServer.ConfigClients[i].Name);
            if (NativeMcpServer.ConfigClients[i].Id == _mcpClient) selectedClient = i;
        }

        _mcpInfoBox.AddChild(UiFactory.SegmentedSwitch(clientNames, selectedClient, index =>
        {
            _mcpClient = NativeMcpServer.ConfigClients[index].Id;
            RefreshConnectSection();
        }));
        var copyUrl = UiFactory.Button(Loc.T("复制地址"), () =>
        {
            var url = AgentRuntime.Instance.McpUrl;
            if (!string.IsNullOrWhiteSpace(url))
            {
                CopyText(url);
            }
        });
        var copyCfg = UiFactory.Button(Loc.T("复制配置"), () => CopyText(AgentRuntime.Instance.McpClientConfigFor(_mcpClient)), UiFactory.ButtonKind.Primary);
        _mcpConfigEdit = UiFactory.Multiline("", 120);
        _mcpConfigEdit.Editable = false;
        _mcpInfoBox.AddChild(_mcpConfigEdit);
        _mcpInfoBox.AddChild(UiFactory.Row(copyCfg, copyUrl));

        page.AddChild(HelpCard.Build(
            "settings.mcp",
            Loc.T("MCP 服务"),
            Loc.T("游戏内自动游玩和一起玩都不需要 MCP，只有 Claude Code / Cursor / Codex 等外部客户端才需要。\n打开后选你的客户端再复制配置：Claude Code 在终端运行这条命令，Cursor 贴进 mcp.json，Codex 贴进 ~/.codex/config.toml。服务只监听本机 127.0.0.1。\n本机 HTTP API 始终可用（GET /health /state，POST /action）；MCP 打开后才会在同一端口提供 /mcp。地址以本页复制为准。\nPython sidecar 仅支持 stdio / layered / full。"),
            _mcpToggle,
            _mcpStatus,
            _apiAddressLabel));
        // The whole card follows the switch, not just its contents: with MCP off it used to stay on
        // the page as an empty titled box.
        _mcpClientCard = UiFactory.Card(Loc.T("客户端配置"), _mcpInfoBox);
        _mcpClientCard.Visible = AgentRuntime.Instance.McpRunning;
        page.AddChild(_mcpClientCard);
        return page;
    }

    private Control BuildEndpointCard(LlmEndpoint endpoint, int index)
    {
        var box = new PanelContainer();
        UiFactory.TagSurface(box, UiFactory.SurfaceRole.ChromeRaised, UiFactory.RadiusCard);
        var column = UiFactory.Column();
        var name = UiFactory.Line(endpoint.Name, Loc.T("名称"));
        var url = UiFactory.Line(endpoint.BaseUrl, "https://api.openai.com/v1");
        var key = UiFactory.Line(endpoint.ApiKey, "API Key", secret: true);
        WatchLine(name);
        WatchLine(url);
        WatchLine(key);
        var enabled = UiFactory.Check(Loc.T("启用"), endpoint.Enabled);
        WatchCheck(enabled);
        var remove = UiFactory.Button(Loc.T("删除"), () => RemoveEndpoint(index));
        column.AddChild(UiFactory.Row(name, enabled, remove));
        column.AddChild(url);
        column.AddChild(key);
        var protocol = ChoiceCombo(ThinkingChoices.EndpointProtocols(), endpoint.ThinkingProtocol);
        WatchCombo(protocol);
        if (_showAdvancedValue) column.AddChild(Labeled(Loc.T("思考参数格式"), protocol));
        box.AddChild(column);
        _endpointEditors.Add(new EndpointEditors(endpoint.Id, name, url, key, enabled, protocol));
        return box;
    }

    private Control BuildModelCard(LlmModelConfig model, int index, AgentSettings settings)
    {
        var box = new PanelContainer();
        UiFactory.TagSurface(box, UiFactory.SurfaceRole.ChromeRaised, UiFactory.RadiusCard);
        var column = UiFactory.Column();
        var display = UiFactory.Line(model.DisplayName, Loc.T("显示名"));
        var modelName = UiFactory.Line(model.Model, Loc.T("模型名"));
        WatchLine(display);
        WatchLine(modelName);
        var endpointCombo = UiFactory.Combo();
        BoundRowCombo(endpointCombo);
        var selectedEndpointIndex = -1;
        for (var i = 0; i < settings.Endpoints.Count; i++)
        {
            var endpoint = settings.Endpoints[i];
            endpointCombo.AddItem(string.IsNullOrWhiteSpace(endpoint.Name) ? endpoint.Id : endpoint.Name);
            endpointCombo.SetItemMetadata(i, endpoint.Id);
            if (string.Equals(endpoint.Id, model.EndpointId, StringComparison.OrdinalIgnoreCase))
            {
                selectedEndpointIndex = i;
            }
        }

        if (selectedEndpointIndex < 0)
        {
            var missingEndpoint = string.IsNullOrWhiteSpace(model.EndpointId)
                ? Loc.T("(未绑定端点)")
                : Loc.T("(端点不可用：{0})", model.EndpointId);
            endpointCombo.AddItem(missingEndpoint);
            endpointCombo.SetItemMetadata(endpointCombo.ItemCount - 1, model.EndpointId ?? "");
            selectedEndpointIndex = endpointCombo.ItemCount - 1;
        }

        endpointCombo.Selected = selectedEndpointIndex;
        WatchCombo(endpointCombo);

        var vision = UiFactory.Check(Loc.T("视觉"), model.SupportsVision);
        WatchCheck(vision);
        var thinkingMode = ChoiceCombo(ThinkingChoices.ModelModes(), model.ThinkingMode);
        WatchCombo(thinkingMode);
        var thinkingIntensity = ChoiceCombo(ThinkingChoices.Intensities(), model.ThinkingIntensity);
        WatchCombo(thinkingIntensity);
        var contextWindow = UiFactory.Line(model.ContextWindow?.ToString() ?? "", Loc.T("默认 256000"));
        WatchLine(contextWindow);
        var remove = UiFactory.Button(Loc.T("删除"), () => RemoveModel(index));

        // The per-model test: a real ping plus a real tool-calling probe, and the badge beside it is
        // the recorded verdict for exactly this endpoint+model+key. The badge lives on the card
        // because "which model is proven" is the question the player asks while looking at the card,
        // not while reading a summary paragraph at the top of the page.
        var testButton = UiFactory.Button(Loc.T("测试"), () => _ = TestModelFromUiAsync(model.Id), UiFactory.ButtonKind.Ghost);
        _modelTestButtons.Add(testButton);
        testButton.Disabled = _modelTestCancellation != null;
        var badge = UiFactory.Wrapped("", UiFactory.FontCaption);
        ShowBadge(badge, ModelTestBadge(model.Id));
        _modelTestBadges[model.Id] = badge;
        column.AddChild(UiFactory.Row(display, remove));
        column.AddChild(UiFactory.Row(modelName, endpointCombo));
        column.AddChild(BuildModelBrowser(modelName, endpointCombo, () =>
        {
            var id = endpointCombo.GetItemMetadata(endpointCombo.Selected).AsString();
            var editor = _endpointEditors.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
            return editor == null ? ("", "") : (editor.Url.Text, editor.Key.Text);
        }, MarkSettingsDirty, _endpointEditors.SelectMany(e => new[] { e.Url, e.Key }).ToArray()));
        column.AddChild(UiFactory.Row(testButton));
        column.AddChild(badge);
        if (_showAdvancedValue)
        {
            column.AddChild(UiFactory.Row(vision));
            column.AddChild(Labeled(Loc.T("思考参数格式（本模型）"), thinkingMode));
            column.AddChild(Labeled(Loc.T("思考强度"), thinkingIntensity));
            column.AddChild(Labeled(Loc.T("上下文窗口"), contextWindow));
        }
        box.AddChild(column);
        _modelEditors.Add(new ModelEditors(model.Id, display, modelName, endpointCombo, vision, thinkingMode, thinkingIntensity, contextWindow));
        return box;
    }

    /// <summary>
    /// Reads every editor on the settings form into a fresh settings clone. Lives beside the form
    /// that builds those editors: a field added to the form without a harvest line here is a setting
    /// that silently never saves, and the two belong in one file so that mistake is visible.
    /// </summary>
    private AgentSettings HarvestSettings()
    {
        var current = HarvestQuickSetup(CloneSettings(AgentRuntime.Instance.Settings));
        // Matched by id, not only by position: the settings can change underneath an open form, and a
        // purely positional match would write one endpoint's editors into another if the list moved.
        for (var i = 0; i < _endpointEditors.Count; i++)
        {
            var editor = _endpointEditors[i];
            var endpoint = MatchById(current.Endpoints, i, editor.Id, item => item.Id);
            if (endpoint == null)
            {
                continue;
            }

            endpoint.Name = editor.Name.Text.Trim();
            endpoint.BaseUrl = editor.Url.Text.Trim();
            endpoint.ApiKey = editor.Key.Text;
            endpoint.Enabled = editor.Enabled.ButtonPressed;
            endpoint.ThinkingProtocol = SelectedMetadata(editor.Protocol);
        }

        for (var i = 0; i < _modelEditors.Count; i++)
        {
            var editor = _modelEditors[i];
            var model = MatchById(current.Models, i, editor.Id, item => item.Id);
            if (model == null)
            {
                continue;
            }

            model.DisplayName = editor.Display.Text.Trim();
            model.Model = editor.ModelName.Text.Trim();
            model.SupportsVision = editor.Vision.ButtonPressed;
            // SupportsTools is not harvested from a checkbox anymore: the per-model test's
            // tool-calling probe is the authority, and a hand tick could claim a capability the
            // provider does not have.
            model.ThinkingMode = SelectedMetadata(editor.ThinkingMode);
            model.ThinkingIntensity = SelectedMetadata(editor.ThinkingIntensity);
            model.ContextWindow = int.TryParse(editor.ContextWindow.Text.Trim(), out var contextWindow) && contextWindow > 0
                ? contextWindow
                : null;
            if (editor.Endpoint.Selected >= 0)
            {
                model.EndpointId = editor.Endpoint.GetItemMetadata(editor.Endpoint.Selected).AsString();
            }
        }

        if (_conversationCombo != null)
        {
            current.ConversationModelId = EmptyToNull(SelectedMetadata(_conversationCombo));
        }

        // One main model plays and chats: the play-role combo is gone from the page, and the stored
        // PlayModelId is cleared so the runtime's fallback (play = conversation) is the only rule.
        if (_showAdvancedValue) current.PlayModelId = null;

        if (_visionCombo != null)
        {
            current.VisionModelId = EmptyToNull(SelectedMetadata(_visionCombo));
        }
        current.ThinkingIntensity = current.FindModel(current.ConversationModelId)?.ThinkingIntensity
            ?? current.ThinkingIntensity;
        if (_hotkeyEdit != null)
        {
            current.Hotkey = _hotkeyEdit.Text.Trim() is { Length: > 0 } hotkey ? hotkey : "F8";
        }

        if (_proactiveChatToggle != null)
        {
            current.ProactiveChatEnabled = _proactiveChatToggle.ButtonPressed;
        }

        if (_companionChoiceToggle != null)
        {
            current.CompanionAutoSelectCharacter = !_companionChoiceToggle.ButtonPressed;
        }

        if (_proactiveToneCombo != null)
        {
            current.ProactiveChatTone = ProactiveChatTones.Normalize(SelectedMetadata(_proactiveToneCombo));
        }

        // The swatch grid keeps the selection in a field rather than in a control: the tile that was
        // clicked is freed by the rebuild that follows it. Normalised on the way in, so an id this
        // build does not know cannot be written back out and leave the next start choosing between a
        // stored value and a drawn one.
        current.OverlayTheme = OverlayThemeCatalog.Normalize(SelectedTheme);

        current.AttachStateInChat = _attachState?.ButtonPressed ?? true;
        current.AttachScreenshotInChat = _attachShot?.ButtonPressed ?? false;
        _budgetInputError = null;
        if (_maxTokensEdit != null || _maxRequestsEdit != null)
        {
            if (!SessionBudgetLimits.TryHarvestBudget(
                    current,
                    _maxTokensEdit?.Text,
                    _maxRequestsEdit?.Text,
                    out var budgetError))
            {
                _budgetInputError = budgetError;
            }
        }

        if (_maxOutputTokensEdit != null)
        {
            var rawOutputCap = _maxOutputTokensEdit.Text.Trim();
            if (rawOutputCap.Length == 0)
            {
                current.MaxOutputTokens = null;
            }
            else if (int.TryParse(rawOutputCap, out var outputTokens))
            {
                current.MaxOutputTokens = outputTokens > 0
                    ? Math.Min(outputTokens, AgentSettings.MaxMaxOutputTokens)
                    : null;
            }
        }

        if (_llmTimeoutEdit != null)
        {
            current.LlmRequestTimeoutSeconds =
                int.TryParse(_llmTimeoutEdit.Text.Trim(), out var seconds) && seconds > 0
                    ? Math.Min(seconds, 3600)
                    : null;
        }

        if (_minDecisionIntervalEdit != null &&
            SettingsInput.TryParseOptionalIntervalSeconds(_minDecisionIntervalEdit.Text, out var minInterval))
        {
            current.MinDecisionIntervalSeconds = minInterval;
        }

        if (_playerPreferencesEdit != null)
        {
            current.PlayerPreferences = _playerPreferencesEdit.Text;
        }

        ModelRoleProbe.InvalidateMismatched(current);

        if (_jevBaseUrlEdit != null)
        {
            current.JevBaseUrl = _jevBaseUrlEdit.Text.Trim();
        }

        if (_jevApiKeyEdit != null)
        {
            current.JevApiKey = _jevApiKeyEdit.Text.Trim();
            RememberJevKey();
            current.JevProviderKeys = new Dictionary<string, string>(_jevKeys, StringComparer.OrdinalIgnoreCase);
        }

        if (_jevProtocolCombo != null)
        {
            current.JevProtocol = _jevProtocolCombo.Selected == 1 ? JevProtocol.OpenAiDecisions : JevProtocol.SystemOne;
        }

        if (_jevModelEdit != null)
        {
            current.JevModel = _jevModelEdit.Text.Trim();
        }

        // Locale-independent and range-checked; see SettingsInput. An unreadable value keeps the old one.
        if (_jevThresholdEdit != null &&
            SettingsInput.TryParseThreshold(_jevThresholdEdit.Text, out var threshold))
        {
            current.JevConfidenceThreshold = threshold;
        }

        if (_jevTimeoutEdit != null)
        {
            current.JevRequestTimeoutSeconds =
                int.TryParse(_jevTimeoutEdit.Text.Trim(), out var jevSeconds) && jevSeconds > 0
                    ? Math.Min(jevSeconds, 3600)
                    : null;
        }

        return current;
    }

    private static AgentSettings CloneSettings(AgentSettings source)
    {
        // The copy lives in Config so the executable test project can cover it.
        return SettingsClone.Clone(source);
    }

}
