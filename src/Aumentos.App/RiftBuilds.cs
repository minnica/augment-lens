using System;
using System.Collections.Generic;
using System.Linq;

namespace Aumentos;

internal enum RiftPosition { Top, Jungle, Mid, Bottom, Support }

internal static class RiftPositions
{
    internal static RiftPosition? Read(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        "TOP" => RiftPosition.Top,
        "JUNGLE" => RiftPosition.Jungle,
        "MIDDLE" or "MID" => RiftPosition.Mid,
        "BOTTOM" or "ADC" => RiftPosition.Bottom,
        "UTILITY" or "SUPPORT" => RiftPosition.Support,
        _ => null
    };

    internal static string SourceKey(RiftPosition position) => position switch
    {
        RiftPosition.Bottom => "adc",
        _ => position.ToString().ToLowerInvariant()
    };

    internal static string Label(RiftPosition position) => position switch
    {
        RiftPosition.Top => "Superior",
        RiftPosition.Jungle => "Jungla",
        RiftPosition.Mid => "Central",
        RiftPosition.Bottom => "Inferior",
        RiftPosition.Support => "Apoyo",
        _ => ""
    };
}

internal sealed record RiftRival(string Champion, int[] Items, RiftPosition? Position, MayhemScore? Score,
    int? Keystone, int? Level);
internal sealed record RiftMatch(int[] Items, RiftRival[] Opponents, MayhemScore? Score, int[] AllyItems,
    int? Level = null, bool ExtraBootSlot = false);
internal sealed record RiftBuildAdvice(MayhemBuildPlan? Plan, string? Matchup, BuildStep? Immediate, OpGgBuildItem[] Starters,
    RiftPosition? Position = null, bool IsComplete = false);

internal sealed class RiftBuilds(Ratings ratings, string assets, ShopItemCatalog shopItems)
{
    private enum Style { Magic, Fighter, Marksman, Tank, Support }
    private sealed record Threat(RiftRival Rival, Champion Champion, EnemyDamageMix? Damage, bool Attacks, bool Critical)
    {
        internal string? AttackRune => Rival.Keystone switch
        {
            8005 => "Estrategia Ofensiva",
            8008 => "Cadencia Letal",
            9923 => "Lluvia de Espadas",
            _ => null
        };
    }

    private readonly Dictionary<int, RiftItem> items = RiftItems.Load(assets, ratings.Catalog.Patch);
    private readonly Dictionary<string, Champion> champions =
        ratings.Catalog.Champions.ToDictionary(champion => champion.Key, StringComparer.OrdinalIgnoreCase);

