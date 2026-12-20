using System.Text.Json;

namespace AutoMakeTimeline;

public sealed record BarrierReading(long? Amount, string Source, uint? CurrentHp = null, uint? MaxHp = null);
public sealed record BarrierSample(int Version, uint EntityId, int CurrentHp, int MaxHp, int ShieldPercent,
    int BarrierHp, string CalculationSource, long SampledAtMilliseconds, bool IsReplay = false);
public static class BarrierWire
{
    public static BarrierReading Read(string json, uint entityId, uint? maxHp, long now, bool isReplay = false)
    {
        try
        {
            var s = string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<BarrierSample>(json);
            if (s == null) return new(null, "devLibraに対象の最新データがありません（パーティリストを確認してください）");
            if (s.Version != 1 || s.IsReplay != isReplay || s.EntityId != entityId || s.EntityId is 0 or 0xE0000000 || s.BarrierHp < 0 ||
                s.MaxHp <= 0 || maxHp.HasValue && s.MaxHp != maxHp || now - s.SampledAtMilliseconds is < 0 or > 500)
                return new(null, "devLibraの対象・更新時刻・最大HPが一致しません");
            return new(s.BarrierHp, "devLibra / " + s.CalculationSource,
                s.CurrentHp >= 0 && s.CurrentHp <= s.MaxHp ? (uint)s.CurrentHp : null, (uint)s.MaxHp);
        }
        catch (JsonException) { return new(null, "devLibraからのデータ形式が不正です"); }
    }
}

public static class EnemyStatusRules
{
    // Outgoing damage and attack power modifiers from Status (including Feint
    // and Addle, whose Japanese descriptions omit 与). Keep ID-based matching
    // available in all client languages and in old history without descriptions.
    private static readonly HashSet<uint> Outgoing =
    [
        // Main-attribute reductions, including the two BLU debuffs, can
        // affect the enemy's output but never add to party mitigation.
        43, 44, 51, 182, 183, 724, 748, 2115, 3642,
        26, 34, 54, 58, 62, 186, 215, 281, 282, 344, 389, 395, 398, 408, 438, 546,
        591, 597, 628, 696, 753, 844, 859, 860, 869, 995, 1016, 1059, 1067, 1090,
        1193, 1195, 1203, 1242, 1256, 1334, 1370, 1401, 1405, 1715, 1793, 1948,
        1980, 1988, 2041, 2067, 2076, 2092, 2101, 2181, 2373, 2388, 2404, 2442,
        2483, 2485, 2504, 2522, 2533, 2798, 2911, 3027, 3106, 3122, 3166, 3179,
        3232, 3242, 3256, 3304, 3518, 3945, 3964, 4250, 4259, 4264, 4279, 4299,
        4333, 4370, 4371, 4372, 4458, 4480, 4514, 4801, 4802, 4874, 5451
    ];
    public static bool Include(StatusInfo s)
    {
        if (s.Id == 2586 || s.Name is "デスデザイン" || string.Equals(s.Name, "Death's Design", StringComparison.OrdinalIgnoreCase)
            || DotStatusIds.Values.Contains(s.Id)) return false;
        if (s.Category != 2 || Outgoing.Contains(s.Id)) return true;
        // A pending marker for a future debuff is not the debuff itself.
        if (s.Id == 692 || s.Name.StartsWith("指定：", StringComparison.Ordinal)) return false;
        return AffectsOutgoing(s.Description) || AffectsOutgoing(s.Name);
    }

