using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AutoMakeTimeline;

public static class StatusText
{
    public static bool Unresolved(string text) => text.Contains("_rsv_", StringComparison.OrdinalIgnoreCase);
    public static string Name(StatusInfo status) => Unresolved(status.Name) || string.IsNullOrWhiteSpace(status.Name)
        ? $"名称未取得（Status#{status.Id}）" : status.Name;
    public static string Effect(StatusInfo status) => string.IsNullOrWhiteSpace(status.Description) || Unresolved(status.Description)
        ? "効果説明未取得（ゲームからの配信待ち）" : status.Description;
}

public static class ActionTipContext
{
    public const int Level = 100;
    // ActionTransient uses gnum68 for action job and gnum72 for level. Substitute
    // in a private macro copy; never write the game's global text parameters.
    public static string AtLevel100(string macro, uint job)
    {
        // Role actions (e.g. Rampart) have no ClassJob but list the eligible
        // classes in equivalent nested trait gates. Bind to the first listed one.
        if (job == uint.MaxValue)
            uint.TryParse(Regex.Match(macro, @"\[gnum68==(\d+)\]").Groups[1].Value,
                NumberStyles.None, CultureInfo.InvariantCulture, out job);
        return Regex.Replace(macro, @"\bgnum(?:68|72)\b", m => m.Value == "gnum72"
            ? Level.ToString(CultureInfo.InvariantCulture) : job.ToString(CultureInfo.InvariantCulture));
    }

    public static bool CanUseNative(string fallback, string native)
    {
        if (string.IsNullOrWhiteSpace(native) || StatusText.Unresolved(native)) return false;
        if (!fallback.Contains("軽減")) return true;
        if (!native.Contains("軽減")) return false;
        // A partially expanded native tooltip may still contain 軽減 but omit
        // the number or an entire named child. Preserve a more complete sheet.
        const string clause = @"\d+(?:\.\d+)?\s*%\s*軽減";
        return Regex.Count(ReductionDescription.Clean(native), clause) >= Regex.Count(ReductionDescription.Clean(fallback), clause);
    }
}

public sealed record AbilityText(uint Id, string Name, string Description);
public sealed record DescriptionRate(decimal Physical, decimal Magical, string Evidence);

public static class ReductionDescription
{
    public static string Clean(string text) => text.Normalize(NormalizationForm.FormKC).Replace("**", "").Replace("\r", "");
    // Status#2711 and Action#25868 spell the same effect with different kanji.
    // Normalize only the lookup key. The original spelling remains visible in the UI.
    private static string Key(string name) => Clean(name).Trim().Replace("怒濤の計", "怒涛の計");
    public static string BaseName(string name) => Key(name).Replace(":効果", "").Replace("[被]", "");
    public static DescriptionRate? Parse(string text)
    {
        var physical = new HashSet<decimal>();
        var magical = new HashSet<decimal>();
        var evidence = new List<string>();
        foreach (var sentence in Regex.Split(Clean(text), "[。\n]"))
        {
            if (!sentence.Contains("軽減")) continue;
            var matches = Regex.Matches(sentence, @"(?<kind>被物理ダメージと被?魔法ダメージ|被魔法ダメージと被?物理ダメージ|(?:被|受ける(?:\d+回の攻撃の)?)(?:物理|魔法)?ダメージ)を\s*(?<n>\d+(?:\.\d+)?)\s*%");
            foreach (Match m in matches)
            {
                // Reject a percentage followed by a different effect such as damage increase.
                var suffix = sentence[(m.Index + m.Length)..];
                if (!suffix.Contains("軽減") || Regex.IsMatch(suffix.Split('、')[0], "上昇|増加|回復")) continue;
                if (!decimal.TryParse(m.Groups["n"].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n)
                    || n is < 0 or > 100) continue;
                var kind = m.Groups["kind"].Value;
                if (!kind.Contains("魔法") || kind.Contains("物理")) physical.Add(n);
                if (!kind.Contains("物理") || kind.Contains("魔法")) magical.Add(n);
                evidence.Add(m.Value + "軽減");
            }
        }
        if (physical.Count > 1 || magical.Count > 1 || physical.Count + magical.Count == 0) return null;
        return new(physical.SingleOrDefault(), magical.SingleOrDefault(), string.Join(" / ", evidence.Distinct()));
    }
    public static DescriptionRate? ForStatus(AbilityText action, string statusName)
    {
        var description = Key(action.Description);
        var status = BaseName(statusName);
        if (string.IsNullOrEmpty(status)) return null;
        var marker = Key(statusName) + "効果:";
        var index = description.IndexOf(marker, StringComparison.Ordinal);
        if (index < 0) { marker = status + "効果:"; index = description.IndexOf(marker, StringComparison.Ordinal); }
        if (index >= 0)
        {
            var section = description[(index + marker.Length)..];
            var end = Regex.Match(section, @"追加効果(?:\([^)]*\))?:|(?:^|[。\n])[^。\n]{1,45}効果:");
            if (end.Success) section = section[..end.Index];
            return Parse(section);
        }
        if (BaseName(action.Name) != status) return null;
        // Taurochole and Holos grant their own reduction as an unnamed additional
        // effect. Stop at a named child's section, not at the first 追加効果.
        var child = Regex.Match(description, @"(?:^|[。\n])(?!\s*追加効果)[^。\n]{1,45}効果:");
        return Parse(child.Success ? description[..child.Index] : description);
    }