    internal RiftBuildAdvice Recommend(GameContext game, RiftMatch? match, OpGgBuildSnapshot? build,
        MayhemPurchase? previous = null)
    {
        if (game.Mode != Mode.Grieta || items.Count == 0 || !champions.TryGetValue(game.Champion, out var champion))
            return new(null, null, null, []);
        if (build is not null && (build.Mode != game.Mode || build.Position != game.Position ||
            !string.Equals(build.Champion, game.Champion, StringComparison.OrdinalIgnoreCase)))
            build = null;

        int[] inventory = match?.Items ?? [];
        var owned = inventory.Where(id => items.GetValueOrDefault(id)?.Finished == true)
            .Select(id => Step(id, owned: true)).ToArray();
        int[] published = Choices(build, OpGgBuildSection.Core).SelectMany(choice => choice)
            .Where(IsLegendary).Distinct().ToArray();
        var style = BuildStyle(champion, game.Position, published);
        int[] baseline = published.Concat(Choices(build, OpGgBuildSection.Late).SelectMany(choice => choice))
            .Concat(LocalCore(champion, style)).Where(IsLegendary).Distinct().ToArray();
        var threats = ReadThreats(match);
        var lane = threats.Where(threat => InSameLane(game.Position, threat.Rival.Position))
            .OrderByDescending(threat => threat.Rival.Position == game.Position).ToArray();
        string? matchup = lane.Length == 0 ? null : "Contra " + string.Join(" y ", lane.Select(threat => threat.Champion.Name));
        var carry = threats.Where(threat => HasLead(threat.Rival, match!))
            .OrderByDescending(threat => threat.Rival.Score?.Pressure ?? 0).FirstOrDefault();
        var laneLead = lane.FirstOrDefault(threat => HasLead(threat.Rival, match!) ||
            (IsBasicAttackThreat(threat) && threat.AttackRune is not null &&
                threat.Rival.Score is { Kills: >= 2 } score && score.Pressure >= Math.Max(2, (match!.Score?.Pressure ?? 0) + 2)));
        var danger = laneLead ?? carry;
        var urgent = danger is null ? null : DefensivePick(style, danger);
        var later = urgent ?? (lane.FirstOrDefault(IsBasicAttackThreat) is { } duelist && owned.Count(s => !IsBoot(s.Item.Id)) >= 2
            ? DefensivePick(style, duelist) : null);
        var situational = SituationalPick(style, lane.Concat(threats).Distinct(), inventory, match?.AllyItems ?? []);

        bool Owns(int id) => owned.Any(step => RiftItems.BaseId(step.Item.Id) == RiftItems.BaseId(id));
        bool CanAdd(int id, IEnumerable<BuildStep> steps) =>
            steps.All(step => CanCombine(id, step.Item.Id));

        int capacity = match?.ExtraBootSlot == true ? 7 : 6;
        if (owned.Length >= capacity)
        {
            var candidates = new[] { later, situational }.OfType<BuildStep>().Where(step => !Owns(step.Item.Id)).ToArray();
            var protectedCore = baseline.Take(2).ToArray();
            var replaceable = owned.Reverse().Where(step => !IsBoot(step.Item.Id) && !RiftItems.IsSupportItem(step.Item.Id) &&
                !protectedCore.Contains(RiftItems.BaseId(step.Item.Id)));
            var swap = BuildSwap.Find(owned, replaceable,
                candidates.Select(step => new SwapCounter(step.Detail!, [step.Item.Id], id => !CanCombine(id, step.Item.Id))),
                (id, kept) => CanAdd(id, kept), id => Step(id).Item,
                (outgoing, incoming) => PreservesResistance(outgoing, incoming));
            return new(new(owned, swap, published.Length == 0), matchup, null, [], game.Position, IsComplete: true);
        }

        var boots = owned.Any(step => IsBoot(step.Item.Id))
            ? null : RecommendBoots(style, lane, carry, threats, build);
        var pending = new List<BuildStep>();
        var components = Components(inventory);
        var route = baseline.Select(id => Step(id)).ToArray();
        var tracked = previous is { } purchase && CanAdd(purchase.ItemId, owned) ? previous : null;
        var progress = ContinuePurchase(tracked, components, new[] { later, situational }.OfType<BuildStep>().Concat(route)
            .Where(step => CanAdd(step.Item.Id, owned)));
        Add(progress);
        if (urgent is not null)
            Add(urgent);
        Add(route.FirstOrDefault(step => CanAdd(step.Item.Id, pending.Concat(owned))));
        Add(later);
        Add(situational);
        foreach (var item in route)
            Add(item);

        int slots = capacity - owned.Length;
        var steps = owned.Concat(pending.Take(slots - (boots is null ? 0 : 1)))
            .Concat(boots is null ? [] : new[] { boots }).ToArray();
        var immediate = urgent is { Item.Id: 3157 } && slots > (boots is null ? 0 : 1) && !Owns(3157) &&
            !inventory.Any(id => RiftItems.BaseId(id) == 2420) && Available(2420)
            ? Step(2420, "Armadura y estasis · empieza con Armadura de Tela") : null;
        var starters = StartingItems(champion, game.Position, inventory, owned, build);
        return new(new(steps, IsLocalRoute: published.Length == 0), matchup, immediate, starters, game.Position);

        void Add(BuildStep? step)
        {
            if (step is not null && CanAdd(step.Item.Id, pending.Concat(owned)))
                pending.Add(step);
        }
    }

