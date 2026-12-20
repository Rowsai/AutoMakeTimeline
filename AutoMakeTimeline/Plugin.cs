using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using Dalamud.Configuration;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Command;
using Dalamud.Game.ClientState.Party;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Group;
using Dalamud.Hooking;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Network;
using Lumina.Excel.Sheets;
using NativeCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using Status = Lumina.Excel.Sheets.Status;
using StatusList = Dalamud.Game.ClientState.Statuses.StatusList;

namespace AutoMakeTimeline;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;
    public bool Enabled { get; set; }
    public CaptureMode Mode { get; set; }
    public string OutputFolder { get; set; } = "";
    public HashSet<int> HiddenColumns { get; set; } = [];
}

public sealed unsafe class Plugin : IDalamudPlugin
{
    private readonly IDalamudPluginInterface pi;
    private readonly ICommandManager commands;
    private readonly IFramework framework;
    private readonly ICondition condition;
    private readonly IClientState client;
    private readonly IObjectTable objects;
    private readonly IPartyList party;
    private readonly IDataManager data;
    private readonly IDutyState duty;
    private readonly IPluginLog log;
    private readonly StatusCatalog statusCatalog;
    private readonly GameTooltipText gameText;
    private readonly AbilityRateCatalog abilityRates;
    private readonly BuffApplicationTracker buffApplications = new();
    private Hook<ActionEffectHandler.Delegates.Receive>? hook;
    private Hook<PacketDispatcher.Delegates.HandleActorControlPacket>? periodicHook;
    private delegate void EffectResultDelegate(uint target, byte* packet, byte replaying);
    private Hook<StatusManager.Delegates.ProcessHotDot>? periodicDetails;
    [ThreadStatic] private static DotContext? pendingDot;
    private sealed class DotContext(uint actor, uint status, uint amount)
    {
        public readonly uint Actor = actor, Status = status, Amount = amount;
        public uint Source;
        public byte Type;
    }
    private readonly RecordedStatusText recorded = new();
    private bool metadataWarning;
    private Encounter? lastCompleted;
    private long completedTick;
    private void EndSession(string reason, bool discontinuity = false)
    {
        // On a seek, queued HP may already come from the new playback position.
        if (discontinuity) hpResults.Clear();
        Drain();
        Finish(reason);
        lastCompleted = null;
        hpResults.Clear();
        Libra.Clear();
        buffApplications.Clear();
    }
    private Hook<EffectResultDelegate>? resultHook;
    private Hook<EffectResultDelegate>? basicResultHook;
    private readonly ConcurrentQueue<HpResult> hpResults = new();
    private readonly ConcurrentQueue<Packet> queue = new();
    private AttackGrouper grouper = new();
    private readonly MainWindow window;
    private StreamWriter? writer;
    private long startTick;
    private long? outOfCombatTick;
    private bool seenCombat;
    private bool waitForCombatClear;
    private bool disposed;
    private string pendingPath = "";
    private readonly ReplayCursor replayCursor = new();
    private double replayPositionSeconds;
    internal bool ReplayActive { get; private set; }
    internal bool ReplayPaused { get; private set; }
    // Both capture modes use real elapsed time. Playback position is only
    // used for seek detection and metadata; it may remain zero in some replays.
    private long ClockTick => Stopwatch.GetTimestamp();
    internal string ModeLabel => Config.Mode == CaptureMode.Replay ? "リプレイモード" : "通常モード";
    internal string StateLabel => !HookReady ? "監視エラー" : !Config.Enabled ? "停止中" :
        Config.Mode == CaptureMode.Replay && !ReplayActive ? "リプレイ待機中" :
        Config.Mode == CaptureMode.Normal && ReplayActive ? "通常戦闘待機中" :
        ReplayPaused && Config.Mode == CaptureMode.Replay ? "一時停止中" : Current != null ? "記録中" : "戦闘開始待機中";
    private record Packet(long Tick, DateTimeOffset At, uint Source, uint Sequence, uint ActionId, string Enemy, string Action, List<Hit> Hits, string Origin = "ActionEffect", List<StatusInfo>? EnemyEffects = null);

    internal Configuration Config { get; }
    internal DevLibraLink Libra { get; }
    internal HistoryStore History { get; }
    internal Encounter? Current { get; private set; }
    private Encounter? selected;
    internal Encounter? Selected
    {
        get => selected;
        set
        {
            if (value is { AnalysisVersion: < 4 })
            {
                // Upgrade legacy data in memory only when opened. No file rewrite.
                var memo = new Dictionary<(uint, uint, bool?, string), StatusInfo>();
                value.Rows = value.Rows.Select(row => CombatDetails.RefreshDotName(row with { Hit = Analyse(row.Hit, memo) })).ToList();
                value.AnalysisVersion = 4;
            }
            selected = value;
        }
    }
    internal string Message { get; private set; } = "";
    internal string Error { get; private set; } = "";
    internal bool HookReady => hook?.IsEnabled == true && periodicHook?.IsEnabled == true;
    internal double Elapsed => Current == null ? 0 : Math.Max(0, Stopwatch.GetElapsedTime(startTick, ClockTick).TotalSeconds);
    private bool PartyInCombat => (Config.Mode == CaptureMode.Normal && condition[ConditionFlag.InCombat]) || ActiveMembers().Any(m =>
        m.GameObject is IBattleChara b && (b.StatusFlags & StatusFlags.InCombat) != 0);
    internal string ContentName
    {
        get
        {
            if (Config.Mode == CaptureMode.Replay && ReplayActive)
            {
                var replay = ContentsReplayManager.Instance();
                if (replay != null)
                {
                    var title = data.GetExcelSheet<ContentFinderCondition>().GetRowOrDefault(replay->Header.ContentFinderConditionId)?.Name.ToString();
                    if (!string.IsNullOrWhiteSpace(title)) return title;
                }
            }
            var name = duty.ContentFinderCondition.ValueNullable?.Name.ToString();
            if (!string.IsNullOrWhiteSpace(name)) return name;
            return data.GetExcelSheet<TerritoryType>().GetRowOrDefault(client.TerritoryType)?.PlaceName.Value.Name.ToString() ?? $"Territory-{client.TerritoryType}";
        }
    }

