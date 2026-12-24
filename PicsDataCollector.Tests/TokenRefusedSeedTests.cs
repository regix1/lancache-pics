using System.Reflection;
using PicsDataCollector.Models;
using PicsDataCollector.Services;
using Xunit;
using static PicsDataCollector.Tests.FetchAppsTests;

namespace PicsDataCollector.Tests;

public sealed class TokenRefusedSeedTests
{
    [Fact]
    public async Task FullRunWithRefusedApps_RestoresKnownDepotsWithoutPendingThem()
    {
        var names = new Dictionary<uint, string>
        {
            [500] = "Refused Main Game",
            [5999] = "Refused Orphan App"
        };
        var types = new Dictionary<uint, string>
        {
            [500] = "game",
            [5999] = "game"
        };
        var headerImages = new Dictionary<uint, string>();
        var relationships = new Dictionary<uint, List<PicsDepotRelationship>>
        {
            [501] = [DepotIdentity.CreateRelationship(500, 501, null, null, true)],
            [6000] = [DepotIdentity.CreateRelationship(5999, 6000, null, null, true)]
        };
        var steam = new FakeSteam
        {
            Answer = id => id is 500 or 502 or 5999 ? Refused(id) : WithDepots(id)
        };
        DepotMappingService service = steam.Service();

        DepotMappingService.FetchResult mainResult = await service.BuildDepotIndexAsync([730, 500, 502], CancellationToken.None);
        DepotMappingService.FetchResult orphanResult = await service.ResolveOrphanDepotsAsync([6000], CancellationToken.None);
        List<uint> restoreIds = mainResult.LeftOutAppIds
            .Union(orphanResult.LeftOutAppIds)
            .Union(ExtraAppIds(mainResult))
            .Union(ExtraAppIds(orphanResult))
            .ToList();
        service.RestoreLeftOutApps(restoreIds, names, types, headerImages, relationships);

        List<uint> pending = Program.CombinePendingAppIds(mainResult, orphanResult);
        Assert.DoesNotContain(500u, pending);
        Assert.DoesNotContain(502u, pending);
        Assert.DoesNotContain(5999u, pending);
        Assert.True(
            service.DepotMappings.TryGetValue(501, out HashSet<uint>? mainApps) && mainApps.Contains(500u),
            "Full run dropped depot 501 for known app 500 after Steam refused its access token in the main phase.");
        Assert.True(
            service.DepotMappings.TryGetValue(6000, out HashSet<uint>? orphanApps) && orphanApps.Contains(5999u),
            "Full run dropped depot 6000 for known app 5999 after Steam refused its access token in the orphan phase.");
        Assert.False(
            service.DepotMappings.Values.Any(apps => apps.Contains(502u)),
            "Unknown refused app 502 gained a depot mapping.");
    }

    private static IEnumerable<uint> ExtraAppIds(DepotMappingService.FetchResult result)
    {
        return result.GetType()
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property =>
                property.Name != nameof(DepotMappingService.FetchResult.UnfetchedAppIds) &&
                property.Name != nameof(DepotMappingService.FetchResult.LeftOutAppIds) &&
                typeof(IEnumerable<uint>).IsAssignableFrom(property.PropertyType))
            .SelectMany(property => property.GetValue(result) is IEnumerable<uint> ids ? ids : []);
    }
}