    internal EnemyDamageMix? EstimateEnemyDamage(RiftMatch? match) =>
        EnemyDamageMix.Estimate(ReadThreats(match).Select(threat => threat.Damage is { } mix
            ? ((double Physical, double True)?)(mix.PhysicalPercent / 100d, mix.TruePercent / 100d) : null));

    internal MayhemPurchase? TrackPurchase(MayhemBuildPlan? shown, RiftMatch match, MayhemPurchase? previous)
    {
        if (shown?.NextPurchaseId is not int id)
            return null;
        int gold = shopItems.ComponentGold(id, Components(match.Items));
        return new(id, previous is { } last && last.ItemId == id ? Math.Min(last.StartingGold, gold) : gold);
    }

    private Threat[] ReadThreats(RiftMatch? match) => (match?.Opponents ?? []).Where(rival => champions.ContainsKey(rival.Champion))
        .Select(rival =>
        {
            var champion = champions[rival.Champion];
            var purchases = rival.Items.Select(id => items.GetValueOrDefault(id)).OfType<RiftItem>().ToArray();
            int physical = purchases.Count(item => item.AttackDamage > 0 || item.Crit > 0);
            int magic = purchases.Count(item => item.AbilityPower > 0);
            int trueDamage = rival.Items.Distinct().Count(id => shopItems.Find(id, Mode.Grieta)?.HasTrueDamage == true) +
                (rival.Keystone == 9923 ? 1 : 0);
            var damage = EnemyDamageMix.Estimate([EnemyDamageMix.Shares(ratings, champion, physical, magic, trueDamage)]);
            bool attacks = champion.Roles[0] == "Marksman" || ratings.HasTrait(champion.Key, "attacks") ||
                purchases.Any(item => item.AttackSpeed >= .20m);
            bool critical = ratings.HasTrait(champion.Key, "crit") || purchases.Sum(item => item.Crit) >= .35m;
            return new Threat(rival, champion, damage, attacks, critical);
        }).ToArray();

    private static bool HasLead(RiftRival rival, RiftMatch match) =>
        rival.Score is { } score && score.Kills >= 3 &&
        score.Pressure >= Math.Max(3, (match.Score?.Pressure ?? 0) + 3) ||
        rival.Level is { } level && match.Level is { } playerLevel && level >= playerLevel + 2;

    private static bool InSameLane(RiftPosition? player, RiftPosition? rival) =>
        player.HasValue && rival.HasValue && (player == rival ||
            (player is RiftPosition.Bottom or RiftPosition.Support && rival is RiftPosition.Bottom or RiftPosition.Support));

    private static bool IsBasicAttackThreat(Threat threat) => threat.Attacks && threat.Damage?.PhysicalPercent >= 55;

    private BuildStep? DefensivePick(Style style, Threat threat)
    {
        var (id, reason) = threat.Damage switch
        {
            { PhysicalPercent: >= 65 } => (style switch
            {
                Style.Magic => 3157,
                Style.Fighter => 6333,
                Style.Marksman => 3026,
                Style.Tank => threat.Critical ? 3143 : 3075,
                _ => 3190
            }, threat.Critical ? "Críticos" : "Daño físico"),
            { MagicPercent: >= 65 } => (style switch
            {
                Style.Magic => 3102,
                Style.Fighter => 3156,
                Style.Marksman => 3091,
                Style.Tank => 4401,
                _ => 3190
            }, "Daño mágico"),
            _ => (0, "")
        };
        if (!IsLegendary(id))
            return null;
        var mechanic = id == 3157 && threat.Champion.Key == "Tryndamere" ? "Armadura y estasis contra" : reason + " de";
        return Step(id, $"{mechanic} {threat.Champion.Name}{RuneSuffix(threat)}");
    }