    public static decimal? InterventionBonus(string description)
    {
        var bonus = Regex.Match(Clean(description), @"ランパート[^。\n]+場合は効果量が\s*(\d+(?:\.\d+)?)\s*%上昇");
        return bonus.Success && decimal.TryParse(bonus.Groups[1].Value, NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var rate) && rate is > 0 and <= 100 ? rate : null;
    }
}

public sealed class AbilityRateCatalog
{
    private readonly Dictionary<uint, AbilityText> actions;
    private readonly Func<uint, AbilityText?>? liveTips;
    private readonly Dictionary<uint, string> statusNames;
    private readonly Dictionary<string, List<AbilityText>> byEffect = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, StatusInfo> defaults = [];
    private readonly Dictionary<(uint Action, string Status), (string Text, DescriptionRate? Rate)> parsed = [];
    // Identity mappings only. No reduction percentage is hard-coded.
    private static readonly Dictionary<uint, uint> Canonical = new()
    {
        [71] = 10, [1191] = 7531, [1978] = 7531, [4168] = 7531, [299] = 188, [2638] = 188,
        [2177] = 16889, [1839] = 16160, [1894] = 16471, [1951] = 16889, [1873] = 16536,
        [2674] = 25746, [2678] = 25751, [2679] = 25751, [2683] = 25758,
        [2684] = 25758, [1174] = 7382, [317] = 16538,
        [1834] = 16148, [1858] = 16464, [1875] = 16551, [1934] = 7405, [1826] = 16012,
        [1232] = 7498, [3853] = 36962, [3854] = 36962, [2711] = 25868,
        [2619] = 24303, [3003] = 24310, [3985] = 16536, [1176] = 7385,
    };
    public static bool IsMitigationStatus(uint id) => Canonical.ContainsKey(id) || id == 2675;

    // A field/caster status describes an aura. Only its recipient status grants
    // the percentage to the character taking damage (including the caster).
    public static bool IsEmitter(uint id) => id is 298 or 1944 or 2637 or 1175 or 1872 or 2283 or 2639;
    public AbilityRateCatalog(IEnumerable<AbilityText> source, IDictionary<uint, string> names, Func<uint, AbilityText?>? liveTips = null)
    {
        this.liveTips = liveTips;
        actions = source.ToDictionary(a => a.Id); statusNames = new(names);
        foreach (var action in actions.Values)
        {
            Add(ReductionDescription.BaseName(action.Name), action);
            foreach (Match match in Regex.Matches(ReductionDescription.Clean(action.Description), @"(?:^|[。\n])\s*(?<name>[^:\n。]{1,35}(?::[^:\n。]{1,10})?)効果:"))
                Add(ReductionDescription.BaseName(match.Groups["name"].Value), action);
        }
    }
    private void Add(string name, AbilityText action)
    {
        if (!byEffect.TryGetValue(name, out var list)) byEffect[name] = list = [];
        if (!list.Any(a => a.Id == action.Id)) list.Add(action);
    }

