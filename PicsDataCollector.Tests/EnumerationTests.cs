using PicsDataCollector.Services;
using SteamKit2;
using Xunit;

namespace PicsDataCollector.Tests;

public sealed class EnumerationTests
{
    [Fact]
    public async Task RetryAsync_ReturnsTheValueAfterTwoFailures()
    {
        int calls = 0;

        uint value = await PicsEnumerationService.RetryAsync("Test call", () =>
        {
            calls++;
            return calls switch
            {
                1 => Task.FromException<uint>(new HttpRequestException("first failure")),
                2 => Task.FromException<uint>(new TaskCanceledException("job timed out")),
                _ => Task.FromResult(31_000_000u)
            };
        }, () => Task.CompletedTask);

        Assert.Equal(31_000_000u, value);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task RetryAsync_ThrowsAfterThreeFailures_AndNeverCallsAFourthTime()
    {
        int calls = 0;

        TaskCanceledException thrown = await Assert.ThrowsAsync<TaskCanceledException>(() => PicsEnumerationService.RetryAsync("Test call", () =>
        {
            calls++;
            return Task.FromException<uint>(new TaskCanceledException($"failure {calls}"));
        }, () => Task.CompletedTask));

        Assert.Equal("failure 3", thrown.Message);
        Assert.Equal(3, calls);
    }

    // A client that never connected fails every job at once, as a dropped session does, and sends nothing.
    [Fact]
    public async Task CurrentChangeNumber_RenewsTheSessionBeforeEachRetry()
    {
        int renewals = 0;
        var service = new PicsEnumerationService(new SteamConnectionService(), () =>
        {
            renewals++;
            return Task.CompletedTask;
        });

        await Assert.ThrowsAsync<AsyncJobFailedException>(() => service.GetCurrentChangeNumberAsync().WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Equal(2, renewals);
    }

    [Fact]
    public async Task ChangesSince_IsTriedThreeTimesWithARenewalBeforeEachRetry()
    {
        int renewals = 0;
        var service = new PicsEnumerationService(new SteamConnectionService(), () =>
        {
            renewals++;
            return Task.CompletedTask;
        });

        await Assert.ThrowsAsync<AsyncJobFailedException>(() => service.EnumerateAllAppIdsAsync(incrementalOnly: true, lastChangeNumberSeen: 5).WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Equal(2, renewals);
    }

    [Fact]
    public async Task FirstAppListPageWithoutApps_RetriesThreeTimesAndThrows()
    {
        int calls = 0;
        int delays = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() => PicsEnumerationService.GetAppListPageAsync(
            "App list page 1",
            () =>
            {
                calls++;
                return Task.FromResult(new KeyValue("response"));
            },
            () =>
            {
                delays++;
                return Task.CompletedTask;
            },
            isFirstPage: true));

        Assert.Equal(3, calls);
        Assert.Equal(2, delays);
    }

    [Fact]
    public async Task LaterAppListPageWithoutAppsSayingMoreFollow_RetriesThreeTimesAndThrows()
    {
        int calls = 0;
        int delays = 0;
        KeyValue moreFollow = KeyValueText.Parse("""
            "response" { "have_more_results" "1" "last_appid" "100" }
            """);

        await Assert.ThrowsAsync<InvalidOperationException>(() => PicsEnumerationService.GetAppListPageAsync(
            "App list page 2",
            () =>
            {
                calls++;
                return Task.FromResult(moreFollow);
            },
            () =>
            {
                delays++;
                return Task.CompletedTask;
            },
            isFirstPage: false));

        Assert.Equal(3, calls);
        Assert.Equal(2, delays);
    }

    [Fact]
    public async Task LaterAppListPageWithoutAppsSayingNoMore_RetriesThreeTimesAndEndsList()
    {
        int calls = 0;
        int delays = 0;
        KeyValue noMore = KeyValueText.Parse("""
            "response" { "have_more_results" "0" }
            """);

        KeyValue result = await PicsEnumerationService.GetAppListPageAsync(
            "App list page 2",
            () =>
            {
                calls++;
                return Task.FromResult(noMore);
            },
            () =>
            {
                delays++;
                return Task.CompletedTask;
            },
            isFirstPage: false);

        Assert.Empty(result["apps"].Children);
        Assert.Equal(3, calls);
        Assert.Equal(2, delays);
    }

    [Fact]
    public async Task AppListPageWithAppsOnSecondTry_ReturnsSecondPage()
    {
        int calls = 0;
        int delays = 0;
        KeyValue withApp = KeyValueText.Parse("""
            "response" { "apps" { "0" { "appid" "730" } } "have_more_results" "0" }
            """);

        KeyValue result = await PicsEnumerationService.GetAppListPageAsync(
            "App list page 1",
            () =>
            {
                calls++;
                return Task.FromResult(calls == 1 ? new KeyValue("response") : withApp);
            },
            () =>
            {
                delays++;
                return Task.CompletedTask;
            },
            isFirstPage: true);

        Assert.Single(result["apps"].Children);
        Assert.Equal(2, calls);
        Assert.Equal(1, delays);
    }
}
