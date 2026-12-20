using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Aumentos;

internal record GameContext(Mode Mode, string Champion, RiftPosition? Position = null);
internal readonly record struct MayhemMagicPenetration(double Flat, double Remaining);
internal sealed record MayhemCombatStats(double? CritChance, double? LifeSteal, double? AttackRange);
internal sealed record MayhemScore(int Kills, int Deaths, int Assists)
{
    internal double Pressure => Kills + 0.5 * Assists - Deaths;
}
internal sealed record MayhemOpponent(string Champion, int[] Items, int? Level = null, MayhemScore? Score = null);
internal sealed record MayhemAlly(int[] Items, MayhemScore? Score);
internal sealed record MayhemMatch(int[] Items, MayhemOpponent[] Opponents, MayhemMagicPenetration? MagicPenetration = null,
    MayhemCombatStats? CombatStats = null, MayhemScore? Score = null, MayhemAlly[]? Allies = null);
internal sealed record ArenaParticipant(string Champion, int[] Items);
internal sealed record ArenaMatch(int[] Items, ArenaParticipant[] Opponents, bool InventoryKnown = true,
    ArenaParticipant[]? LobbyOpponents = null, ArenaParticipant[]? Allies = null, ArenaParticipant[]? Participants = null);
internal sealed record LiveMatchState(Mode Mode, LiveMatch? Match = null);
internal sealed record LiveMatch(GameContext Game, MayhemMatch? Mayhem = null, ArenaMatch? Arena = null,
    double? GameTime = null, string[]? OwnedAugments = null, RiftMatch? Rift = null)
{
    internal bool IsNewSession(LiveMatch previous) =>
        (Game.Mode, Game.Champion) != (previous.Game.Mode, previous.Game.Champion) ||
        (GameTime is { } time && previous.GameTime is { } earlier && time + 5 < earlier);
}

internal sealed class LiveGame : IDisposable
{
    private readonly X509Certificate2 root;
    private readonly HttpClient client;

    public LiveGame(string rootPath)
    {
        root = X509Certificate2.CreateFromPem(File.ReadAllText(rootPath));
        client = new HttpClient(LocalHandler(root, 2999))
        {
            BaseAddress = new Uri("https://127.0.0.1:2999/liveclientdata/"),
            Timeout = TimeSpan.FromMilliseconds(750)
        };
    }