    public StatusInfo ResolveForHit(StatusInfo status, uint targetId, uint observedAction = 0, bool? interventionBoost = null)
    {
        // Two PLD actions grant Knight's Resolve with different rates. A valid
        // source-target pair disambiguates an existing buff on replay entry.
        if (observedAction == 0 && targetId is not (0 or 0xE0000000) && status.SourceId is not (0 or 0xE0000000))
        {
            var self = status.SourceId == targetId;
            observedAction = status.Id switch
            {
                2675 => self ? 25746u : 7382u,
                2679 => self ? 25751u : 16464u,
                _ => 0
            };
        }
        interventionBoost ??= status.InterventionBoost;
        var resolved = Resolve(status, observedAction) with { InterventionBoost = interventionBoost };
        if (status.Id != 1174 || resolved.ReductionActionId != 7382 ||
            resolved.ReductionPhysical == null || resolved.ReductionMagical == null) return resolved;

        // The bonus belongs to Intervention itself, never to Knight's Resolve.
        // Test the caster's condition at application, not the recipient's at impact.
        var bonus = ReductionDescription.InterventionBonus(resolved.ActionTips);
        if (bonus == null || interventionBoost == false) return resolved;
        if (interventionBoost == null)
            return resolved with { ReductionSource = $"{resolved.ReductionSource}（付与時の強化条件が不明のため基本値）" };
        return resolved with
        {
            ReductionPhysical = resolved.ReductionPhysical + bonus,
            ReductionMagical = resolved.ReductionMagical + bonus,
            ReductionSource = $"{resolved.ReductionSource} ＋ 付与時強化 {bonus:0.##}%"
        };
    }

