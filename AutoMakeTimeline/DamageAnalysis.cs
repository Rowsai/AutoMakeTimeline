namespace AutoMakeTimeline;

public static class TimelineOrder
{
    public static List<TimelineRow> Sort(IEnumerable<TimelineRow> rows) => rows.OrderBy(r => r.No)
        .ThenByDescending(r => r.Hit.Damage).ToList(); // LINQ keeps equal-damage targets stable.
}

public static class DefenseRules
{
    public static bool IsBarrier(StatusInfo s) => s.Barrier || DefenseStatusIds.Barriers.Contains(s.Id);
    public static bool IsDefensive(StatusInfo s) => s.Defensive || IsBarrier(s) || DefenseStatusIds.Defensive.Contains(s.Id) || AbilityRateCatalog.IsMitigationStatus(s.Id);
    public static bool AltersDamage(StatusInfo s) => s.AltersDamage || DefenseStatusIds.DamageModifiers.Contains(s.Id);
    public static StatusInfo Describe(uint id, string name, uint icon, byte category, bool company, string description) =>
        new(id, name, icon, category, company,
            DefenseStatusIds.Defensive.Contains(id) || ReductionDescription.Parse(description) != null,
            DefenseStatusIds.Barriers.Contains(id) || description.Contains("一定量のダメージを軽減") || description.Contains("一定量のダメージを防ぐバリア"),
            DefenseStatusIds.DamageModifiers.Contains(id) || description.Contains("ダメージ") &&
            (description.Contains("軽減") || description.Contains("低下") || description.Contains("増加") || description.Contains("上昇") || description.Contains("無効")), Description: description);
    public static string StatusLabel(StatusInfo s, Hit? hit = null)
    {
        return StatusText.Name(s);
    }
    public static string EnemyText(TimelineRow r, bool debuff) => r.EnemyEffects == null ? "取得不可" :
        string.Join(",", r.EnemyEffects.Where(EnemyStatusRules.Include).Where(s => debuff ? s.Category == 2 : s.Category != 2).Select(s => StatusLabel(s)));
}

public sealed record DamageEstimate(long? Value, string Reason, bool Partial = false)
{
    public string Display => Value is { } v ? (Partial ? "参考 " : "") + $"{v:N0}" : "—";
    public static long Calculate(long damage, decimal percent, long barrier)
    {
        if (damage < 0 || percent < 0 || barrier < 0) throw new ArgumentOutOfRangeException(nameof(damage));
        return checked((long)decimal.Ceiling(damage * (1m + percent / 100m) + barrier));
    }
    public static DamageEstimate For(TimelineRow row)
    {
        if (row.Hit.Damage is not { } damage) return new(null, "ダメージなし");
        var mitigation = MitigationSummary.For(row);
        var percent = mitigation.Percent ?? 0;
        var barrier = row.Hit.BarrierTotal ?? row.Hit.BarrierEstimate;
        var notes = new List<string>();
        if (mitigation.Percent == null) notes.Add("バフ情報なし。軽減分を除外");
        else if (!mitigation.Complete) notes.Add(mitigation.UpperBound.HasValue ?
            $"軽減 {mitigation.Display} の下限を使用" : "判明した軽減分のみ");
        if (row.Hit.BarrierTotal == null)
            notes.Add(barrier.HasValue ? $"最大HP × シールド表示 {row.Hit.ShieldPercent}% でバリアを概算" : "バリア量不明のため除外");
        var value = mitigation.ExtraDamage is { } extra
            ? checked((long)decimal.Ceiling(damage + extra + (barrier ?? 0))) : Calculate(damage, percent, barrier ?? 0);
        var formula = $"{damage:N0}" + (mitigation.ExtraDamage.HasValue ? $" + {mitigation.ExtraDamage:0.####}（属性別）" :
            mitigation.Percent.HasValue ? $" × (1 + {percent:0.##} / 100)" : "") +
                      (barrier.HasValue ? $" + {barrier:N0}" : "") + $" ＝ {value:N0}（切り上げ）";
        return new(value, formula + (notes.Count > 0 ? "　参考値　" + string.Join("、", notes) : ""), notes.Count > 0);
    }
}

public sealed record HpResult(uint Sequence, uint Target, uint Hp, byte? Shield, long Tick);
public static class HpPackets
{
    public static List<HpResult> Read(ReadOnlySpan<byte> packet, bool basic, long tick)
    {
        var result = new List<HpResult>();
        if (packet.Length < 4) return result;
        int count = packet[0], stride = basic ? 0x10 : 0x58;
        if (count > (basic ? 64 : 16) || packet.Length < 4 + count * stride) return result;
        for (var i = 0; i < count; i++)
        {
            var entry = packet.Slice(4 + i * stride, stride);
            result.Add(new(System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(entry),
                System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]),
                System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]), basic ? null : entry[20], tick));
        }
        return result;
    }
}
public static class HpCorrelation
{
    // A replay can reuse the same action sequence. Apply only to the newest
    // matching target. A repeated notification still consumes the match.
    public static bool Update(Encounter encounter, HpResult result, long frequency)
    {
        for (var i = encounter.Rows.Count - 1; i >= 0; --i)
        {
            var row = encounter.Rows[i];
            var updated = Apply(row, result, frequency);
            if (ReferenceEquals(row, updated)) continue;
            encounter.Rows[i] = updated;
            return true;
        }
        return false;
    }

    public static TimelineRow Apply(TimelineRow row, HpResult result, long frequency) =>
        row.Origin == "ActionEffect" && row.Sequence != 0 && row.Sequence == result.Sequence &&
        row.Hit.TargetId == result.Target && row.Hit.Damage.HasValue && row.Hit.CaptureTick > 0 && result.Tick >= row.Hit.CaptureTick &&
        result.Tick - row.Hit.CaptureTick <= frequency * 15 ?
            row with { Hit = row.Hit with { RemainingHp = result.Hp, ShieldAfter = result.Shield ?? row.Hit.ShieldAfter } } : row;
}