    public Plugin(IDalamudPluginInterface pi, ICommandManager commands, IFramework framework,
        ICondition condition, IClientState client, IObjectTable objects, IPartyList party,
        IDataManager data, IDutyState duty, IGameInteropProvider interop, IPluginLog log, ITextureProvider textures, ISeStringEvaluator evaluator,
        IAddonLifecycle lifecycle)
    {
        this.pi = pi; this.commands = commands; this.framework = framework; this.condition = condition;
        this.client = client; this.objects = objects; this.party = party; this.data = data; this.duty = duty; this.log = log;
        gameText = new(framework, log, evaluator);
        var descriptions = data.GetExcelSheet<ActionTransient>(Dalamud.Game.ClientLanguage.Japanese);
        abilityRates = new(data.GetExcelSheet<Lumina.Excel.Sheets.Action>(Dalamud.Game.ClientLanguage.Japanese)
            .Where(a => !a.IsPvP && a.ClassJobCategory.RowId != 0)
            .Where(a => descriptions.GetRowOrDefault(a.RowId) is { } d && !d.Description.IsEmpty)
            .Select(a => ReadAbilityTips(a.RowId)!)
            .Where(a => a.Description.Length > 0),
            data.GetExcelSheet<Status>(Dalamud.Game.ClientLanguage.Japanese).ToDictionary(s => s.RowId, s => s.Name.ExtractText()), ReadAbilityTips);
        statusCatalog = new(data.GetExcelSheet<Status>().Select(s =>
            DefenseRules.Describe(s.RowId, s.Name.ExtractText(), s.Icon, s.StatusCategory, s.IsFcBuff, s.Description.ExtractText())));
        Config = pi.GetPluginConfig() as Configuration ?? new();
        Config.HiddenColumns ??= [];
        if (string.IsNullOrWhiteSpace(Config.OutputFolder))
        {
            try { Config.OutputFolder = DownloadsFolder.Get(); }
            catch (Exception ex) { Message = ex.Message; }
        }
        History = new(Path.Combine(pi.GetPluginConfigDirectory(), "history"));
        try { History.Load(); if (History.Error != null) Message = History.Error; }
        catch (Exception ex) { Fail("履歴読み込み", ex); }
        try
        {
            recorded.Learn(History.Items.SelectMany(e => e.Rows));
            var aaNames = data.GetExcelSheet<Lumina.Excel.Sheets.Action>()
                .Where(a => a.ActionCategory.RowId == 1 || a.RowId == 7)
                .Select(a => a.Name.ToString()).Where(n => n.Length > 0).ToHashSet(StringComparer.Ordinal);
            var excludedNames = statusCatalog.ExcludedNames;
            foreach (var encounter in History.Items)
                encounter.Rows = TimelineOrder.Sort(encounter.Rows.Select(r => RecordingRules.NormalizeHistory(r, aaNames, excludedNames))
                    .Select(r => r with { Hit = statusCatalog.Normalize(r.Hit) }));
        }
        catch (Exception ex) { Fail("履歴の表示情報更新", ex); }
        Selected = History.Items.FirstOrDefault();
        window = new(this, textures);
        try
        {
            hook = interop.HookFromAddress<ActionEffectHandler.Delegates.Receive>(ActionEffectHandler.Addresses.Receive.Value, Receive);
            periodicHook = interop.HookFromAddress<PacketDispatcher.Delegates.HandleActorControlPacket>(
                PacketDispatcher.Addresses.HandleActorControlPacket.Value, ReceiveActorControl);
            hook.Enable();
            periodicHook.Enable();
        }
        catch (Exception ex)
        {
            hook?.Disable(); periodicHook?.Disable();
            Config.Enabled = false; Fail("攻撃監視を初期化できません。ゲーム更新との互換性を確認してください", ex);
        }
        try
        {
            resultHook = interop.HookFromSignature<EffectResultDelegate>("48 8B C4 44 88 40 18 89 48 08", ReceiveResult);
            resultHook.Enable();
        }
        catch (Exception ex) { log.Warning(ex, "詳細HP通知の監視を開始できません。取得できないHPは推定します。"); }
        try
        {
            basicResultHook = interop.HookFromSignature<EffectResultDelegate>("40 53 41 54 41 55 48 83 EC 40 83 3D ?? ?? ?? ?? ??", ReceiveBasicResult);
            basicResultHook.Enable();
        }
        catch (Exception ex) { log.Warning(ex, "簡易HP通知の監視を開始できません。取得できないHPは推定します。"); }
        try
        {
            periodicDetails = interop.HookFromAddress<StatusManager.Delegates.ProcessHotDot>(
                StatusManager.Addresses.ProcessHotDot.Value, ObservePeriodic);
            periodicDetails.Enable();
        }
        catch (Exception ex) { log.Warning(ex, "DoT追加情報を取得できません。継続ダメージ通知のみ使用します。"); }
        commands.AddHandler("/amt", new CommandInfo(Command) { HelpMessage = "画面表示: /amt | 記録開始: /amt on | 記録停止: /amt off" });
        Libra = new(pi, lifecycle, framework);
        framework.Update += Update;
        client.TerritoryChanged += TerritoryChanged;
        client.Logout += Logout;
        duty.DutyWiped += Wiped;
        duty.DutyCompleted += Completed;
        pi.UiBuilder.Draw += window.Draw;
        pi.UiBuilder.OpenMainUi += window.Open;
        pi.UiBuilder.OpenConfigUi += window.Open;
    }