    public StatusInfo Resolve(StatusInfo status, uint observedAction = 0)
    {
        if (status.CandidateMin != null) status = status with { CandidateMin = null, CandidateMax = null };
        if (IsEmitter(status.Id))
            return status with { ReductionPhysical = 0, ReductionMagical = 0, ReductionSource = "範囲効果の発生側（受け手の効果のみ加算）" };
        if (liveTips == null && observedAction == 0 && defaults.TryGetValue(status.Id, out var cached)) return CopyRate(status, cached);
        var name = statusNames.GetValueOrDefault(status.Id, status.Name);
        if (StatusText.Unresolved(name) || string.IsNullOrWhiteSpace(name)) name = status.Name;
        var candidates = new List<(AbilityText Action, DescriptionRate Rate)>();
        var observed = observedAction == 0 ? null : GetAction(observedAction);
        if (observed != null && RateFor(observed, name) is { } observedRate)
            candidates.Add((observed, observedRate));

        // Effect packets may name a helper action without any text. Retry the
        // canonical player action, but never silently swap PLD child sources.
        if (candidates.Count == 0 && Canonical.TryGetValue(status.Id, out var id) && id != observedAction &&
            GetAction(id) is { } canonical && RateFor(canonical, name) is { } canonicalRate)
            candidates.Add((canonical, canonicalRate));
        if (candidates.Count == 0 && !(status.Id == 2675 && observedAction is 7382 or 25746))
        {
            foreach (var entry in byEffect.GetValueOrDefault(ReductionDescription.BaseName(name)) ?? [])
            {
                var action = GetAction(entry.Id) ?? entry;
                if (RateFor(action, name) is { } rate) candidates.Add((action, rate));
            }
        }
        var distinct = candidates.Select(c => (c.Rate.Physical, c.Rate.Magical)).Distinct().ToList();
        var result = status with { ReductionPhysical = null, ReductionMagical = null, ReductionActionId = 0,
            ActionTips = string.Join("\n\n", candidates.Select(c => $"{c.Action.Name}（Lv100）\n{c.Action.Description}").Distinct()),
            ReductionSource = distinct.Count > 1 ? "付与元により説明の率が異なります（付与元未確認）" : "対応するアビリティの軽減説明が未取得" };
        // If the caster is unavailable (replay entry, a legacy log), preserve
        // the bounded alternatives without claiming a particular source.
        if (distinct.Count > 1 && distinct.All(v => v.Physical == v.Magical))
            result = result with { CandidateMin = distinct.Min(v => v.Physical), CandidateMax = distinct.Max(v => v.Physical) };
        if (distinct.Count == 1)
        {
            var choice = candidates[0];
            result = status with { ReductionPhysical = choice.Rate.Physical, ReductionMagical = choice.Rate.Magical,
                ReductionActionId = choice.Action.Id, ActionTips = $"{choice.Action.Name}（Lv100）\n{choice.Action.Description}",
                ReductionSource = $"Lv100 / {choice.Action.Name} (Action#{choice.Action.Id}): {choice.Rate.Evidence}" };
        }
        if (distinct.Count == 0)
        {
            if (DefenseRules.IsBarrier(status)) result = BarrierOnly(status, observedAction);
            else if (ReductionDescription.Parse(status.Description) is { } direct)
                result = result with { ReductionPhysical = direct.Physical, ReductionMagical = direct.Magical,
                    ReductionSource = $"ステータス説明 / {direct.Evidence}" };
            if (observed != null)
                result = result with { ReductionActionId = observed.Id, ActionTips = $"{observed.Name}（Lv100）\n{observed.Description}" };
            // Only Last Bastion carries the shared tank LB3 text in the sheet.
            // Keep the actual limit break ID and prefer a job-specific Tip if present.
            var lb3 = status.Id switch { 863 => 4240u, 864 => 4241u, 1931 => 17105u, _ => 0u };
            if (lb3 != 0 && result.ReductionPhysical == null && string.IsNullOrWhiteSpace(GetAction(lb3)?.Description)
                && GetAction(199) is { } shared && RateFor(shared, shared.Name) is { } sharedRate)
                result = result with
                {
                    ReductionActionId = lb3, ReductionPhysical = sharedRate.Physical, ReductionMagical = sharedRate.Magical,
                    ActionTips = $"{name}（タンクLB3共通）\n{shared.Description}",
                    ReductionSource = $"タンクLB3共通軽減（Action#{shared.Id}参照） {sharedRate.Evidence}"
                };
        }
        if (liveTips == null && observedAction == 0) defaults[status.Id] = result;
        return result;
    }
    private static StatusInfo BarrierOnly(StatusInfo status, uint action) => status with
    {
        ReductionPhysical = 0, ReductionMagical = 0, ReductionActionId = action,
        ReductionSource = "吸収バリア（割合軽減ではありません）。吸収量はdevLibraのバリア合計を参照"
    };
    private AbilityText? GetAction(uint id)
    {
        var live = liveTips?.Invoke(id);
        return live == null || string.IsNullOrWhiteSpace(live.Description) || StatusText.Unresolved(live.Description)
            ? actions.GetValueOrDefault(id) : live;
    }
    private DescriptionRate? RateFor(AbilityText action, string name)
    {
        var key = (action.Id, name);
        if (parsed.TryGetValue(key, out var prior) && prior.Text == action.Description) return prior.Rate;
        var current = ReductionDescription.ForStatus(action, name);
        parsed[key] = (action.Description, current);
        return current;
    }
    private static StatusInfo CopyRate(StatusInfo status, StatusInfo source) => status with
    { ReductionPhysical = source.ReductionPhysical, ReductionMagical = source.ReductionMagical,
        ReductionSource = source.ReductionSource, ReductionActionId = source.ReductionActionId, ActionTips = source.ActionTips,
        CandidateMin = source.CandidateMin, CandidateMax = source.CandidateMax };
}

public sealed class BuffApplicationTracker
{
    private readonly Dictionary<(uint Target, uint Status, uint Source), (uint Action, long At, bool? Boost)> entries = [];
    public void Observe(uint target, uint status, uint source, uint action, long now, bool? interventionBoost = null)
    {
        if (entries.Count > 4096) entries.Clear();
        entries[(target, status, source)] = (action, now, interventionBoost);
    }
    public uint Find(uint target, uint status, uint source, long now) => entries.TryGetValue((target, status, source), out var entry) &&
        now >= entry.At && now - entry.At < Lifetime(status) ? entry.Action : 0;
    public bool? InterventionBoost(uint target, uint status, uint source, long now) =>
        status == 1174 && entries.TryGetValue((target, status, source), out var entry) && entry.Action == 7382 &&
        now >= entry.At && now - entry.At < Lifetime(status) ? entry.Boost : null;
    private static long Lifetime(uint status) => status switch { 2675 or 2679 => 5000, 1174 => 9000, _ => 120_000 };
    public void Clear() => entries.Clear();
}