    private BuildStep? RecommendBoots(Style style, Threat[] lane, Threat? carry, Threat[] threats, OpGgBuildSnapshot? build)
    {
        var basicAttacker = lane.FirstOrDefault(IsBasicAttackThreat) ?? (carry is not null && IsBasicAttackThreat(carry) ? carry : null);
        if (Available(3047) && basicAttacker is not null)
            return Step(3047, $"Ataques básicos de {basicAttacker.Champion.Name}{RuneSuffix(basicAttacker)}");
        if (Available(3047) && threats.Count(IsBasicAttackThreat) >= 3)
            return Step(3047, "Varios rivales dependen de ataques básicos");
        if (Available(3111) && (carry?.Damage?.MagicPercent >= 80 || threats.Count(rival => rival.Damage?.MagicPercent >= 65) >= 3))
            return Step(3111, "Resistencia al daño mágico rival");
        int id = Choices(build, OpGgBuildSection.Boots).SelectMany(choice => choice)
            .FirstOrDefault(id => id < 3170 && Available(id) && IsBoot(id));
        if (id == 0)
            id = style switch { Style.Magic => 3020, Style.Marksman => 3006, Style.Support => 3158, _ => 3047 };
        return Available(id) ? Step(id) : null;
    }

    private BuildStep? SituationalPick(Style style, IEnumerable<Threat> threats, int[] inventory, int[] allyItems)
    {
        var rivals = threats.ToArray();
        var healer = rivals.FirstOrDefault(rival => rival.Champion.Key is "Aatrox" or "DrMundo" or "Soraka" or "Vladimir" or "Warwick" ||
            rival.Rival.Items.Count(id => items.GetValueOrDefault(id) is { Sustain: true, Finished: true }) >= 2);
        if (healer is not null && !inventory.Concat(allyItems).Any(IsAntiHeal))
        {
            int id = style switch { Style.Magic => 3165, Style.Fighter => 6609, Style.Marksman => 3033, Style.Tank => 3075, _ => 3011 };
            if (IsLegendary(id))
                return Step(id, $"Reduce la curación de {healer.Champion.Name}");
        }
        var resistant = rivals.FirstOrDefault(rival => rival.Rival.Items.Sum(id => style == Style.Magic
            ? items.GetValueOrDefault(id)?.MagicResist ?? 0 : items.GetValueOrDefault(id)?.Armor ?? 0) >= 70);
        if (resistant is null)
            return null;
        int penetration = style switch { Style.Magic => 3135, Style.Fighter => 3071, Style.Marksman => 3036, _ => 0 };
        return IsLegendary(penetration) ? Step(penetration,
            $"{(style == Style.Magic ? "Resistencia mágica" : "Armadura")} de {resistant.Champion.Name}") : null;
    }

    private BuildStep? ContinuePurchase(MayhemPurchase? previous, int[] components, IEnumerable<BuildStep> options)
    {
        if (components.Length == 0)
            return null;
        if (previous is { } tracked && IsLegendary(tracked.ItemId))
        {
            int gold = shopItems.ComponentGold(tracked.ItemId, components);
            if (gold > tracked.StartingGold || HasProgress(tracked.ItemId, gold))
                return Step(tracked.ItemId, "En construcción");
        }
        return options.DistinctBy(step => step.Item.Id)
            .Select(step => (Step: step, Gold: shopItems.ComponentGold(step.Item.Id, components)))
            .Where(entry => HasProgress(entry.Step.Item.Id, entry.Gold)).OrderByDescending(entry => entry.Gold)
            .Select(entry => entry.Step with { Detail = "En construcción" }).FirstOrDefault();
    }