    private void Command(string command, string args)
    {
        switch (args.Trim().ToLowerInvariant())
        {
            case "": window.Open(); break;
            case "on": SetEnabled(true); break;
            case "off": SetEnabled(false); break;
            default: Message = "使用方法: /amt、/amt on、/amt off"; window.Open(); break;
        }
    }
    internal void SetEnabled(bool enabled)
    {
        if (enabled && !HookReady) { Message = "攻撃監視が利用できません。Dalamudログを確認してください。"; return; }
        if (!enabled) EndSession("手動停止");
        Config.Enabled = enabled;
        pi.SavePluginConfig(Config);
        Message = enabled ? "自動作成を起動しました。戦闘開始を待機中です。" : "自動作成を停止しました。";
    }
    internal void SaveFolder(string folder)
    {
        try
        {
            var full = Path.GetFullPath(folder);
            Directory.CreateDirectory(full);
            Config.OutputFolder = full; pi.SavePluginConfig(Config); Message = "出力先を保存しました。次の戦闘から適用します。";
        }
        catch (Exception ex) { Fail("出力先設定", ex); }
    }
    internal void SetColumnVisible(int column, bool visible)
    {
        TimelineColumns.SetVisible(Config.HiddenColumns, column, visible);
        pi.SavePluginConfig(Config);
    }
    internal void Export()
    {
        if (Selected == null || Selected.End == null) return;
        try
        {
            RefreshLabels(Selected);
            Message = "CSV保存: " + Csv.Export(Selected, Config.OutputFolder);
        }
        catch (Exception ex) { Fail("CSV出力", ex); }
    }

    private void RefreshLabels(Encounter encounter)
    {
        for (var index = 0; index < encounter.Rows.Count; index++)
        {
            var row = encounter.Rows[index];
            foreach (var effects in new[] { row.Hit.Effects, row.EnemyEffects })
            {
                if (effects == null) continue;
                for (var i = 0; i < effects.Count; i++)
                {
                    var status = effects[i];
                    if (StatusText.Unresolved(status.Name) || StatusText.Unresolved(status.Description) || string.IsNullOrEmpty(status.Description) ||
                        status.Name.Contains("Status#") || string.IsNullOrWhiteSpace(status.Name))
                        effects[i] = StatusForDisplay(status);
                }
            }
            encounter.Rows[index] = CombatDetails.RefreshDotName(row);
        }
    }

    internal void SetMode(CaptureMode mode)
    {
        if (mode == Config.Mode) return;
        EndSession("モード変更");
        Config.Mode = mode; waitForCombatClear = false; outOfCombatTick = null;
        replayCursor.Reset(); pi.SavePluginConfig(Config);
        Message = ModeLabel + "に切り替えました。";
    }

    private void SyncPlayback()
    {
        var replay = ContentsReplayManager.Instance();
        var active = replay != null && (replay->PlaybackControls & ContentsReplayPlaybackControl.InPlayback) != 0;
        var paused = active && (replay->PlaybackControls & ContentsReplayPlaybackControl.Paused) != 0;
        if (active != ReplayActive)
        {
            EndSession(active ? "リプレイ開始" : "リプレイ終了", true);
            replayCursor.Reset(); waitForCombatClear = false; outOfCombatTick = null;
        }
        if (active)
        {
            var seconds = Math.Max(0, replay->PositionMs / 1000.0);
            if (replayCursor.Observe(seconds, Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency, replay->PlaybackSpeed) &&
                Config.Mode == CaptureMode.Replay)
            {
                EndSession("リプレイ位置変更", true);
                waitForCombatClear = false; outOfCombatTick = null;
            }
            replayPositionSeconds = seconds;
        }
        else replayCursor.Reset();
        ReplayActive = active; ReplayPaused = paused;
    }

    private bool CanCapture
    {
        get
        {
            SyncPlayback();
            return !disposed && !waitForCombatClear && Config.Enabled && client.IsLoggedIn && !client.IsPvP &&
                CapturePolicy.Allows(Config.Mode, ReplayActive, ReplayPaused);
        }
    }

    private List<IPartyMember> ActiveMembers()
    {
        if (Config.Mode != CaptureMode.Replay) return party.ToList();
        var result = new List<IPartyMember>();
        if (!ReplayActive) return result;
        var manager = GroupManager.Instance();
        if (manager == null) return result;
        var group = &manager->ReplayGroup;
        for (var i = 0; i < Math.Min((int)group->MemberCount, 8); i++)
        {
            fixed (FFXIVClientStructs.FFXIV.Client.Game.Group.PartyMember* native = &group->PartyMembers[i])
            {
                var member = party.CreatePartyMemberReference((nint)native);
                if (member != null) result.Add(member);
            }
        }
        return result;
    }

