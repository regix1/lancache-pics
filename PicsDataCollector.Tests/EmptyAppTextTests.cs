using PicsDataCollector.Models;
using PicsDataCollector.Services;
using SteamKit2;
using Xunit;
using static PicsDataCollector.Tests.FetchAppsTests;

namespace PicsDataCollector.Tests;

// Steam can answer one app of a request without its text while the other apps of the same answer have depots.
// SteamKit2 hands such an app over as an empty KeyValue. It was not read, so it is stored under no made-up name
// or type, the next run asks for it again, and a full run keeps what the last map knew of it.
public sealed class EmptyAppTextTests : IDisposable
{
    private const string MainList = "the app list";
    private const string FollowUps = "the apps that answers name";
    private const string OrphanFollowUps = "the apps that answers to orphan candidates name";
    private const uint EmptyAppId = 20;

    private readonly string _folder = Directory.CreateTempSubdirectory().FullName;

    public void Dispose()
    {
        Directory.Delete(_folder, recursive: true);
    }

    [Theory]
    [InlineData(MainList)]
    [InlineData(FollowUps)]
    [InlineData(OrphanFollowUps)]
    public async Task AppWithoutText_IsNotStored_AndTheNextRunAsksForIt(string askedWith)
    {
        var steam = new FakeSteam
        {
            // Apps 20 and 21 are always asked for together, and app 21 has depots.
            Answer = id => id switch
            {
                EmptyAppId => new KeyValue(),
                10 or 4998 => DepotFromApp(id, id + 100, EmptyAppId),
                11 or 4999 => DepotFromApp(id, id + 100, 21),
                _ => WithDepots(id)
            }
        };
        DepotMappingService service = steam.Service();
        List<uint> appIds = askedWith switch
        {
            MainList => [EmptyAppId, 21],
            FollowUps => [10, 11],
            _ => [30]
        };

        DepotMappingService.FetchResult mainResult = await service.BuildDepotIndexAsync(appIds, CancellationToken.None);
        DepotMappingService.FetchResult orphanResult = askedWith == OrphanFollowUps
            ? await service.ResolveOrphanDepotsAsync([5000], CancellationToken.None)
            : new DepotMappingService.FetchResult([], []);

        Assert.Contains(steam.Requests, request => request.Contains(EmptyAppId) && request.Contains(21u));
        Assert.Equal("Game 21", service.AppNames[21]);
        Assert.False(
            service.AppTypes.ContainsKey(EmptyAppId),
            $"Steam gave no text for app {EmptyAppId} of {askedWith}, and it was stored as \"{service.AppNames.GetValueOrDefault(EmptyAppId)}\" of type \"{service.AppTypes.GetValueOrDefault(EmptyAppId)}\".");

        // Steam reports no changed app to the next run, which now gets every text.
        var persistence = new DataPersistenceService(Path.Combine(_folder, "map.json"));
        await persistence.SaveMappingsAsync(service, 5, [], Program.CombinePendingAppIds(mainResult, orphanResult));
        (PicsJsonData? seed, uint _) = await persistence.LoadExistingDataAsync();
        (Dictionary<uint, HashSet<uint>> depotMappings, Dictionary<uint, string> appNames, Dictionary<uint, uint> depotOwners, Dictionary<uint, string> appTypes, Dictionary<uint, string> headerImages, Dictionary<uint, List<PicsDepotRelationship>> relationships, _, List<uint> pendingAppIds) =
            persistence.ExtractMappingsFromData(seed);
        var nextSteam = new FakeSteam();
        DepotMappingService nextRun = nextSteam.Service();
        nextRun.LoadExistingMappings(depotMappings, appNames, depotOwners, appTypes, headerImages, relationships);
        (uint _, List<uint> nextAppIds) = await Program.ReadAppListAsync(
            () => Task.FromResult(5u),
            () => Task.FromResult<(List<uint> AppIds, bool IsAppList)>(([], false)),
            pendingAppIds,
            appNames.Keys);
        await nextRun.BuildDepotIndexAsync(nextAppIds, CancellationToken.None);

        Assert.True(
            nextSteam.Requests.Any(request => request.Contains(EmptyAppId)),
            $"Steam gave no text for app {EmptyAppId} of {askedWith}, and the next run did not ask for it again.");
        Assert.Equal("Game 20", nextRun.AppNames[EmptyAppId]);
        Assert.Contains(EmptyAppId, nextRun.DepotMappings[21]);
    }

    [Fact]
    public async Task FullRunWithoutTheTextOfAKnownApp_KeepsItsDepot()
    {
        var steam = new FakeSteam { Answer = id => id == EmptyAppId ? new KeyValue() : WithDepots(id) };
        DepotMappingService service = steam.Service();

        DepotMappingService.FetchResult result = await service.BuildDepotIndexAsync([EmptyAppId, 30], CancellationToken.None);
        service.RestoreLeftOutApps(
            result.LeftOutAppIds,
            new Dictionary<uint, string> { [EmptyAppId] = "Known Game" },
            new Dictionary<uint, string> { [EmptyAppId] = "game" },
            [],
            new Dictionary<uint, List<PicsDepotRelationship>> { [21] = [DepotIdentity.CreateRelationship(EmptyAppId, 21, null, null, true)] });

        Assert.True(Program.CanSaveRun(incrementalOnly: false, seedHasDepots: true, result.UnfetchedAppIds));
        Assert.True(
            service.DepotMappings.ContainsKey(21),
            $"Steam gave no text for app {EmptyAppId}, and the full run saved a map without its depot 21, which the last map had.");
        Assert.Equal<uint>([EmptyAppId], service.DepotMappings[21]);
        Assert.Equal("Known Game", service.AppNames[EmptyAppId]);
        Assert.Equal("game", service.AppTypes[EmptyAppId]);
    }
}
