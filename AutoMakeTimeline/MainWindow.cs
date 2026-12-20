using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;

namespace AutoMakeTimeline;

internal sealed class MainWindow : IDisposable
{
    private readonly Plugin plugin;
    private readonly ITextureProvider textures;
    private bool open;
    private string folder;
    private bool follow = true;
    private bool editColumns;
    private bool editVisibility;
    private static readonly Vector4 Accent = new(.29f, .87f, .8f, 1);
    private static readonly Vector4 Muted = new(.64f, .72f, .82f, 1);
    public MainWindow(Plugin plugin, ITextureProvider textures)
    {
        this.plugin = plugin; this.textures = textures; folder = plugin.Config.OutputFolder;
    }
    public void Open() => open = true;
    public void Dispose() { }
    public void Draw()
    {
        if (!open) return;
        ImGui.SetNextWindowSize(new(1480, 870), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSizeConstraints(new(1020, 620), new(float.MaxValue, float.MaxValue));
        var colors = new (ImGuiCol, Vector4)[]
        {
            (ImGuiCol.WindowBg, new(.035f,.047f,.073f,1)),
            (ImGuiCol.TitleBg, new(.055f,.075f,.11f,1)),
            (ImGuiCol.TitleBgActive, new(.075f,.12f,.17f,1)),
            (ImGuiCol.ChildBg, new(.055f,.073f,.105f,1)),
            (ImGuiCol.TableHeaderBg, new(.075f,.13f,.18f,1)),
            (ImGuiCol.TableBorderStrong, new(.15f,.23f,.29f,1)),
            (ImGuiCol.TableBorderLight, new(.10f,.15f,.21f,1)),
            (ImGuiCol.TableRowBgAlt, new(.08f,.11f,.16f,.65f)),
            (ImGuiCol.Button, new(.08f,.30f,.32f,1)),
            (ImGuiCol.ButtonHovered, new(.10f,.43f,.43f,1)),
            (ImGuiCol.ButtonActive, new(.08f,.53f,.48f,1)),
            (ImGuiCol.Header, new(.10f,.27f,.31f,1)),
            (ImGuiCol.HeaderHovered, new(.12f,.24f,.31f,1)),
            (ImGuiCol.HeaderActive, new(.13f,.34f,.38f,1)),
            (ImGuiCol.FrameBg, new(.075f,.11f,.16f,1)),
            (ImGuiCol.CheckMark, Accent),
            (ImGuiCol.Text, new(.88f,.93f,.98f,1)),
        };
        foreach (var (color, value) in colors) ImGui.PushStyleColor(color, value);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(20, 18));
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(10, 6));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(9, 6));
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 6f);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, 8f);
        try
        {
            var visible = ImGui.Begin("Auto Make Timeline v1.0.0.4###AMT", ref open);
            try { if (visible) DrawContents(); }
            finally { ImGui.End(); }
        }
        finally { ImGui.PopStyleVar(5); ImGui.PopStyleColor(colors.Length); }
    }
    private void DrawContents()
    {
        if (!ImGui.BeginTabBar("amtTabs")) return;
        if (ImGui.BeginTabItem("タイムライン"))
        {
            DrawTimelineContents();
            ImGui.EndTabItem();
        }
        if (ImGui.BeginTabItem("連携プラグイン"))
        {
            ImGui.Spacing();
            ImGui.TextColored(Accent, "devLibra / Barrier HP");
            ImGui.TextColored(plugin.Libra.Available ? Accent : new Vector4(1,.65f,.3f,1), plugin.Libra.State);
            ImGui.Separator();
            if (plugin.Libra.Available)
                Wrapped("直近の照合    " + (plugin.Libra.LastRead.Length > 0 ? plugin.Libra.LastRead : "被弾待ち"), Muted);
            ImGui.TextWrapped("devLibra v1.0.0.4 以上を有効にしてください。標準版のまま利用できます。");
            ImGui.TextWrapped("devLibraのBarrier HPタブで計算されるBarrier値を、被弾時に取得してバリア合計列へ保存します。現在HPを加えたDisplay HPではありません。個々のバリア名の横には量を表示しません。");
            ImGui.TextWrapped("devLibraの設定画面を開いておく必要はありません。パーティリストが更新され、対象者のデータを取得できる状態が必要です。HP表示への加算チェックは連携データの取得には不要です。");
            ImGui.TextWrapped("未接続やデータ不足の場合、想定ダメージの計算だけに最大HPとシールド割合からの概算を使います。devLibraの計算方法による推定誤差を含み、攻撃が吸収した量を示すものではありません。");
            ImGui.TextWrapped("パーティの表示位置、対象ID、HP、シールド率を照合します。更新待ちや不一致のときはバリア合計を「—」と表示します。");
            ImGui.TextColored(Muted, "AMT v1.0.0.4  /  従来の専用IPC v1にも対応");
            ImGui.EndTabItem();
        }
        ImGui.EndTabBar();
    }
    private static readonly Vector4 Dot = new(.82f, .69f, 1, 1);
    private static readonly Vector4 Warn = new(1, .78f, .43f, 1);
    private static readonly Vector4 Death = new(1, .32f, .33f, 1);
    private int filter;
    private bool showHistory = true;
    private bool showPanel = true;
    private (int No, uint Target)? focus;
    private bool resetDetail;
    private Encounter? view;
    private int lastCount = -1;
    private int lastFilter = -1;
    private readonly List<int> indices = [];
    private int directCount, dotCount;
    private long directAmount, dotAmount;

    private void Reindex(Encounter? selected)
    {
        if (view != selected)
        {
            view = selected;
            lastCount = -1;
            focus = null;
            resetDetail = true;
        }
        var count = selected?.Rows.Count ?? 0;
        if (count == lastCount && filter == lastFilter) return;
        if (filter != lastFilter) { focus = null; resetDetail = true; }
        lastCount = count;
        lastFilter = filter;
        indices.Clear();
        directCount = dotCount = 0;
        directAmount = dotAmount = 0;
        for (var i = 0; i < count; ++i)
        {
            var row = selected!.Rows[i];
            var dot = CombatDetails.IsDot(row);
            if (row.Hit.Damage is { } damage)
            {
                if (dot) { dotCount++; dotAmount += damage; }
                else { directCount++; directAmount += damage; }
            }
            if (filter == 0 || filter == 1 && !dot && row.Hit.Damage.HasValue || filter == 2 && dot)
                indices.Add(i);
        }
    }

    private static bool Choice(string label, bool selected)
    {
        ImGui.PushStyleColor(ImGuiCol.Button, selected ? new Vector4(.10f,.35f,.39f,1) : new(.10f,.14f,.20f,1));
        ImGui.PushStyleColor(ImGuiCol.Text, selected ? new Vector4(.8f,1,1,1) : new(.73f,.81f,.89f,1));
        var clicked = ImGui.Button(label);
        ImGui.PopStyleColor(2);
        return clicked;
    }

    private void Summary(Encounter? selected)
    {
        var total = directAmount + dotAmount;
        if (ImGui.BeginTable("overview", 4, ImGuiTableFlags.SizingStretchSame))
        {
            ImGui.TableSetupColumn("content", ImGuiTableColumnFlags.WidthStretch, 2.5f);
            ImGui.TableSetupColumn("duration", ImGuiTableColumnFlags.WidthStretch, .9f);
            ImGui.TableSetupColumn("direct", ImGuiTableColumnFlags.WidthStretch, 1.25f);
            ImGui.TableSetupColumn("dot", ImGuiTableColumnFlags.WidthStretch, 1.2f);
            ImGui.TableNextColumn();
            ImGui.TextColored(Muted, selected == null ? "コンテンツ" :
                $"{(selected.Mode == CaptureMode.Replay ? "REPLAY" : "LIVE")}    {selected.Start:MM/dd  HH:mm:ss}   {selected.EndReason}");
            ImGui.TextUnformatted(selected?.Content ?? plugin.ContentName);
            if (ImGui.IsItemHovered() && selected != null) ImGui.SetTooltip(selected.Content);
            ImGui.TableNextColumn();
            ImGui.TextColored(Muted, "戦闘時間");
            ImGui.TextUnformatted(Csv.Time(selected == plugin.Current ? plugin.Elapsed : selected?.DurationSeconds ?? 0));
            ImGui.TableNextColumn();
            ImGui.TextColored(Accent, $"直接攻撃  {directCount:N0} 件");
            ImGui.TextUnformatted($"{directAmount:N0}" + (total > 0 ? $"    {100d * directAmount / total:0.#}%" : ""));
            ImGui.TableNextColumn();
            ImGui.TextColored(Dot, $"DoT   {dotCount:N0} 件");
            ImGui.TextUnformatted($"{dotAmount:N0}" + (total > 0 ? $"    {100d * dotAmount / total:0.#}%" : ""));
            ImGui.EndTable();
        }
        var pos = ImGui.GetCursorScreenPos();
        var w = ImGui.GetContentRegionAvail().X;
        var draw = ImGui.GetWindowDrawList();
        var split = total == 0 ? 0f : w * (float)((double)directAmount / total);
        draw.AddRectFilled(pos, pos + new Vector2(w, 4), ImGui.GetColorU32(total == 0 ? Muted : Dot));
        if (split > 0) draw.AddRectFilled(pos, pos + new Vector2(split, 4), ImGui.GetColorU32(Accent));
        ImGui.Dummy(new Vector2(w, 4));
        if (ImGui.IsItemHovered()) ImGui.SetTooltip($"戦闘全体の被ダメージ  {total:N0}    直接攻撃とDoTの割合");
    }

    private void DrawTimelineContents()
    {
        ImGui.SetNextItemWidth(165);
        var mode = (int)plugin.Config.Mode;
        if (ImGui.Combo("##mode", ref mode, "通常モード\0リプレイモード\0"))
            plugin.SetMode((CaptureMode)mode);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("リプレイも戦闘開始から実時間で計測します。位置を移動すると記録を分割します。");
        ImGui.SameLine();
        if (ImGui.Button(plugin.Config.Enabled ? "記録を停止" : "記録を有効化")) plugin.SetEnabled(!plugin.Config.Enabled);
        ImGui.SameLine();
        ImGui.TextColored(plugin.Current != null ? Accent : Muted, "● " + plugin.StateLabel);
        ImGui.SameLine();
        if (ImGui.SmallButton("現在の記録")) plugin.Selected = plugin.Current ?? plugin.History.Items.FirstOrDefault();
        ImGui.SameLine();
        ImGui.TextColored(Muted, "Lv100  /  特性込み");
        var selected = plugin.Selected;
        Reindex(selected);
        Summary(selected);
        if (Choice("すべて", filter == 0)) filter = 0;
        ImGui.SameLine();
        if (Choice("直接攻撃", filter == 1)) filter = 1;
        ImGui.SameLine();
        if (Choice("DoT", filter == 2)) filter = 2;
        ImGui.SameLine();
        ImGui.Checkbox("末尾を追従", ref follow);
        ImGui.SameLine();
        if (Choice(editColumns ? "列移動中" : "列を移動", editColumns)) editColumns = !editColumns;
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("許可中は見出しをドラッグして並べ替えます。");
        ImGui.SameLine();
        if (Choice("表示列", editVisibility)) editVisibility = !editVisibility;
        ImGui.SameLine();
        if (Choice("履歴", showPanel && showHistory)) { showPanel = !(showPanel && showHistory); showHistory = true; }
        ImGui.SameLine();
        if (Choice("詳細", showPanel && !showHistory)) { showPanel = !(showPanel && !showHistory); showHistory = false; }
        if (editVisibility) DrawVisibilityHeader();
        Reindex(selected);
        var height = Math.Max(150, ImGui.GetContentRegionAvail().Y - ImGui.GetFrameHeightWithSpacing() - ImGui.GetTextLineHeightWithSpacing() - 12);
        var width = ImGui.GetContentRegionAvail().X;
        var panelWidth = Math.Clamp(width * .30f, 300, 470);
        var drawPanel = showPanel;
        var timelineWidth = drawPanel ? width - panelWidth - ImGui.GetStyle().ItemSpacing.X : width;
        if (ImGui.BeginChild("timelinePanel", new Vector2(timelineWidth, height), false))
        {
            if (selected != null && indices.Count > 0) DrawTimeline(selected);
            else
            {
                ImGui.Spacing();
                ImGui.TextColored(Accent, selected?.Rows.Count > 0 ? "条件に一致する記録はありません" : "戦闘の記録がありません");
                ImGui.TextWrapped(selected?.Rows.Count > 0 ? "「すべて」を選ぶと他の行も確認できます。" :
                    "記録を有効にすると戦闘開始時に自動で計測します。履歴から過去の戦闘も選べます。");
            }
        }
        ImGui.EndChild();
        if (drawPanel)
        {
            ImGui.SameLine();
            if (ImGui.BeginChild("inspector", new Vector2(0, height), true))
            {
                if (Choice("被弾詳細", !showHistory)) showHistory = false;
                ImGui.SameLine();
                if (Choice($"履歴   {plugin.History.Items.Count} / 100", showHistory)) showHistory = true;
                ImGui.Separator();
                if (ImGui.BeginChild(showHistory ? "past" : "incident", new Vector2(0, 0), false))
                {
                    if (showHistory) DrawHistory(selected);
                    else DrawDetails(selected);
                }
                ImGui.EndChild();
            }
            ImGui.EndChild();
        }
        ImGui.BeginDisabled(plugin.Selected?.End == null);
        if (ImGui.Button("戦闘全体をCSVに出力")) plugin.Export();
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("出力先設定")) ImGui.OpenPopup("出力先設定");
        ImGui.SameLine();
        ImGui.TextColored(Muted, $"{indices.Count:N0} 行   /   行をクリックして被弾詳細を表示");
        if (ImGui.BeginPopup("出力先設定"))
        {
            ImGui.SetNextItemWidth(550);
            ImGui.InputText("フォルダ", ref folder, 1024);
            if (ImGui.Button("保存")) { plugin.SaveFolder(folder); ImGui.CloseCurrentPopup(); }
            ImGui.SameLine();
            if (ImGui.Button("標準ダウンロード")) folder = DownloadsFolder.Get();
            ImGui.EndPopup();
        }
        ImGui.TextColored(Muted, string.IsNullOrEmpty(plugin.Message) ? "履歴は戦闘終了時に自動保存されます" : plugin.Message);
        if (!string.IsNullOrEmpty(plugin.Error))
        {
            ImGui.PushStyleColor(ImGuiCol.Text, Death);
            ImGui.TextWrapped(plugin.Error);
            ImGui.PopStyleColor();
        }
    }

    private void DrawHistory(Encounter? selected)
    {
        if (plugin.History.Items.Count == 0) ImGui.TextColored(Muted, "完了した戦闘はありません");
        foreach (var e in plugin.History.Items)
        {
            var label = $"{e.Start:MM/dd  HH:mm:ss}   {(e.Mode == CaptureMode.Replay ? "REPLAY" : "LIVE")}\n{e.Content}\n{Csv.Time(e.DurationSeconds)}   /   {e.Rows.Count:N0} 行";
            if (ImGui.Selectable(label + "###" + e.Id, selected?.Id == e.Id, ImGuiSelectableFlags.None,
                new Vector2(0, ImGui.GetTextLineHeight() * 3 + 10))) plugin.Selected = e;
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(Csv.FileName(e));
        }
    }

    private static void Wrapped(string text, Vector4? color = null)
    {
        ImGui.PushTextWrapPos(0);
        if (color.HasValue) ImGui.PushStyleColor(ImGuiCol.Text, color.Value);
        ImGui.TextUnformatted(text);
        if (color.HasValue) ImGui.PopStyleColor();
        ImGui.PopTextWrapPos();
    }

    private void DrawDetails(Encounter? selected)
    {
        var r = focus is { } key && selected != null ?
            selected.Rows.FirstOrDefault(row => row.No == key.No && row.Hit.TargetId == key.Target) : null;
        if (r == null)
        {
            Wrapped("タイムラインで確認したい行を選択してください。", Muted);
            return;
        }
        if (resetDetail) { ImGui.SetScrollY(0); resetDetail = false; }
        var hit = r.Hit;
        var dot = CombatDetails.IsDot(r);
        var hp = HpReading.For(hit);
        var estimate = DamageEstimate.For(r);
        var mitigation = MitigationSummary.For(r);
        ImGui.TextColored(dot ? Dot : Accent, $"#{r.No}    {Csv.Time(r.Seconds)}    {hit.Job}    {CombatDetails.Kind(r)}");
        Wrapped(r.Enemy + "   /   " + r.Action);
        Wrapped((dot ? "ステータス" : "アクション") + $" #{r.ActionId}    {AttackKind.Name(hit.DamageType)}", Muted);
        if (hit.Damage.HasValue)
        {
            ImGui.Separator();
            ImGui.TextColored(hit.Fatal ? Death : Accent, $"被ダメージ   {hit.Damage:N0}" + (hit.Fatal ? "    致死" : ""));
            Wrapped(CombatDetails.Breakdown(r));
            if (dot && r.ActionId == 0 && hit.SourceBasis.Length > 0) Wrapped(hit.SourceBasis, Warn);
            Wrapped($"HP    {hit.HpBefore?.ToString("N0") ?? "—"}  →  {hp.Display}   /   {hit.MaxHp?.ToString("N0") ?? "—"}");
            Wrapped(hp.Reason, hp.Estimated ? Warn : Muted);
            ImGui.Separator();
            Wrapped("想定ダメージ   " + estimate.Display, estimate.Partial ? Warn : Accent);
            Wrapped(estimate.Reason);
            Wrapped("バリア合計   " + (hit.BarrierTotal?.ToString("N0") ?? "—") + "    " + hit.BarrierSource, Muted);
            Wrapped("軽減   " + mitigation.Display, mitigation.Complete ? Accent : Warn);
            Wrapped(mitigation.Reason);
        }
        DetailsGroup("味方バフ", hit.Effects, false, hit);
        DetailsGroup("味方デバフ", hit.Effects, true, hit);
        var prefix = dot && r.ActionId == 0 && r.EnemyEffects != null ? "付与元候補の" : "";
        DetailsGroup(prefix + "敵バフ", r.EnemyEffects, false, null);
        DetailsGroup(prefix + "敵デバフ（与ダメージ）", r.EnemyEffects, true, null);
    }

    private void DetailsGroup(string title, List<StatusInfo>? effects, bool debuff, Hit? hit)
    {
        ImGui.Separator();
        var list = Statuses(effects, debuff, hit == null);
        ImGui.TextColored(debuff ? Warn : Accent, title + (list == null ? "   記録なし" : $"   {list.Count}"));
        if (list == null) return;
        foreach (var status in list)
        {
            DrawStatus(status, ImGui.GetTextLineHeight(), hit);
            Wrapped($"#{status.Id}   {CombatDetails.Metadata(status)}", Muted);
            Wrapped(StatusText.Effect(status));
            if (hit != null && status.ActionTips.Length > 0)
            {
                if (ImGui.TreeNode($"付与元の説明##{hit.TargetId}_{status.Id}_{status.SourceId}_{title}"))
                {
                    Wrapped(status.ActionTips);
                    ImGui.TreePop();
                }
            }
            ImGui.Spacing();
        }
    }

    private List<StatusInfo>? Statuses(List<StatusInfo>? effects, bool debuff, bool enemy) =>
        effects?.Where(s => (s.Category == 2) == debuff).Select(plugin.StatusForDisplay)
            .Where(s => !enemy || EnemyStatusRules.Include(s)).ToList();

    private void DrawTimeline(Encounter selected)
    {
        if (Enumerable.Range(0, TimelineColumns.Names.Length).All(plugin.Config.HiddenColumns.Contains))
        { ImGui.TextColored(Muted, "すべての列が非表示です。ヘッダーのチェックを入れると再表示できます。"); return; }
        if (!ImGui.BeginTable("timelineDetails", TimelineColumns.Names.Length, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg |
            ImGuiTableFlags.Resizable | ImGuiTableFlags.Reorderable | ImGuiTableFlags.Hideable | ImGuiTableFlags.ScrollY | ImGuiTableFlags.ScrollX,
            new Vector2(0, Math.Max(100, ImGui.GetContentRegionAvail().Y)))) return;
        ImGui.TableSetupScrollFreeze(0, 1);
        var columnFlags = ImGuiTableColumnFlags.WidthFixed | (editColumns ? ImGuiTableColumnFlags.None : ImGuiTableColumnFlags.NoReorder);
        for (var column = 0; column < TimelineColumns.Names.Length; column++)
        {
            ImGui.TableSetupColumn(TimelineColumns.Names[column], columnFlags, TimelineColumns.Widths[column], (uint)(column + 1));
            ImGui.TableSetColumnEnabled(column, !plugin.Config.HiddenColumns.Contains(column));
        }
        ImGui.TableHeadersRow();
        var lineHeight = Math.Max(20, ImGui.GetTextLineHeight());
        var rowHeight = (lineHeight + ImGui.GetStyle().ItemSpacing.Y) * 3 + ImGui.GetStyle().CellPadding.Y * 2;
        var clipper = ImGui.ImGuiListClipper();
        clipper.Begin(indices.Count, rowHeight);
        while (clipper.Step())
        {
            for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
            {
                var r = selected.Rows[indices[i]];
                var first = i == clipper.DisplayStart || selected.Rows[indices[i - 1]].No != r.No;
                var dot = CombatDetails.IsDot(r);
                var key = (r.No, r.Hit.TargetId);
                ImGui.TableNextRow(ImGuiTableRowFlags.None, rowHeight);
                var isActive = !showHistory && showPanel && focus == key;
                var showNumber = ImGui.TableSetColumnIndex(0);
                var y = ImGui.GetCursorScreenPos().Y - ImGui.GetStyle().CellPadding.Y;
                var mouse = ImGui.GetMousePos();
                var hover = ImGui.IsWindowHovered() && mouse.Y >= y && mouse.Y < y + rowHeight &&
                    mouse.Y >= ImGui.GetWindowPos().Y + ImGui.GetFrameHeight() &&
                    mouse.Y < ImGui.GetWindowPos().Y + ImGui.GetWindowSize().Y - ImGui.GetStyle().ScrollbarSize &&
                    mouse.X < ImGui.GetWindowPos().X + ImGui.GetWindowSize().X - ImGui.GetStyle().ScrollbarSize;
                if (hover || isActive)
                    ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, ImGui.GetColorU32(isActive ?
                        new Vector4(.09f,.26f,.30f,1) : new(.12f,.18f,.25f,1)));
                if (hover && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                {
                    focus = key;
                    resetDetail = true;
                    showPanel = true;
                    showHistory = false;
                }
                if (showNumber && first) ImGui.TextColored(Muted, r.No.ToString());
                Cell(first ? Csv.Time(r.Seconds) : "", dot ? Dot : Accent);
                Cell(first ? r.Enemy : ""); ActionCell(first ? r.Action : "", r.Hit.DamageType);
                Cell(r.Hit.Job, JobColor(r.Hit.Job));
                if (Cell(r.Hit.Damage?.ToString("N0") ?? "—", r.Hit.Fatal ? Death : dot ? Dot : null, CombatDetails.Breakdown(r))
                    && r.Hit.Damage.HasValue) ImGui.TextColored(dot ? Dot : Muted, CombatDetails.Kind(r));
                var estimate = DamageEstimate.For(r);
                Cell(r.Hit.Damage.HasValue ? estimate.Display : "—", estimate.Partial ? Warn : estimate.Value.HasValue ? Accent : Muted, estimate.Reason);
                var hp = HpReading.For(r.Hit);
                Cell(hp.Display, r.Hit.Fatal ? Death : hp.Estimated ? Warn : null, hp.Reason);
                StatusCell(r.Hit.Effects, false, lineHeight, r.Hit);
                StatusCell(r.Hit.Effects, true, lineHeight, r.Hit);
                var candidate = dot && r.ActionId == 0 && r.EnemyEffects != null;
                StatusCell(r.EnemyEffects, false, lineHeight, candidate: candidate);
                StatusCell(r.EnemyEffects, true, lineHeight, candidate: candidate);
                Cell(r.Hit.BarrierTotal?.ToString("N0") ?? "—", Muted, r.Hit.BarrierSource);
                var mitigation = MitigationSummary.For(r);
                Cell(mitigation.Display, mitigation.Complete ? Accent : Warn, mitigation.Reason);
            }
        }
        clipper.End(); clipper.Destroy();
        if (follow && selected == plugin.Current) ImGui.SetScrollY(ImGui.GetScrollMaxY());
        ImGui.EndTable();
    }
    private void StatusCell(List<StatusInfo>? effects, bool debuff, float size, Hit? hit = null, bool candidate = false)
    {
        if (!ImGui.TableNextColumn()) return;
        if (effects == null)
        {
            ImGui.TextColored(Muted, "取得不可");
            return;
        }
        var list = Statuses(effects, debuff, hit == null)!;
        if (list.Count == 0) { ImGui.TextColored(Muted, "—"); return; }
        var lines = candidate ? 2 : 3;
        if (candidate) ImGui.TextColored(Warn, "付与元候補");
        var shown = list.Count > lines ? lines - 1 : list.Count;
        var cellHovered = false;
        for (var i = 0; i < shown; i++) cellHovered |= DrawStatus(list[i], size, hit);
        if (list.Count > shown)
        {
            ImGui.TextColored(Muted, $"+{list.Count - shown} 件（行選択で全件）");
            cellHovered |= ImGui.IsItemHovered();
        }
        if (cellHovered)
        {
            ImGui.BeginTooltip();
            ImGui.TextColored(debuff ? new Vector4(1,.62f,.55f,1) : Accent, debuff ? "デバフ" : "バフ");
            foreach (var status in list.Take(4))
            {
                DrawStatus(status, size, hit);
                var metadata = CombatDetails.Metadata(status);
                if (metadata.Length > 0) ImGui.TextColored(Muted, metadata);
                ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + 480);
                ImGui.TextUnformatted(StatusText.Effect(status));
                var tips = hit == null || list.Count > 2 ? "" : plugin.StatusTips(status);
                if (!string.IsNullOrWhiteSpace(tips))
                {
                    ImGui.Spacing();
                    ImGui.TextUnformatted(tips);
                }
                ImGui.PopTextWrapPos();
                ImGui.Spacing();
            }
            ImGui.TextColored(Accent, "行を選択すると全件の詳細を確認できます");
            ImGui.EndTooltip();
        }
    }
    private bool DrawStatus(StatusInfo status, float size, Hit? hit = null)
    {
        var wrap = status.Icon == 0 ? null : textures.GetFromGameIcon(status.Icon).GetWrapOrDefault();
        if (wrap != null) ImGui.Image(wrap.Handle, new Vector2(size, size));
        else ImGui.Dummy(new Vector2(size, size));
        var hovered = ImGui.IsItemHovered();
        ImGui.SameLine(0, 5);
        ImGui.TextUnformatted(status.Category == 0 ? StatusText.Name(status) + "（分類不明）" : DefenseRules.StatusLabel(status, hit));
        return hovered || ImGui.IsItemHovered();
    }
    private static void ActionCell(string text, byte type)
    {
        if (!ImGui.TableNextColumn() || text.Length == 0) return;
        // Code-drawn sword / staff avoid missing font glyphs and undocumented game icon IDs.
        var size = ImGui.GetTextLineHeight();
        var p = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        var physical = AttackKind.Physical(type);
        if (physical || AttackKind.Magical(type))
        {
            var color = ImGui.GetColorU32(physical ? new Vector4(1,.63f,.43f,1) : new Vector4(.5f,.75f,1,1));
            Vector2 P(float x, float y) => p + new Vector2(x * size, y * size);
            if (physical)
            {
                draw.AddLine(P(.25f,.8f), P(.83f,.16f), color, 3);
                draw.AddLine(P(.16f,.57f), P(.48f,.87f), color, 2);
                draw.AddTriangleFilled(P(.83f,.16f), P(.64f,.22f), P(.77f,.36f), color);
            }
            else
            {
                draw.AddLine(P(.28f,.9f), P(.65f,.32f), color, 3);
                draw.AddCircle(P(.67f,.24f), size * .16f, color, 12, 2);
                draw.AddCircleFilled(P(.67f,.24f), size * .06f, color);
            }
            ImGui.Dummy(new Vector2(size, size));
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(AttackKind.Name(type) + "ダメージ");
            ImGui.SameLine(0, 5);
        }
        ImGui.TextUnformatted(text);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(AttackKind.Name(type) + " / " + text);
    }
    private static Vector4 JobColor(string job) => job switch
    {
        "PLD" or "WAR" or "DRK" or "GNB" => new(.45f,.68f,1,1),
        "WHM" or "SCH" or "AST" or "SGE" => new(.45f,.87f,.6f,1),
        _ => new(.98f,.62f,.57f,1),
    };
    private void DrawVisibilityHeader()
    {
        ImGui.TextColored(Muted, "表示する列（チェックで再表示できます）");
        if (!ImGui.BeginTable("columnVisibilityHeader", 4, ImGuiTableFlags.SizingStretchSame)) return;
        for (var i = 0; i < TimelineColumns.Names.Length; i++)
        {
            ImGui.TableNextColumn();
            var enabled = !plugin.Config.HiddenColumns.Contains(i);
            if (ImGui.Checkbox(TimelineColumns.Names[i] + "##visible" + i, ref enabled)) plugin.SetColumnVisible(i, enabled);
        }
        ImGui.EndTable();
    }
    private static bool Cell(string text, Vector4? color = null, string? tooltip = null)
    {
        if (!ImGui.TableNextColumn()) return false;
        if (color.HasValue) ImGui.PushStyleColor(ImGuiCol.Text, color.Value);
        ImGui.TextUnformatted(text);
        if (color.HasValue) ImGui.PopStyleColor();
        if (text.Length > 0 && ImGui.IsItemHovered()) ImGui.SetTooltip(tooltip ?? text);
        return true;
    }
}