    private HashSet<uint> PartyIds()
    {
        var ids = ActiveMembers().Select(m => m.EntityId).Where(id => id != 0 && id != 0xE0000000).ToHashSet();
        if (Config.Mode == CaptureMode.Normal && objects.LocalPlayer is { } local) ids.Add(local.EntityId);
        return ids;
    }

    private AbilityText? ReadAbilityTips(uint id)
    {
        var action = data.GetExcelSheet<Lumina.Excel.Sheets.Action>(Dalamud.Game.ClientLanguage.Japanese).GetRowOrDefault(id);
        if (action == null || action.Value.IsPvP) return null;
        var descriptionRow = data.GetExcelSheet<ActionTransient>(Dalamud.Game.ClientLanguage.Japanese).GetRowOrDefault(id);
        var description = descriptionRow == null ? "" : gameText.ReadActionTips(id, action.Value.ClassJob.RowId, descriptionRow.Value.Description);
        return new(id, gameText.ResolveRsv(action.Value.Name.ExtractText()), description);
    }

    internal string StatusTips(StatusInfo status)
    {
        if (status.ActionTips.Length > 0) return status.ActionTips;
        return status.Category == 1 && DefenseRules.IsDefensive(status)
            ? abilityRates.Resolve(status, status.ReductionActionId).ActionTips : "";
    }

    private void WarnMetadata(Exception ex)
    {
        if (metadataWarning) return;
        metadataWarning = true;
        log.Warning(ex, "付加情報の取得に失敗しました。被ダメージの記録を継続します。");
    }

    internal StatusInfo StatusForDisplay(StatusInfo status) => ResolveStatus(status, false);
    private StatusInfo ResolveStatus(StatusInfo status, bool capture)
    {
        try { return recorded.Fill(ExpandStatus(status, capture)); }
        catch (Exception ex) { WarnMetadata(ex); return recorded.Fill(status); }
    }
    private StatusInfo ExpandStatus(StatusInfo status, bool capture)
    {
        if (status.Id == 0 || (!capture && !status.Name.Contains("Status#") && !string.IsNullOrWhiteSpace(status.Name) && !StatusText.Unresolved(status.Name) &&
            status.Description.Length > 0 && !StatusText.Unresolved(status.Description))) return status;
        var row = data.GetExcelSheet<Status>().GetRowOrDefault(status.Id);
        if (row == null) return status;
        var name = gameText.Read("Status", status.Id, 0, row.Value.Name.ExtractText());
        var description = gameText.Read("Status", status.Id, 1, row.Value.Description.ExtractText());
        // Preserve already resolved historical text when its RSV is no longer loaded.
        if ((name.Length == 0 || StatusText.Unresolved(name)) && !StatusText.Unresolved(status.Name)) name = status.Name;
        if ((StatusText.Unresolved(description) || description.Length == 0) && status.Description.Length > 0 && !StatusText.Unresolved(status.Description)) description = status.Description;
        if (name == status.Name && description == status.Description) return status;
        var metadata = DefenseRules.Describe(status.Id, name, status.Icon, status.Category, status.IsCompany, description);
        return status with { Name = name, Description = description,
            Defensive = status.Defensive || metadata.Defensive, Barrier = status.Barrier || metadata.Barrier };
    }

    private Hit Analyse(Hit hit, Dictionary<(uint, uint, bool?, string), StatusInfo>? memo = null)
    {
        if (hit.Effects == null) return hit;
        var effects = new List<StatusInfo>(hit.Effects.Count);
        foreach (var slot in hit.Effects)
        {
            var s = ResolveStatus(slot, memo == null);
            if (s.Category == 1 && DefenseRules.IsDefensive(s))
            {
                var action = CombatDetails.Origin(s, hit.Effects);
                var key = (s.Id, action, s.InterventionBoost, s.Description);
                if (memo != null && s.SourceId == 0 && memo.TryGetValue(key, out var cached))
                    s = s with { ReductionPhysical = cached.ReductionPhysical, ReductionMagical = cached.ReductionMagical,
                        ReductionSource = cached.ReductionSource, ReductionActionId = cached.ReductionActionId, ActionTips = cached.ActionTips,
                        CandidateMin = cached.CandidateMin, CandidateMax = cached.CandidateMax };
                else
                {
                    StatusInfo parsed;
                    try { parsed = abilityRates.ResolveForHit(s, hit.TargetId, action, s.InterventionBoost); }
                    catch (Exception ex) { WarnMetadata(ex); effects.Add(s); continue; }
                    // Older logs sometimes retain an action which is no longer in the current sheet.
                    if (parsed.ReductionPhysical.HasValue || parsed.CandidateMin.HasValue || !s.ReductionPhysical.HasValue) s = parsed;
                    if (memo != null && s.SourceId == 0) memo[key] = s;
                }
            }
            effects.Add(s);
        }
        return hit with { Effects = effects, Statuses = string.Join(",", effects.Select(StatusText.Name)) };
    }