    private static bool AffectsOutgoing(string text) =>
        text.Contains("与ダメージ") || text.Contains("与えるダメージ") || text.Contains("与物理ダメージ") ||
        text.Contains("与魔法ダメージ") || text.Contains("与える物理ダメージ") || text.Contains("与える魔法ダメージ") ||
        text.Contains("攻撃力低下") || text.Contains("攻撃力が低下") || text.Contains("攻撃力ダウン") ||
        text.Contains("damage dealt", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("damage inflicted", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("damage output", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("attack power reduced", StringComparison.OrdinalIgnoreCase);
    public static List<StatusInfo>? Display(IEnumerable<StatusInfo>? effects) => effects?.Where(Include).ToList();
}

public static class TimelineColumns
{
    public static readonly string[] Names = ["No.", "時間", "エネミー", "攻撃名称", "ジョブ", "ダメージ", "想定ダメージ",
        "残りHP", "味方バフ", "味方デバフ", "敵バフ", "敵デバフ（与ダメージ）", "バリア合計", "軽減%"];
    public static readonly float[] Widths = [38, 58, 160, 200, 58, 105, 146, 136, 240, 230, 230, 230, 125, 95];
    public static void SetVisible(HashSet<int> hidden, int column, bool visible)
    {
        if (column < 0 || column >= Names.Length) return;
        if (visible) hidden.Remove(column); else hidden.Add(column);
    }
}

public static class AttackKind
{
    public static bool Physical(byte type) => type is 1 or 2 or 3 or 4 or 7;
    public static bool Magical(byte type) => type == 5;
    public static string Name(byte type) => Physical(type) ? "物理" : Magical(type) ? "魔法" : "種別不明";
}

public static class AdditiveRates
{
    public static decimal? Percent(StatusInfo status, byte type)
    {
        if (AbilityRateCatalog.IsEmitter(status.Id)) return 0;
        if (status.ReductionPhysical is { } physical && status.ReductionMagical is { } magical)
        {
            if (physical == magical) return physical;
            return AttackKind.Physical(type) ? physical : AttackKind.Magical(type) ? magical : null;
        }
        return DefenseRules.IsBarrier(status) ? 0 : null;
    }
}

public sealed record MitigationSummary(decimal? Percent, string Reason, bool Complete = true, decimal? UpperBound = null,
    decimal? ExtraDamage = null)
{
    public string Display => Percent is not { } p ? "未取得" :
        UpperBound is { } upper && upper > p ? $"{p:0.##}～{upper:0.##}%" :
        $"{p:0.##}%" + (Complete ? "" : "＋未設定");

    // These statuses cannot stack. Prefer the single resolved contribution
    // when a refresh packet overlaps with the old status in a snapshot.
    private static uint Group(uint id) => id switch
    {
        1826 or 1934 or 1951 or 2177 => 1951, // ranged party mitigation
        2618 or 2619 => 2618,
        299 or 2638 => 299,
        1873 or 3985 => 1873,
        849 or 1206 or 2640 => 849,
        317 or 1875 => 317,
        194 or 195 or 196 or 863 or 864 or 1931 or 2831 => 194,
        _ => id
    };

    public static MitigationSummary For(TimelineRow row)
    {
        if (row.Hit.Effects == null) return new(null, "バフ情報が未取得", false);
        decimal physical = 0, magical = 0, conditional = 0;
        var details = new List<string>();
        var complete = true;
        var type = row.Hit.DamageType;
        var groups = row.Hit.Effects.Where(s => s.Category == 1 && DefenseRules.IsDefensive(s) && !AbilityRateCatalog.IsEmitter(s.Id))
            .GroupBy(s => (Group(s.Id), LegacyName: s.Id == 0 ? s.Name : ""));
        foreach (var group in groups)
        {
            var status = group.FirstOrDefault(s => s.ReductionPhysical != null && s.ReductionMagical != null) ?? group.First();
            var name = StatusText.Name(status);
            var p = AdditiveRates.Percent(status, 1);
            var m = AdditiveRates.Percent(status, 5);
            if (group.Skip(1).Any())
            {
                var values = group.Select(s => (AdditiveRates.Percent(s, 1), AdditiveRates.Percent(s, 5)))
                    .Where(v => v.Item1.HasValue && v.Item2.HasValue).Distinct().ToList();
                if (values.Count > 1)
                {
                    complete = false;
                    p = values.Min(v => v.Item1);
                    m = values.Min(v => v.Item2);
                    details.Add($"{name}など同時付与不可の効果が異なる率で重複。最小値を1回だけ加算");
                }
                else details.Add($"{name}の重複または同時付与不可の効果を1回だけ加算");
            }
            if (!p.HasValue && !m.HasValue && status.CandidateMin is { } lower && status.CandidateMax is { } higher)
            {
                physical += lower;
                magical += lower;
                conditional += higher - lower;
                details.Add($"{name} {lower:0.##}～{higher:0.##}%（付与元未確認）");
                continue;
            }
            if (p.HasValue && m.HasValue)
            {
                physical += p.Value;
                magical += m.Value;
                if (status.Id == 1174 && status.InterventionBoost == null && status.ReductionActionId == 7382 &&
                    ReductionDescription.InterventionBonus(status.ActionTips) is { } bonus)
                {
                    conditional += bonus;
                    details.Add($"付与時の強化が不明。インターベンションは最大＋{bonus:0.##}%");
                }
                var label = p == m ? $"{p:0.##}%" : $"物理{p:0.##}%／魔法{m:0.##}%";
                details.Add($"{name} {label}" + (DefenseRules.IsBarrier(status) ? "（バリア合計へ計上）" : "") +
                    (string.IsNullOrEmpty(status.ReductionSource) ? "" : $" [{status.ReductionSource}]"));
            }
            else { complete = false; details.Add($"{name} {status.ReductionSource ?? "軽減率不明"}（加算対象外）"); }
        }
        var knownType = AttackKind.Physical(type) || AttackKind.Magical(type);
        var total = AttackKind.Physical(type) ? physical : AttackKind.Magical(type) ? magical : Math.Min(physical, magical);
        var upper = knownType ? total : Math.Max(physical, magical);
        decimal? extra = null;
        if (physical != magical && row.Hit is { Parts.Count: > 1, Damage: > 0 } hit &&
            hit.Parts.All(part => part.Amount >= 0) && hit.Parts.Sum(part => (decimal)part.Amount) == hit.Damage.Value)
        {
            decimal physicalDamage = 0, magicalDamage = 0;
            foreach (var part in hit.Parts)
            {
                var kind = (byte)(part.TypeAndElement & 15);
                if (AttackKind.Physical(kind)) physicalDamage += part.Amount;
                if (AttackKind.Magical(kind)) magicalDamage += part.Amount;
            }
            // Average only for display. Preserve the exact weighted sum for the
            // final ceiling even when the displayed percentage is recurring.
            var unknownDamage = hit.Damage.Value - physicalDamage - magicalDamage;
            var weighted = physicalDamage * physical + magicalDamage * magical;
            var minimum = weighted + unknownDamage * Math.Min(physical, magical);
            total = minimum / hit.Damage.Value;
            upper = (weighted + unknownDamage * Math.Max(physical, magical)) / hit.Damage.Value;
            extra = minimum / 100m;
            details.Add($"内訳で加重平均。物理 {physicalDamage:N0} × {physical:0.##}%、魔法 {magicalDamage:N0} × {magical:0.##}%" +
                (unknownDamage > 0 ? $"、種別不明 {unknownDamage:N0} × {Math.Min(physical, magical):0.##}～{Math.Max(physical, magical):0.##}%" : ""));
        }
        else if (upper != total)
            details.Add($"物理なら{physical:0.##}%、魔法なら{magical:0.##}%");
        upper += conditional;
        if (upper != total) details.Add("参考計算には小さい方を採用");
        return new(total, "味方の割合軽減だけを単純加算。" +
            (details.Count == 0 ? "対象バフなし" : string.Join(" / ", details)), complete && upper == total,
            upper != total && complete ? upper : null, extra);
    }
}
