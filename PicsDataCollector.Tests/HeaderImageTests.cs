using System.Collections.Concurrent;
using System.Net;
using PicsDataCollector.Services;
using SteamKit2;
using Xunit;

namespace PicsDataCollector.Tests;

public sealed class HeaderImageTests
{
    [Fact]
    public void LanguageKeyedHeaderImage_KeepsTheHashFolder()
    {
        var headerImage = new KeyValue("header_image")
        {
            Children =
            {
                new KeyValue("english", "53102adf431b15696af222c482939ba449c7169e/header.jpg"),
                new KeyValue("russian", "7ab39e8f6f19eaa3fdbac03c0747caaa4994b787/header_russian.jpg")
            }
        };
        var service = new DepotMappingService(new SteamConnectionService());

        service.ProcessAppDepots(3578040, App(headerImage));

        Assert.Equal(
            "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/3578040/53102adf431b15696af222c482939ba449c7169e/header.jpg",
            service.AppHeaderImages[3578040]);
    }

    [Fact]
    public void HeaderImageWithoutEnglish_UsesAnotherLanguagesPath()
    {
        var headerImage = new KeyValue("header_image")
        {
            Children = { new KeyValue("schinese", "9c1f0d3e5a7b2c4d6e8f0a1b3c5d7e9f1a2b3c4d/header_schinese.jpg") }
        };
        var service = new DepotMappingService(new SteamConnectionService());

        service.ProcessAppDepots(3589210, App(headerImage));

        Assert.Equal(
            "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/3589210/9c1f0d3e5a7b2c4d6e8f0a1b3c5d7e9f1a2b3c4d/header_schinese.jpg",
            service.AppHeaderImages[3589210]);
    }

    [Fact]
    public void FlatHeaderImage_StillLoads()
    {
        var service = new DepotMappingService(new SteamConnectionService());

        service.ProcessAppDepots(70, App(new KeyValue("header_image", "header.jpg")));

        Assert.Equal(
            "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/70/header.jpg",
            service.AppHeaderImages[70]);
    }

