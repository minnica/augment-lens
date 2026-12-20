using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Aumentos;

internal static class BuildTests
{
    internal static async Task Run(Ratings ratings)
    {
        const string patch = "16.23";
        const string prior = "16.22";
        var catalog = ratings.Catalog with { Patch = patch };
        var zyra = new GameContext(Mode.Caos, "Zyra");
        var elise = new GameContext(Mode.Arena, "Elise");
        var mayhemHtml = Page(zyra, patch,
            Table("Objetos iniciales", [Item(2031, "Poción Reutilizable"), Item(3802, "Capítulo Perdido")]),
            Table("Botas", [Item(3020, "Botas del Hechicero")], [Item(3158, "Botas Jonias de la Lucidez")]),
            Table("Builds principales", [Item(2503, "Antorcha de Fuegoscuro"), Item(6653, "El Tormento de Liandry"),
                Item(3116, "Cetro de Cristal de Rylai")],
                [Item(2503, "Antorcha de Fuegoscuro"), Item(3116, "Cetro de Cristal de Rylai"), Item(6653, "El Tormento de Liandry")],
                [Item(3118, "Ignorado")]),
            Table("Sinergias", [Item(9999, "Ignorado")]));
        var mayhem = OpGgBuildPage.Read(mayhemHtml, zyra, patch);
        Check(mayhem is { IsPrevious: false, SourcePatch: patch, Groups.Length: 3 } &&
            mayhem.Groups.Single(group => group.Section == OpGgBuildSection.Start).Choices.Single()[1].Name == "Capítulo Perdido",
            "los objetos iniciales de Caos conservan sus nombres localizados");
        var core = mayhem.Groups.Single(group => group.Section == OpGgBuildSection.Core).Choices;
        Check(core.Length == 2 && core[0].Select(item => item.Id).SequenceEqual([2503, 6653, 3116]) &&
            core[1].Select(item => item.Id).SequenceEqual([2503, 3116, 6653]),
            "las dos rutas conservan el orden de los objetos de OP.GG");

        var arenaHtml = Page(elise, prior,
            Table("Objetos iniciales"),
            Table("Builds principales", [Item(223020, "Botas del Hechicero")], [Item(223158, "Botas Jonias de la Lucidez")]),
            Table("Objetos prismáticos", [Item(444636, "Cosechador Nocturno")]),
            Table("Builds principales", [Item(224645, "Lumbría"), Item(223089, "Sombrero Mortífero de Rabadon"),
                Item(223135, "Báculo del Vacío")]));
        var arena = OpGgBuildPage.Read(arenaHtml, elise, patch);
        Check(arena.IsPrevious && arena.Groups.Select(group => group.Section)
            .SequenceEqual([OpGgBuildSection.Boots, OpGgBuildSection.Core, OpGgBuildSection.Prismatic]) &&
            arena.Groups.Single(group => group.Section == OpGgBuildSection.Boots).Choices[0][0].Id == 223020,
            "Arena separa sus botas de las rutas principales y conserva los prismáticos");
        Reject(arenaHtml, zyra, "una página de otro modo o campeón se rechaza");
        Reject(arenaHtml.Replace("parche 16.22", "parche 16.21"), elise, "un parche demasiado antiguo se rechaza");
        Reject(arenaHtml.Replace("parche 16.22", "parche 16.24"), elise, "un parche futuro se rechaza");

        using var directory = new TemporaryFolder();
        var firstPage = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = new Handler((_, token) => firstPage.Task.WaitAsync(token));
        using var http = new HttpClient(server);
        var provider = new OpGgBuilds(catalog, directory.Path, http);
        Check(provider.Current(zyra, default).Data is null, "la consulta inicial deja libre al overlay");
        var read = provider.ForCaptureAsync(zyra, default);
        var simultaneousRead = provider.ForCaptureAsync(zyra with { Champion = "zyra" }, default);
        firstPage.SetResult(Ok(mayhemHtml));
        var downloaded = await read;
        Check(downloaded.Data is { IsPrevious: false } && (await simultaneousRead).Data == downloaded.Data &&
            server.Requests == 1 && provider.SourceUrl == OpGgBuildPage.Address(zyra).AbsoluteUri,
            "una sola descarga para el mismo campeón y acceso a la página de origen");

        var nextServer = new Handler((_, _) => Task.FromResult(Ok(arenaHtml.Replace("parche 16.22", "parche 16.23"))));
        using var nextHttp = new HttpClient(nextServer);
        var restarted = new OpGgBuilds(catalog, directory.Path, nextHttp);
        Check((await restarted.ForCaptureAsync(zyra, default)).Data is { IsPrevious: false } && nextServer.Requests == 0,
            "la build del parche vigente reusa su copia en disco");
        var arenaCache = Path.Combine(directory.Path, "opgg-builds", patch, "Arena-elise.json");
        File.WriteAllText(arenaCache, JsonSerializer.Serialize(arena with { FetchedAt = DateTimeOffset.UtcNow.AddHours(-1) }));
        Check((await restarted.ForCaptureAsync(elise, default)).Data is { IsPrevious: false } && nextServer.Requests == 1,
            "el parche vigente reemplaza la build anterior");

        var blocked = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        using var offlineHttp = new HttpClient(blocked);
        File.WriteAllText(arenaCache, JsonSerializer.Serialize(arena with { FetchedAt = DateTimeOffset.UtcNow.AddHours(-1) }));
        var fallback = await new OpGgBuilds(catalog, directory.Path, offlineHttp).ForCaptureAsync(elise, default);
        Check(fallback.Data is { IsPrevious: true } && fallback.Status.Contains("Parche anterior 26.22") &&
            fallback.Status.Contains("Copia guardada") && blocked.Requests == 1,
            "si falla OP.GG se identifica la copia del parche inmediatamente anterior");
        var unavailable = new Handler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        using var unavailableHttp = new HttpClient(unavailable);
        var failedBuilds = new OpGgBuilds(catalog, directory.Path, unavailableHttp);
        var amumu = new GameContext(Mode.Caos, "Amumu");
        var failed = await failedBuilds.ForCaptureAsync(amumu, default);
        Check(failed.Data is null && failed.Status.Contains("(500)") &&
            await failedBuilds.ForCaptureAsync(amumu, default) == failed && unavailable.Requests == 1,
            "el error 500 sin caché deja el diagnóstico disponible y espera antes de reintentar");

        var top = new GameContext(Mode.Grieta, "Vladimir", RiftPosition.Top);
        var mid = top with { Position = RiftPosition.Mid };
        var topPage = Page(top, patch, Table("Builds Table", [Item(4646, "Descarga Tormentosa"), Item(3089, "Sombrero Mortífero de Rabadon")]),
            Table("Depth <!-- -->4<!-- --> Items Table", [Item(3157, "Reloj de Arena de Zhonya")]),
            Table("Depth <!-- -->5<!-- --> Items Table", [Item(3135, "Báculo del Vacío")]));
        var midPage = Page(mid, patch, Table("Builds Table", [Item(4629, "Impulso Cósmico")]));
        var riftServer = new Handler((request, _) =>
            Task.FromResult(Ok(request.RequestUri == OpGgBuildPage.Address(top) ? topPage : midPage)));
        using var riftHttp = new HttpClient(riftServer);
        var riftProvider = new OpGgBuilds(catalog, directory.Path, riftHttp);
        var topBuild = await riftProvider.ForCaptureAsync(top, default);
        var midBuild = await riftProvider.ForCaptureAsync(mid, default);
        Check(topBuild.Data is { Position: RiftPosition.Top } topRoute &&
            topRoute.Groups.Single(group => group.Section == OpGgBuildSection.Core).Choices[0].Select(item => item.Id)
                .SequenceEqual([4646, 3089]) &&
            topRoute.Groups.Single(group => group.Section == OpGgBuildSection.Late).Choices[0].Select(item => item.Id)
                .SequenceEqual([3157, 3135]) &&
            midBuild.Data is { Position: RiftPosition.Mid } midRoute &&
            midRoute.Groups.Single().Choices[0][0].Id == 4629 && riftServer.Requests == 2,
            "la Grieta conserva el orden de compra y separa los datos por posición");
        Reject(topPage, mid, "la página de otra posición se rechaza, incluso con el mismo campeón");
        var riftRestarted = new OpGgBuilds(catalog, directory.Path, riftHttp);
        Check((await riftRestarted.ForCaptureAsync(top, default)).Data?.Position == RiftPosition.Top &&
            (await riftRestarted.ForCaptureAsync(mid, default)).Data?.Position == RiftPosition.Mid &&
            riftServer.Requests == 2, "la caché de una posición no sustituye la de otra");
        var nextCatalog = catalog with { Patch = "16.24" };
        var riftOffline = new OpGgBuilds(nextCatalog, directory.Path, offlineHttp);
        var priorTop = await riftOffline.ForCaptureAsync(top, default);
        Check(priorTop.Data is { Position: RiftPosition.Top, IsPrevious: true, SourcePatch: patch } &&
            priorTop.Status.Contains("Parche anterior 26.23") &&
            priorTop.Data.Groups.First().Choices[0][0].Id == 4646,
            "la Grieta recupera únicamente la copia de la misma posición del parche anterior");
        Console.WriteLine("Builds de OP.GG verificadas para ARAM Caos, Arena y la Grieta por posición.");

        static void Reject(string html, GameContext game, string message)
        {
            try { OpGgBuildPage.Read(html, game, patch); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException(message);
        }
    }

    private static string Page(GameContext game, string patch, params string[] tables) =>
        $"""<title>Build de {game.Champion}, parche {patch}</title><link href="{OpGgBuildPage.Address(game)}" rel="canonical">{string.Concat(tables)}""";

    private static string Table(string title, params string[][] rows) =>
        $"<table><caption>{title}</caption><thead><tr><th>{title}</th></tr></thead><tbody>" +
        string.Concat(rows.Select(items => $"<tr><td>{string.Concat(items)}</td><td>20 %</td></tr>")) + "</tbody></table>";

    private static string Item(int id, string name) =>
        $"""<img alt="{name}" src="https://opgg-static.akamaized.net/meta/images/lol/16.23.1/item/{id}.png?w=64">""";

    private static HttpResponseMessage Ok(string html) => new(HttpStatusCode.OK) { Content = new StringContent(html) };

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            return send(request, cancellationToken);
        }
    }

    private sealed class TemporaryFolder : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("Aumentos-BuildTests-").FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }
}
