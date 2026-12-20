namespace AutoMakeTimeline;

public sealed record DamagePart(byte Effect, long Amount, byte Flags, byte TypeAndElement, byte Routing)
{
    public string Detail()
    {
        var label = Effect switch { 1 => "ミス", 2 => "完全レジスト", 5 => "ブロック", 6 => "受け流し", 7 => "無効", _ => "命中" };
        if (Effect is 3 or 5 or 6)
        {
            label += (TypeAndElement & 15) switch { 1 => "・斬", 2 => "・突", 3 => "・打", 4 => "・射撃", 5 => "・魔法",
                6 => "・ブレス", 7 => "・物理", 8 => "・LB", _ => "" };
            label += (TypeAndElement >> 4) switch { 1 => "・火", 2 => "・氷", 3 => "・風", 4 => "・土", 5 => "・雷", 6 => "・水", 7 => "・無属性", _ => "" };
            if ((Flags & 32) != 0) label += "・クリティカル";
            if ((Flags & 64) != 0) label += "・ダイレクトヒット";
            if ((Routing & 16) != 0) label += "・無効";
        }
        if ((Routing & 0xA0) != 0) label += "・反射等";
        return $"{Amount:N0}（{label}）";
    }
}

public sealed record HpReading(uint? Value, bool Estimated, string Reason)
{
    public string Display => Value is { } amount ? (Estimated ? "推定 " : "") + $"{amount:N0}" : "—";
    public static HpReading For(Hit hit)
    {
        if (hit.RemainingHp is { } confirmed)
            return new(confirmed, false, "HP確定通知と攻撃番号・対象が一致");
        if (hit.Damage is not { } damage) return new(null, false, "被ダメージなし");
        if (hit.HpBefore is not { } before) return new(null, false, "HPの記録なし");
        return new((uint)Math.Max(0, before - damage), true,
            $"推定　{(hit.HpBasis.Length == 0 ? "被弾前HP" : hit.HpBasis)} {before:N0} − {damage:N0}。同時の回復・別の攻撃・戦闘不能を防ぐ効果などは未反映");
    }
}

// Use only matching status metadata from local history. Never reuse a caster,
// duration, stack count, mitigation amount or action from another hit.
public sealed class RecordedStatusText
{
    private readonly Dictionary<(uint, uint, byte), (string Name, string Description)?> known = new();
    private static bool Valid(string text) => !string.IsNullOrWhiteSpace(text) && !StatusText.Unresolved(text)
        && !text.Contains("Status#") && !text.StartsWith("名称未取得") && !text.StartsWith("効果説明未取得");

    public void Learn(IEnumerable<TimelineRow> rows)
    {
        foreach (var row in rows)
        {
            if (row.Hit.Effects != null) LearnList(row.Hit.Effects);
            if (row.EnemyEffects != null) LearnList(row.EnemyEffects);
        }
    }
    private void LearnList(List<StatusInfo> effects)
    {
        foreach (var s in effects)
        {
            if (s.Id == 0 || s.Icon == 0 || !Valid(s.Name)) continue;
            var key = (s.Id, s.Icon, s.Category);
            var description = Valid(s.Description) ? s.Description : "";
            if (!known.TryGetValue(key, out var saved)) known[key] = (s.Name, description);
            else if (saved is { } old)
            {
                if (s.Name != old.Name || description.Length > 0 && old.Description.Length > 0 && description != old.Description)
                    known[key] = null;
                else if (old.Description.Length == 0 && description.Length > 0) known[key] = (s.Name, description);
            }
        }
    }
    public StatusInfo Fill(StatusInfo s)
    {
        if (!known.TryGetValue((s.Id, s.Icon, s.Category), out var saved) || saved is not { } text ||
            Valid(s.Name) && s.Name != text.Name || Valid(s.Description) && text.Description.Length > 0 && s.Description != text.Description) return s;
        var name = Valid(s.Name) ? s.Name : text.Name;
        var description = Valid(s.Description) || text.Description.Length == 0 ? s.Description : text.Description;
        return name == s.Name && description == s.Description ? s : s with { Name = name, Description = description };
    }
}

