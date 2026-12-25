using System.Text.Json;
using System.Text.Json.Nodes;
using PicsDataCollector.Models;
using PicsDataCollector.Services;
using SteamKit2;
using Xunit;
using static PicsDataCollector.Tests.FetchAppsTests;

namespace PicsDataCollector.Tests;

// Steam moves depot 101 from game 50 to game 100. The old game has the lower ID, so it names the depot for as long
// as the list holds both. Each hourly run reads only the apps Steam names as changed, and starts from the file of the
// run before it.
public sealed class MovedDepotTests : IDisposable
{
    private const uint OldGame = 50;
    private const uint NewGame = 100;
    private const uint OtherGame = 200;
    private const uint Lender = 900;
    private const uint MovedDepot = 101;

    private const string Seed = """
        {
          "metadata": { "version": "1.1", "lastChangeNumber": 3 },
          "depotMappings": {
            "51": {
              "ownerId": 50, "appIds": [50], "appNames": ["Game 50"], "appTypes": ["game"], "appHeaderImages": [""],
              "relationships": [ { "sourceAppId": 50, "hasPublicManifest": true } ],
              "discoveredAt": "2026-12-01T00:00:00Z"
            },
            "101": {
              "ownerId": 50, "appIds": [50], "appNames": ["Game 50"], "appTypes": ["game"], "appHeaderImages": [""],
              "relationships": [ { "sourceAppId": 50, "hasPublicManifest": true } ],
              "discoveredAt": "2026-12-02T00:00:00Z"
            }
          }
        }
        """;

    private readonly string _folder = Directory.CreateTempSubdirectory().FullName;
    private readonly Dictionary<uint, KeyValue> _answers = new()
    {
        [OldGame] = Game(OldGame, 51, MovedDepot),
        [NewGame] = Game(NewGame, 102),
        [OtherGame] = Game(OtherGame, 201)
    };
    private readonly FakeSteam _steam = new();

    public MovedDepotTests()
    {
        _steam.Answer = id => _answers.TryGetValue(id, out KeyValue? answer) ? answer : WithDepots(id);
        File.WriteAllText(MapPath, Seed);
    }

    private string MapPath => Path.Combine(_folder, "map.json");

    public void Dispose()
    {
        Directory.Delete(_folder, recursive: true);
    }

