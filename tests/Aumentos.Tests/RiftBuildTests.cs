using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Aumentos;

internal static class RiftBuildTests
{
    private const string Players = """
        [
          {"riotId":"Self#001","team":"ORDER","position":"MIDDLE","level":7,
           "rawChampionName":"game_character_displayname_Vladimir","items":[{"itemID":1056},{"itemID":3340}],
           "scores":{"kills":0,"deaths":3,"assists":0}},
          {"riotId":"Ally#002","team":"ORDER","position":"","items":[{"itemID":3865}],
           "rawChampionName":"game_character_displayname_Karma"},
          {"riotId":"Rival#003","team":"CHAOS","position":"MIDDLE","level":7,
           "rawChampionName":"game_character_displayname_Tryndamere","items":[{"itemID":3031},{"itemID":3006}],
           "scores":{"kills":5,"deaths":0,"assists":0},"runes":{"keystone":{"id":9923}}},
          {"riotId":"Jungle#004","team":"CHAOS","position":"","level":6,
           "rawChampionName":"game_character_displayname_Diana","items":[],
           "summonerSpells":{"summonerSpellOne":{"rawDisplayName":"GeneratedTip_SummonerSpell_SummonerSmite_DisplayName"}}},
          {"riotId":"Support#005","team":"CHAOS","position":"","level":5,
           "rawChampionName":"game_character_displayname_Lux","items":[{"itemID":3865}]}
        ]
        """;

    internal static void Run(Ratings ratings, string assets, bool smoke)
    {
        using var http = new HttpClient(new MatchClient()) { BaseAddress = new("https://127.0.0.1:2999/liveclientdata/") };
        var loaded = LiveGame.ReadMatch(http, default).GetAwaiter().GetResult();
        Check(loaded is { Mode: Mode.Grieta, Match: { GameTime: 385, Mayhem: null, Arena: null, Rift: not null } }
            && LiveGame.ParseMode("CLASSIC", 12) is null && LiveGame.ParseMode("CLASSIC") is null &&
            LiveGame.ParseMode("ARAM", 11) is null, "la Grieta se reconoce por el modo CLASSIC y el mapa 11");
        var live = loaded!.Match!;
        var game = live.Game;
        var match = live.Rift!;
        Check(game == new GameContext(Mode.Grieta, "Vladimir", RiftPosition.Mid) &&
            match.Items.SequenceEqual([1056, 3340]) && match.AllyItems.SequenceEqual([3865]) &&
            match.Opponents is
            [
                { Champion: "Tryndamere", Position: RiftPosition.Mid, Keystone: 9923, Level: 7,
                    Score: { Kills: 5, Deaths: 0 }, Items: [3031, 3006] },
                { Champion: "Diana", Position: RiftPosition.Jungle },
                { Champion: "Lux", Position: RiftPosition.Support }
            ], "la API local vincula posición, inventario, marcador y runa clave con el rival");

        var patch = ratings.Catalog.Patch;
        var builds = new RiftBuilds(ratings, assets, ShopItemCatalog.Load(assets, patch));
        var source = new OpGgBuildSnapshot(Mode.Grieta, "Vladimir", patch, patch, DateTimeOffset.UtcNow,
            [
                new(OpGgBuildSection.Start, [[new(1056, "Sortija de Doran"), new(2003, "Poción de Vida")]]),
                new(OpGgBuildSection.Boots, [[new(3020, "Botas del Hechicero")]]),
                new(OpGgBuildSection.Core, [[new(4646, "Descarga Tormentosa"), new(3089, "Sombrero Mortífero de Rabadon")]])
            ], Position: RiftPosition.Mid);
        var fed = builds.Recommend(game, match, source);
        var fedRoute = fed.Plan?.Steps.Where(step => !step.Owned && !OpGgBuildPage.IsBoot(step.Item.Id))
            .Select(step => step.Item.Id).Take(3) ?? [];
        Check(fed.Matchup?.Contains("Tryndamere", StringComparison.Ordinal) == true &&
            fed.Immediate is { Item.Id: 1029 or 2420 } && fedRoute.SequenceEqual([3157, 4646, 3089]) &&
            fed.Plan?.Steps.Any(step => step.Item.Id == 3047 && !step.Owned) == true &&
            fed.Starters.Length == 0, "Vladimir adelanta armadura y Zhonya frente a un Tryndamere con ventaja sin perder su núcleo");

        var even = match with
        {
            Score = new(0, 0, 0),
            Opponents = [match.Opponents[0] with { Score = new(0, 0, 0), Items = [] }, .. match.Opponents.Skip(1)]
        };
        var evenRoute = builds.Recommend(game, even, source);
        Check(evenRoute.Plan?.NextPurchaseId == 4646 &&
            evenRoute.Matchup?.Contains("Tryndamere", StringComparison.Ordinal) == true,
            "si el enfrentamiento está parejo se conserva la primera compra publicada");
        var modestLead = even.Opponents[0] with { Score = new(2, 0, 0) };
        var withRune = builds.Recommend(game, even with { Opponents = [modestLead] }, source);
        var withoutRune = builds.Recommend(game, even with { Opponents = [modestLead with { Keystone = null }] }, source);
        Check(withRune.Immediate?.Item.Id == 2420 && withRune.Plan?.NextPurchaseId == 3157 &&
            withRune.Plan.Steps.Any(step => step.Detail?.Contains("Lluvia de Espadas", StringComparison.Ordinal) == true) &&
            withoutRune.Immediate is null && withoutRune.Plan?.NextPurchaseId == 4646,
            "la runa de ataques básicos adelanta la defensa cuando llega una ventaja temprana");
        var noLane = builds.Recommend(game with { Position = null }, match, source);
        Check(noLane.Matchup?.Contains("Tryndamere", StringComparison.Ordinal) != true,
            "sin posición propia el panel no presenta a ningún enemigo como rival de línea");
        var localRoute = builds.Recommend(game, match, null);
        Check(localRoute.Plan is { IsLocalRoute: true, NextPurchaseId: 3157 },
            "si falta OP.GG, la ruta local conserva la misma respuesta a la presión del enfrentamiento");
        Check(builds.EstimateEnemyDamage(match)?.PhysicalPercent is > 0,
            "la estimación de daño de la Grieta incluye campeones y compras rivales");

        var unspent = even with { Items = [3340] };
        Check(builds.Recommend(game, unspent, source).Starters.Select(item => item.Id).SequenceEqual([1056, 2003]),
            "un guardián de visión no oculta los objetos iniciales");
        var inventory = match with { Items = [1056, 3340, 3157, 3047] };
        var bought = builds.Recommend(game, inventory, source);
        Check(bought.Plan?.NextPurchaseId == 4646 &&
            !bought.Plan.Steps.Any(step => !step.Owned && (step.Item.Id == 3157 || OpGgBuildPage.IsBoot(step.Item.Id))),
            "el panel retira las botas y la defensa completadas y retoma la ruta principal");
        var started = builds.Recommend(game, match with { Items = [1056, 3145] }, source,
            builds.TrackPurchase(evenRoute.Plan, even, null));
        Check(started.Plan?.NextPurchaseId == 4646 && started.Immediate?.Item.Id == 2420 &&
            started.Plan.Steps.Any(step => step.Item.Id == 4646 && step.Detail == "En construcción"),
            "el componente ya comprado conserva la ruta y deja visible la compra defensiva");

        var adc = new GameContext(Mode.Grieta, "Jinx", RiftPosition.Bottom);
        var adcSource = source with
        {
            Champion = adc.Champion, Position = adc.Position,
            Groups = [new(OpGgBuildSection.Core, [[new(3072, "La Sanguinaria")]])]
        };
        var adcMatch = new RiftMatch([3032, 3031, 3094, 3036, 3026, 3006], [], null, [], ExtraBootSlot: true);
        Check(builds.Recommend(adc, adcMatch, adcSource) is { IsComplete: false, Plan.NextPurchaseId: 3072 } &&
            builds.Recommend(adc, adcMatch with { ExtraBootSlot = false }, adcSource).IsComplete,
            "las botas en el espacio de misión de tirador dejan sitio para otro objeto");
        Console.WriteLine("Grieta verificada con la API local simulada y Vladimir contra Tryndamere.");
        if (smoke)
            Smoke(fed, source, patch);
    }