    private OpGgBuildItem[] StartingItems(Champion champion, RiftPosition? position, int[] inventory,
        BuildStep[] owned, OpGgBuildSnapshot? build)
    {
        if (owned.Length > 0 || inventory.Any(id => RiftItems.IsSupportItem(id) || RiftItems.IsJungleStarter(id) ||
            id is 1054 or 1055 or 1056 or 1082 or 1083 or 1086 or 1120 or 2031 or 3070) ||
            inventory.Any(id => id != 2003 && shopItems.Find(id, Mode.Grieta)?.Cost >= 250))
            return [];
        var starter = Choices(build, OpGgBuildSection.Start).FirstOrDefault() ?? [];
        if (position == RiftPosition.Support)
            starter = new[] { 3865 }.Concat(starter).Distinct().ToArray();
        if (!starter.Any(id => id != 2003 && Available(id)))
        {
            int id = position == RiftPosition.Jungle ? 1102 : champion.Roles[0] switch
            {
                "Mage" => 1056, "Marksman" => 1055, "Tank" => 1054, _ => 1055
            };
            starter = [id, 2003];
        }
        return starter.Where(id => Available(id) && !inventory.Contains(id)).Distinct()
            .Select(id => Step(id).Item).ToArray();
    }

    private Style BuildStyle(Champion champion, RiftPosition? position, int[] core)
    {
        var published = core.Select(id => items[id]).ToArray();
        int magic = published.Count(item => item.AbilityPower > 0);
        int physical = published.Count(item => item.AttackDamage > 0 || item.AttackSpeed > 0);
        if (position == RiftPosition.Support && magic + physical < 2)
            return Style.Support;
        if (magic > physical || (magic + physical == 0 &&
            (champion.Roles[0] == "Mage" || ratings.HasTrait(champion.Key, "ap"))))
            return Style.Magic;
        if (champion.Roles[0] == "Marksman")
            return Style.Marksman;
        return champion.Roles[0] == "Tank" ? Style.Tank : Style.Fighter;
    }

    private static int[] LocalCore(Champion champion, Style style) => (champion.Key, style) switch
    {
        ("Vladimir", _) => [4646, 3089, 4629, 4633, 3157, 3135],
        (_, Style.Magic) => [4646, 4645, 3089, 3157, 3135],
        (_, Style.Marksman) => [3032, 3031, 3094, 3036, 3026],
        (_, Style.Tank) => [3068, 3065, 3143, 3083],
        (_, Style.Support) when champion.Roles[0] == "Tank" => [3190, 3109, 3050, 3107],
        (_, Style.Support) => [6617, 3107, 3222, 3504],
        _ => [3071, 6333, 3053, 3156]
    };

    private static int[][] Choices(OpGgBuildSnapshot? build, OpGgBuildSection section) =>
        build?.Groups.FirstOrDefault(group => group.Section == section)?.Choices.Select(choice => choice.Select(item => item.Id).ToArray()).ToArray() ?? [];

    private bool IsBoot(int id) => items.GetValueOrDefault(id)?.Boots == true;
    private bool Available(int id) => items.GetValueOrDefault(id)?.Available == true;
    private bool IsLegendary(int id) => items.GetValueOrDefault(id) is { Available: true, Finished: true, Boots: false } &&
        !RiftItems.IsSupportItem(id);
    private int[] Components(int[] inventory) => inventory.Select(RiftItems.BaseId)
        .Where(id => items.GetValueOrDefault(id)?.Finished == false).ToArray();
    private bool HasProgress(int id, int gold) => gold > 0 && shopItems.Find(id, Mode.Grieta)?.Cost is int cost && gold * 3 >= cost;
    private BuildStep Step(int id, string? reason = null, bool owned = false) => new(new(id, items[id].Name), reason, owned);
    private static string RuneSuffix(Threat threat) => threat.Attacks && threat.AttackRune is { } rune ? $" · {rune}" : "";
    private static bool CanCombine(int id, int other) => RiftItems.BaseId(id) != RiftItems.BaseId(other) && !SameGroup(id, other);
    private static bool SameGroup(int id, int other) =>
        (id is 3135 or 3137 && other is 3135 or 3137) || (id is 3033 or 3036 && other is 3033 or 3036);
    private static bool IsAntiHeal(int id) => id is 3011 or 3033 or 3075 or 3076 or 3123 or 3165 or 3916 or 6609;
    private bool PreservesResistance(int from, int to) =>
        items[from].Armor <= items[to].Armor && items[from].MagicResist <= items[to].MagicResist;

}
