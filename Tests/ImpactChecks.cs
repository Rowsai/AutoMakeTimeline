using AutoMakeTimeline;

internal static class ImpactChecks
{
    public static void Run(Action<bool, string> check)
    {
        var catalog = new StatusCatalog([
            new(40000, "_rsv_40000", 1, 2, Description: "_rsv_40000_2"),
            new(40001, "攻撃力アップ", 2, 1),
            new(48, "食事", 3, 1), new(360, "カンパニー", 4, 1, true)]);
        var slot = catalog.ForSlot(40000, 101, "敵A", 2.5f, 2, 3)! with { Name = "裂傷", Description = "継続ダメージを受ける。" };
        var other = slot with { SourceId = 102, SourceName = "敵B" };
        var buff = catalog.ForSlot(40001, 99, "BRD", 20, 400, 0)!;
        var hit = catalog.Normalize(new("PLD", 200, "", 11, [slot, other, buff], 150, 5000, 10));
        var dot = new TimelineRow(1, 0, "合算DoT", "継続ダメージ", hit, Origin: "ActorControlDoT");
        check(hit.Effects![0] is { Name: "裂傷", Stacks: 2, SecondsLeft: 2.5f, SourceId: 101 } &&
            hit.Effects[1].SourceId == 102 && hit.Effects[2].Stacks == null, "Resolved names and separate source slots survive migration");
        check(catalog.ForSlot(360, 1, "", 5, 0, 0) == null && catalog.ForSlot(48, 1, "", 5, 0, 0) == null,
            "New snapshot path retains company and meal exclusions");
        check(hit.Buffs == "攻撃力アップ" && MitigationSummary.For(dot).Percent == 0, "Show all buffs without treating offensive boosts as mitigation");
        check(CombatDetails.Breakdown(dot).Contains("敵A") && CombatDetails.Breakdown(dot).Contains("敵B") &&
            CombatDetails.SourceForDot(0, [slot]) == 0, "Combined DoT retains candidates without invented attribution");
        check(CombatDetails.SourceForDot(40000, [slot, other]) == 0 && CombatDetails.SourceForDot(40000, [slot]) == 101,
            "Named DoT may use a single unambiguous status source only");
        check(HpReading.For(hit) is { Estimated: true, Value: 0 } && !hit.Fatal, "Estimated zero is not a confirmed fatal hit");
        check(HpReading.For(hit with { RemainingHp = 1 }) is { Estimated: false, Value: 1 }, "Survival confirmed by HP overrides estimate");
        check(HpReading.For(hit with { Damage = 0 }) is { Estimated: true, Value: 150 }, "No HP packet required for zero damage fallback");
        check(HpReading.For(hit with { HpBefore = null }).Value == null, "Missing HP evidence is never reported as zero");
        check(DamageEstimate.For(dot) is { Value: 700, Partial: true } && hit.BarrierTotal == null, "DoT estimate uses shield percentage without claiming IPC data");
        check(DamageEstimate.For(dot with { Hit = hit with { Effects = null, ShieldPercent = null } }) is { Value: 200, Partial: true },
            "Known-only estimate remains labelled with missing inputs");
        check(DamageEstimate.For(dot with { Hit = hit with { Damage = null } }).Value == null, "Damage-less actions have no estimate");
        check(CombatDetails.CommonDotCandidate([slot, other]) == 0 &&
            CombatDetails.CommonDotCandidate([slot, slot with { Id = 18 }]) == 101 &&
            CombatDetails.CommonDotCandidate([slot, other with { SourceId = 0 }]) == 0,
            "Only a unique observed DoT caster may supply candidate enemy effects");
        check(CombatDetails.RefreshDotName(dot with { ActionId = slot.Id }).Action == "裂傷（継続ダメージ）" &&
            CombatDetails.RefreshDotName(dot) == dot, "Late status name corrects named DoT without relabelling aggregate");
        var known = new RecordedStatusText();
        known.Learn([dot]);
        var pending = slot with { Name = "_rsv_40000", Description = "_rsv_40000_2", SourceId = 105, Stacks = 1 };
        check(known.Fill(pending) is { Name: "裂傷", Description: "継続ダメージを受ける。", SourceId: 105, Stacks: 1 },
            "Consistent local history supplies names and Tips only");
        check(known.Fill(pending with { Icon = 900 }).Name == pending.Name &&
            known.Fill(pending with { Category = 1 }).Name == pending.Name &&
            known.Fill(pending with { Name = "新名称" }).Name == "新名称", "Different icon, category or known text blocks substitution");
        known.Learn([dot with { EnemyEffects = [slot with { Name = "別の効果" }] }]);
        check(known.Fill(pending) == pending, "Ambiguous records never supply a mistaken name");
        var sample = new BarrierSample(1, 11, 1234, 5000, 10, 500, "test", 1000);
        BarrierReading Read(BarrierSample s, long time = 1100) =>
            BarrierWire.Read(System.Text.Json.JsonSerializer.Serialize(s), 11, null, time);
        check(Read(sample, 1500) is { CurrentHp: 1234, MaxHp: 5000 } && Read(sample, 1501).CurrentHp == null,
            "Only fresh IPC HP samples can supplement missing party HP");
        check(Read(sample with { IsReplay = true }).CurrentHp == null && Read(sample with { EntityId = 99 }).CurrentHp == null &&
            Read(sample with { CurrentHp = 5001 }).CurrentHp == null && Read(sample with { CurrentHp = -1 }).CurrentHp == null,
            "Wrong mode, actor or invalid HP cannot be used as IPC HP evidence");
        var old = new TimelineRow(1, 0, "敵", "攻撃", hit with { CaptureTick = 100 }, Sequence: 12);
        var latest = old with { No = 2, Hit = hit with { CaptureTick = 220 } };
        var battle = new Encounter { Rows = [old, latest] };
        var result = new HpResult(12, 11, 50, 0, 225);
        check(HpCorrelation.Update(battle, result, 1000) && battle.Rows[0] == old && battle.Rows[1].Hit.RemainingHp == 50,
            "Reused action sequence updates only the latest matching row");
        check(HpCorrelation.Update(battle, result, 1000) && battle.Rows[0] == old &&
            !HpCorrelation.Update(battle, result with { Target = 12 }, 1000), "Duplicate HP match cannot spill into a previous encounter");
        check(EnemyStatusRules.Include(new(2115, "ＩＮＴ・ＭＮＤ低下", 1, 2)) &&
            EnemyStatusRules.Include(new(3642, "キャンディケーン", 1, 2)), "Enemy outgoing stat reductions are included");
        var csv = Csv.Line(dot);
        check(csv.Contains("DoT合算") && csv.Contains("2スタック") && csv.Contains("推定") && csv.Contains("参考") && !csv.Contains("_rsv_"),
            "CSV identifies DoT, provenance, estimates and resolved status details");
        var party = new HashSet<uint> { 10, 11 };
        var batch = new DamageBatch(party);
        batch.Add(10, 11, 7, 0, 0, 0);
        check(!batch.Entries.Any(), "Friendly action immunity does not create an enemy hit");
        batch.Add(100, 11, 5, 0, 0, 40, 0x71, 0x20);
        batch.Add(100, 11, 3, 0, 0, 20, 0x15, 0x40);
        var parts = batch.Entries.Single().Parts;
        var mixed = new TimelineRow(2, 1, "敵", "複合", hit with { Parts = parts, Damage = 60, BarrierTotal = 0,
            Effects = [new(1894, "ダークミッショナリー", 1, 1, ReductionPhysical: 5, ReductionMagical: 10)] });
        check(CombatDetails.Breakdown(mixed).Contains("ブロック") && CombatDetails.Breakdown(mixed).Contains("クリティカル") &&
            CombatDetails.Breakdown(mixed).Contains("ダイレクトヒット"), "Every direct component keeps its individual outcome");
        check(DamageEstimate.For(mixed).Value == 64, "Weighted mixed hit does not round the displayed rate before applying the formula");
        var child = new StatusInfo(2675, "ナイトの堅守", 1, 1);
        check(CombatDetails.Origin(child, [child, new(1174, "インターベンション", 1, 1)]) == 7382 &&
            CombatDetails.Origin(child, [child, new(2674, "ホーリーシェルトロン", 1, 1)]) == 25746, "Use coexisting parent when upgrading legacy party rows");
        check(CombatDetails.Origin(child, [child, new(1174, "インターベンション", 1, 1), new(2674, "ホーリーシェルトロン", 1, 1)]) == 0,
            "Do not arbitrarily pick one of two coexisting sources");
    }
}