    private StatusInfo? Slot(uint target, uint id, uint source, float remaining, ushort param)
    {
        if (id == 0) return null;
        string sourceName = "";
        byte max = 0;
        try
        {
            var actor = source is 0 or 0xE0000000 ? null : objects.SearchByEntityId(source);
            sourceName = source == target ? "自身" : actor is IPlayerCharacter pc
                ? pc.ClassJob.Value.Abbreviation.ExtractText() : actor?.Name.TextValue ?? "";
            max = data.GetExcelSheet<Status>().GetRowOrDefault(id)?.MaxStacks ?? 0;
        }
        catch (Exception ex) { WarnMetadata(ex); }
        var status = statusCatalog.ForSlot(id, source, sourceName, remaining, param, max);
        if (status == null || status.Category != 1) return status;
        var now = Environment.TickCount64;
        return status with
        {
            ReductionActionId = buffApplications.Find(target, id, source, now),
            InterventionBoost = buffApplications.InterventionBoost(target, id, source, now)
        };
    }

    private List<StatusInfo>? ReadStatuses(uint target, StatusList? statuses)
    {
        if (statuses == null || statuses.Address == 0) return null;
        var list = new List<StatusInfo>();
        foreach (var live in statuses)
        {
            if (live.StatusId == 0) continue;
            if (Slot(target, live.StatusId, live.SourceId, live.RemainingTime, live.Param) is { } slot) list.Add(slot);
        }
        return list;
    }

    private Hit Snapshot(uint targetId, long? amount)
    {
        var tick = ClockTick;
        IPartyMember? member = null;
        IBattleChara? battle = null;
        uint? before = null, maxHp = null;
        byte? shield = null;
        var job = "不明";
        List<StatusInfo>? effects = null;
        try { member = ActiveMembers().FirstOrDefault(m => m.EntityId == targetId); }
        catch (Exception ex) { WarnMetadata(ex); }
        try
        {
            battle = objects.SearchByEntityId(targetId) as IBattleChara ?? member?.GameObject as IBattleChara;
            if (battle?.Address == 0 || battle?.EntityId != targetId) battle = null;
            if (battle != null && battle.MaxHp > 0 && battle.CurrentHp <= battle.MaxHp)
            {
                before = battle.CurrentHp;
                maxHp = battle.MaxHp;
                shield = ((NativeCharacter*)battle.Address)->CharacterData.ShieldValue;
            }
            else if (member != null && member.MaxHP > 0 && member.CurrentHP <= member.MaxHP)
            {
                before = member.CurrentHP;
                maxHp = member.MaxHP;
            }
            job = battle?.ClassJob.Value.Abbreviation.ToString() ?? member?.ClassJob.Value.Abbreviation.ToString() ?? job;
        }
        catch (Exception ex) { WarnMetadata(ex); }
        try { effects = ReadStatuses(targetId, battle?.StatusList); }
        catch (Exception ex) { WarnMetadata(ex); }
        if (effects == null && member != null)
        {
            try { effects = ReadStatuses(targetId, member.Statuses); }
            catch (Exception ex) { WarnMetadata(ex); }
        }
        var barrier = Libra.Read(targetId, maxHp, ReplayActive);
        return new(job, amount, effects == null ? "取得不可" : "", targetId, effects, before ?? barrier.CurrentHp, maxHp ?? barrier.MaxHp, shield,
            CaptureTick: tick, BarrierTotal: barrier.Amount, BarrierSource: barrier.Source,
            HpBasis: before == null && barrier.CurrentHp.HasValue ? "devLibraの直近HP（500ms以内）" : "");
    }

    private List<StatusInfo>? EnemySnapshot(uint id, NativeCharacter* caster = null)
    {
        try { return ReadEnemy(id, caster); }
        catch (Exception ex) { WarnMetadata(ex); return null; }
    }

    private List<StatusInfo>? ReadEnemy(uint id, NativeCharacter* caster)
    {
        if (caster != null && (caster->EntityId == id || id == 0) &&
            caster->ObjectKind is FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.BattleNpc or FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.Pc)
        {
            var manager = caster->GetStatusManager();
            if (manager != null)
            {
                var result = new List<StatusInfo>();
                var slots = manager->Status;
                foreach (ref var s in slots[..Math.Min(slots.Length, (int)manager->NumValidStatuses)])
                    if (Slot(id, s.StatusId, s.SourceObject.ObjectId, s.RemainingTime, s.Param) is { } item) result.Add(item);
                return result;
            }
        }
        return id is 0 or 0xE0000000 ? null : ReadStatuses(id, (objects.SearchByEntityId(id) as IBattleChara)?.StatusList);
    }

    // Packet layout: four-byte count header, then 0x58-byte full or 0x10-byte basic entries.
    // Sequence + actor identify the hit; unrelated HP updates must never paint a row red.
    private void ReadResults(uint target, byte* packet, bool basic, byte replaying)
    {
        if (packet == null || disposed || !Config.Enabled || !client.IsLoggedIn || client.IsPvP ||
            !CapturePolicy.Allows(Config.Mode, ReplayActive, ReplayPaused) || (replaying != 0 && Config.Mode != CaptureMode.Replay)) return;
        var count = packet[0];
        if (count > (basic ? 64 : 16)) return;
        var ids = PartyIds();
        foreach (var result in HpPackets.Read(new ReadOnlySpan<byte>(packet, 4 + count * (basic ? 0x10 : 0x58)), basic, ClockTick))
        {
            var actor = count == 1 && result.Target is (0 or 0xE0000000) ? target : result.Target;
            if (result.Sequence != 0 && ids.Contains(actor)) hpResults.Enqueue(result with { Target = actor });
        }
    }
    private void ReceiveResult(uint target, byte* packet, byte replaying)
    {
        try { ReadResults(target, packet, false, replaying); }
        catch (Exception ex) { Fail("HP結果取得", ex); }
        finally { resultHook!.Original(target, packet, replaying); }
    }
    private void ReceiveBasicResult(uint target, byte* packet, byte replaying)
    {
        try { ReadResults(target, packet, true, replaying); }
        catch (Exception ex) { Fail("HP結果取得", ex); }
        finally { basicResultHook!.Original(target, packet, replaying); }
    }

