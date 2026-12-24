using PicsDataCollector.Models;
using PicsDataCollector.Services;
using Xunit;
using static PicsDataCollector.Tests.FetchAppsTests;

namespace PicsDataCollector.Tests;

public sealed class LendingAppNameTests
{
    // App 60 lists depot 61, which app 90 lends it. Steam refuses app 60's token or does not answer for it, so the
    // depot comes back from the last map, and no answer of the run contains app 90.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FullRun_RestoredDepotOfALendingApp_PublishesTheNameAndPictureTheLastMapKnew(bool tokenRefused)
    {
        const string lenderUrl = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/90/abc/header.jpg";
        var names = new Dictionary<uint, string> { [60] = "Borrower", [90] = "Owner Game" };
        var types = new Dictionary<uint, string> { [60] = "game", [90] = "game" };
        var headerImages = new Dictionary<uint, string> { [90] = lenderUrl };
        var relationships = new Dictionary<uint, List<PicsDepotRelationship>>
        {
            [61] = [DepotIdentity.CreateRelationship(60, 61, 90, null, true)]
        };
        var steam = new FakeSteam
        {
            Answer = id => id == 60 ? Refused(id) : WithDepots(id),
            Fails = appIds => !tokenRefused && appIds.Contains(60u)
        };
        DepotMappingService service = steam.Service();

        DepotMappingService.FetchResult result = await service.BuildDepotIndexAsync([60, 730], CancellationToken.None);
        service.RestoreLeftOutApps(result.LeftOutAppIds, names, types, headerImages, relationships);

        string path = Path.GetTempFileName();
        try
        {
            DataPersistenceService output = new DataPersistenceService(path);
            await output.SaveMappingsAsync(service, 42488606, [], []);
            (PicsJsonData? map, uint _) = await output.LoadExistingDataAsync();
            PicsDepotMapping depot = map!.DepotMappings!["61"];

            Assert.Equal<uint>([90, 60], depot.AppIds!);
            Assert.True(
                depot.AppNames![0] == "Owner Game" && depot.AppHeaderImages![0] == lenderUrl,
                $"The map published app 90, which lends depot 61, as '{depot.AppNames[0]}' with picture '{depot.AppHeaderImages![0]}'; the last map knew it as 'Owner Game' with picture '{lenderUrl}' (tokenRefused={tokenRefused}).");
        }
        finally
        {
            File.Delete(path);
        }
    }
}