    [Theory]
    [InlineData(OldGame, NewGame)]
    [InlineData(NewGame, OldGame)]
    public async Task BothGamesInOneRun_NamesTheNewGame(uint readFirst, uint readSecond)
    {
        _answers[OldGame] = Game(OldGame, 51);
        _answers[NewGame] = Game(NewGame, 102, MovedDepot);

        PicsJsonData map = await RunHourlyAsync(readFirst, readSecond);

        AssertNamedByAlone(map, NewGame);
        Assert.Equal(["51", "101", "102"], map.DepotMappings!.Keys.OrderBy(uint.Parse));
        Assert.Equal(new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc), map.DepotMappings["101"].DiscoveredAt);
    }

    [Fact]
    public async Task OldGameDropsItFirst_KeepsTheOldNameUntilTheNewGameListsIt()
    {
        _answers[OldGame] = Game(OldGame, 51);
        PicsJsonData between = await RunHourlyAsync(OldGame);
        AssertNamedByAlone(between, OldGame);

        _answers[NewGame] = Game(NewGame, 102, MovedDepot);
        PicsJsonData map = await RunHourlyAsync(NewGame);

        AssertNamedByAlone(map, NewGame);
    }

    [Fact]
    public async Task NewGameListsItFirst_NamesTheNewGameOnceTheOldGameDropsIt()
    {
        _answers[NewGame] = Game(NewGame, 102, MovedDepot);
        PicsJsonData between = await RunHourlyAsync(NewGame);
        Assert.Equal<uint>([OldGame, NewGame], between.DepotMappings!["101"].AppIds!);

        _answers[OldGame] = Game(OldGame, 51);
        PicsJsonData map = await RunHourlyAsync(OldGame);

        AssertNamedByAlone(map, NewGame);
    }

    [Fact]
    public async Task OldGameThatCannotBeRead_IsPendingAndTheNextRunNamesTheNewGame()
    {
        _answers[OldGame] = Game(OldGame, 51);
        await RunHourlyAsync(OldGame);
        _answers[NewGame] = Game(NewGame, 102, MovedDepot);
        _steam.Fails = ids => ids.Contains(OldGame);

        PicsJsonData between = await RunHourlyAsync(NewGame);
        Assert.Equal<uint>([OldGame], between.Metadata!.PendingAppIds);
        Assert.Equal(OldGame, between.DepotMappings!["101"].OwnerId);

        _steam.Fails = _ => false;
        PicsJsonData map = await RunHourlyAsync();

        AssertNamedByAlone(map, NewGame);
        Assert.Empty(map.Metadata!.PendingAppIds);
    }

    // The first answer holds no depot block. Steam refused the token for the second one, so it can leave depots out.
    [Theory]
    [InlineData("""
        "50" { "common" { "name" "Game 50" "type" "Game" } }
        """)]
    [InlineData("""
        "50" { "public_only" "1" "common" { "name" "Game 50" "type" "Game" } "depots" { "51" { "manifests" { "public" { "gid" "1" } } } } }
        """)]
    public async Task AnswerThatDoesNotShowTheDepots_TakesNothingOff(string answer)
    {
        _answers[OldGame] = KeyValueText.Parse(answer);
        _answers[NewGame] = Game(NewGame, 102, MovedDepot);

        PicsJsonData map = await RunHourlyAsync(OldGame, NewGame);

        Assert.Equal<uint>([OldGame, NewGame], map.DepotMappings!["101"].AppIds!);
        Assert.Equal(OldGame, map.DepotMappings["101"].OwnerId);
        Assert.Equal<uint>([OldGame], map.DepotMappings["51"].AppIds!);
    }

    [Fact]
    public async Task ListedDepotThatTheScanSkips_StaysWithItsGame()
    {
        _answers[OldGame] = KeyValueText.Parse("""
            "50" { "common" { "name" "Game 50" "type" "Game" } "depots" {
              "51" { "manifests" { "public" { "gid" "1" } } }
              "101" { "manifests" { "public" { "gid" "1" "size" "0" "download" "0" } } } } }
            """);
        _answers[NewGame] = Game(NewGame, 102, MovedDepot);

        PicsJsonData map = await RunHourlyAsync(OldGame, NewGame);

        Assert.Equal<uint>([OldGame, NewGame], map.DepotMappings!["101"].AppIds!);
        Assert.Equal(OldGame, map.DepotMappings["101"].OwnerId);
    }

    [Fact]
    public async Task DepotNewlyListedAsLent_ReadsNoOtherAppOfIt()
    {
        _answers[NewGame] = DepotFromApp(NewGame, MovedDepot, Lender);

        await RunHourlyAsync(NewGame);

        Assert.DoesNotContain(OldGame, _steam.Requests.SelectMany(ids => ids));
    }

    [Fact]
    public async Task DepotThatStoredAppsBorrow_ReadsNoneOfThemWhenAnAppNewlyListsIt()
    {
        _answers[OldGame] = DepotFromApp(OldGame, MovedDepot, Lender);
        await RunHourlyAsync(OldGame);
        _steam.Requests.Clear();
        _answers[NewGame] = Game(NewGame, 102, MovedDepot);

        await RunHourlyAsync(NewGame);

        Assert.DoesNotContain(OldGame, _steam.Requests.SelectMany(ids => ids));
    }

    // The lender is in the depot's app list only because the old game borrows the depot from it.
    [Fact]
    public async Task BorrowedDepotThatMoves_LeavesNoLenderBehind()
    {
        _answers[OldGame] = DepotFromApp(OldGame, MovedDepot, Lender);
        PicsJsonData between = await RunHourlyAsync(OldGame);
        Assert.Equal(Lender, between.DepotMappings!["101"].OwnerId);
        _answers[OldGame] = Game(OldGame, 51);
        _answers[NewGame] = Game(NewGame, 102, MovedDepot);

        PicsJsonData map = await RunHourlyAsync(OldGame, NewGame);

        AssertNamedByAlone(map, NewGame);
    }

    [Fact]
    public async Task LenderThatDropsTheDepot_StaysListedWhileAGameBorrowsIt()
    {
        _answers[Lender] = Game(Lender, 901, MovedDepot);
        _answers[NewGame] = DepotFromApp(NewGame, MovedDepot, Lender);
        await RunHourlyAsync(OldGame, NewGame, Lender);
        _answers[OldGame] = Game(OldGame, 51);
        _answers[Lender] = Game(Lender, 901);

        PicsJsonData map = await RunHourlyAsync(OldGame, Lender);

        Assert.Equal<uint>([Lender, NewGame], map.DepotMappings!["101"].AppIds!);
        Assert.Equal(Lender, map.DepotMappings["101"].OwnerId);
        Assert.Equal<uint>([NewGame], map.DepotMappings["101"].Relationships!.Select(relationship => relationship.SourceAppId));
    }

    [Fact]
    public async Task DepotThatEveryAppDrops_StaysInTheListWithItsApps()
    {
        _answers[OtherGame] = Game(OtherGame, 201, MovedDepot);
        await RunHourlyAsync(OtherGame);
        _answers[OldGame] = Game(OldGame, 51);
        _answers[OtherGame] = Game(OtherGame, 201);

        PicsJsonData map = await RunHourlyAsync(OldGame, OtherGame);

        Assert.Equal<uint>([OldGame, OtherGame], map.DepotMappings!["101"].AppIds!);
        Assert.Equal(OldGame, map.DepotMappings["101"].OwnerId);

        _answers[NewGame] = Game(NewGame, 102, MovedDepot);
        AssertNamedByAlone(await RunHourlyAsync(NewGame), NewGame);
    }

    [Fact]
    public async Task MovedDepot_KeepsTheFieldsOfTheFile()
    {
        await RunHourlyAsync(OldGame);
        List<string> before = await DepotFieldsAsync();
        _answers[OldGame] = Game(OldGame, 51);
        _answers[NewGame] = Game(NewGame, 102, MovedDepot);

        await RunHourlyAsync(OldGame, NewGame);

        Assert.Equal(before, await DepotFieldsAsync());
    }

    private static KeyValue Game(uint id, params uint[] depotIds)
    {
        string depots = string.Join(" ", depotIds.Select(depotId => $$"""
            "{{depotId}}" { "manifests" { "public" { "gid" "1" } } }
            """));
        return KeyValueText.Parse($$"""
            "{{id}}" { "common" { "name" "Game {{id}}" "type" "Game" } "depots" { {{depots}} } }
            """);
    }

    // The steps of an hourly run between the login and the header picture check, with the file as start and as result.
    private async Task<PicsJsonData> RunHourlyAsync(params uint[] changedAppIds)
    {
        var persistence = new DataPersistenceService(MapPath);
        (PicsJsonData? seed, uint changeNumber) = await persistence.LoadExistingDataAsync();
        (Dictionary<uint, HashSet<uint>> depotMappings, Dictionary<uint, string> appNames, Dictionary<uint, uint> depotOwners, Dictionary<uint, string> appTypes, Dictionary<uint, string> headerImages, Dictionary<uint, List<PicsDepotRelationship>> relationships, Dictionary<uint, DateTime> discoveredAt, List<uint> seedPendingAppIds) =
            persistence.ExtractMappingsFromData(seed);
        DepotMappingService service = _steam.Service();
        service.LoadExistingMappings(depotMappings, appNames, depotOwners, appTypes, headerImages, relationships);
        (uint finalChangeNumber, List<uint> appIds) = await Program.ReadAppListAsync(
            () => Task.FromResult(changeNumber + 1),
            () => Task.FromResult((changedAppIds.ToList(), false)),
            seedPendingAppIds,
            appNames.Keys);

        DepotMappingService.FetchResult result = await service.BuildDepotIndexAsync(appIds, CancellationToken.None);
        service.RemoveAppsFromUnlistedDepots();
        List<uint> pendingAppIds = Program.CombinePendingAppIds(result, new DepotMappingService.FetchResult([], []));
        await persistence.SaveMappingsAsync(service, finalChangeNumber, discoveredAt, pendingAppIds);

        (PicsJsonData? written, _) = await persistence.LoadExistingDataAsync();
        return written!;
    }

    private async Task<List<string>> DepotFieldsAsync()
    {
        JsonNode map = JsonNode.Parse(await File.ReadAllTextAsync(MapPath))!;
        JsonObject depot = map["depotMappings"]!["101"]!.AsObject();
        JsonObject relationship = depot["relationships"]![0]!.AsObject();
        return depot.Concat(relationship)
            .Select(field => $"{field.Key}: {field.Value?.GetValueKind() ?? JsonValueKind.Null}")
            .ToList();
    }

    private static void AssertNamedByAlone(PicsJsonData map, uint game)
    {
        PicsDepotMapping depot = map.DepotMappings!["101"];
        Assert.Equal(game, depot.OwnerId);
        Assert.Equal<uint>([game], depot.AppIds!);
        Assert.Equal([$"Game {game}"], depot.AppNames!);
        Assert.Equal<uint>([game], depot.Relationships!.Select(relationship => relationship.SourceAppId));
    }
}
