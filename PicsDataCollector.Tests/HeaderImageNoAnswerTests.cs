using System.Net;
using PicsDataCollector.Services;
using Xunit;

namespace PicsDataCollector.Tests;

public sealed class HeaderImageNoAnswerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HourlyRun_NoAnswerOrCanceledCheck_KeepsPlainSeedLinkOnly(bool cancelCheck)
    {
        const string plainUrl = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/70/header.jpg";
        const string hashedUrl = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/72/53102adf431b15696af222c482939ba449c7169e/header.jpg";
        var handler = new HeaderImageTests.HeadAnswer(HttpStatusCode.ServiceUnavailable, 45_357);
        var output = new StringWriter();
        DepotMappingService service = HeaderImageTests.ServiceForTest(handler, output);
        service.LoadExistingMappings(
            new Dictionary<uint, HashSet<uint>> { [71] = [70], [73] = [72] },
            new Dictionary<uint, string> { [70] = "Plain game", [72] = "Hashed game" },
            headerImages: new Dictionary<uint, string> { [70] = plainUrl, [72] = hashedUrl });

        service.ProcessAppDepots(70, HeaderImageTests.App(null));
        service.ProcessAppDepots(72, HeaderImageTests.App(null));
        CancellationToken token = cancelCheck ? new CancellationToken(canceled: true) : CancellationToken.None;
        await service.ValidateHeaderImagesAsync(token).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(
            service.AppHeaderImages.TryGetValue(70, out string? keptPlain) && keptPlain == plainUrl,
            $"App 70 lost its plain seeded header image link '{plainUrl}' when the check got no answer (cancelCheck={cancelCheck}).");
        Assert.False(
            service.AppHeaderImages.ContainsKey(72),
            $"App 72 kept its hashed seeded header image link '{hashedUrl}' after Steam omitted header_image (cancelCheck={cancelCheck}).");
    }
}
