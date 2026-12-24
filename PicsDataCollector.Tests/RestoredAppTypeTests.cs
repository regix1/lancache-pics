using PicsDataCollector.Models;
using PicsDataCollector.Services;
using Xunit;
using static PicsDataCollector.Services.DepotMappingService;
using static PicsDataCollector.Tests.FetchAppsTests;

namespace PicsDataCollector.Tests;

public sealed class RestoredAppTypeTests
{
    [Fact]
    public async Task FullRun_OmittedOwnerApp_RestoresTypeAndKeepsOwner()
    {
        var names = new Dictionary<uint, string>
        {
            [60] = "Borrower",
            [90] = "Owner Game"
        };
        var types = new Dictionary<uint, string>
        {
            [60] = "game",
            [90] = "game"
        };
        var headerImages = new Dictionary<uint, string>();
        var relationships = new Dictionary<uint, List<PicsDepotRelationship>>
        {
            [61] = [DepotIdentity.CreateRelationship(60, 61, 90, null, true)]
        };
        var steam = new FakeSteam
        {
            Answer = id => id == 60 ? DepotFromApp(60, 61, 90) : WithDepots(id),
            ArrivalOrder = appIds => appIds.Where(id => id != 90u)
        };
        DepotMappingService service = steam.Service();

        FetchResult result = await service.BuildDepotIndexAsync([60], CancellationToken.None);
        service.RestoreLeftOutApps(result.LeftOutAppIds, names, types, headerImages, relationships);

        Assert.Empty(Program.CombinePendingAppIds(result, new FetchResult([], [])));
        Assert.Equal("Owner Game", service.AppNames[90]);
        bool hasOwnerType = service.AppTypes.TryGetValue(90, out string? ownerType);
        string ownerTypeText = hasOwnerType && ownerType != null ? ownerType : "(not set)";
        Assert.True(
            hasOwnerType && ownerType == "game" && service.DepotOwners[61] == 90u,
            $"Full run restored name '{service.AppNames[90]}' for app 90 when no answer contained it, but left its type as '{ownerTypeText}' and depot 61's owner as {service.DepotOwners[61]} instead of type 'game' and owner 90.");
    }
}
