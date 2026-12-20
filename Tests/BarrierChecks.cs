using AutoMakeTimeline;
using System.Collections;
using System.Reflection;
using System.Runtime.Loader;

internal static class BarrierChecks
{
    internal static void Run(Action<bool, string> check, string[] args)
    {
        var frame = new BarrierPartyFrame();
        PartyVitals[] slots = new PartyVitals[8];
        slots[0] = new(101, 5000, 10000, 12);
        slots[7] = new(102, 5000, 10000, 12);
        frame.Set(slots, 1000, false);
        check(frame.Find(101, 10000, 1000, false) == 1 && frame.Find(102, 10000, 1000, false) == 8,
            "One-based party positions identify members with identical HP and shield percentage");
        check(frame.Find(103, 10000, 1000, false) == 0 && frame.Find(0, null, 1000, false) == 0 &&
            frame.Find(0xE0000000, null, 1000, false) == 0, "Unknown and invalid party identities rejected");
        check(frame.Find(101, 10000, 1500, false) == 1 && frame.Find(101, 10000, 1501, false) == 0 &&
            frame.Find(101, 10000, 999, false) == 0, "Party frame retains original 500ms freshness window");
        check(frame.Find(101, 9999, 1000, false) == 0 && frame.Find(101, 10000, 1000, true) == 0,
            "Mismatching HP capacity and replay mode rejected");
        (slots[0], slots[7]) = (slots[7], slots[0]);
        frame.Set(slots, 1500, true);
        check(frame.Find(101, null, 1501, true) == 8 && frame.Find(101, null, 1501, false) == 0,
            "Reordered replay party remaps actors and discards live slots");
        slots[3] = slots[0];
        frame.Set(slots, 1600, true);
        check(frame.Find(102, null, 1601, true) == 0, "Ambiguous repeated entity is ignored during party swaps");
        slots[3] = new(103, 101, 100, 3);
        slots[6] = new(104, 80, 100, 255);
        frame.Set(slots, 1700, false);
        check(frame.Find(103, null, 1700, false) == 0 && frame.Find(104, null, 1700, false) == 0, "Invalid party readings rejected");
        frame.Clear();
        check(frame.Find(101, null, 1701, false) == 0, "Party close or replay seek clears last sample");
        check(BarrierCompatibility.Minimum == new Version(1,0,0,4) &&
            BarrierCompatibility.Bind(typeof(BarrierChecks).Assembly, new Version(1,0,1,3)) == null,
            "Only the devLibra assembly is a candidate for direct reading");

        // Optional offline integration check with local, trusted devLibra builds.
        // This test-only loader is never included in AutoMakeTimeline.dll.
        if (args.Length == 0) return;
        if (args[0] != "--devlibra" || args.Length < 3) throw new ArgumentException("--devlibra <Dalamud directory> <DLL> [...]");
        foreach (var file in args.Skip(2))
        {
            var context = new AssemblyLoadContext("Barrier compatibility test", isCollectible: true);
            try
            {
                context.Resolving += (ctx, name) =>
                {
                    var path = Path.Combine(args[1], name.Name + ".dll");
                    return File.Exists(path) ? ctx.LoadFromAssemblyPath(Path.GetFullPath(path)) : null;
                };
                VerifyBinary(context.LoadFromAssemblyPath(Path.GetFullPath(file)), check);
            }
            finally { context.Unload(); }
        }
    }

