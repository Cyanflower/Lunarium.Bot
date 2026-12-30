using System.Reflection;
using System.Text.Json;
using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using Lunarium.Bot.AI;
using Lunarium.Bot.AI.Interaction;
using Lunarium.Bot.Framework;
using Lunarium.Bot.Framework.Configuration;
using Lunarium.Bot.Framework.Interaction;
using Lunarium.Bot.Moderation.AppInteraction;
using Lunarium.Bot.Moderation.InteractionSession;
using Lunarium.Bot.Moderation.Model;
using Lunarium.Logging;
using Microsoft.Extensions.DependencyInjection;

namespace Lunarium.Bot.Moderation.Tests;

public sealed class ConfigEditorTests
{
    private const ulong ConfiguredGuildId = 10001UL;
    private const ulong UnconfiguredGuildId = 20002UL;
    private const ulong OtherGuildId = 30003UL;
    private const ulong StaffCommandChannelId = 50001UL;
    private const ulong WrongChannelId = 59999UL;
    private const ulong StaffRoleId = 60001UL;
    private const ulong DeployerUserId = 1001UL;
    private const ulong PrimaryMaintainerUserId = 1002UL;
    private const ulong StaffUserId = 2001UL;
    private const ulong StrangerUserId = 9999UL;

    [Fact]
    public void ModerationThresholdLimits_MatchesRuleThresholdsValidateBoundaries()
    {
        var minValid = new RuleThresholds
        {
            MinSubstantiveChars = ModerationThresholdLimits.MinSubstantiveCharsMin,
            BurstMergeMinutes = ModerationThresholdLimits.BurstMergeMinutesMin,
            OpOtherReplyExemptMinutes = ModerationThresholdLimits.OpOtherReplyExemptMinutesMin,
            CleanResetDays = ModerationThresholdLimits.CleanResetDaysMin,
            NonOpSingleThreadMaxPerHour = ModerationThresholdLimits.NonOpSingleThreadMaxPerHourMin,
            NonOpSingleThreadMaxPerDay = ModerationThresholdLimits.NonOpSingleThreadMaxPerDayMin,
            CrossThreadWindowMinutes = ModerationThresholdLimits.CrossThreadWindowMinutesMin,
            CrossThreadMinThreads = ModerationThresholdLimits.CrossThreadMinThreadsMin,
            NewThreadMaxAgeDays = ModerationThresholdLimits.NewThreadMaxAgeDaysMin,
            NewThreadMaxPerHour = ModerationThresholdLimits.NewThreadMaxPerHourMin,
            NewThreadMaxPerDay = ModerationThresholdLimits.NewThreadMaxPerDayMin,
            OldThreadImmediateCooldownMinutes = ModerationThresholdLimits.OldThreadImmediateCooldownMinutesMin,
            OldThreadSoftCooldownMinutes = ModerationThresholdLimits.OldThreadSoftCooldownMinutesMin,
            OldThreadSoftViolationMinCount = ModerationThresholdLimits.OldThreadSoftViolationMinCountMin,
            OldMultiRhythmAWindowMinutes = ModerationThresholdLimits.OldMultiRhythmAWindowMinutesMin,
            OldMultiRhythmAMaxBumps = ModerationThresholdLimits.OldMultiRhythmAMaxBumpsMin,
            OldMultiRhythmBWindowMinutes = ModerationThresholdLimits.OldMultiRhythmBWindowMinutesMin,
            OldMultiRhythmBMaxBumps = ModerationThresholdLimits.OldMultiRhythmBMaxBumpsMin,
        };
        Assert.Empty(ConfigValidation.Validate(minValid));

        var maxValid = new RuleThresholds
        {
            MinSubstantiveChars = ModerationThresholdLimits.MinSubstantiveCharsMax,
            BurstMergeMinutes = ModerationThresholdLimits.BurstMergeMinutesMax,
            OpOtherReplyExemptMinutes = ModerationThresholdLimits.OpOtherReplyExemptMinutesMax,
            CleanResetDays = ModerationThresholdLimits.CleanResetDaysMax,
            NonOpSingleThreadMaxPerHour = ModerationThresholdLimits.NonOpSingleThreadMaxPerHourMax,
            NonOpSingleThreadMaxPerDay = ModerationThresholdLimits.NonOpSingleThreadMaxPerDayMax,
            CrossThreadWindowMinutes = ModerationThresholdLimits.CrossThreadWindowMinutesMax,
            CrossThreadMinThreads = ModerationThresholdLimits.CrossThreadMinThreadsMax,
            NewThreadMaxAgeDays = ModerationThresholdLimits.NewThreadMaxAgeDaysMax,
            NewThreadMaxPerHour = ModerationThresholdLimits.NewThreadMaxPerHourMax,
            NewThreadMaxPerDay = ModerationThresholdLimits.NewThreadMaxPerDayMax,
            OldThreadImmediateCooldownMinutes = ModerationThresholdLimits.OldThreadImmediateCooldownMinutesMax,
            OldThreadSoftCooldownMinutes = ModerationThresholdLimits.OldThreadSoftCooldownMinutesMax,
            OldThreadSoftViolationMinCount = ModerationThresholdLimits.OldThreadSoftViolationMinCountMax,
            OldMultiRhythmAWindowMinutes = ModerationThresholdLimits.OldMultiRhythmAWindowMinutesMax,
            OldMultiRhythmAMaxBumps = ModerationThresholdLimits.OldMultiRhythmAMaxBumpsMax,
            OldMultiRhythmBWindowMinutes = ModerationThresholdLimits.OldMultiRhythmBWindowMinutesMax,
            OldMultiRhythmBMaxBumps = ModerationThresholdLimits.OldMultiRhythmBMaxBumpsMax,
        };
        Assert.Empty(ConfigValidation.Validate(maxValid));

        var allOutOfRange = new RuleThresholds
        {
            MinSubstantiveChars = ModerationThresholdLimits.MinSubstantiveCharsMin - 1,
            BurstMergeMinutes = ModerationThresholdLimits.BurstMergeMinutesMax + 1,
            OpOtherReplyExemptMinutes = ModerationThresholdLimits.OpOtherReplyExemptMinutesMin - 1,
            CleanResetDays = ModerationThresholdLimits.CleanResetDaysMax + 1,
            NonOpSingleThreadMaxPerHour = ModerationThresholdLimits.NonOpSingleThreadMaxPerHourMax + 1,
            NonOpSingleThreadMaxPerDay = ModerationThresholdLimits.NonOpSingleThreadMaxPerDayMin - 1,
            CrossThreadWindowMinutes = ModerationThresholdLimits.CrossThreadWindowMinutesMin - 1,
            CrossThreadMinThreads = ModerationThresholdLimits.CrossThreadMinThreadsMax + 1,
            NewThreadMaxAgeDays = ModerationThresholdLimits.NewThreadMaxAgeDaysMin - 1,
            NewThreadMaxPerHour = ModerationThresholdLimits.NewThreadMaxPerHourMax + 1,
            NewThreadMaxPerDay = ModerationThresholdLimits.NewThreadMaxPerDayMin - 1,
            OldThreadImmediateCooldownMinutes = ModerationThresholdLimits.OldThreadImmediateCooldownMinutesMax + 1,
            OldThreadSoftCooldownMinutes = ModerationThresholdLimits.OldThreadSoftCooldownMinutesMin - 1,
            OldThreadSoftViolationMinCount = ModerationThresholdLimits.OldThreadSoftViolationMinCountMax + 1,
            OldMultiRhythmAWindowMinutes = ModerationThresholdLimits.OldMultiRhythmAWindowMinutesMax + 1,
            OldMultiRhythmAMaxBumps = ModerationThresholdLimits.OldMultiRhythmAMaxBumpsMax + 1,
            OldMultiRhythmBWindowMinutes = ModerationThresholdLimits.OldMultiRhythmBWindowMinutesMin - 1,
            OldMultiRhythmBMaxBumps = ModerationThresholdLimits.OldMultiRhythmBMaxBumpsMin - 1,
        };
        Assert.Equal(23, ConfigValidation.Validate(allOutOfRange).Count);

        var crossFieldInvalid = new RuleThresholds
        {
            NonOpSingleThreadMaxPerHour = 15,
            NonOpSingleThreadMaxPerDay = 10,
            NewThreadMaxPerHour = 15,
            NewThreadMaxPerDay = 10,
            OldThreadImmediateCooldownMinutes = 120,
            OldThreadSoftCooldownMinutes = 90,
            OldMultiRhythmAWindowMinutes = 400,
            OldMultiRhythmBWindowMinutes = 300,
            OldMultiRhythmAMaxBumps = 20,
            OldMultiRhythmBMaxBumps = 15,
        };
        var crossErrors = ConfigValidation.Validate(crossFieldInvalid);
        Assert.Contains(crossErrors, e => e.Contains("NonOpSingleThreadMaxPerHour"));
        Assert.Contains(crossErrors, e => e.Contains("NewThreadMaxPerHour"));
        Assert.Contains(crossErrors, e => e.Contains("OldThreadImmediateCooldownMinutes"));
        Assert.Contains(crossErrors, e => e.Contains("OldMultiRhythmAWindowMinutes"));
        Assert.Contains(crossErrors, e => e.Contains("OldMultiRhythmAMaxBumps"));

        Assert.Empty(ConfigValidation.Validate(new GuildConfig { ReviewChannelId = 40001UL, ReviewTimeoutMinutes = 0 }));
        Assert.Empty(ConfigValidation.Validate(new GuildConfig { ReviewChannelId = 40001UL, ReviewTimeoutMinutes = ModerationThresholdLimits.ReviewTimeoutMinutesMax }));
        Assert.Contains(
            ConfigValidation.Validate(new GuildConfig { ReviewChannelId = 40001UL, ReviewTimeoutMinutes = -1 }),
            e => e.Contains("ReviewTimeoutMinutes"));
        Assert.Contains(
            ConfigValidation.Validate(new GuildConfig { ReviewChannelId = 40001UL, ReviewTimeoutMinutes = ModerationThresholdLimits.ReviewTimeoutMinutesMax + 1 }),
            e => e.Contains("ReviewTimeoutMinutes"));
    }

