using AutoMakeTimeline;

internal static class RateChecks
{
    public static void Run(Action<bool, string> check)
    {
        check(ActionTipContext.AtLevel100("<if([gnum72>=94],<if([gnum68==1],回復効果アップ,)>,)>", uint.MaxValue)
            .Contains("[1==1]"), "Role actions include Lv100 traits when no individual job is assigned");
        check(!ActionTipContext.CanUseNative("被ダメージを15％軽減する。", "被ダメージを％軽減する。"),
            "An incomplete native percentage cannot erase a fully evaluated Tip");
        check(!ActionTipContext.CanUseNative("被ダメージを10％軽減する。\n堅守効果：被ダメージを10％軽減する。", "被ダメージを10％軽減する。"),
            "An incomplete native Tip cannot erase a child mitigation section");
        var catalog = new AbilityRateCatalog([
            new(25868, "疾風怒濤の計", "疾風の計効果：移動速度を上昇させる。\n怒涛の計効果：被ダメージを10％軽減させる。"),
            new(24303, "タウロコレ", "対象のＨＰを回復する。\n追加効果：対象の被ダメージを10％軽減させる。\n追加効果：ＭＰを7％分回復する。"),
            new(24310, "ホーリズム", "追加効果：バリアを張る。\n回復量の100％分のダメージを軽減する。\n追加効果：パーティメンバーの被ダメージを10％軽減させる。"),
            new(7498, "心眼", "効果時間中に受ける1回の攻撃のダメージを10％軽減する。"),
            new(36962, "天眼通", "受ける1回の攻撃のダメージを10％軽減する。\n追加効果：「天眼通：生」に変化する。\n天眼通：生効果：自身の被ダメージを12％軽減する。"),
            new(7382, "インターベンション", "対象の被ダメージを10％軽減する。\n追加効果：自身にランパートまたはエクストリームガードが付与されている場合は効果量が10％上昇する。\n追加効果：「ナイトの堅守」を付与する。\nナイトの堅守効果：対象の被ダメージを10％軽減する。"),
            new(25746, "ホーリーシェルトロン", "自身の被ダメージを15％軽減する。\nナイトの堅守効果：対象の被ダメージを15％軽減する。"),
            new(16464, "原初の猛り", "原初の猛り効果：自身のＨＰを回復する。\n原初の猛り［被］効果：回復量の100％分のＨＰを回復する。\nさらに、被ダメージを10％軽減する。\n原初の血潮効果：対象の被ダメージを10％軽減する。"),
            new(16889, "タクティシャン", "パーティメンバーの被ダメージを15％軽減する。"),
            new(188, "野戦治療の陣", "パーティメンバーの被ダメージを10％軽減し、かつＨＰを継続回復する。"),
            new(16536, "テンパランス", "回復魔法の回復量を20％上昇させ、被ダメージを10％軽減する。"),
            new(199, "ラストバスティオン", "一定時間、パーティメンバーの被ダメージを80％軽減させる。"),
            new(4241, "ダークフォース", ""),
            new(50000, "代替アクション", "")
        ], new Dictionary<uint, string>());
        StatusInfo Buff(uint id, string name, uint source = 3) => new(id, name, 1, 1, SourceId: source);
        MitigationSummary Sum(byte type, params StatusInfo[] effects) =>
            MitigationSummary.For(new(1, 0, "敵", "攻撃", new("DRK", 100, "", Effects: [.. effects], DamageType: type)));
        var expedient = catalog.Resolve(Buff(2711, "怒濤の計"), 25868);
        check(expedient.ReductionPhysical == 10 && expedient.Name == "怒濤の計", "Expedient alt kanji resolves without renaming status");
        check(catalog.Resolve(Buff(2619, "タウロコレ")).ReductionMagical == 10, "Taurochole additional mitigation parsed separately from MP recovery");
        check(catalog.Resolve(Buff(3003, "ホーリズム")).ReductionPhysical == 10, "Holos additional mitigation ignores shield coefficient");
        check(catalog.Resolve(Buff(3365, "ホーリズム［バリア］"), 24310).ReductionPhysical == 0, "Holos separate shield cannot double reduction");
        check(catalog.Resolve(Buff(1232, "心眼")).ReductionPhysical == 10, "One-hit damage clause is recognized");
        check(catalog.Resolve(Buff(3853, "天眼通")).ReductionPhysical == 10 &&
            catalog.Resolve(Buff(3854, "天眼通：生")).ReductionMagical == 12, "Nested effect label with colon is isolated from its parent");
        var nascent = catalog.Resolve(Buff(1858, "原初の猛り［被］"));
        check(nascent.ReductionPhysical == 10 && Sum(1, nascent).Percent == 10, "Nascent Flash recipient included even if not in static defense list");
        check(catalog.Resolve(Buff(1951, "タクティシャン"), 50000).ReductionPhysical == 15, "Empty helper action falls back to canonical player Tips");
        check(catalog.Resolve(Buff(864, "ダークフォース"), 4241) is { ReductionPhysical: 80, ReductionMagical: 80, ReductionActionId: 4241 },
            "Tank LB3 borrows shared action text without losing the actual source action");
        var soil = catalog.Resolve(Buff(299, "野戦治療の陣：効果"));
        var temperance = catalog.Resolve(Buff(1873, "テンパランス：効果"));
        check(Sum(5, soil, Buff(1944, "野戦治療の陣"), temperance, Buff(1872, "テンパランス")).Percent == 20,
            "Emitter and recipient statuses do not duplicate Sacred Soil or Temperance");
        check(Sum(1, Buff(1175, "パッセージ・オブ・アームズ")).Percent == 0, "Passage caster block is not a recipient percentage");
        check(Sum(1, soil, soil with { SourceId = 9 }, expedient).Percent == 20, "Duplicate status does not stack on refresh");
        var tactician = catalog.Resolve(Buff(1951, "タクティシャン"));
        check(Sum(1, tactician, tactician with { Id = 1934, Name = "トルバドゥール" }).Percent == 15, "Mutually exclusive ranged buffs count once");
        check(Sum(0, soil, Buff(1894, "ダークミッショナリー") with { ReductionPhysical = 5, ReductionMagical = 10 })
            is { Percent: 15, Complete: false, UpperBound: 20 }, "Unknown attack type retains both physical and magical alternatives");
        var knight = Buff(2675, "ナイトの堅守");
        check(catalog.ResolveForHit(knight, 3).ReductionPhysical == 15 &&
            catalog.ResolveForHit(knight, 4).ReductionPhysical == 10, "PLD child source and target distinguish self and ally in replay");
        check(catalog.ResolveForHit(knight with { SourceId = 0xE0000000 }, 4).ReductionPhysical == null, "Missing caster cannot choose PLD source");
        check(Sum(1, catalog.ResolveForHit(knight with { SourceId = 0 }, 4), soil) is { Percent: 20, UpperBound: 25, Complete: false },
            "Unknown source of Knight's Resolve retains both candidate rates and other known buffs");
        check(catalog.ResolveForHit(knight, 4, 7382, true).ReductionPhysical == 10, "Intervention boost does not increase its child rate");
        var intervention = Buff(1174, "インターベンション");
        check(catalog.ResolveForHit(intervention, 4, 7382, true).ReductionPhysical == 20 &&
            catalog.ResolveForHit(intervention, 4, 7382, false).ReductionPhysical == 10, "Intervention conditional bonus follows observed source status");
        check(Sum(1, catalog.ResolveForHit(intervention, 4, 7382)) is { Complete: false, Percent: 10, UpperBound: 20 } &&
            Sum(1, catalog.ResolveForHit(intervention, 4, 7382, true)) is { Complete: true, Percent: 20 },
            "Unknown Intervention condition yields bounded estimate and known boost is counted once");
        var mixed = new TimelineRow(1, 0, "敵", "複合", new("DRK", 60, "",
            Effects: [Buff(1894, "ダークミッショナリー") with { ReductionPhysical = 5, ReductionMagical = 10 }],
            Parts: [new(3, 40, 0, 0x71, 0), new(3, 20, 0, 0x75, 0)]));
        check(MitigationSummary.For(mixed) is { Complete: true, ExtraDamage: 4 } mixedRates && mixedRates.Percent == 400m / 60,
            "Mixed physical/magical packet preserves exact extra damage despite a recurring percentage");
        check(MitigationSummary.For(mixed with { Hit = mixed.Hit with { Parts = [new(3, 40, 0, 5, 0), new(3, 20, 0, 0, 0)] } })
            is { Complete: false, ExtraDamage: 5, UpperBound: 10 }, "Unknown component uses a bounded subtotal");
        var applications = new BuffApplicationTracker();
        applications.Observe(4, 1174, 3, 7382, 100, true);
        check(applications.InterventionBoost(4, 1174, 3, 8000) == true &&
            applications.InterventionBoost(4, 1174, 2, 8000) == null &&
            applications.InterventionBoost(4, 1174, 3, 9100) == null, "Intervention caster state scoped to grant and lifetime");
        check(new uint[] { 1193, 1195, 1203, 860 }.All(id => EnemyStatusRules.Include(new(id, "", 1, 2))),
            "Enemy outgoing modifiers include Reprisal, Feint, Addle and Dismantle without descriptions");
        check(!EnemyStatusRules.Include(new(2185, "牽制", 1, 2, Description: "受けるダメージが増加する状態。")),
            "Same-named vulnerability is not the outgoing Feint debuff");
        check(EnemyStatusRules.Include(new(61000, "新規弱体", 1, 2, Description: "与ダメージが低下する。")) &&
            !EnemyStatusRules.Include(new(61001, "新規弱体", 1, 2, Description: "受けるダメージが増加する。")),
            "Fresh enemy debuffs match outgoing damage only");
        check(EnemyStatusRules.Include(new(61001, "敵の強化", 1, 1)) &&
            !EnemyStatusRules.Include(new(2586, "デスデザイン", 1, 2)) &&
            !EnemyStatusRules.Include(new(18, "毒", 1, 2)), "Enemy buffs retained and previous DoT/death design exclusions kept");
    }
}
