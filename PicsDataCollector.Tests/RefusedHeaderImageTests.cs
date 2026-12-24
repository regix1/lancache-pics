using System.Net;
using PicsDataCollector.Services;
using Xunit;

namespace PicsDataCollector.Tests;

public sealed class RefusedHeaderImageTests
{
    [Fact]
    public async Task HourlyRun_RefusedAppWithoutHeaderImage_KeepsHashedSeedLink()
    {
        const string hashedUrl = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/70/53102adf431b15696af222c482939ba449c7169e/header.jpg";
        var handler = new HeaderImageTests.HeadAnswer(HttpStatusCode.ServiceUnavailable, 45_357);
        DepotMappingService service = HeaderImageTests.ServiceForTest(handler, TextWriter.Null);
        service.LoadExistingMappings(
            new Dictionary<uint, HashSet<uint>> { [71] = [70] },
            new Dictionary<uint, string> { [70] = "Deadlock" },
            headerImages: new Dictionary<uint, string> { [70] = hashedUrl });

        service.ProcessAppDepots(70, FetchAppsTests.Refused(70));
        await service.ValidateHeaderImagesAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        bool hasKeptUrl = service.AppHeaderImages.TryGetValue(70, out string? keptUrl);
        string keptText = hasKeptUrl && keptUrl != null ? keptUrl : "(not set)";
        Assert.True(
            hasKeptUrl && keptUrl == hashedUrl,
            $"App 70 lost its hashed seeded header image link '{hashedUrl}' when Steam refused its token without naming a picture (kept '{keptText}').");
        Assert.Empty(handler.RequestedUrls);
    }
}