    private void Receive(uint source, NativeCharacter* caster, Vector3* pos, ActionEffectHandler.Header* header,
        ActionEffectHandler.TargetEffects* effects, GameObjectId* targets)
    {
        try
        {
            if (CanCapture && header != null && header->NumTargets <= 64 &&
                (header->NumTargets == 0 || (effects != null && targets != null)))
            {
                var tick = ClockTick;
                var at = DateTimeOffset.Now;
                var ids = PartyIds();
                // Observe status provenance even for pet actions, without logging the pet action.
                for (var i = 0; i < header->NumTargets; i++)
                {
                    var rawStatus = (ActionEffectHandler.Effect*)(effects + i);
                    for (var j = 0; j < 8; j++)
                    {
                        var effect = rawStatus[j];
                        if (effect.Type is not (14 or 15)) continue;
                        var recipient = effect.Type == 15 || (effect.Param4 & 0x80) != 0 ? source : (uint)(ulong)targets[i];
                        if (!ids.Contains(recipient)) continue;
                        var giver = (effect.Param4 & 0x20) != 0 ? (uint)(ulong)targets[i] : source;
                        bool? boosted = null;
                        try
                        {
                            if (header->ActionId == 7382 && objects.SearchByEntityId(giver) is IBattleChara paladin &&
                                paladin.StatusList is { Address: not 0 } buffs)
                                boosted = buffs.Any(b => b.StatusId is 71 or 1191 or 1978 or 4168 or 74 or 3829);
                        }
                        catch (Exception ex) { WarnMetadata(ex); }
                        buffApplications.Observe(recipient, effect.Value, giver, header->ActionId, Environment.TickCount64, boosted);
                    }
                }
                var sourceObject = objects.SearchByEntityId(source);
                var ownerId = sourceObject?.OwnerId ?? (caster != null ? caster->OwnerId : 0);
                var npcKind = sourceObject is IBattleNpc npc ? (byte)npc.BattleNpcKind :
                    caster != null && caster->ObjectKind == FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.BattleNpc ? caster->SubKind : (byte)0;
                // Exclude the complete pet action, including damage-less buff/heal rows.
                // Returning here still calls the game's original function in finally.
                if (RecordingRules.IsPetAction(ownerId, npcKind, ids)) return;
                var batch = new DamageBatch(ids);
                // Do not filter by actor kind: invisible helpers, unknown sources and
                // effects directed back at a player can all damage a party member.
                for (var i = 0; i < header->NumTargets; i++)
                {
                    var target = (uint)(ulong)targets[i];
                    var raw = (ActionEffectHandler.Effect*)(effects + i);
                    for (var j = 0; j < 8; j++)
                    {
                        var effect = raw[j];
                        batch.Add(source, target, effect.Type, effect.Param3, effect.Param4, effect.Value, effect.Param1, effect.Param0);
                    }
                }
                var action = data.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(header->ActionId);
                var name = RecordingRules.ActionName(header->ActionId, action?.ActionCategory.RowId ?? 0, gameText.ResolveRsv(action?.Name.ExtractText() ?? ""));
                var sourceName = sourceObject?.Name.TextValue;
                if (string.IsNullOrEmpty(sourceName) && caster != null) sourceName = caster->NameString;
                if (string.IsNullOrEmpty(sourceName)) sourceName = $"不明（ID:{source:X8}）";
                var anyDamage = false;
                foreach (var group in batch.Entries.GroupBy(d => d.Source))
                {
                    anyDamage = true;
                    var originName = group.Key == source ? sourceName :
                        objects.SearchByEntityId(group.Key)?.Name.TextValue ?? $"不明（ID:{group.Key:X8}）";
                    var eventName = group.Any(d => d.Redirected) ? name + "（反射・反撃等）" : name;
                    queue.Enqueue(new(tick, at, group.Key, header->GlobalSequence, header->ActionId, originName,
                        eventName, group.Select(d => Snapshot(d.Target, d.Amount) with { DamageType = d.DamageType, SpecialDamage = d.Special, Parts = d.Parts }).ToList(),
                        EnemyEffects: EnemySnapshot(group.Key, group.Key == source ? caster : null)));
                }
                if (!anyDamage && (Current != null || PartyInCombat) && sourceObject is IBattleNpc)
                {
                    var hits = new List<Hit>();
                    for (var i = 0; i < header->NumTargets; i++)
                    {
                        var target = (uint)(ulong)targets[i];
                        if (ids.Contains(target)) hits.Add(Snapshot(target, null));
                    }
                    queue.Enqueue(new(tick, at, source, header->GlobalSequence, header->ActionId, sourceName, name, hits, EnemyEffects: EnemySnapshot(source, caster)));
                }
            }
        }
        catch (Exception ex) { Fail("攻撃結果取得", ex); }
        finally { hook!.Original(source, caster, pos, header, effects, targets); }
    }