    [Fact]
    public void ModerationConfigEditorSession_DraftIsolationRenderingAndLifecycle_RespectDiscordLimits()
    {
        var original = new GuildConfig
        {
            MonitorForumChannelIds = [20001UL],
            StaffRoleIds = [StaffRoleId],
            ExemptRoleIds = [60002UL],
            ReviewChannelId = 40001UL,
            AuditLogChannelId = 40002UL,
            PublicityChannelId = 40003UL,
            StaffCommandChannelId = StaffCommandChannelId,
        };

        var context = new ModerationConfigEditorContext(
            ConfiguredGuildId,
            "TestGuild",
            original,
            IsNew: false,
            AllowModify: true);
        var session = context.CreateSession($"{DeployerUserId}|abc1234567", DateTimeOffset.UtcNow.AddHours(1));

        // 1. 活跃态渲染：组件总数不超过 Discord 40 上限，且 15 个按钮齐全（含自动提醒与 AI 预审模式热切换）
        var activeRendered = session.Render();
        var activeCount = CountAllComponents(activeRendered);
        Assert.True(activeCount <= 40, $"Component count {activeCount} exceeded Discord limit 40");
        Assert.Equal(29, activeCount);

        var activeButtons = CollectButtons(activeRendered);
        Assert.Equal(15, activeButtons.Count);
        Assert.All(activeButtons, button =>
        {
            Assert.StartsWith($"{ModerationConfigEditorSession.ScopeName}:", button.CustomId);
            Assert.EndsWith($":{session.SessionId}", button.CustomId);
        });
        var activeModeBtn = Assert.Single(activeButtons, b => b.CustomId.Contains($":{ModerationConfigEditorSession.ActionSetModeActive}:"));
        Assert.True(activeModeBtn.IsDisabled);
        Assert.Equal(ButtonStyle.Primary, activeModeBtn.Style);
        Assert.All(activeButtons.Where(b => b != activeModeBtn), button => Assert.False(button.IsDisabled));

        // 2. 修改草稿（含模式、TriageMode 与 AutoNotify 切换）不污染原始 GuildConfig
        session.SetMode(ModerationMode.ObserveOnly);
        session.ToggleAutoNotify();
        session.ToggleTriageMode();
        session.SetRoles([61001UL, 61001UL, 0UL], [62001UL]);
        session.SetMonitorForumChannelIds([21001UL, 21002UL, 21001UL]);
        session.SetChannels(41001UL, 0UL, 41003UL, 0UL);
        session.SetBaseThresholds(8, 5, 12, 14);
        Assert.Equal(ModerationMode.Active, original.Mode);
        Assert.Equal(TriageMode.MagiCouncil, original.TriageMode);
        Assert.False(original.AutoNotify);
        Assert.Equal([StaffRoleId], original.StaffRoleIds);
        Assert.Equal(40001UL, original.ReviewChannelId);
        Assert.Equal(5, original.Thresholds.MinSubstantiveChars);

        Assert.Equal(ModerationMode.ObserveOnly, session.Snapshot.Mode);
        Assert.Equal(TriageMode.Single, session.Snapshot.TriageMode);
        Assert.True(session.Snapshot.AutoNotify);
        Assert.Equal([61001UL], session.Snapshot.StaffRoleIds);
        Assert.Equal([21001UL, 21002UL], session.Snapshot.MonitorForumChannelIds);
        Assert.Equal(8, session.Snapshot.Thresholds.MinSubstantiveChars);

        var updatedRendered = session.Render();
        var updatedButtons = CollectButtons(updatedRendered);
        var observeBtn = Assert.Single(updatedButtons, b => b.CustomId.Contains($":{ModerationConfigEditorSession.ActionSetModeObserve}:"));
        Assert.True(observeBtn.IsDisabled);
        Assert.Equal(ButtonStyle.Primary, observeBtn.Style);
        var autoNotifyBtn = Assert.Single(updatedButtons, b => b.CustomId.Contains($":{ModerationConfigEditorSession.ActionToggleAutoNotify}:"));
        Assert.Equal("自动提醒：开", autoNotifyBtn.Label);
        Assert.Equal(ButtonStyle.Success, autoNotifyBtn.Style);
        var triageBtn = Assert.Single(updatedButtons, b => b.CustomId.Contains($":{ModerationConfigEditorSession.ActionToggleTriageMode}:"));
        Assert.Equal("AI：单审", triageBtn.Label);
        Assert.False(Assert.Single(updatedButtons, b => b.CustomId.Contains($":{ModerationConfigEditorSession.ActionSetModeActive}:")).IsDisabled);

        var updatedText = CollectAllTextDisplays(updatedRendered);
        Assert.Contains("TestGuild", updatedText);
        Assert.Contains("仅观察", updatedText);
        Assert.Contains("已开启（需 Active + AI High + 非脚本）", updatedText);
        Assert.Contains("<@&61001>", updatedText);
        Assert.Contains("<#21001>", updatedText);
        Assert.Contains("<#41001>", updatedText);
        Assert.Contains("**8** 字", updatedText);

        session.ToggleTriageMode();
        Assert.Contains("已开启（需 Active + 3:0全票 + AI High/Medium + 非脚本）", CollectAllTextDisplays(session.Render()));
        session.ToggleTriageMode();

        // 3. 恢复默认只重置阈值（保留已切换的运行模式、自动提醒、AI 模式与频道）
        session.ResetThresholdsToDefault();
        Assert.Equal(5, session.Snapshot.Thresholds.MinSubstantiveChars);
        Assert.Equal(ModerationMode.ObserveOnly, session.Snapshot.Mode);
        Assert.Equal(TriageMode.Single, session.Snapshot.TriageMode);
        Assert.True(session.Snapshot.AutoNotify);
        Assert.Equal(41001UL, session.Snapshot.ReviewChannelId);

        // 4. Complete 后：编辑按钮全部禁用、隐藏应用/取消、状态文案切换
        session.Complete();
        Assert.True(session.IsFinished);
        Assert.True(session.IsCompleted);
        var completedRendered = session.Render();
        var completedButtons = CollectButtons(completedRendered);
        Assert.Equal(13, completedButtons.Count);
        Assert.All(completedButtons, button => Assert.True(button.IsDisabled));
        Assert.Contains("配置已应用", CollectAllTextDisplays(completedRendered));

        // 5. Cancel 分支同样禁用按钮并显示取消状态，且 TryBeginApply/TryCancel 互斥防并发双击
        var cancelSession = context.CreateSession($"{DeployerUserId}|xyz9876543", DateTimeOffset.UtcNow.AddHours(1));
        Assert.True(cancelSession.TryBeginApply());
        Assert.False(cancelSession.TryBeginApply());
        Assert.False(cancelSession.TryCancel());
        cancelSession.EndApply(succeeded: false);
        Assert.True(cancelSession.TryCancel());
        Assert.False(cancelSession.TryCancel());
        Assert.False(cancelSession.TryBeginApply());
        Assert.True(cancelSession.IsFinished);
        Assert.True(cancelSession.IsCancelled);
        var cancelledRendered = cancelSession.Render();
        Assert.All(CollectButtons(cancelledRendered), button => Assert.True(button.IsDisabled));
        Assert.Contains("已取消", CollectAllTextDisplays(cancelledRendered));
    }