    private static void Smoke(RiftBuildAdvice advice, OpGgBuildSnapshot source, string patch)
    {
        var bounds = new Int32Rect(-30000, -30000, 1600, 900);
        var shop = new Int32Rect(350, 100, 900, 600);
        var view = new BuildDisplay(bounds, 0, "Vladimir", Mode.Grieta, new(source, "Prueba"),
            Shop: shop, Plan: advice.Plan, ClientPatch: patch, EnemyDamage: new(75), Rift: advice);
        var panel = new BuildPanel(null);
        panel.Render(view, 215);
        panel.Measure(new Size(215, double.PositiveInfinity));
        var labels = ReadText(panel).ToArray();
        Check(labels.Contains("Build de Vladimir") && labels.Any(label => label.Contains("Tryndamere", StringComparison.Ordinal)) &&
            labels.Contains(advice.Immediate!.Item.Name) && labels.Contains("Reloj de Arena de Zhonya") &&
            labels.Contains("Punteras de Acero Revestidas") && labels.Contains("Daño rival estimado") &&
            labels.Contains("El mejor") && panel.DesiredSize.Width <= 215,
            "el panel compacto muestra el enfrentamiento, la compra urgente, la ruta y las botas");

        var overlay = new BuildOverlay { Left = bounds.X, Top = bounds.Y };
        try
        {
            overlay.Render(view);
            var handle = new WindowInteropHelper(overlay).Handle;
            var displayed = Native.Bounds(handle);
            Check(handle != 0 && overlay.IsVisible && displayed.Width > 0 && displayed.Height > 0 &&
                (displayed.X + displayed.Width <= bounds.X + shop.X || displayed.X >= bounds.X + shop.X + shop.Width),
                "la build de la Grieta se ubica junto a la tienda");
            overlay.Render(null);
            Check(!overlay.IsVisible, "el panel de la Grieta se oculta al cerrar la tienda");
        }
        finally { overlay.Close(); }
        Console.WriteLine("Panel WPF de la Grieta verificado junto a la tienda y en formato compacto.");
    }

    private static IEnumerable<string> ReadText(UIElement element) => element switch
    {
        TextBlock text => [text.Text],
        Panel panel => panel.Children.Cast<UIElement>().SelectMany(ReadText),
        Decorator { Child: { } child } => ReadText(child),
        _ => []
    };

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class MatchClient : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.RequestUri!.Segments[^1] switch
            {
                "gamestats" => """{"gameMode":"CLASSIC","mapNumber":11,"gameTime":385}""",
                "activeplayer" => """{"riotIdGameName":"Self","riotIdTagLine":"001"}""",
                "playerlist" => Players,
                _ => throw new InvalidOperationException($"Ruta de la API inesperada: {request.RequestUri.AbsolutePath}")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