    // Enrich only the nested DoT notification. This path never emits a second damage event.
    private void ObservePeriodic(StatusManager* manager, BattleChara* target, uint status, int mode, uint value, uint source, int type)
    {
        try
        {
            if (pendingDot is { } dot && target != null && target->EntityId == dot.Actor &&
                dot.Status == status && dot.Amount == value && status != 0)
            {
                if (source is not (0 or 0xE0000000)) dot.Source = source;
                if (type is >= 1 and <= 8) dot.Type = (byte)type;
            }
        }
        catch (Exception ex) { log.Warning(ex, "DoT補足情報の取得に失敗"); }
        finally { periodicDetails!.Original(manager, target, status, mode, value, source, type); }
    }

    private void ReceiveActorControl(uint entityId, uint category, uint arg1, uint arg2, uint arg3, uint arg4,
        uint arg5, uint arg6, uint arg7, uint arg8, GameObjectId targetId, bool isRecorded)
    {
        DotContext? context = null;
        Hit? hit = null;
        var at = default(DateTimeOffset);
        try
        {
            if (PeriodicDamage.Decode(category, arg2) is { } damage && CanCapture &&
                (!isRecorded || Config.Mode == CaptureMode.Replay) && PartyIds().Contains(entityId))
            {
                at = DateTimeOffset.Now;
                hit = Snapshot(entityId, damage);
                context = new(entityId, arg1, arg2);
            }
        }
        catch (Exception ex) { Fail("継続ダメージ取得", ex); }
        var previous = pendingDot;
        pendingDot = context;
        try { periodicHook!.Original(entityId, category, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8, targetId, isRecorded); }
        finally { pendingDot = previous; }
        if (hit == null || context == null) return;
        try
        {
            var source = context.Source != 0 ? context.Source : CombatDetails.SourceForDot(arg1, hit.Effects);
            var origin = source == 0 ? null : objects.SearchByEntityId(source);
            if (source != 0)
            {
                var ids = PartyIds();
                if (ids.Contains(source) || RecordingRules.IsPetAction(origin?.OwnerId ?? 0,
                    origin is IBattleNpc npc ? (byte)npc.BattleNpcKind : (byte)0, ids)) return;
            }
            var statusName = arg1 == 0 ? null : gameText.ResolveRsv(data.GetExcelSheet<Status>().GetRowOrDefault(arg1)?.Name.ExtractText() ?? "");
            var candidate = arg1 == 0 ? CombatDetails.CommonDotCandidate(hit.Effects) : 0;
            var basis = arg1 == 0 ? "合算通知（個別内訳なし）" : context.Source != 0 ? "継続ダメージ通知" :
                source != 0 ? "同じステータスの付与元から推定" : "付与元未特定";
            var name = source == 0 ? (arg1 == 0 ? "合算DoT" : "発生源不明") : origin?.Name.TextValue ?? $"敵 #{source:X8}";
            // Only describe a common observed enemy. Never assign the combined amount to that actor.
            var enemy = EnemySnapshot(source);
            if (candidate != 0 && objects.SearchByEntityId(candidate) is IBattleNpc npcCandidate &&
                !RecordingRules.IsPetAction(npcCandidate.OwnerId, (byte)npcCandidate.BattleNpcKind, PartyIds()))
            {
                enemy = EnemySnapshot(candidate);
                basis = $"合算通知。敵ステータスは付与元候補 {npcCandidate.Name.TextValue} のもの";
            }
            queue.Enqueue(new(hit.CaptureTick, at, source, 0, arg1, name, PeriodicDamage.Name(arg1, statusName),
                [hit with { DamageType = context.Type, SourceBasis = basis }], "ActorControlDoT", enemy));
        }
        catch (Exception ex)
        {
            log.Warning(ex, "DoTの追加情報に失敗したため受信額のみ記録します");
            queue.Enqueue(new(hit.CaptureTick, at, 0, 0, arg1, "発生源不明", PeriodicDamage.Name(arg1, null), [hit], "ActorControlDoT"));
        }
    }