    private static void VerifyBinary(Assembly assembly, Action<bool, string> check)
    {
        var version = assembly.GetName().Version!;
        void Verify(bool ok, string label) => check(ok, $"devLibra {version} / {label}");
        Verify(BarrierCompatibility.Bind(assembly, new Version(1,0,0,3)) == null, "lower version excluded");
        Verify(BarrierCompatibility.Bind(assembly, new Version(1,0,9,0)) != null, "compatible future version has no upper cutoff");
        var reader = BarrierCompatibility.Bind(assembly, version) ?? throw new MissingMethodException(version.ToString());
        Verify(reader.Snapshot() is IEnumerable empty && !empty.Cast<object>().Any(), "uninitialized getter returns no data");
        var row = assembly.GetType("devLibra.BarrierHpDebugInfo", true)!;
        object Entry(int slot, int barrier, int current = 5000, int max = 10000, int shield = 12) =>
            Activator.CreateInstance(row, slot, current, max, shield, 0, barrier, current + barrier, "observed", 0, 0, 0)!;
        var frame = new BarrierPartyFrame();
        PartyVitals[] slots = new PartyVitals[8];
        slots[0] = new(101, 5000, 10000, 12);
        slots[7] = new(102, 5000, 10000, 12);
        frame.Set(slots, 1000, false);
        BarrierReading Read(params object[] entries) => reader.Read(entries, frame, 102, 10000, 1010, false);
        // Populate a private test load context without starting the game or
        // invoking either plugin constructor. Exercise the actual static getter.
        var plugin = assembly.GetType("devLibra.Plugin", true)!;
        var display = assembly.GetType("devLibra.PartyListBarrierHpDisplay", true)!;
        const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
        var instance = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(plugin);
        var state = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(display);
        var debug = display.GetField("debugInfo", fields)!;
        var list = (IList)Activator.CreateInstance(debug.FieldType)!;
        list.Add(Entry(8, 1234));
        list.Add(Entry(1, 1250));
        debug.SetValue(state, list);
        plugin.GetField("partyListBarrierHpDisplay", fields)!.SetValue(instance, state);
        var singleton = plugin.GetField("instance", BindingFlags.NonPublic | BindingFlags.Static)!;
        BarrierReading value;
        try
        {
            singleton.SetValue(null, instance);
            var snapshot = reader.Snapshot();
            value = reader.Read(snapshot, frame, 102, 10000, 1010, false);
            Verify(reader.Read(snapshot, frame, 101, 10000, 1010, false).Amount == 1250,
                "real getter preserves distinct first and eighth party rows");
            (slots[0], slots[7]) = (slots[7], slots[0]);
            frame.Set(slots, 1010, true);
            Verify(reader.Read(snapshot, frame, 102, 10000, 1010, true).Amount == 1250 &&
                reader.Read(snapshot, frame, 102, 10000, 1010, false).Amount == null,
                "matching displayed replay slot used after party reorder");
            (slots[0], slots[7]) = (slots[7], slots[0]);
            frame.Set(slots, 1010, false);
        }
        finally { singleton.SetValue(null, null); }
        Verify(value is { Amount: 1234, CurrentHp: 5000, MaxHp: 10000 } && value.Source.Contains("observed"),
            "BarrierHp is distinct from DisplayHp and rounded shield percentage");
        Verify(Read(Entry(8, 0, shield: 0)).Amount == null && Read(Entry(8, 1000, current: 4900)).Amount == null &&
            Read(Entry(8, 1000, max: 11000)).Amount == null, "snapshot and native party values must agree");
        Verify(Read(Entry(1, 2000)).Amount == null && Read(Entry(8, -1)).Amount == null &&
            Read(Entry(8, 1300), Entry(8, 1200)).Amount == null, "missing, negative and duplicate slots rejected");
        slots[7] = slots[7] with { ShieldPercentage = 0 };
        frame.Set(slots, 1010, false);
        Verify(Read(Entry(8, 0, shield: 0)).Amount == 0, "measured zero preserved");
        var hit = new Hit("PLD", 10000, "", 102, [new(1191, "ランパート", 1, 1,
            ReductionPhysical: 20, ReductionMagical: 20)], BarrierTotal: value.Amount, BarrierSource: value.Source);
        foreach (var origin in new[] { "ActionEffect", "ActorControlDoT" })
        {
            var line = new TimelineRow(1, 2, "敵", "攻撃", hit, Origin: origin);
            var csv = Csv.Line(line);
            Verify(DamageEstimate.For(line) is { Value: 13234, Partial: false } &&
                csv.Contains("\"1234\"") && csv.Contains($"devLibra v{version}"), origin + " estimate and CSV");
        }
    }
}