public static class CombatDetails
{
    public static bool IsDot(TimelineRow r) => r.Origin == "ActorControlDoT";
    public static string Kind(TimelineRow r) => IsDot(r) ? (r.ActionId == 0 ? "DoT合算" : "DoT") :
        r.Hit.Damage.HasValue ? "直接" : "行動";
    public static bool IsDotCandidate(StatusInfo s) => s.Category == 2 &&
        (DotStatusIds.Values.Contains(s.Id) || s.Description.Contains("継続ダメージ") || s.Description.Contains("ＨＰが徐々に減少"));
    public static string Breakdown(TimelineRow r)
    {
        if (!IsDot(r)) return r.Hit.Parts is { Count: > 0 } parts ? string.Join(" ＋ ", parts.Select(p => p.Detail()))
            : (r.Hit.Damage.HasValue ? AttackKind.Name(r.Hit.DamageType) : "ダメージなし");
        if (r.ActionId != 0) return $"ステータス #{r.ActionId}　{r.Hit.SourceBasis}";
        var candidates = r.Hit.Effects?.Where(IsDotCandidate).Select(s => StatusText.Name(s) +
            (s.SourceName.Length > 0 ? $"（{s.SourceName}）" : "")).ToArray();
        return "合算通知" + (candidates?.Length > 0 ? "　被弾時の候補 " + string.Join("、", candidates) : "　個別内訳なし");
    }
    public static string Metadata(StatusInfo effect)
    {
        var text = new List<string>();
        if (effect.SourceName.Length > 0) text.Add($"付与元 {effect.SourceName}");
        else if (effect.SourceId is not (0 or 0xE0000000)) text.Add($"付与元 #{effect.SourceId:X8}");
        if (effect.SecondsLeft is { } time)
        {
            if (time > 0) text.Add($"残り {time:0.0}秒");
            else if (time < 0) text.Add("残り時間未確定");
        }
        if (effect.Stacks is { } n) text.Add($"{n}スタック");
        return string.Join("  /  ", text);
    }
    public static string StatusDetails(IEnumerable<StatusInfo>? effects) => effects == null ? "" :
        string.Join(" ｜ ", effects.Select(s => $"{StatusText.Name(s)} (#{s.Id}) {Metadata(s)}　" +
            (StatusText.Unresolved(s.Description) ? "" : s.Description.ReplaceLineEndings(" "))));
    public static uint CommonDotCandidate(List<StatusInfo>? effects)
    {
        if (effects == null) return 0;
        var sources = effects.Where(IsDotCandidate).Select(s => s.SourceId).Distinct().Take(2).ToArray();
        return sources.Length == 1 && sources[0] != 0xE0000000 ? sources[0] : 0;
    }

    public static TimelineRow RefreshDotName(TimelineRow row)
    {
        if (!IsDot(row) || row.ActionId == 0 || row.Hit.Effects == null) return row;
        var status = row.Hit.Effects.FirstOrDefault(s => s.Id == row.ActionId && !string.IsNullOrWhiteSpace(s.Name) &&
            !s.Name.Contains("Status#") && !StatusText.Unresolved(s.Name));
        return status == null ? row : row with { Action = PeriodicDamage.Name(row.ActionId, status.Name) };
    }

    public static uint SourceForDot(uint id, List<StatusInfo>? effects)
    {
        if (id == 0 || effects == null) return 0;
        var sources = effects.Where(s => s.Category == 2 && s.Id == id).Select(s => s.SourceId).Distinct().ToList();
        return sources.Count == 1 && sources[0] != 0xE0000000 ? sources[0] : 0;
    }
    public static uint Origin(StatusInfo effect, List<StatusInfo> all)
    {
        if (effect.ReductionActionId != 0) return effect.ReductionActionId;
        if (effect.Id is not (2675 or 2679)) return 0;
        var (self, other, selfAction, otherAction) = effect.Id == 2675
            ? (2674u, 1174u, 25746u, 7382u) : (2678u, 1858u, 25751u, 16464u);
        bool Has(uint id) => all.Any(s => s.Id == id && (effect.SourceId == 0 || s.SourceId == effect.SourceId));
        return (Has(self), Has(other)) switch { (true, false) => selfAction, (false, true) => otherAction, _ => 0 };
    }
}