    private void Update(IFramework _)
    {
        try
        {
            SyncPlayback();
            Libra.Update();
            if (!Config.Enabled) return;
            Drain();
            if (!CapturePolicy.Allows(Config.Mode, ReplayActive, ReplayPaused)) return;
            if (!client.IsLoggedIn || client.IsPvP) { Finish("監視対象外"); return; }
            var inCombat = PartyInCombat;
            if (waitForCombatClear)
            {
                if (inCombat) return;
                waitForCombatClear = false;
            }
            if (inCombat)
            {
                if (Current == null) Start(ClockTick, DateTimeOffset.Now);
                seenCombat = true; outOfCombatTick = null;
            }
            else if (Current != null)
            {
                outOfCombatTick ??= ClockTick;
                // Debounce short flag changes. Timestamp ends at the first clear frame.
                if (Stopwatch.GetElapsedTime(outOfCombatTick.Value, ClockTick).TotalSeconds >= (seenCombat ? 1.5 : 5))
                    Finish("戦闘終了", outOfCombatTick.Value);
            }
        }
        catch (Exception ex) { Fail("戦闘監視", ex); }
    }
    private void Start(long tick, DateTimeOffset at)
    {
        Current = new() { AnalysisVersion = 4, Content = ContentName, Start = at, Mode = Config.Mode, ReplayStartSeconds = Config.Mode == CaptureMode.Replay ? replayPositionSeconds : 0 };
        Selected = Current; startTick = tick; grouper = new(); seenCombat = false; outOfCombatTick = null;
        pendingPath = "";
        try
        {
            Directory.CreateDirectory(Config.OutputFolder);
            pendingPath = Csv.Unique(Config.OutputFolder, $"{Csv.Safe(Current.Content)}_{at:yyyyMMdd-HHmmss-fff}_記録中_AMTLOG.csv");
            writer = Csv.Open(pendingPath);
            Current.CsvPath = pendingPath;
        }
        catch (Exception ex) { Fail("CSV書き込み開始（内部記録は継続）", ex); }
    }
    private void Drain()
    {
        var added = false;
        while (queue.TryDequeue(out var packet))
        {
            if (Current == null) Start(packet.Tick, packet.At);
            outOfCombatTick = null;
            var enemy = packet.EnemyEffects?.Select(s => ResolveStatus(s, true)).ToList();
            var hits = packet.Hits.Count > 0 ? packet.Hits : [new Hit("", null, "")];
            foreach (var row in grouper.Add(packet.Source, packet.Sequence, packet.ActionId, packet.Tick,
                         Math.Max(0, Stopwatch.GetElapsedTime(startTick, packet.Tick).TotalSeconds), packet.Enemy, packet.Action, hits, packet.Origin))
            {
                var enriched = CombatDetails.RefreshDotName(row with { EnemyEffects = enemy, Hit = Analyse(row.Hit) });
                Current!.Rows.Add(enriched);
                added = true;
                try { writer?.WriteLine(Csv.Line(enriched)); }
                catch (Exception ex) { try { writer?.Dispose(); } catch { } writer = null; Fail("CSV書き込み（内部記録は継続）", ex); }
            }
        }
        if (added && Current != null) Current.Rows = TimelineOrder.Sort(Current.Rows);
        var changed = new HashSet<Encounter>();
        while (hpResults.TryDequeue(out var result))
        {
            // Late resolution after duty completion can still update the most recent encounter.
            if (Current != null && HpCorrelation.Update(Current, result, Stopwatch.Frequency)) continue;
            if (lastCompleted != null && lastCompleted.Mode == Config.Mode && result.Tick >= completedTick &&
                result.Tick - completedTick <= Stopwatch.Frequency * 15 &&
                HpCorrelation.Update(lastCompleted, result, Stopwatch.Frequency)) changed.Add(lastCompleted);
        }
        foreach (var encounter in changed)
        {
            try { History.Save(encounter); if (!string.IsNullOrEmpty(encounter.CsvPath)) Csv.Rewrite(encounter, encounter.CsvPath); }
            catch (Exception ex) { Fail("確定HPの履歴更新", ex); }
        }
    }
    private void Finish(string reason, long? tick = null)
    {
        var e = Current;
        if (e == null) return;
        lastCompleted = e;
        completedTick = ClockTick;
        Current = null;
        e.DurationSeconds = Math.Max(e.Rows.LastOrDefault()?.Seconds ?? 0, Stopwatch.GetElapsedTime(startTick, tick ?? ClockTick).TotalSeconds);
        e.End = e.Start.AddSeconds(e.DurationSeconds); e.EndReason = reason;
        try
        {
            var complete = writer != null;
            writer?.Dispose(); writer = null;
            RefreshLabels(e);
            recorded.Learn(e.Rows);
            RefreshLabels(e);
            if (complete)
            {
                var final = Csv.Unique(Path.GetDirectoryName(pendingPath)!, Csv.FileName(e));
                Csv.Rewrite(e, pendingPath);
                File.Move(pendingPath, final); e.CsvPath = final;
            }
            else e.CsvPath = Csv.Export(e, Config.OutputFolder);
        }
        catch (Exception ex) { Fail("CSV確定（履歴から再出力できます）", ex); }
        finally { writer = null; }
        try { History.Save(e); }
        catch (Exception ex)
        {
            Fail("履歴保存", ex);
            if (!History.Items.Contains(e)) History.Items.Insert(0, e);
            if (History.Items.Count > 100) History.Items.RemoveRange(100, History.Items.Count - 100);
        }
    }
    private void Boundary(string reason) { waitForCombatClear = Config.Mode == CaptureMode.Normal; Drain(); Finish(reason); }
    private void TerritoryChanged(uint _) { waitForCombatClear = Config.Mode == CaptureMode.Normal; EndSession("エリア移動"); }
    private void Logout(int type, int code) => EndSession("ログアウト");
    private void Wiped(Dalamud.Game.DutyState.IDutyStateEventArgs _) => Boundary("全滅");
    private void Completed(Dalamud.Game.DutyState.IDutyStateEventArgs _) => Boundary("コンテンツ終了");
    private void Fail(string context, Exception ex) { Error = context + ": " + ex.Message; log.Error(ex, context); }
    public void Dispose()
    {
        disposed = true; hook?.Disable(); periodicHook?.Disable(); periodicDetails?.Disable(); resultHook?.Disable(); basicResultHook?.Disable();
        framework.Update -= Update; client.TerritoryChanged -= TerritoryChanged; client.Logout -= Logout;
        duty.DutyWiped -= Wiped; duty.DutyCompleted -= Completed;
        pi.UiBuilder.Draw -= window.Draw; pi.UiBuilder.OpenMainUi -= window.Open; pi.UiBuilder.OpenConfigUi -= window.Open;
        commands.RemoveHandler("/amt"); Drain(); Finish("プラグイン終了"); hook?.Dispose(); periodicHook?.Dispose(); periodicDetails?.Dispose(); resultHook?.Dispose(); basicResultHook?.Dispose(); Libra.Dispose(); window.Dispose();
    }
}
