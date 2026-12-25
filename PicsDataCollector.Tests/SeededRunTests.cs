using System.Net;
using PicsDataCollector.Models;
using PicsDataCollector.Services;
using SteamKit2;
using Xunit;
using static PicsDataCollector.Tests.FetchAppsTests;

namespace PicsDataCollector.Tests;

// The workflow publishes a release whenever a run's map has a different digest from the previous one, so
// a run that got the same answers from Steam must write the same digest. Hourly runs seed from the
// previous map; a full run keeps only what the last map knew of apps Steam cannot answer for.
public sealed class SeededRunTests : IDisposable
{
    private const uint RedistributableAppId = 228980;
    private const uint SharedDepotId = 228981;

    // Games that list the shared redistributable depot. Each pair below swapped places in a live map
    // between two incremental runs that changed none of their relationships.
    private static readonly uint[] GamesSharingTheDepot = [433170, 623840, 676380, 851280, 973000, 1256800];

    private readonly string _folder = Directory.CreateTempSubdirectory().FullName;

    public void Dispose()
    {
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task SharedDepot_KeepsItsRelationshipOrder_WhenSeededRunsChangeNothingInIt()
    {
        string seedPath = Path.Combine(_folder, "full.json");
        DepotMappingService fullRun = new DepotMappingService(new SteamConnectionService());
        fullRun.ProcessAppDepots(RedistributableAppId, WithDepots(RedistributableAppId));
        foreach (uint gameId in GamesSharingTheDepot)
        {
            fullRun.ProcessAppDepots(gameId, DepotFromApp(gameId, SharedDepotId, RedistributableAppId));
        }
        fullRun.RebuildDerivedOwners();
        await new DataPersistenceService(seedPath).SaveMappingsAsync(fullRun, 42488606, [], []);

        // Steam reports one game of the depot as changed each hour, and its answer is the same as before.
        for (int run = 1; run <= 2; run++)
        {
            string outputPath = Path.Combine(_folder, $"incremental-{run}.json");
            (PicsJsonData? seed, uint _) = await new DataPersistenceService(seedPath).LoadExistingDataAsync();
            DataPersistenceService output = new DataPersistenceService(outputPath);
            (Dictionary<uint, HashSet<uint>> depotMappings, Dictionary<uint, string> appNames, Dictionary<uint, uint> depotOwners, Dictionary<uint, string> appTypes, Dictionary<uint, string> headerImages, Dictionary<uint, List<PicsDepotRelationship>> relationships, Dictionary<uint, DateTime> discoveredAt, _) =
                output.ExtractMappingsFromData(seed);
            DepotMappingService incrementalRun = new DepotMappingService(new SteamConnectionService());
            incrementalRun.LoadExistingMappings(depotMappings, appNames, depotOwners, appTypes, headerImages, relationships);
            uint changedGameId = GamesSharingTheDepot[run];
            incrementalRun.ProcessAppDepots(changedGameId, DepotFromApp(changedGameId, SharedDepotId, RedistributableAppId));
            incrementalRun.RebuildDerivedOwners();
            incrementalRun.RemoveAppsFromUnlistedDepots();
            await output.SaveMappingsAsync(incrementalRun, 42488606, discoveredAt, []);

            string seedOrder = string.Join(",", RelationshipSources(seed));
            (PicsJsonData? written, uint _) = await output.LoadExistingDataAsync();
            string writtenOrder = string.Join(",", RelationshipSources(written));
            Assert.True(
                seedOrder == writtenOrder,
                $"Seeded run {run} wrote depot {SharedDepotId}'s relationships in source app order {writtenOrder}; its seed listed the same relationships as {seedOrder}.");
            Assert.True(
                await PersistenceTests.DigestAsync(seedPath) == await PersistenceTests.DigestAsync(outputPath),
                $"Seeded run {run} changed nothing in any depot, yet its map's digest differs from its seed's, so the workflow would publish a release.");
            seedPath = outputPath;
        }
    }

    [Fact]
    public async Task FullRuns_WriteTheSameDigest_WhateverOrderTheAnswerPartsArriveIn()
    {
        // One answer split into three parts, the way Steam splits a large answer.
        uint[][] answerParts = [[RedistributableAppId, 433170], [623840, 676380], [851280, 973000, 1256800]];
        int[][] arrivalOrders = [[0, 1, 2], [0, 2, 1], [1, 0, 2], [1, 2, 0], [2, 0, 1], [2, 1, 0]];
        List<uint> appList = answerParts.SelectMany(part => part).Order().ToList();
        string firstPath = Path.Combine(_folder, "full-0.json");

        for (int i = 0; i < arrivalOrders.Length; i++)
        {
            int[] arrivalOrder = arrivalOrders[i];
            FakeSteam steam = new FakeSteam
            {
                Answer = id => id == RedistributableAppId ? WithDepots(id) : DepotFromApp(id, SharedDepotId, RedistributableAppId),
                ArrivalOrder = appIds => arrivalOrder.SelectMany(part => answerParts[part]).Where(appIds.Contains)
            };
            DepotMappingService fullRun = steam.Service();
            Assert.Empty((await fullRun.BuildDepotIndexAsync(appList, CancellationToken.None)).UnfetchedAppIds);
            string path = Path.Combine(_folder, $"full-{i}.json");
            await new DataPersistenceService(path).SaveMappingsAsync(fullRun, 42488606, [], []);

            (PicsJsonData? first, uint _) = await new DataPersistenceService(firstPath).LoadExistingDataAsync();
            (PicsJsonData? written, uint _) = await new DataPersistenceService(path).LoadExistingDataAsync();
            Assert.True(
                await PersistenceTests.DigestAsync(firstPath) == await PersistenceTests.DigestAsync(path),
                $"A full run whose answer parts arrived in order {string.Join(",", arrivalOrder)} wrote depot {SharedDepotId} with appIds {string.Join(",", written!.DepotMappings![SharedDepotId.ToString()].AppIds!)} and relationships from {string.Join(",", RelationshipSources(written))}; "
                + $"with parts in order {string.Join(",", arrivalOrders[0])} the same answers wrote appIds {string.Join(",", first!.DepotMappings![SharedDepotId.ToString()].AppIds!)} and relationships from {string.Join(",", RelationshipSources(first))}, so the digest differs and the workflow would publish a release.");
        }
    }

    // An hourly run also reads the other apps of a depot that an app newly lists. A full run reads every app anyway.
    [Fact]
    public async Task FullRunWithADepotOfTwoGames_AsksForEachGameOnce()
    {
        var steam = new FakeSteam
        {
            Answer = id => KeyValueText.Parse($$"""
                "{{id}}" { "common" { "name" "Game {{id}}" "type" "Game" } "depots" { "500" { "manifests" { "public" { "gid" "1" } } } } }
                """)
        };
        DepotMappingService service = steam.Service();

        await service.BuildDepotIndexAsync([60, 70], CancellationToken.None);

        Assert.Equal<uint>([60, 70], steam.Requests.SelectMany(ids => ids));
        Assert.Equal<uint>([60, 70], service.DepotMappings[500]);
    }

    [Fact]
    public async Task FullRunWithLeftOutApp_RestoresOnlyItsOwnDepotsAndDetails()
    {
        var names = new Dictionary<uint, string>
        {
            [433170] = "Left Out Shared Game",
            [623840] = "Other Shared Game",
            [999] = "Real Owner 999",
            [998] = "Old Owner 998",
            [777] = "Left Out Orphan Follow-Up"
        };
        var types = new Dictionary<uint, string>
        {
            [433170] = "game",
            [623840] = "game",
            [999] = "game",
            [998] = "game",
            [777] = "game"
        };
        var headerImages = new Dictionary<uint, string>
        {
            [433170] = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/433170/header.jpg",
            [999] = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/999/header.jpg",
            [998] = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/998/header.jpg",
            [777] = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/777/header.jpg"
        };
        var relationships = new Dictionary<uint, List<PicsDepotRelationship>>
        {
            [SharedDepotId] =
            [
                DepotIdentity.CreateRelationship(433170, SharedDepotId, null, null, true),
                DepotIdentity.CreateRelationship(623840, SharedDepotId, null, null, true)
            ],
            [887] = [DepotIdentity.CreateRelationship(101, 887, 998, null, true)],
            [778] = [DepotIdentity.CreateRelationship(777, 778, null, null, true)]
        };

        var steam = new FakeSteam
        {
            Answer = id => id switch
            {
                100 => DepotFromApp(100, 888, 999),
                4999 => DepotFromApp(4999, 5000, 777),
                _ => WithDepots(id)
            },
            Fails = ids => ids.Contains(433170u) || ids.Contains(999u) || ids.Contains(998u) || ids.Contains(777u)
        };
        DepotMappingService service = steam.Service();

        DepotMappingService.FetchResult mainResult = await service.BuildDepotIndexAsync([100, 433170, 998], CancellationToken.None);
        DepotMappingService.FetchResult orphanResult = await service.ResolveOrphanDepotsAsync([5000], CancellationToken.None);
        List<uint> leftOut = mainResult.LeftOutAppIds.Union(orphanResult.LeftOutAppIds).ToList();
        service.RestoreLeftOutApps(leftOut, names, types, headerImages, relationships);

        Assert.True(Program.CanSaveRun(incrementalOnly: false, seedHasDepots: true, mainResult.UnfetchedAppIds));
        Assert.Equal<uint>([433170], service.DepotMappings[SharedDepotId]);
        Assert.Equal("Left Out Shared Game", service.AppNames[433170]);
        Assert.Equal("game", service.AppTypes[433170]);
        Assert.Equal(headerImages[433170], service.AppHeaderImages[433170]);
        Assert.Equal([433170u], service.DepotRelationships[SharedDepotId].Keys);

        // App 100 wrote placeholder "App 999" during the scan; restoring replaces it with the seeded name.
        Assert.Equal("Real Owner 999", service.AppNames[999]);
        Assert.Equal("game", service.AppTypes[999]);
        Assert.Equal(headerImages[999], service.AppHeaderImages[999]);

        // App 998 only owned depot 887 for app 101 in the seed, so depot 887 does not come back.
        Assert.False(service.DepotMappings.ContainsKey(887));
        Assert.Equal("Old Owner 998", service.AppNames[998]);

        // Orphan follow-up 777 comes back with its own depot, name, type, picture link and relationship.
        Assert.Equal<uint>([777], service.DepotMappings[778]);
        Assert.Equal("Left Out Orphan Follow-Up", service.AppNames[777]);
        Assert.Equal("game", service.AppTypes[777]);
        Assert.Equal(headerImages[777], service.AppHeaderImages[777]);
        Assert.Equal([777u], service.DepotRelationships[778].Keys);
    }

    [Fact]
    public async Task FullRunWithRefusedApps_RestoresWhatTheLastMapKnew()
    {
        const string plainUrl = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/70/header.jpg";
        var names = new Dictionary<uint, string> { [60] = "Other Game", [70] = "Old Name", [80] = "Known Game" };
        var types = new Dictionary<uint, string> { [60] = "game", [70] = "game", [80] = "game" };
        var headerImages = new Dictionary<uint, string> { [70] = plainUrl };
        var relationships = new Dictionary<uint, List<PicsDepotRelationship>>
        {
            [71] = [DepotIdentity.CreateRelationship(70, 71, null, null, true)],
            [81] = [DepotIdentity.CreateRelationship(80, 81, null, null, true)],
            [500] =
            [
                DepotIdentity.CreateRelationship(60, 500, null, null, true),
                DepotIdentity.CreateRelationship(70, 500, null, null, true)
            ]
        };
        var steam = new FakeSteam
        {
            Answer = id => id switch
            {
                70 => Refused(id),
                80 => KeyValueText.Parse("""
                    "80" { "appid" "80" "public_only" "1" }
                    """),
                _ => WithDepots(id)
            }
        };
        DepotMappingService service = steam.Service();

        DepotMappingService.FetchResult result = await service.BuildDepotIndexAsync([60, 70, 80], CancellationToken.None);
        service.RestoreLeftOutApps(result.LeftOutAppIds, names, types, headerImages, relationships);

        Assert.True(service.DepotMappings.ContainsKey(71));
        Assert.Equal<uint>([70], service.DepotMappings[71]);
        Assert.Equal(70u, service.DepotOwners[71]);
        Assert.Equal([70u], service.DepotRelationships[71].Keys);
        Assert.Equal(plainUrl, service.AppHeaderImages[70]);
        // The refused answer still named the app, and the newer name stays.
        Assert.Equal("Deadlock", service.AppNames[70]);

        // The refused answer for app 80 held no name and no type.
        Assert.Equal<uint>([80], service.DepotMappings[81]);
        Assert.Equal("Known Game", service.AppNames[80]);
        Assert.Equal("game", service.AppTypes[80]);

        // App 60 was answered without depot 500, so only the refused app comes back on it.
        Assert.Equal<uint>([70], service.DepotMappings[500]);
        Assert.Empty(Program.CombinePendingAppIds(result, new DepotMappingService.FetchResult([], [])));
    }

    [Fact]
    public async Task FullRunWithAnAppWithoutText_KeepsWhatTheLastMapKnew_AndTheNextRunAsksForIt()
    {
        const string pictureUrl = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/80/abc/header.jpg";
        var names = new Dictionary<uint, string> { [60] = "Other Game", [80] = "Known Game" };
        var types = new Dictionary<uint, string> { [60] = "game", [80] = "game" };
        var headerImages = new Dictionary<uint, string> { [80] = pictureUrl };
        var relationships = new Dictionary<uint, List<PicsDepotRelationship>>
        {
            [81] = [DepotIdentity.CreateRelationship(80, 81, null, null, true)],
            [500] =
            [
                DepotIdentity.CreateRelationship(60, 500, null, null, true),
                DepotIdentity.CreateRelationship(80, 500, null, null, true)
            ]
        };
        var steam = new FakeSteam { Answer = id => id == 80 ? new KeyValue() : WithDepots(id) };
        DepotMappingService service = steam.Service();

        DepotMappingService.FetchResult result = await service.BuildDepotIndexAsync([60, 80], CancellationToken.None);
        service.RestoreLeftOutApps(result.LeftOutAppIds, names, types, headerImages, relationships);

        Assert.True(service.DepotMappings.ContainsKey(81));
        Assert.Equal(80u, service.DepotOwners[81]);
        // App 60 was answered without depot 500, so only the app without a text comes back on it.
        Assert.Equal<uint>([80], service.DepotMappings[500]);
        Assert.Equal("Known Game", service.AppNames[80]);
        Assert.Equal("game", service.AppTypes[80]);
        Assert.Equal(pictureUrl, service.AppHeaderImages[80]);
        Assert.Equal<uint>([80], Program.CombinePendingAppIds(result, new DepotMappingService.FetchResult([], [])));
    }

    [Fact]
    public async Task OwnerFirstSeenWithoutText_GetsItsDepotInTheNextRun()
    {
        // Game 10 lists depot 11, which app 900 lends it.
        bool textSent = false;
        var steam = new FakeSteam
        {
            Answer = id => id switch
            {
                10 => DepotFromApp(10, 11, 900),
                900 when !textSent => new KeyValue(),
                _ => WithDepots(id)
            }
        };
        DepotMappingService firstRun = steam.Service();
        DepotMappingService.FetchResult result = await firstRun.BuildDepotIndexAsync([10, 20], CancellationToken.None);
        var persistence = new DataPersistenceService(Path.Combine(_folder, "map.json"));
        await persistence.SaveMappingsAsync(firstRun, 5, [], Program.CombinePendingAppIds(result, new DepotMappingService.FetchResult([], [])));
        (PicsJsonData? seed, uint _) = await persistence.LoadExistingDataAsync();
        (Dictionary<uint, HashSet<uint>> depotMappings, Dictionary<uint, string> appNames, Dictionary<uint, uint> depotOwners, Dictionary<uint, string> appTypes, Dictionary<uint, string> headerImages, Dictionary<uint, List<PicsDepotRelationship>> relationships, _, List<uint> pendingAppIds) =
            persistence.ExtractMappingsFromData(seed);
        // Nothing is known about app 900 yet, so the one game that lists the depot names it.
        Assert.Equal(10u, depotOwners[11]);

        textSent = true;
        DepotMappingService nextRun = steam.Service();
        nextRun.LoadExistingMappings(depotMappings, appNames, depotOwners, appTypes, headerImages, relationships);
        await nextRun.BuildDepotIndexAsync(pendingAppIds, CancellationToken.None);

        Assert.Equal(900u, nextRun.DepotOwners[11]);
        Assert.Equal("Game 900", nextRun.AppNames[900]);
        Assert.Equal("game", nextRun.AppTypes[900]);
    }

    [Fact]
    public async Task FullRun_RestoresAnAppRefusedInTheOrphanPhase()
    {
        var steam = new FakeSteam { Answer = id => id == 70 ? Refused(id) : WithDepots(id) };
        DepotMappingService service = steam.Service();

        await service.BuildDepotIndexAsync([60], CancellationToken.None);
        DepotMappingService.FetchResult orphanResult = await service.ResolveOrphanDepotsAsync([71], CancellationToken.None);
        service.RestoreLeftOutApps(
            orphanResult.LeftOutAppIds,
            new Dictionary<uint, string> { [70] = "Old Name" },
            new Dictionary<uint, string> { [70] = "game" },
            [],
            new Dictionary<uint, List<PicsDepotRelationship>> { [71] = [DepotIdentity.CreateRelationship(70, 71, null, null, true)] });

        Assert.True(service.DepotMappings.ContainsKey(71));
        Assert.Equal<uint>([70], service.DepotMappings[71]);
    }

    [Fact]
    public async Task FullRun_AppRefusedFirstAndAnsweredLater_KeepsTheAnswer()
    {
        bool granted = false;
        var steam = new FakeSteam { Answer = id => id == 70 && !granted ? Refused(id) : WithDepots(id) };
        DepotMappingService service = steam.Service();

        await service.BuildDepotIndexAsync([60, 70], CancellationToken.None);
        granted = true;
        await service.ResolveOrphanDepotsAsync([71], CancellationToken.None);
        service.RestoreLeftOutApps(
            [],
            new Dictionary<uint, string> { [70] = "Old Name" },
            new Dictionary<uint, string> { [70] = "game" },
            [],
            new Dictionary<uint, List<PicsDepotRelationship>> { [75] = [DepotIdentity.CreateRelationship(70, 75, null, null, true)] });

        Assert.Equal<uint>([70], service.DepotMappings[71]);
        Assert.False(service.DepotMappings.ContainsKey(75));
    }

    [Fact]
    public async Task FullRun_AnswerWithoutNameAndType_KeepsTheLastMapsDetailsAndTheNewDepots()
    {
        const string hashedUrl = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/70/53102adf431b15696af222c482939ba449c7169e/header.jpg";
        var steam = new FakeSteam
        {
            Answer = id => id == 70
                ? KeyValueText.Parse("""
                    "70" { "depots" { "71" { "manifests" { "public" { "gid" "1" } } } } }
                    """)
                : WithDepots(id)
        };
        DepotMappingService service = steam.Service();

        DepotMappingService.FetchResult result = await service.BuildDepotIndexAsync([60, 70], CancellationToken.None);
        service.RestoreLeftOutApps(
            result.LeftOutAppIds,
            new Dictionary<uint, string> { [60] = "Old Name", [70] = "Known Game" },
            new Dictionary<uint, string> { [60] = "demo", [70] = "game" },
            new Dictionary<uint, string> { [70] = hashedUrl },
            new Dictionary<uint, List<PicsDepotRelationship>> { [75] = [DepotIdentity.CreateRelationship(70, 75, null, null, true)] });

        Assert.Equal("Known Game", service.AppNames[70]);
        Assert.Equal("game", service.AppTypes[70]);
        Assert.Equal(hashedUrl, service.AppHeaderImages[70]);
        Assert.Equal<uint>([70], service.DepotMappings[71]);
        Assert.False(service.DepotMappings.ContainsKey(75));
        // App 60's answer had a name and a type, so both stay.
        Assert.Equal("Game 60", service.AppNames[60]);
        Assert.Equal("game", service.AppTypes[60]);
    }

    [Theory]
    [InlineData(1_441, false)]
    [InlineData(45_357, true)]
    public async Task FullRun_PlainLinkForKnownAppWithoutLink_RequiresHeaderImageCheck(int length, bool accepted)
    {
        var handler = new HeaderImageTests.HeadAnswer(HttpStatusCode.OK, length);
        var service = new DepotMappingService(
            appIds => Task.FromResult<(bool Complete, List<DepotMappingService.PicsApp>? Apps)>((
                true,
                appIds.Select(id => new DepotMappingService.PicsApp(id, KeyValueText.Parse($$"""
                    "{{id}}" { "common" { "name" "Test game" "type" "game" "header_image" "header.jpg" } "depots" { "71" { "manifests" { "public" { "gid" "1" } } } } }
                    """), new byte[20])).ToList())),
            () => Task.CompletedTask,
            new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
            TextWriter.Null);
        service.NoteAppsWithoutHeaderImage(new Dictionary<uint, string> { [70] = "Test game" }, new Dictionary<uint, string>());

        await service.BuildDepotIndexAsync([70], CancellationToken.None);

        Assert.False(service.AppHeaderImages.ContainsKey(70));

        await service.ValidateHeaderImagesAsync(CancellationToken.None);

        Assert.Equal(accepted, service.AppHeaderImages.ContainsKey(70));
    }

    private static List<uint> RelationshipSources(PicsJsonData? map)
    {
        return map!.DepotMappings![SharedDepotId.ToString()].Relationships!
            .Select(relationship => relationship.SourceAppId)
            .ToList();
    }
}
