using PicsDataCollector.Models;
using PicsDataCollector.Services;
using Xunit;
using static PicsDataCollector.Services.DepotMappingService;

namespace PicsDataCollector.Tests;

public sealed class ProgramTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory().FullName;

    public void Dispose()
    {
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void PartialFetchWithoutASeed_SavesNothing()
    {
        Assert.False(Program.CanSaveRun(incrementalOnly: true, seedHasDepots: false, [10]));
        Assert.False(Program.CanSaveRun(incrementalOnly: false, seedHasDepots: true, [10]));
        Assert.True(Program.CanSaveRun(incrementalOnly: true, seedHasDepots: true, [10]));
        Assert.True(Program.CanSaveRun(incrementalOnly: false, seedHasDepots: false, []));
    }

    [Fact]
    public async Task FullRun_AlsoAsksAboutKnownAndPendingApps()
    {
        (uint changeNumber, List<uint> appIds) = await Program.ReadAppListAsync(
            () => Task.FromResult(42u),
            () => Task.FromResult<(List<uint> AppIds, bool IsAppList)>(([10, 20], true)),
            seedPendingAppIds: [30],
            knownAppIds: [40]);

        Assert.Equal(42u, changeNumber);
        Assert.All<uint>([10, 20, 30, 40], id => Assert.Contains(id, appIds));
    }

    [Fact]
    public async Task ChangeNumber_IsReadBeforeTheAppList()
    {
        var order = new List<string>();

        await Program.ReadAppListAsync(
            () =>
            {
                order.Add("changeNumber");
                return Task.FromResult(1u);
            },
            () =>
            {
                order.Add("appList");
                return Task.FromResult<(List<uint> AppIds, bool IsAppList)>(([10], true));
            },
            seedPendingAppIds: [],
            knownAppIds: []);

        Assert.Equal(["changeNumber", "appList"], order);
    }

    [Fact]
    public async Task PendingAppIds_OrdersUnfetchedBeforeLeftOut_InSavedFile()
    {
        List<uint> pending = Program.CombinePendingAppIds(
            new FetchResult([10, 20], [30, 40]),
            new FetchResult([50], [60]));
        string path = Path.Combine(_folder, "saved.json");
        var service = new DepotMappingService(new SteamConnectionService());

        await new DataPersistenceService(path).SaveMappingsAsync(service, 42, [], pending);
        PicsJsonData? loaded = await SeedText.LoadJsonAsync(await File.ReadAllTextAsync(path));

        Assert.Equal<uint>([10, 20, 50, 30, 40, 60], loaded!.Metadata!.PendingAppIds!);
    }

    [Fact]
    public async Task HourlyRun_AsksPendingAppsInListFirst_ThenList_ThenRemainingPending()
    {
        (_, List<uint> appIds) = await Program.ReadAppListAsync(
            () => Task.FromResult(42u),
            () => Task.FromResult<(List<uint> AppIds, bool IsAppList)>(([10, 20, 30, 40], false)),
            seedPendingAppIds: [99, 30, 88, 10],
            knownAppIds: []);

        Assert.Equal<uint>([30, 10, 20, 40, 99, 88], appIds);
    }

    [Theory]
    [InlineData(true, new uint[] { 10, 20, 40, 30 })]
    [InlineData(false, new uint[] { 10, 20, 30 })]
    public async Task HourlyRun_IncludesKnownAppsOnlyWhenUsingAppList(bool isAppList, uint[] expected)
    {
        (_, List<uint> appIds) = await Program.ReadAppListAsync(
            () => Task.FromResult(42u),
            () => Task.FromResult<(List<uint> AppIds, bool IsAppList)>(([10, 20], isAppList)),
            seedPendingAppIds: [30],
            knownAppIds: [20, 40]);

        Assert.Equal(expected, appIds);
    }
}