    [Fact]
    public void MissingHeaderImage_LeavesNoUrl()
    {
        var service = new DepotMappingService(new SteamConnectionService());

        service.ProcessAppDepots(10, App(null));

        Assert.False(service.AppHeaderImages.ContainsKey(10));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, 1441, false)] // Battlefield 6's gray placeholder
    [InlineData(HttpStatusCode.OK, 45357, true)]
    [InlineData(HttpStatusCode.NotFound, 45357, false)]
    public async Task HeadCheck_AcceptsOnlyFullSizeArt(HttpStatusCode status, int length, bool accepted)
    {
        var service = new DepotMappingService(
            _ => throw new InvalidOperationException("This test makes no Steam request"),
            () => Task.CompletedTask,
            new HttpClient(new HeadAnswer(status, length)),
            TextWriter.Null);
        service.LoadExistingMappings(new Dictionary<uint, HashSet<uint>> { [71] = [70] }, new Dictionary<uint, string> { [70] = "Test game" });

        await service.ValidateHeaderImagesAsync();

        Assert.Equal(accepted, service.AppHeaderImages.ContainsKey(70));
        if (accepted)
        {
            Assert.Equal("https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/70/header.jpg", service.AppHeaderImages[70]);
        }
    }

    [Fact]
    public void AnswerWithoutCommon_KeepsTheStoredNameAndType()
    {
        var service = new DepotMappingService(new SteamConnectionService());
        service.LoadExistingMappings(
            [],
            new Dictionary<uint, string> { [570] = "Dota 2" },
            types: new Dictionary<uint, string> { [570] = "game" });

        service.ProcessAppDepots(570, KeyValueText.Parse("""
            "570" { "depots" { "571" { "manifests" { "public" { "gid" "1" } } } } }
            """));
        service.ProcessAppDepots(20, KeyValueText.Parse("""
            "20" { "depots" { "21" { "manifests" { "public" { "gid" "1" } } } } }
            """));

        Assert.Equal("Dota 2", service.AppNames[570]);
        Assert.Equal("game", service.AppTypes[570]);
        Assert.Equal("App 20", service.AppNames[20]);
        Assert.Equal("unknown", service.AppTypes[20]);
    }

    [Fact]
    public void AnswerWithoutCommon_KeepsTheSeededHeaderLink()
    {
        const string seededUrl = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/570/header.jpg";
        var service = new DepotMappingService(new SteamConnectionService());
        service.LoadExistingMappings(
            new Dictionary<uint, HashSet<uint>> { [571] = [570] },
            new Dictionary<uint, string> { [570] = "Dota 2" },
            types: new Dictionary<uint, string> { [570] = "game" },
            headerImages: new Dictionary<uint, string> { [570] = seededUrl });

        service.ProcessAppDepots(570, KeyValueText.Parse("""
            "570" { "depots" { "571" { "manifests" { "public" { "gid" "1" } } } } }
            """));

        Assert.Equal(seededUrl, service.AppHeaderImages[570]);
    }

    [Fact]
    public void CommonWithoutNameOrType_KeepsTheStoredNameAndType()
    {
        var service = new DepotMappingService(new SteamConnectionService());
        service.LoadExistingMappings(
            [],
            new Dictionary<uint, string> { [570] = "Dota 2", [730] = "Counter-Strike 2", [440] = "Team Fortress 2" },
            types: new Dictionary<uint, string> { [570] = "game", [730] = "game", [440] = "game" });

        service.ProcessAppDepots(570, KeyValueText.Parse("""
            "570" { "common" { "header_image" "header.jpg" } }
            """));
        service.ProcessAppDepots(730, KeyValueText.Parse("""
            "730" { "common" { "name" "CS2" } }
            """));
        service.ProcessAppDepots(440, KeyValueText.Parse("""
            "440" { "common" { "type" "Game" } }
            """));

        Assert.Equal("Dota 2", service.AppNames[570]);
        Assert.Equal("game", service.AppTypes[570]);
        Assert.Equal("CS2", service.AppNames[730]);
        Assert.Equal("game", service.AppTypes[730]);
        Assert.Equal("Team Fortress 2", service.AppNames[440]);
        Assert.Equal("game", service.AppTypes[440]);
    }

    [Fact]
    public async Task ValidateHeaderImages_StopsAtShortLimitAndWritesOneWarning()
    {
        var handler = new HeadAnswer(HttpStatusCode.OK, 45_357, waitForCancel: true);
        var output = new StringWriter();
        var service = ServiceForTest(handler, output);
        service.LoadExistingMappings(
            new Dictionary<uint, HashSet<uint>> { [71] = [70] },
            new Dictionary<uint, string> { [70] = "Test game" });
        using var limit = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await service.ValidateHeaderImagesAsync(limit.Token).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(service.AppHeaderImages.ContainsKey(70));
        string warning = Assert.Single(FetchAppsTests.Warnings(output));
        Assert.Contains("1", warning);
    }

    [Theory]
    [InlineData(45_357, true)]
    [InlineData(5_000, true)]
    [InlineData(4_999, false)]
    [InlineData(1_441, false)]
    public async Task ValidateHeaderImages_StreamedAnswerWithoutLength_ReadsBody(int length, bool accepted)
    {
        var handler = new HeadAnswer(HttpStatusCode.OK, length, omitLength: true);
        var output = new StringWriter();
        var service = ServiceForTest(handler, output);
        service.LoadExistingMappings(
            new Dictionary<uint, HashSet<uint>> { [71] = [70] },
            new Dictionary<uint, string> { [70] = "Test game" });

        await service.ValidateHeaderImagesAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(accepted, service.AppHeaderImages.ContainsKey(70));
        Assert.Equal<HttpMethod>([HttpMethod.Head, HttpMethod.Get], handler.Methods);
        Assert.Empty(FetchAppsTests.Warnings(output));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.Gone, false)]
    [InlineData(HttpStatusCode.Forbidden, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    public async Task ValidateHeaderImages_ClassifiesNonSuccessStatuses(HttpStatusCode status, bool expectsWarning)
    {
        var handler = new HeadAnswer(status, 45_357);
        var output = new StringWriter();
        var service = ServiceForTest(handler, output);
        service.LoadExistingMappings(
            new Dictionary<uint, HashSet<uint>> { [71] = [70] },
            new Dictionary<uint, string> { [70] = "Test game" });

        await service.ValidateHeaderImagesAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(service.AppHeaderImages.ContainsKey(70));
        List<string> warnings = FetchAppsTests.Warnings(output);
        if (expectsWarning)
        {
            string warning = Assert.Single(warnings);
            Assert.Contains("1", warning);
        }
        else
        {
            Assert.Empty(warnings);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, 45_357, false, false)]
    [InlineData(HttpStatusCode.Gone, 45_357, false, false)]
    [InlineData(HttpStatusCode.OK, 1_441, false, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 45_357, true, true)]
    [InlineData(HttpStatusCode.Forbidden, 45_357, true, true)]
    [InlineData(HttpStatusCode.TooManyRequests, 45_357, true, true)]
    public async Task CarriedPlainLink_DropsOnlyOnNoPicture(HttpStatusCode status, int length, bool stays, bool expectsWarning)
    {
        const string plainUrl = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/70/header.jpg";
        var handler = new HeadAnswer(status, length);
        var output = new StringWriter();
        var service = ServiceForTest(handler, output);
        service.LoadExistingMappings(
            new Dictionary<uint, HashSet<uint>> { [71] = [70] },
            new Dictionary<uint, string> { [70] = "Test game" },
            headerImages: new Dictionary<uint, string> { [70] = plainUrl });

        await service.ValidateHeaderImagesAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(stays, service.AppHeaderImages.ContainsKey(70));
        List<string> warnings = FetchAppsTests.Warnings(output);
        if (expectsWarning)
        {
            string warning = Assert.Single(warnings);
            Assert.Contains("1", warning);
        }
        else
        {
            Assert.Empty(warnings);
        }
    }

    [Fact]
    public async Task CarriedPlainLink_NoAnswer_KeepsLinkAndWarns()
    {
        const string plainUrl = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/70/header.jpg";
        var handler = new HeadAnswer(HttpStatusCode.OK, 45_357, waitForCancel: true);
        var output = new StringWriter();
        var service = ServiceForTest(handler, output);
        service.LoadExistingMappings(
            new Dictionary<uint, HashSet<uint>> { [71] = [70] },
            new Dictionary<uint, string> { [70] = "Test game" },
            headerImages: new Dictionary<uint, string> { [70] = plainUrl });
        using var limit = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await service.ValidateHeaderImagesAsync(limit.Token).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(plainUrl, service.AppHeaderImages[70]);
        string warning = Assert.Single(FetchAppsTests.Warnings(output));
        Assert.Contains("1", warning);
    }

    [Fact]
    public async Task CarriedPlainLink_SendFailure_KeepsLinkAndWarns()
    {
        const string plainUrl = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/70/header.jpg";
        var handler = new HeadAnswer(HttpStatusCode.OK, 45_357, throwOnSend: true);
        var output = new StringWriter();
        var service = ServiceForTest(handler, output);
        service.LoadExistingMappings(
            new Dictionary<uint, HashSet<uint>> { [71] = [70] },
            new Dictionary<uint, string> { [70] = "Test game" },
            headerImages: new Dictionary<uint, string> { [70] = plainUrl });

        await service.ValidateHeaderImagesAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(plainUrl, service.AppHeaderImages[70]);
        string warning = Assert.Single(FetchAppsTests.Warnings(output));
        Assert.Contains("1", warning);
    }

    [Fact]
    public async Task CarriedHashedLink_IsNotChecked()
    {
        const string hashedUrl = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/70/53102adf431b15696af222c482939ba449c7169e/header.jpg";
        var handler = new HeadAnswer(HttpStatusCode.NotFound, 0);
        var output = new StringWriter();
        var service = ServiceForTest(handler, output);
        service.LoadExistingMappings(
            new Dictionary<uint, HashSet<uint>> { [71] = [70] },
            new Dictionary<uint, string> { [70] = "Test game" },
            headerImages: new Dictionary<uint, string> { [70] = hashedUrl });

        await service.ValidateHeaderImagesAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(hashedUrl, service.AppHeaderImages[70]);
        Assert.Empty(handler.RequestedUrls);
    }

    [Fact]
    public async Task CarriedPlainLinkReplacedThisRun_IsNotChecked()
    {
        const string plainUrl = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/70/header.jpg";
        var handler = new HeadAnswer(HttpStatusCode.NotFound, 0);
        var output = new StringWriter();
        var service = ServiceForTest(handler, output);
        service.LoadExistingMappings(
            new Dictionary<uint, HashSet<uint>> { [71] = [70] },
            new Dictionary<uint, string> { [70] = "Test game" },
            headerImages: new Dictionary<uint, string> { [70] = plainUrl });
        service.ProcessAppDepots(70, App(new KeyValue("header_image", "header.jpg")));

        await service.ValidateHeaderImagesAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(plainUrl, service.AppHeaderImages[70]);
        Assert.Empty(handler.RequestedUrls);
    }

    [Fact]
    public async Task CarriedPlainLinkClearedByCommonWithoutHeaderImage_IsCheckedOnce()
    {
        const string plainUrl = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/70/header.jpg";
        var handler = new HeadAnswer(HttpStatusCode.OK, 45_357);
        var output = new StringWriter();
        var service = ServiceForTest(handler, output);
        service.LoadExistingMappings(
            new Dictionary<uint, HashSet<uint>> { [71] = [70] },
            new Dictionary<uint, string> { [70] = "Test game" },
            headerImages: new Dictionary<uint, string> { [70] = plainUrl });
        service.ProcessAppDepots(70, App(null));

        await service.ValidateHeaderImagesAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(plainUrl, service.AppHeaderImages[70]);
        Assert.Single(handler.RequestedUrls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task HeaderLinkMissingFromThisAnswer_NoAnswer_KeepsTheLastMapsPlainLink(bool fullRun, bool limitReached)
    {
        const string plainUrl = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/70/header.jpg";
        var output = new StringWriter();
        DepotMappingService service = ServiceForTest(new HeadAnswer(HttpStatusCode.ServiceUnavailable, 0), output);
        LoadLastMapThenAnswerWithoutHeaderImage(service, fullRun, plainUrl);

        await service.ValidateHeaderImagesAsync(new CancellationToken(canceled: limitReached)).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(service.AppHeaderImages.ContainsKey(70));
        Assert.Equal(plainUrl, service.AppHeaderImages[70]);
        string warning = Assert.Single(FetchAppsTests.Warnings(output));
        Assert.Contains("1", warning);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, 0, "header.jpg")]
    [InlineData(HttpStatusCode.Gone, 0, "header.jpg")]
    [InlineData(HttpStatusCode.OK, 1_441, "header.jpg")]
    [InlineData(HttpStatusCode.ServiceUnavailable, 0, "53102adf431b15696af222c482939ba449c7169e/header.jpg")]
    public async Task HeaderLinkMissingFromThisAnswer_NoPictureOrHashedLink_StaysRemoved(HttpStatusCode status, int length, string path)
    {
        foreach (bool fullRun in new[] { false, true })
        {
            DepotMappingService service = ServiceForTest(new HeadAnswer(status, length), TextWriter.Null);
            LoadLastMapThenAnswerWithoutHeaderImage(service, fullRun, $"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/70/{path}");

            await service.ValidateHeaderImagesAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

            Assert.False(service.AppHeaderImages.ContainsKey(70));
        }
    }

    // A full run only notes the last map's links, while an hourly run loads them.
    private static void LoadLastMapThenAnswerWithoutHeaderImage(DepotMappingService service, bool fullRun, string url)
    {
        var names = new Dictionary<uint, string> { [70] = "Test game" };
        var headerImages = new Dictionary<uint, string> { [70] = url };
        if (fullRun)
        {
            service.NoteAppsWithoutHeaderImage(names, headerImages);
        }
        else
        {
            service.LoadExistingMappings(new Dictionary<uint, HashSet<uint>> { [71] = [70] }, names, headerImages: headerImages);
        }
        service.ProcessAppDepots(70, KeyValueText.Parse("""
            "70" { "common" { "name" "Test game" "type" "game" } "depots" { "71" { "manifests" { "public" { "gid" "1" } } } } }
            """));
    }

    [Theory]
    [InlineData(1_441, false)]
    [InlineData(45_357, true)]
    public async Task PlainLinkForKnownAppWithoutLink_IsStoredOnlyAfterCheckSeesPicture(int length, bool accepted)
    {
        var handler = new HeadAnswer(HttpStatusCode.OK, length);
        var output = new StringWriter();
        var service = ServiceForTest(handler, output);
        service.LoadExistingMappings(
            new Dictionary<uint, HashSet<uint>> { [71] = [70] },
            new Dictionary<uint, string> { [70] = "Test game" });

        service.ProcessAppDepots(70, App(new KeyValue("header_image", "header.jpg")));

        Assert.False(service.AppHeaderImages.ContainsKey(70));

        await service.ValidateHeaderImagesAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(accepted, service.AppHeaderImages.ContainsKey(70));
    }

    [Fact]
    public async Task CarriedPlainLinks_CapsAtFiveThousandUniqueApps()
    {
        var handler = new HeadAnswer(HttpStatusCode.OK, 5_000);
        var output = new StringWriter();
        var service = ServiceForTest(handler, output);
        var mappings = new Dictionary<uint, HashSet<uint>>();
        var names = new Dictionary<uint, string>();
        var headerImages = new Dictionary<uint, string>();
        for (uint appId = 1; appId <= 5_001; appId++)
        {
            mappings[appId] = [appId];
            names[appId] = $"Game {appId}";
            headerImages[appId] = $"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{appId}/header.jpg";
        }
        service.LoadExistingMappings(mappings, names, headerImages: headerImages);

        await service.ValidateHeaderImagesAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(5_000, handler.RequestedUrls.Count);
        Assert.Equal(5_000, handler.RequestedUrls.Distinct().Count());
    }

    internal static DepotMappingService ServiceForTest(HeadAnswer handler, TextWriter output)
    {
        return new DepotMappingService(
            _ => throw new InvalidOperationException("This test makes no Steam request"),
            () => Task.CompletedTask,
            new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
            output);
    }

    internal sealed class HeadAnswer(
        HttpStatusCode status,
        int length,
        bool omitLength = false,
        bool waitForCancel = false,
        bool throwOnSend = false) : HttpMessageHandler
    {
        public ConcurrentQueue<HttpMethod> Methods { get; } = new();
        public ConcurrentQueue<string> RequestedUrls { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Methods.Enqueue(request.Method);
            if (request.RequestUri != null)
            {
                RequestedUrls.Enqueue(request.RequestUri.AbsoluteUri);
            }
            if (waitForCancel)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            if (throwOnSend)
            {
                throw new HttpRequestException("Picture server did not answer");
            }

            HttpContent content = omitLength
                ? new StreamContent(new NonSeekableMemoryStream(new byte[length]))
                : new ByteArrayContent(new byte[length]);
            return new HttpResponseMessage(status) { Content = content };
        }
    }

    private sealed class NonSeekableMemoryStream(byte[] bytes) : Stream
    {
        private readonly MemoryStream _inner = new(bytes);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal static KeyValue App(KeyValue? headerImage)
    {
        var common = new KeyValue("common")
        {
            Children = { new KeyValue("name", "Test game"), new KeyValue("type", "game") }
        };
        if (headerImage != null) common.Children.Add(headerImage);

        return new KeyValue("app") { Children = { common } };
    }
}