    [Fact]
    public async Task InteractionService_AddModulesAsync_LoadsMaintainAndConfigEditorModulesCleanly()
    {
        var dir = CreateTempDir();
        var logger = CreateLogger();
        try
        {
            var loader = CreateConfigLoader(dir, logger, staffCommandChannelId: StaffCommandChannelId);
            using var sessionManager = new SessionManager(logger);
            using var client = new DiscordSocketClient();
            using var interactions = new InteractionService(client);

            var services = new ServiceCollection()
                .AddSingleton(logger)
                .AddSingleton(loader)
                .AddSingleton(client)
                .AddStatusNotifier()
                .AddSingleton(sessionManager)
                .AddLunariumAi(proxyUrl: null, _ => loader.Value.AiConfig)
                .AddLunariumAiInteraction<ModerationConfig>()
                .BuildServiceProvider();

            await using (services)
            {
                var maintainModule = await interactions.AddModuleAsync<MaintainCommands>(services);
                var editorModule = await interactions.AddModuleAsync<ConfigEditorModule>(services);
                var aiModule = await interactions.AddLunariumAiInteractionModulesAsync(services);

                Assert.Equal("维护", maintainModule.SlashGroupName);
                Assert.Single(maintainModule.SlashCommands);
                Assert.Contains(maintainModule.SlashCommands, cmd => cmd.Name == "编辑配置");

                Assert.Contains(editorModule.ComponentCommands, cmd => cmd.Name == "modcfg:*:*");
                Assert.Contains(editorModule.ModalCommands, cmd => cmd.Name == "modcfg:*:*");

                Assert.Equal(AiMaintenanceIds.SlashGroupName, aiModule.SlashGroupName);
                Assert.Equal(6, aiModule.SlashCommands.Count);
            }
        }
        finally
        {
            await DisposeLoggerAsync(logger);
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public void ModerationConfigEditorSession_RenderReadOnlyPreview_HidesAllButtonsAndShowsHint()
    {
        var existing = new GuildConfig
        {
            Mode = ModerationMode.ReadOnly,
            MonitorForumChannelIds = [20001UL],
            StaffRoleIds = [StaffRoleId],
            ReviewChannelId = 40001UL,
        };

        var existingPreview = ModerationConfigEditorSession.RenderReadOnlyPreview(
            ConfiguredGuildId,
            "ReadOnlyGuild",
            existing,
            isNew: false);

        Assert.Empty(CollectButtons(existingPreview));
        var existingText = CollectAllTextDisplays(existingPreview);
        Assert.Contains("只读", existingText);
        Assert.Contains("ReadOnly", existingText);
        Assert.Contains("AllowModifyByInteraction = false", existingText);
        Assert.Contains("<#40001>", existingText);

        var newPreview = ModerationConfigEditorSession.RenderReadOnlyPreview(
            UnconfiguredGuildId,
            "NewGuild",
            new GuildConfig(),
            isNew: true);

        Assert.Empty(CollectButtons(newPreview));
        var newText = CollectAllTextDisplays(newPreview);
        Assert.Contains("未配置", newText);
        Assert.Contains("AllowModifyByInteraction = false", newText);
    }

    [Fact]
    public void ConfigEditorModule_AllSevenModalBuilders_SucceedForEmptyAndPopulatedConfigs()
    {
        var emptyConfig = new GuildConfig();
        var oversizedConfig = new GuildConfig
        {
            MonitorForumChannelIds = Enumerable.Range(1, 30).Select(i => (ulong)(20000 + i)).ToList(),
            StaffRoleIds = Enumerable.Range(1, 30).Select(i => (ulong)(30000 + i)).ToList(),
            ExemptRoleIds = [60001UL, 60002UL],
            ReviewChannelId = 40001UL,
            AuditLogChannelId = 40002UL,
            PublicityChannelId = 40003UL,
            StaffCommandChannelId = StaffCommandChannelId,
        };

        var id = new CustomId(ModerationConfigEditorSession.ScopeName, "test", $"{DeployerUserId}|abcdefghij");

        foreach (var cfg in new[] { emptyConfig, oversizedConfig })
        {
            var rolesModal = ConfigEditorModule.BuildRolesModal(id, cfg);
            Assert.Equal("编辑身份组", rolesModal.Title);
            Assert.Equal(2, rolesModal.Component.Components.Count);

            var forumsModal = ConfigEditorModule.BuildForumsModal(id, cfg);
            Assert.Equal("编辑监控论坛白名单", forumsModal.Title);
            Assert.Single(forumsModal.Component.Components);

            var channelsModal = ConfigEditorModule.BuildChannelsModal(id, cfg);
            Assert.Equal("编辑管理与输出频道", channelsModal.Title);
            Assert.Equal(5, channelsModal.Component.Components.Count);

            var baseModal = ConfigEditorModule.BuildBaseThresholdsModal(id, cfg);
            Assert.Equal(5, baseModal.Component.Components.Count);

            var nonOpModal = ConfigEditorModule.BuildNonOpThresholdsModal(id, cfg.Thresholds);
            Assert.Equal(4, nonOpModal.Component.Components.Count);

            var opSingleModal = ConfigEditorModule.BuildOpSingleThresholdsModal(id, cfg.Thresholds);
            Assert.Equal(5, opSingleModal.Component.Components.Count);

            var opRhythmModal = ConfigEditorModule.BuildOpRhythmThresholdsModal(id, cfg.Thresholds);
            Assert.Equal(4, opRhythmModal.Component.Components.Count);
        }
    }

    [Fact]
    public void ConfigEditorModule_TryApplyModalSubmission_ParsesValidInputsAndPreservesDraftOnFailure()
    {
        var session = new ModerationConfigEditorContext(
                ConfiguredGuildId,
                "ParseGuild",
                new GuildConfig { ReviewChannelId = 40001UL },
                IsNew: false,
                AllowModify: true)
            .CreateSession($"{DeployerUserId}|parse12345", DateTimeOffset.UtcNow.AddHours(1));

        // 1. 身份组（去重并忽略 0/非法值）
        Assert.True(ConfigEditorModule.TryApplyModalSubmission(
            ModerationConfigEditorSession.ActionEditRoles,
            MakeModalData(
                (ConfigEditorModule.FieldRolesStaff, null, ["60001", "60001", "0", "bad"]),
                (ConfigEditorModule.FieldRolesExempt, null, ["60009"])),
            session,
            out _));
        Assert.Equal([60001UL], session.Snapshot.StaffRoleIds);
        Assert.Equal([60009UL], session.Snapshot.ExemptRoleIds);

        // 2. 监控论坛（支持清空）
        Assert.True(ConfigEditorModule.TryApplyModalSubmission(
            ModerationConfigEditorSession.ActionEditForums,
            MakeModalData((ConfigEditorModule.FieldMonitorForums, null, ["20001", "20002"])),
            session,
            out _));
        Assert.Equal([20001UL, 20002UL], session.Snapshot.MonitorForumChannelIds);

        Assert.True(ConfigEditorModule.TryApplyModalSubmission(
            ModerationConfigEditorSession.ActionEditForums,
            MakeModalData((ConfigEditorModule.FieldMonitorForums, null, [])),
            session,
            out _));
        Assert.Empty(session.Snapshot.MonitorForumChannelIds);

        // 3. 频道：缺少必填 ReviewChannelId 必须失败且不改写草稿
        Assert.False(ConfigEditorModule.TryApplyModalSubmission(
            ModerationConfigEditorSession.ActionEditChannels,
            MakeModalData(
                (ConfigEditorModule.FieldChannelReview, null, []),
                (ConfigEditorModule.FieldChannelAuditLog, null, ["40099"])),
            session,
            out var channelError));
        Assert.Contains("必填", channelError);
        Assert.Equal(40001UL, session.Snapshot.ReviewChannelId);
        Assert.Equal(0UL, session.Snapshot.AuditLogChannelId);

        // 频道合法提交（含 AppealChannelId 设置与清空）
        Assert.True(ConfigEditorModule.TryApplyModalSubmission(
            ModerationConfigEditorSession.ActionEditChannels,
            MakeModalData(
                (ConfigEditorModule.FieldChannelReview, null, ["41001"]),
                (ConfigEditorModule.FieldChannelAuditLog, null, ["41002"]),
                (ConfigEditorModule.FieldChannelPublicity, null, []),
                (ConfigEditorModule.FieldChannelStaffCmd, null, ["41004"]),
                (ConfigEditorModule.FieldChannelAppeal, null, ["41005"])),
            session,
            out _));
        Assert.Equal(41001UL, session.Snapshot.ReviewChannelId);
        Assert.Equal(41002UL, session.Snapshot.AuditLogChannelId);
        Assert.Equal(0UL, session.Snapshot.PublicityChannelId);
        Assert.Equal(41004UL, session.Snapshot.StaffCommandChannelId);
        Assert.Equal(41005UL, session.Snapshot.AppealChannelId);

        Assert.True(ConfigEditorModule.TryApplyModalSubmission(
            ModerationConfigEditorSession.ActionEditChannels,
            MakeModalData(
                (ConfigEditorModule.FieldChannelReview, null, ["41001"]),
                (ConfigEditorModule.FieldChannelAuditLog, null, ["41002"]),
                (ConfigEditorModule.FieldChannelPublicity, null, []),
                (ConfigEditorModule.FieldChannelStaffCmd, null, ["41004"]),
                (ConfigEditorModule.FieldChannelAppeal, null, [])),
            session,
            out _));
        Assert.Equal(0UL, session.Snapshot.AppealChannelId);
        Assert.True(CountAllComponents(session.Render()) <= 40);

        // 4. 基础阈值：支持首尾空白；某项越界时原子失败，不半改其他字段
        Assert.False(ConfigEditorModule.TryApplyModalSubmission(
            ModerationConfigEditorSession.ActionEditBase,
            MakeModalData(
                (ConfigEditorModule.FieldMinSubstantiveChars, "10", null),
                (ConfigEditorModule.FieldBurstMergeMinutes, "5", null),
                (ConfigEditorModule.FieldOpReplyExempt, "0", null),
                (ConfigEditorModule.FieldCleanResetDays, "999", null),
                (ConfigEditorModule.FieldReviewTimeoutMinutes, "240", null)),
            session,
            out var baseError));
        Assert.Contains("清零天数", baseError);
        Assert.Equal(5, session.Snapshot.Thresholds.MinSubstantiveChars);

        Assert.False(ConfigEditorModule.TryApplyModalSubmission(
            ModerationConfigEditorSession.ActionEditBase,
            MakeModalData(
                (ConfigEditorModule.FieldMinSubstantiveChars, "10", null),
                (ConfigEditorModule.FieldBurstMergeMinutes, "5", null),
                (ConfigEditorModule.FieldOpReplyExempt, "0", null),
                (ConfigEditorModule.FieldCleanResetDays, "14", null),
                (ConfigEditorModule.FieldReviewTimeoutMinutes, "-1", null)),
            session,
            out var timeoutLowErr));
        Assert.Contains("超时自动关闭", timeoutLowErr);
        Assert.Equal(5, session.Snapshot.Thresholds.MinSubstantiveChars);
        Assert.Equal(ModerationThresholdLimits.DefaultReviewTimeoutMinutes, session.Snapshot.ReviewTimeoutMinutes);

        Assert.False(ConfigEditorModule.TryApplyModalSubmission(
            ModerationConfigEditorSession.ActionEditBase,
            MakeModalData(
                (ConfigEditorModule.FieldMinSubstantiveChars, "10", null),
                (ConfigEditorModule.FieldBurstMergeMinutes, "5", null),
                (ConfigEditorModule.FieldOpReplyExempt, "0", null),
                (ConfigEditorModule.FieldCleanResetDays, "14", null),
                (ConfigEditorModule.FieldReviewTimeoutMinutes, "10081", null)),
            session,
            out var timeoutHighErr));
        Assert.Contains("超时自动关闭", timeoutHighErr);
        Assert.Equal(ModerationThresholdLimits.DefaultReviewTimeoutMinutes, session.Snapshot.ReviewTimeoutMinutes);

        Assert.Contains("4 小时（240 分钟，不自动续期）", CollectAllTextDisplays(session.Render()));

        Assert.True(ConfigEditorModule.TryApplyModalSubmission(
            ModerationConfigEditorSession.ActionEditBase,
            MakeModalData(
                (ConfigEditorModule.FieldMinSubstantiveChars, " 8 ", null),
                (ConfigEditorModule.FieldBurstMergeMinutes, "4", null),
                (ConfigEditorModule.FieldOpReplyExempt, "0", null),
                (ConfigEditorModule.FieldCleanResetDays, "14", null),
                (ConfigEditorModule.FieldReviewTimeoutMinutes, "180", null)),
            session,
            out _));
        Assert.Equal(8, session.Snapshot.Thresholds.MinSubstantiveChars);
        Assert.Equal(4, session.Snapshot.Thresholds.BurstMergeMinutes);
        Assert.Equal(0, session.Snapshot.Thresholds.OpOtherReplyExemptMinutes);
        Assert.Equal(14, session.Snapshot.Thresholds.CleanResetDays);
        Assert.Equal(180, session.Snapshot.ReviewTimeoutMinutes);
        Assert.Contains("3 小时（180 分钟，不自动续期）", CollectAllTextDisplays(session.Render()));

        Assert.True(ConfigEditorModule.TryApplyModalSubmission(
            ModerationConfigEditorSession.ActionEditBase,
            MakeModalData(
                (ConfigEditorModule.FieldMinSubstantiveChars, "8", null),
                (ConfigEditorModule.FieldBurstMergeMinutes, "4", null),
                (ConfigEditorModule.FieldOpReplyExempt, "0", null),
                (ConfigEditorModule.FieldCleanResetDays, "14", null),
                (ConfigEditorModule.FieldReviewTimeoutMinutes, "0", null)),
            session,
            out _));
        Assert.Equal(0, session.Snapshot.ReviewTimeoutMinutes);
        Assert.Contains("已关闭（0）", CollectAllTextDisplays(session.Render()));

        // 5. 非 OP 规则阈值（含跨字段校验拒绝）
        Assert.False(ConfigEditorModule.TryApplyModalSubmission(
            ModerationConfigEditorSession.ActionEditNonOp,
            MakeModalData(
                (ConfigEditorModule.FieldNonOpSinglePerHour, "15", null),
                (ConfigEditorModule.FieldNonOpSinglePerDay, "10", null),
                (ConfigEditorModule.FieldCrossThreadWindow, "15", null),
                (ConfigEditorModule.FieldCrossThreadCount, "18", null)),
            session,
            out var nonOpHourErr));
        Assert.Contains("单日上限", nonOpHourErr);

        Assert.True(ConfigEditorModule.TryApplyModalSubmission(
            ModerationConfigEditorSession.ActionEditNonOp,
            MakeModalData(
                (ConfigEditorModule.FieldNonOpSinglePerHour, "3", null),
                (ConfigEditorModule.FieldNonOpSinglePerDay, "15", null),
                (ConfigEditorModule.FieldCrossThreadWindow, "15", null),
                (ConfigEditorModule.FieldCrossThreadCount, "18", null)),
            session,
            out _));
        Assert.Equal(3, session.Snapshot.Thresholds.NonOpSingleThreadMaxPerHour);
        Assert.Equal(15, session.Snapshot.Thresholds.NonOpSingleThreadMaxPerDay);
        Assert.Equal(15, session.Snapshot.Thresholds.CrossThreadWindowMinutes);
        Assert.Equal(18, session.Snapshot.Thresholds.CrossThreadMinThreads);

        // 6. OP 单帖阈值（含跨字段校验拒绝）
        Assert.False(ConfigEditorModule.TryApplyModalSubmission(
            ModerationConfigEditorSession.ActionEditOpSingle,
            MakeModalData(
                (ConfigEditorModule.FieldNewThreadMaxAgeDays, "30", null),
                (ConfigEditorModule.FieldNewThreadMaxPerHour, "15", null),
                (ConfigEditorModule.FieldNewThreadMaxPerDay, "10", null),
                (ConfigEditorModule.FieldOldImmediateCooldown, "60", null),
                (ConfigEditorModule.FieldOldSoftCooldown, "110", null)),
            session,
            out var opHourErr));
        Assert.Contains("单日上限", opHourErr);

        Assert.False(ConfigEditorModule.TryApplyModalSubmission(
            ModerationConfigEditorSession.ActionEditOpSingle,
            MakeModalData(
                (ConfigEditorModule.FieldNewThreadMaxAgeDays, "30", null),
                (ConfigEditorModule.FieldNewThreadMaxPerHour, "2", null),
                (ConfigEditorModule.FieldNewThreadMaxPerDay, "12", null),
                (ConfigEditorModule.FieldOldImmediateCooldown, "120", null),
                (ConfigEditorModule.FieldOldSoftCooldown, "90", null)),
            session,
            out var opCdErr));
        Assert.Contains("容差冷却", opCdErr);

        Assert.True(ConfigEditorModule.TryApplyModalSubmission(
            ModerationConfigEditorSession.ActionEditOpSingle,
            MakeModalData(
                (ConfigEditorModule.FieldNewThreadMaxAgeDays, "20", null),
                (ConfigEditorModule.FieldNewThreadMaxPerHour, "3", null),
                (ConfigEditorModule.FieldNewThreadMaxPerDay, "14", null),
                (ConfigEditorModule.FieldOldImmediateCooldown, "50", null),
                (ConfigEditorModule.FieldOldSoftCooldown, "100", null)),
            session,
            out _));
        Assert.Equal(20, session.Snapshot.Thresholds.NewThreadMaxAgeDays);
        Assert.Equal(3, session.Snapshot.Thresholds.NewThreadMaxPerHour);
        Assert.Equal(14, session.Snapshot.Thresholds.NewThreadMaxPerDay);
        Assert.Equal(50, session.Snapshot.Thresholds.OldThreadImmediateCooldownMinutes);
        Assert.Equal(100, session.Snapshot.Thresholds.OldThreadSoftCooldownMinutes);

        // 7. 老帖多作品 A/B 节奏（含跨字段校验拒绝）
        Assert.False(ConfigEditorModule.TryApplyModalSubmission(
            ModerationConfigEditorSession.ActionEditOpRhythm,
            MakeModalData(
                (ConfigEditorModule.FieldRhythmAWindow, "400", null),
                (ConfigEditorModule.FieldRhythmAMax, "5", null),
                (ConfigEditorModule.FieldRhythmBWindow, "300", null),
                (ConfigEditorModule.FieldRhythmBMax, "15", null)),
            session,
            out var rhythmWinErr));
        Assert.Contains("小于节奏 B 滑窗", rhythmWinErr);

        Assert.False(ConfigEditorModule.TryApplyModalSubmission(
            ModerationConfigEditorSession.ActionEditOpRhythm,
            MakeModalData(
                (ConfigEditorModule.FieldRhythmAWindow, "110", null),
                (ConfigEditorModule.FieldRhythmAMax, "20", null),
                (ConfigEditorModule.FieldRhythmBWindow, "345", null),
                (ConfigEditorModule.FieldRhythmBMax, "15", null)),
            session,
            out var rhythmMaxErr));
        Assert.Contains("小于节奏 B 上限", rhythmMaxErr);

        Assert.True(ConfigEditorModule.TryApplyModalSubmission(
            ModerationConfigEditorSession.ActionEditOpRhythm,
            MakeModalData(
                (ConfigEditorModule.FieldRhythmAWindow, "100", null),
                (ConfigEditorModule.FieldRhythmAMax, "4", null),
                (ConfigEditorModule.FieldRhythmBWindow, "360", null),
                (ConfigEditorModule.FieldRhythmBMax, "16", null)),
            session,
            out _));
        Assert.Equal(100, session.Snapshot.Thresholds.OldMultiRhythmAWindowMinutes);
        Assert.Equal(4, session.Snapshot.Thresholds.OldMultiRhythmAMaxBumps);
        Assert.Equal(360, session.Snapshot.Thresholds.OldMultiRhythmBWindowMinutes);
        Assert.Equal(16, session.Snapshot.Thresholds.OldMultiRhythmBMaxBumps);

        // 8. 未知 action 拒绝
        Assert.False(ConfigEditorModule.TryApplyModalSubmission("unknown", MakeModalData(), session, out var unknownErr));
        Assert.Contains("未注册", unknownErr);
    }

    [Fact]
    public async Task StaffGuard_ValidateConfigEditorAsync_EnforcesChannelScopeRoleAndCreateModeRules()
    {
        var dir = CreateTempDir();
        var logger = CreateLogger();
        try
        {
            var loader = CreateConfigLoader(dir, logger, staffCommandChannelId: StaffCommandChannelId);

            // 1. 私信（Guild 为 null）必须拒绝
            var dmResult = await StaffGuard.ValidateConfigEditorAsync(
                MakeContext(guildId: null, channelId: StaffCommandChannelId, userId: DeployerUserId, roleIds: []),
                loader);
            Assert.NotNull(dmResult);
            Assert.Contains("服务器内", CollectAllTextDisplays(dmResult));

            // 2. 跨服会话必须拒绝
            var crossGuildResult = await StaffGuard.ValidateConfigEditorAsync(
                MakeContext(ConfiguredGuildId, StaffCommandChannelId, DeployerUserId, []),
                loader,
                expectedGuildId: OtherGuildId);
            Assert.NotNull(crossGuildResult);
            Assert.Contains("不属于当前服务器", CollectAllTextDisplays(crossGuildResult));

            // 3. 已有配置 + 配了 StaffCommandChannelId：
            //    维护者在非管理频道也必须被 RequireInChannel 挡住（范围规则优先于 MaintainerBypass）
            var maintainerWrongChannel = await StaffGuard.ValidateConfigEditorAsync(
                MakeContext(ConfiguredGuildId, WrongChannelId, DeployerUserId, []),
                loader);
            Assert.NotNull(maintainerWrongChannel);
            Assert.Contains($"<#{StaffCommandChannelId}>", CollectAllTextDisplays(maintainerWrongChannel));

            //    维护者在管理频道通过
            Assert.Null(await StaffGuard.ValidateConfigEditorAsync(
                MakeContext(ConfiguredGuildId, StaffCommandChannelId, PrimaryMaintainerUserId, []),
                loader));

            //    管理身份组在管理频道通过，在错误频道被拒
            Assert.Null(await StaffGuard.ValidateConfigEditorAsync(
                MakeContext(ConfiguredGuildId, StaffCommandChannelId, StaffUserId, [StaffRoleId]),
                loader));
            Assert.NotNull(await StaffGuard.ValidateConfigEditorAsync(
                MakeContext(ConfiguredGuildId, WrongChannelId, StaffUserId, [StaffRoleId]),
                loader));

            //    普通成员在管理频道被拒
            Assert.NotNull(await StaffGuard.ValidateConfigEditorAsync(
                MakeContext(ConfiguredGuildId, StaffCommandChannelId, StrangerUserId, []),
                loader));

            // 4. 未配置服务器（新建模式）：严格走 RequireMaintainer，不限频道
            Assert.Null(await StaffGuard.ValidateConfigEditorAsync(
                MakeContext(UnconfiguredGuildId, WrongChannelId, DeployerUserId, []),
                loader));
            Assert.Null(await StaffGuard.ValidateConfigEditorAsync(
                MakeContext(UnconfiguredGuildId, WrongChannelId, PrimaryMaintainerUserId, []),
                loader));

            var staffOnUnconfigured = await StaffGuard.ValidateConfigEditorAsync(
                MakeContext(UnconfiguredGuildId, WrongChannelId, StaffUserId, [StaffRoleId]),
                loader);
            Assert.NotNull(staffOnUnconfigured);
            Assert.Contains("维护者", CollectAllTextDisplays(staffOnUnconfigured));

            // 5. StaffCommandChannelId == 0 时不限频道
            var openLoader = CreateConfigLoader(dir, logger, staffCommandChannelId: 0UL, fileName: "appsettings.open.json");
            Assert.Null(await StaffGuard.ValidateConfigEditorAsync(
                MakeContext(ConfiguredGuildId, WrongChannelId, StaffUserId, [StaffRoleId]),
                openLoader));
            Assert.NotNull(await StaffGuard.ValidateConfigEditorAsync(
                MakeContext(ConfiguredGuildId, WrongChannelId, StrangerUserId, []),
                openLoader));
        }
        finally
        {
            await DisposeLoggerAsync(logger);
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task ApplySessionToConfig_ValidatesAndWritesOnlyTargetGuildPreservingAllOtherSections()
    {
        var dir = CreateTempDir();
        var logger = CreateLogger();
        try
        {
            var loader = CreateConfigLoader(dir, logger, staffCommandChannelId: StaffCommandChannelId);

            // 1. 新建模式未填必填 ReviewChannelId：TryUpdate 拦截且磁盘保持原样
            var newSession = new ModerationConfigEditorContext(
                    UnconfiguredGuildId,
                    "NewGuild",
                    new GuildConfig(),
                    IsNew: true,
                    AllowModify: true)
                .CreateSession($"{DeployerUserId}|create0001", DateTimeOffset.UtcNow.AddHours(1));

            var failedErrors = ConfigEditorModule.ApplySessionToConfig(loader, newSession);
            Assert.NotEmpty(failedErrors);
            Assert.False(loader.Value.GuildConfigs.ContainsKey(UnconfiguredGuildId));

            // 2. 补齐 ReviewChannelId、运行模式、TriageMode、AutoNotify 与自定义阈值后再次应用：成功落盘并即时更新内存快照
            newSession.SetMode(ModerationMode.ObserveOnly);
            newSession.ToggleAutoNotify();
            newSession.ToggleTriageMode();
            newSession.SetRoles([61001UL], [61002UL]);
            newSession.SetMonitorForumChannelIds([22001UL]);
            newSession.SetChannels(42001UL, 42002UL, 0UL, 42004UL);
            newSession.SetBaseThresholds(7, 3, 10, 10);

            var okErrors = ConfigEditorModule.ApplySessionToConfig(loader, newSession);
            Assert.Empty(okErrors);

            // 内存快照即时生效
            Assert.True(loader.Value.GuildConfigs.TryGetValue(UnconfiguredGuildId, out var saved));
            Assert.Equal(ModerationMode.ObserveOnly, saved.Mode);
            Assert.Equal(TriageMode.Single, saved.TriageMode);
            Assert.True(saved.AutoNotify);
            Assert.Equal(42001UL, saved.ReviewChannelId);
            Assert.Equal(7, saved.Thresholds.MinSubstantiveChars);
            Assert.Equal([22001UL], saved.MonitorForumChannelIds);

            // 磁盘 JSON 写为人类可读枚举字符串而非裸整数
            var writtenJson = File.ReadAllText(loader.FilePath);
            Assert.Contains("\"Mode\": \"ObserveOnly\"", writtenJson);
            Assert.Contains("\"TriageMode\": \"Single\"", writtenJson);
            Assert.Contains("\"AutoNotify\": true", writtenJson);

            // 原有服务器配置与其他顶层节完全保留、未被误改
            Assert.True(loader.Value.GuildConfigs.ContainsKey(ConfiguredGuildId));
            Assert.True(loader.Value.GuildConfigs.ContainsKey(OtherGuildId));
            Assert.Equal("deepseek-flash", loader.Value.AiConfig.DefaultModel);
            Assert.Equal(52002, loader.Value.RpcConfig.Remote["Archive"].Port);
            Assert.Equal(PrimaryMaintainerUserId, loader.Value.DeployerConfig.PrimaryMaintainerId);

            // 从磁盘重新加载验证原子持久化一致
            var reloaded = new ConfigLoader<ModerationConfig>(logger, loader.FilePath);
            Assert.True(reloaded.Value.GuildConfigs.TryGetValue(UnconfiguredGuildId, out var reloadedGuild));
            Assert.Equal(ModerationMode.ObserveOnly, reloadedGuild.Mode);
            Assert.Equal(42001UL, reloadedGuild.ReviewChannelId);
            Assert.Equal(10, reloadedGuild.Thresholds.CleanResetDays);
            Assert.Equal(3, reloaded.Value.GuildConfigs.Count);

            // 非法枚举整数值应被 Validate 拒绝
            var invalidModeErrors = ConfigValidation.Validate(new GuildConfig
            {
                Mode = (ModerationMode)99,
                ReviewChannelId = 42001UL,
            });
            Assert.Contains(invalidModeErrors, e => e.Contains("Mode"));
        }
        finally
        {
            await DisposeLoggerAsync(logger);
            TryDeleteDir(dir);
        }
    }

    private static ConfigLoader<ModerationConfig> CreateConfigLoader(
        string dir,
        ILogger logger,
        ulong staffCommandChannelId,
        string fileName = "appsettings.json")
    {
        var path = Path.Combine(dir, fileName);
        var cfg = new ModerationConfig
        {
            DeployerConfig = new DeployerConfig
            {
                DeployerIds = [DeployerUserId],
                PrimaryMaintainerId = PrimaryMaintainerUserId,
                LogChannelId = 900001UL,
                AllowModifyByInteraction = true,
            },
            AiConfig = new AiConfig
            {
                Enabled = true,
                DefaultModel = "deepseek-flash",
                ReasoningEffort = "Low",
            },
            GuildConfigs = new Dictionary<ulong, GuildConfig>
            {
                [ConfiguredGuildId] = new()
                {
                    MonitorForumChannelIds = [20001UL],
                    StaffRoleIds = [StaffRoleId],
                    ReviewChannelId = 40001UL,
                    StaffCommandChannelId = staffCommandChannelId,
                },
                [OtherGuildId] = new()
                {
                    MonitorForumChannelIds = [29999UL],
                    StaffRoleIds = [69999UL],
                    ReviewChannelId = 49999UL,
                },
            },
        };
        File.WriteAllText(path, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));
        return new ConfigLoader<ModerationConfig>(logger, path);
    }

    private static IModalInteractionData MakeModalData(
        params (string CustomId, string? Value, string[]? Values)[] components)
    {
        var items = components
            .Select(entry => CreateModalComponent(entry.CustomId, entry.Value, entry.Values))
            .ToArray();

        var proxy = DispatchProxy.Create<IModalInteractionData, FakeModalDataProxy>();
        ((FakeModalDataProxy)(object)proxy).Components = items;
        return proxy;
    }

    private static IComponentInteractionData CreateModalComponent(string customId, string? value, string[]? values)
    {
        var proxy = DispatchProxy.Create<IComponentInteractionData, FakeModalComponentProxy>();
        var state = (FakeModalComponentProxy)(object)proxy;
        state.CustomId = customId;
        state.Value = value;
        state.Values = values;
        return proxy;
    }

    private static IInteractionContext MakeContext(
        ulong? guildId,
        ulong? channelId,
        ulong userId,
        IReadOnlyCollection<ulong> roleIds)
    {
        IGuild? guild = guildId.HasValue ? CreateFakeGuild(guildId.Value) : null;
        IMessageChannel? channel = channelId.HasValue ? CreateFakeChannel(channelId.Value) : null;
        IUser user = CreateFakeGuildUser(userId, roleIds);
        return new StubInteractionContext(guild, channel, user);
    }

    private static IGuild CreateFakeGuild(ulong guildId)
    {
        var proxy = DispatchProxy.Create<IGuild, FakeIdProxy>();
        ((FakeIdProxy)(object)proxy).Id = guildId;
        return proxy;
    }

    private static IMessageChannel CreateFakeChannel(ulong channelId)
    {
        var proxy = DispatchProxy.Create<IMessageChannel, FakeIdProxy>();
        ((FakeIdProxy)(object)proxy).Id = channelId;
        return proxy;
    }

    private static IGuildUser CreateFakeGuildUser(ulong userId, IReadOnlyCollection<ulong> roleIds)
    {
        var proxy = DispatchProxy.Create<IGuildUser, FakeGuildUserProxy>();
        var state = (FakeGuildUserProxy)(object)proxy;
        state.UserId = userId;
        state.RoleIds = roleIds;
        return proxy;
    }

    private static int CountAllComponents(MessageComponent root)
    {
        var count = 0;
        Walk(root.Components, _ => count++);
        return count;
    }

    private static List<ButtonComponent> CollectButtons(MessageComponent root)
    {
        var buttons = new List<ButtonComponent>();
        Walk(root.Components, item =>
        {
            if (item is ButtonComponent button)
            {
                buttons.Add(button);
            }
        });
        return buttons;
    }

    private static string CollectAllTextDisplays(MessageComponent root)
    {
        var texts = new List<string>();
        Walk(root.Components, item =>
        {
            if (item is TextDisplayComponent td)
            {
                texts.Add(td.Content);
            }
        });
        return string.Join("\n", texts);
    }

    private static void Walk(IEnumerable<IMessageComponent> components, Action<IMessageComponent> visitor)
    {
        foreach (var item in components)
        {
            visitor(item);
            switch (item)
            {
                case ContainerComponent container:
                    Walk(container.Components, visitor);
                    break;
                case ActionRowComponent row:
                    Walk(row.Components, visitor);
                    break;
                case SectionComponent section:
                    Walk(section.Components, visitor);
                    if (section.Accessory is not null)
                    {
                        visitor(section.Accessory);
                    }
                    break;
            }
        }
    }

    private static ILogger CreateLogger() =>
        new LoggerBuilder().SetLoggerName($"ConfigEditorTest-{Guid.NewGuid():N}").Build();

    private static async Task DisposeLoggerAsync(ILogger logger)
    {
        if (logger is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync();
        }
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"lunarium-mod-cfgeditor-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
            // 测试清理忽略文件锁
        }
    }

    private sealed class StubInteractionContext(IGuild? guild, IMessageChannel? channel, IUser user) : IInteractionContext
    {
        public IDiscordClient Client => null!;
        public IGuild Guild => guild!;
        public IMessageChannel Channel => channel!;
        public IUser User => user;
        public IDiscordInteraction Interaction => null!;
    }

    private class FakeIdProxy : DispatchProxy
    {
        public ulong Id { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "get_Id")
            {
                return Id;
            }

            return targetMethod?.ReturnType.IsValueType == true
                ? Activator.CreateInstance(targetMethod.ReturnType)
                : null;
        }
    }

    private class FakeGuildUserProxy : DispatchProxy
    {
        public ulong UserId { get; set; }
        public IReadOnlyCollection<ulong> RoleIds { get; set; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            return targetMethod?.Name switch
            {
                "get_Id" => UserId,
                "get_RoleIds" => RoleIds,
                _ => targetMethod?.ReturnType.IsValueType == true
                    ? Activator.CreateInstance(targetMethod.ReturnType)
                    : null,
            };
        }
    }

    private class FakeModalDataProxy : DispatchProxy
    {
        public IReadOnlyCollection<IComponentInteractionData> Components { get; set; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "get_Components")
            {
                return Components;
            }

            return targetMethod?.ReturnType.IsValueType == true
                ? Activator.CreateInstance(targetMethod.ReturnType)
                : null;
        }
    }

    private class FakeModalComponentProxy : DispatchProxy
    {
        public string CustomId { get; set; } = string.Empty;
        public string? Value { get; set; }
        public string[]? Values { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            return targetMethod?.Name switch
            {
                "get_CustomId" => CustomId,
                "get_Value" => Value,
                "get_Values" => (IReadOnlyCollection<string>?)Values,
                _ => targetMethod?.ReturnType.IsValueType == true
                    ? Activator.CreateInstance(targetMethod.ReturnType)
                    : null,
            };
        }
    }
}