    internal static HttpClientHandler LocalHandler(X509Certificate2 root, int port) => new()
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        ServerCertificateCustomValidationCallback = (request, certificate, _, errors) =>
            ValidateLocal(request, certificate, errors, root, port)
    };

    private static bool ValidateLocal(HttpRequestMessage request, X509Certificate2? certificate, SslPolicyErrors errors,
        X509Certificate2 root, int port)
    {
        if (request.RequestUri is not { Scheme: "https", Host: "127.0.0.1" } address || address.Port != port || certificate is null)
            return false;
        if (errors == SslPolicyErrors.None)
            return true;
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        return chain.Build(certificate);
    }

    internal async Task<GameContext?> Read(CancellationToken cancellation) =>
        (await ReadMatch(cancellation).ConfigureAwait(false))?.Match?.Game;

    internal Task<LiveMatchState?> ReadMatch(CancellationToken cancellation) => ReadMatch(client, cancellation);

    internal static async Task<LiveMatchState?> ReadMatch(HttpClient client, CancellationToken cancellation)
    {
        using var game = await ReadJson("gamestats").ConfigureAwait(false);
        int? map = game.RootElement.TryGetProperty("mapNumber", out var mapNumber) &&
            mapNumber.ValueKind == JsonValueKind.Number && mapNumber.TryGetInt32(out int id) ? id : null;
        var mode = ParseMode(Identity(game.RootElement, "gameMode"), map);
        if (mode is null)
            return null;
        var gameTime = ReadGameTime(game.RootElement);
        if (mode == Mode.Arena)
        {
            try
            {
                using var snapshot = await ReadJson("allgamedata").ConfigureAwait(false);
                if (ParseArenaMatch(snapshot.RootElement) is { } arena)
                    return new(mode.Value, arena with { GameTime = arena.GameTime ?? gameTime });
            }
            catch (Exception error) when (!cancellation.IsCancellationRequested &&
                error is HttpRequestException or JsonException or TaskCanceledException) { }
        }

        try
        {
            var (active, penetration, combatStats, augments) = await ReadActivePlayer().ConfigureAwait(false);
            using var players = await ReadJson("playerlist").ConfigureAwait(false);
            var match = ParseMatch(mode.Value, players.RootElement, active);
            if (match?.Mayhem is { } mayhem)
                match = match with { Mayhem = mayhem with { MagicPenetration = penetration, CombatStats = combatStats } };
            return new(mode.Value, match is null ? null : match with { GameTime = gameTime, OwnedAugments = augments ?? match.OwnedAugments });
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested &&
            error is HttpRequestException or JsonException or TaskCanceledException)
        {
            return new(mode.Value);
        }

        async Task<(string? Name, MayhemMagicPenetration? Penetration, MayhemCombatStats? CombatStats, string[]? Augments)> ReadActivePlayer()
        {
            if (mode is Mode.Caos or Mode.Grieta)
            {
                try
                {
                    using var player = await ReadJson("activeplayer").ConfigureAwait(false);
                    if (ArenaIdentity(player.RootElement) is { Length: > 0 } identity)
                    {
                        if (mode == Mode.Grieta)
                            return (identity, null, null, null);
                        var augments = ReadOwnedAugments(player.RootElement);
                        if (!player.RootElement.TryGetProperty("championStats", out var stats) ||
                            stats.ValueKind != JsonValueKind.Object)
                            return (identity, null, null, augments);
                        double? crit = ReadStat(stats, "critChance") is >= 0 and <= 1 and var chance ? chance : null;
                        double? lifeSteal = ReadStat(stats, "lifeSteal") is >= 0 and var steal ? steal : null;
                        double? range = ReadStat(stats, "attackRange") is > 0 and var attackRange ? attackRange : null;
                        var combat = crit.HasValue || lifeSteal.HasValue || range.HasValue
                            ? new MayhemCombatStats(crit, lifeSteal, range) : null;
                        return (identity, ReadMagicPenetration(stats), combat, augments);
                    }
                }
                catch (Exception error) when (!cancellation.IsCancellationRequested &&
                    error is HttpRequestException or JsonException or TaskCanceledException) { }
            }

            using var name = await ReadJson("activeplayername").ConfigureAwait(false);
            return (name.RootElement.ValueKind == JsonValueKind.String ? name.RootElement.GetString() : null, null, null, null);
        }

        async Task<JsonDocument> ReadJson(string path)
        {
            using var response = await client.GetAsync(path, cancellation).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
            return JsonDocument.Parse(json);
        }
    }

    internal static Mode? ParseMode(string? mode, int? map = null) => mode switch
    {
        "KIWI" => Mode.Caos,
        "CHERRY" => Mode.Arena,
        "CLASSIC" or "PRACTICETOOL" when map == 11 => Mode.Grieta,
        _ => null
    };

    internal static LiveMatch? ParseMatch(Mode mode, JsonElement players, string? active)
    {
        if (string.IsNullOrWhiteSpace(active) || players.ValueKind != JsonValueKind.Array)
            return null;
        var roster = players.EnumerateArray().Where(player => player.ValueKind == JsonValueKind.Object).ToArray();
        if (mode == Mode.Arena)
        {
            var aliases = ArenaAliases(roster);
            if (!aliases.TryGetValue(active, out int current) || ChampionKey(roster[current]) is not { } champion)
                return null;
            var items = ReadItems(roster[current]);
            return new(new(mode, champion), Arena: new(items ?? [], [], items is not null), OwnedAugments: ReadOwnedAugments(roster[current]));
        }
        if (mode == Mode.Grieta)
            return ParseRiftMatch(roster, active);

        foreach (var player in roster)
        {
            if (Identity(player, "riotId") != active && Identity(player, "summonerName") != active ||
                ChampionKey(player) is not { } champion)
                continue;
            var game = new GameContext(mode, champion);
            var team = Identity(player, "team");
            if (team is not ("ORDER" or "CHAOS") || ReadItems(player) is not { } owned)
                return new(game);

            var enemyTeam = team == "ORDER" ? "CHAOS" : "ORDER";
            var opponents = roster.Where(rival => Identity(rival, "team") == enemyTeam)
                .Select(rival => ChampionKey(rival) is { } key
                    ? new MayhemOpponent(key, ReadItems(rival) ?? [], ReadLevel(rival), ReadMayhemScore(rival)) : null)
                .OfType<MayhemOpponent>().ToArray();
            var allies = roster.Where(ally => !ally.Equals(player) && Identity(ally, "team") == team)
                .Select(ally => new MayhemAlly(ReadItems(ally) ?? [], ReadMayhemScore(ally))).ToArray();
            return new(game, new MayhemMatch(owned, opponents, Score: ReadMayhemScore(player), Allies: allies),
                OwnedAugments: ReadOwnedAugments(player));
        }
        return null;
    }

    private static LiveMatch? ParseRiftMatch(JsonElement[] roster, string active)
    {
        if (!ArenaAliases(roster).TryGetValue(active, out int current) ||
            ChampionKey(roster[current]) is not { } champion)
            return null;

        var player = roster[current];
        var owned = ReadItems(player);
        var game = new GameContext(Mode.Grieta, champion, Position(player, owned ?? []));
        var team = Identity(player, "team");
        if (owned is null || team is not ("ORDER" or "CHAOS"))
            return new(game);

        var enemy = team == "ORDER" ? "CHAOS" : "ORDER";
        var opponents = roster.Where(rival => Identity(rival, "team") == enemy).Select(rival =>
        {
            var items = ReadItems(rival) ?? [];
            return ChampionKey(rival) is { } key
                ? new RiftRival(key, items, Position(rival, items), ReadMayhemScore(rival), Keystone(rival), ReadLevel(rival, 20))
                : null;
        }).OfType<RiftRival>().ToArray();
        var allyItems = roster.Where(ally => !ally.Equals(player) && Identity(ally, "team") == team)
            .SelectMany(ally => ReadItems(ally) ?? []).ToArray();
        bool extraBootSlot = game.Position == RiftPosition.Bottom && ItemEntries(player).Any(item =>
            OpGgBuildPage.IsBoot(ItemId(item) ?? 0) && item.TryGetProperty("slot", out var slot) &&
            slot.ValueKind == JsonValueKind.Number && slot.TryGetInt32(out int index) && index >= 6);
        return new(game, Rift: new(owned, opponents, ReadMayhemScore(player), allyItems, ReadLevel(player, 20), extraBootSlot));

        static RiftPosition? Position(JsonElement entry, int[] items)
        {
            var position = RiftPositions.Read(Identity(entry, "position"));
            if (position.HasValue)
                return position;
            if (items.Any(RiftItems.IsJungleStarter) || HasSmite(entry))
                return RiftPosition.Jungle;
            return items.Any(RiftItems.IsSupportItem) ? RiftPosition.Support : null;
        }

        static bool HasSmite(JsonElement entry) =>
            entry.TryGetProperty("summonerSpells", out var spells) && spells.ValueKind == JsonValueKind.Object &&
            spells.EnumerateObject().Any(spell =>
                Identity(spell.Value, "rawDisplayName")?.Contains("SummonerSmite", StringComparison.OrdinalIgnoreCase) == true);

        static int? Keystone(JsonElement entry) =>
            entry.TryGetProperty("runes", out var runes) && runes.ValueKind == JsonValueKind.Object &&
            runes.TryGetProperty("keystone", out var rune) && rune.ValueKind == JsonValueKind.Object &&
            rune.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out int value)
                ? value : null;
    }

    internal static LiveMatch? ParseArenaMatch(JsonElement snapshot)
    {
        if (snapshot.ValueKind != JsonValueKind.Object ||
            !snapshot.TryGetProperty("gameData", out var game) || ParseMode(Identity(game, "gameMode")) != Mode.Arena ||
            !snapshot.TryGetProperty("activePlayer", out var active) ||
            !snapshot.TryGetProperty("allPlayers", out var players) || players.ValueKind != JsonValueKind.Array)
            return null;

        var roster = players.EnumerateArray().Where(player => player.ValueKind == JsonValueKind.Object).ToArray();
        var aliases = ArenaAliases(roster);
        var identity = ArenaIdentity(active);
        if (identity is null || !aliases.TryGetValue(identity, out int current) ||
            ChampionKey(roster[current]) is not { } champion)
            return null;

        var context = new GameContext(Mode.Arena, champion);
        var items = ReadItems(roster[current]);
        var participants = roster.Select(ReadArenaParticipant).ToArray();
        if (!snapshot.TryGetProperty("events", out var eventData) || eventData.ValueKind != JsonValueKind.Object ||
            !eventData.TryGetProperty("Events", out var events) || events.ValueKind != JsonValueKind.Array)
            return CreateMatch([], []);

        var kills = ReadArenaKills(events, aliases).ToArray();
        var teams = Enumerable.Range(0, roster.Length).ToArray();
        foreach (var kill in kills)
            foreach (int ally in kill.Assisters)
                teams[TeamOf(ally)] = TeamOf(kill.Killer);

        // Arena's roster can report ORDER for every player. Only joint kills establish team ties.
        var conflicting = kills.Where(kill => TeamOf(kill.Killer) == TeamOf(kill.Victim))
            .Select(kill => TeamOf(kill.Killer)).ToHashSet();
        int ownTeam = TeamOf(current);
        if (conflicting.Contains(ownTeam))
            return CreateMatch([], []);

        var lastSeen = new Dictionary<int, double>();
        foreach (var kill in kills)
        {
            int killerTeam = TeamOf(kill.Killer), victimTeam = TeamOf(kill.Victim);
            if (killerTeam != ownTeam && victimTeam != ownTeam)
                continue;
            int opponentTeam = killerTeam == ownTeam ? victimTeam : killerTeam;
            if (!conflicting.Contains(opponentTeam) && kill.Time > lastSeen.GetValueOrDefault(opponentTeam, -1))
                lastSeen[opponentTeam] = kill.Time;
        }

        var members = participants.Select((player, index) => (Player: player, Team: TeamOf(index))).ToArray();
        var opponents = members
            .Where(player => lastSeen.ContainsKey(player.Team))
            .OrderByDescending(player => lastSeen[player.Team])
            .Select(player => player.Player).OfType<ArenaParticipant>().ToArray();
        // The live roster includes all slots. Use complete squads to identify enemies even outside our own rounds.
        var counts = members.GroupBy(member => member.Team).ToDictionary(group => group.Key, group => group.Count());
        int teamSize = roster.Length switch { 18 => 3, 8 or 16 => 2, _ => 0 };
        bool knownFormat = teamSize > 0 && counts.Values.All(count => count <= teamSize);
        bool ownTeamComplete = knownFormat && counts[ownTeam] == teamSize;
        var lobbyOpponents = members.Where(member => member.Team != ownTeam && !conflicting.Contains(member.Team) &&
            (ownTeamComplete || lastSeen.ContainsKey(member.Team) || (knownFormat && counts[member.Team] == teamSize)))
            .Select(member => member.Player).OfType<ArenaParticipant>().ToArray();
        var allies = members.Where((member, index) => index != current && member.Team == ownTeam)
            .Select(member => member.Player).OfType<ArenaParticipant>().ToArray();
        return CreateMatch(opponents, lobbyOpponents, allies);

        LiveMatch CreateMatch(ArenaParticipant[] rivals, ArenaParticipant[] lobbyRivals, ArenaParticipant[]? allies = null) => new(context,
            Arena: new(items ?? [], rivals, items is not null, lobbyRivals, allies, participants.OfType<ArenaParticipant>().ToArray()),
            GameTime: ReadGameTime(game), OwnedAugments: ReadOwnedAugments(active) ?? ReadOwnedAugments(roster[current]));

        int TeamOf(int index)
        {
            while (teams[index] != index)
                index = teams[index];
            return index;
        }
    }

    private static string[]? ReadOwnedAugments(JsonElement player)
    {
        if (player.ValueKind != JsonValueKind.Object || !player.TryGetProperty("augments", out var list) ||
            list.ValueKind != JsonValueKind.Array)
            return null;
        return list.EnumerateArray().Select(augment => augment.ValueKind switch
        {
            JsonValueKind.String => augment.GetString(),
            JsonValueKind.Number when augment.TryGetInt32(out int id) && id > 0 => id.ToString(CultureInfo.InvariantCulture),
            JsonValueKind.Object when augment.TryGetProperty("id", out var number) && number.ValueKind == JsonValueKind.Number &&
                number.TryGetInt32(out int id) && id > 0 => id.ToString(CultureInfo.InvariantCulture),
            JsonValueKind.Object => Identity(augment, "key") ?? Identity(augment, "name"),
            _ => null
        }).OfType<string>().Where(value => value.Length is > 0 and <= 120).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static ArenaParticipant? ReadArenaParticipant(JsonElement player) => ChampionKey(player) is { } champion
        ? new(champion, ReadItems(player) ?? []) : null;

    private sealed record ArenaKill(int Killer, int Victim, int[] Assisters, double Time);

    private static IEnumerable<ArenaKill> ReadArenaKills(JsonElement events, IReadOnlyDictionary<string, int> aliases)
    {
        foreach (var gameEvent in events.EnumerateArray())
        {
            if (Identity(gameEvent, "EventName") != "ChampionKill" ||
                Identity(gameEvent, "KillerName") is not { } killer || !aliases.TryGetValue(killer, out int killerIndex) ||
                Identity(gameEvent, "VictimName") is not { } victim || !aliases.TryGetValue(victim, out int victimIndex) ||
                killerIndex == victimIndex || !gameEvent.TryGetProperty("EventTime", out var eventTime) ||
                eventTime.ValueKind != JsonValueKind.Number || !eventTime.TryGetDouble(out double time) ||
                !double.IsFinite(time) || time < 0)
                continue;

            var assisters = gameEvent.TryGetProperty("Assisters", out var names) && names.ValueKind == JsonValueKind.Array
                ? names.EnumerateArray().Where(name => name.ValueKind == JsonValueKind.String)
                    .Select(name => aliases.GetValueOrDefault(name.GetString()!, -1))
                    .Where(index => index >= 0 && index != killerIndex && index != victimIndex).Distinct().ToArray()
                : [];
            yield return new(killerIndex, victimIndex, assisters, time);
        }
    }

    private static Dictionary<string, int> ArenaAliases(JsonElement[] roster) => roster
        .SelectMany((player, index) => PlayerNames(player).Select(name => (name, index)))
        .GroupBy(alias => alias.name, StringComparer.OrdinalIgnoreCase)
        .Where(group => group.Select(alias => alias.index).Distinct().Count() == 1)
        .ToDictionary(group => group.Key, group => group.First().index, StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<string> PlayerNames(JsonElement player) =>
        new[] { ArenaIdentity(player), Identity(player, "summonerName"), Identity(player, "riotIdGameName") }
            .OfType<string>().Where(name => !string.IsNullOrWhiteSpace(name));

    private static string? ArenaIdentity(JsonElement player)
    {
        var riotId = Identity(player, "riotId");
        if (!string.IsNullOrWhiteSpace(riotId))
            return riotId;
        var name = Identity(player, "riotIdGameName");
        var tag = Identity(player, "riotIdTagLine");
        if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(tag))
            return $"{name}#{tag}";
        var summoner = Identity(player, "summonerName");
        return string.IsNullOrWhiteSpace(summoner) ? name : summoner;
    }

    private static double? ReadGameTime(JsonElement game) =>
        game.ValueKind == JsonValueKind.Object && game.TryGetProperty("gameTime", out var elapsed) &&
        elapsed.ValueKind == JsonValueKind.Number && elapsed.TryGetDouble(out var seconds) &&
        double.IsFinite(seconds) && seconds >= 0 ? seconds : null;

    private static int? ReadLevel(JsonElement player, int maximum = 18) => player.TryGetProperty("level", out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int level) && level >= 1 && level <= maximum ? level : null;

    private static MayhemScore? ReadMayhemScore(JsonElement player)
    {
        if (!player.TryGetProperty("scores", out var scores) || scores.ValueKind != JsonValueKind.Object)
            return null;
        return ReadCount("kills") is { } kills && ReadCount("deaths") is { } deaths && ReadCount("assists") is { } assists
            ? new(kills, deaths, assists) : null;

        int? ReadCount(string name) => scores.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out int count) && count >= 0 ? count : null;
    }

    private static MayhemMagicPenetration? ReadMagicPenetration(JsonElement stats) =>
        ReadStat(stats, "magicPenetrationFlat") is >= 0 and var flat &&
        ReadStat(stats, "magicPenetrationPercent") is >= 0 and <= 1 and var remaining ? new(flat, remaining) : null;

    private static double? ReadStat(JsonElement stats, string name) =>
        stats.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out double number) && double.IsFinite(number) ? number : null;

    private static string? ChampionKey(JsonElement player)
    {
        const string displayNamePrefix = "game_character_displayname_";
        const string characterPrefix = "Character_";
        const string characterSuffix = "_Name";
        var name = Identity(player, "rawChampionName");
        if (name is null)
            return null;
        if (name.Length > displayNamePrefix.Length && name.StartsWith(displayNamePrefix, StringComparison.OrdinalIgnoreCase))
            return name[displayNamePrefix.Length..];
        if (name.Length > characterPrefix.Length + characterSuffix.Length &&
            name.StartsWith(characterPrefix, StringComparison.OrdinalIgnoreCase) &&
            name.EndsWith(characterSuffix, StringComparison.OrdinalIgnoreCase))
            return name[characterPrefix.Length..^characterSuffix.Length];
        return null;
    }

    private static int[]? ReadItems(JsonElement player)
    {
        if (!player.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return null;
        return items.EnumerateArray().Select(ItemId).OfType<int>().ToArray();
    }

    private static IEnumerable<JsonElement> ItemEntries(JsonElement player) =>
        player.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array ? items.EnumerateArray() : [];

    private static int? ItemId(JsonElement item) => item.ValueKind == JsonValueKind.Object &&
        item.TryGetProperty("itemID", out var id) && id.ValueKind == JsonValueKind.Number &&
        id.TryGetInt32(out int number) && number > 0 ? number : null;

    private static string? Identity(JsonElement player, string field) =>
        player.ValueKind == JsonValueKind.Object && player.TryGetProperty(field, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public void Dispose()
    {
        client.Dispose();
        root.Dispose();
    }
}
