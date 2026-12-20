using System.Reflection;

namespace AutoMakeTimeline;

// devLibra 1.0.0.4+ numbers the _PartyList slots from 1. This is not the
// index into Dalamud's party list and it can change after the party is sorted.
internal readonly record struct PartyVitals(uint EntityId, int Hp, int MaxHp, int ShieldPercentage);

internal sealed class BarrierCompatibility
{
    internal static readonly Version Minimum = new(1, 0, 0, 4);
    private readonly MethodInfo getter;
    private readonly PropertyInfo index, hp, maximum, percent, amount;
    private readonly PropertyInfo? source;
    private readonly string label;

    private BarrierCompatibility(MethodInfo getter, Type row, Version version)
    {
        this.getter = getter;
        label = $"devLibra v{version} / Barrier HP";
        PropertyInfo Integer(string name) => row.GetProperty(name) is { CanRead: true } p &&
            p.PropertyType == typeof(int) && p.GetIndexParameters().Length == 0
            ? p : throw new MissingMemberException(row.FullName, name);
        index = Integer("PartyIndex");
        hp = Integer("CurrentHp");
        maximum = Integer("MaxHp");
        percent = Integer("ShieldPercentage");
        amount = Integer("BarrierHp");
        source = row.GetProperty("CalculationSource");
    }

    // The caller supplies only an assembly already loaded and identified by
    // Dalamud. No DLL is opened, loaded or installed by the plugin.
    internal static BarrierCompatibility? Bind(Assembly assembly, Version version)
    {
        if (version < Minimum || assembly.GetName().Name != "devLibra") return null;
        var plugin = assembly.GetType("devLibra.Plugin");
        var method = plugin?.GetMethod("GetBarrierHpDebugInfo", BindingFlags.Static | BindingFlags.NonPublic |
            BindingFlags.Public, null, Type.EmptyTypes, null);
        if (method == null) return null;
        var type = method.ReturnType;
        var row = type.IsArray ? type.GetElementType() : type.IsGenericType && type.GetGenericArguments().Length == 1
            ? type.GetGenericArguments()[0] : null;
        if (row == null || !typeof(System.Collections.IEnumerable).IsAssignableFrom(type)) return null;
        try { return new(method, row, version); }
        catch (MissingMemberException) { return null; }
    }

    internal System.Collections.IEnumerable? Snapshot() => getter.Invoke(null, null) as System.Collections.IEnumerable;

    internal BarrierReading Read(System.Collections.IEnumerable? rows, BarrierPartyFrame frame, uint entity,
        uint? maxHp, long now, bool replay)
    {
        var slot = frame.Find(entity, maxHp, now, replay);
        if (slot == 0 || rows == null) return new(null, label + " / 対象のパーティリスト更新待ち");
        object? match = null;
        foreach (var row in rows)
        {
            if (row == null || (int)index.GetValue(row)! != slot) continue;
            if (match != null) return new(null, label + " / 表示位置が重複しています");
            match = row;
        }
        if (match == null) return new(null, label + " / 対象データなし");
        var value = frame.Member(slot);
        var barrier = (int)amount.GetValue(match)!;
        if ((int)hp.GetValue(match)! != value.Hp || (int)maximum.GetValue(match)! != value.MaxHp ||
            (int)percent.GetValue(match)! != value.ShieldPercentage || barrier < 0)
            return new(null, label + " / パーティリストとの照合待ち");
        var reason = source?.GetValue(match) as string;
        return new(barrier, string.IsNullOrWhiteSpace(reason) ? label : label + " / " + reason,
            (uint)value.Hp, (uint)value.MaxHp);
    }
}

// This timestamp is the observed game UI update, not the time of a later read.
// Never make an old row look fresh by polling GetBarrierHpDebugInfo().
internal sealed class BarrierPartyFrame
{
    private readonly PartyVitals[] members = new PartyVitals[8];
    private long? updated;
    private bool isReplay;
    internal void Clear() => updated = null;
    internal bool Fresh(long now, bool replay) => isReplay == replay && updated is { } at && now - at is >= 0 and <= 500;
    internal void Set(ReadOnlySpan<PartyVitals> slots, long now, bool replay)
    {
        Clear();
        if (slots.Length != members.Length) return;
        slots.CopyTo(members);
        isReplay = replay;
        updated = now;
    }
    internal PartyVitals Member(int slot) => members[slot - 1];

    internal int Find(uint entity, uint? maxHp, long now, bool replay)
    {
        if (!Fresh(now, replay) || entity is 0 or 0xE0000000) return 0;
        var slot = 0;
        for (var i = 0; i < members.Length; ++i)
        {
            var v = members[i];
            if (v.EntityId != entity) continue;
            if (slot != 0 || v.MaxHp <= 0 || v.Hp < 0 || v.Hp > v.MaxHp ||
                v.ShieldPercentage is < 0 or > 200 || maxHp.HasValue && v.MaxHp != maxHp) return 0;
            slot = i + 1;
        }
        return slot;
    }
}
