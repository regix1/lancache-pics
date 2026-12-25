using PicsDataCollector.Services;
using SteamKit2;
using SteamKit2.Internal;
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
    public async Task CurrentChangeNumber_AsksAgainWhenSteamAnswersZero()
    {
        var steam = new AnsweringSteam(0, 42_000_500);

        uint value = await steam.Service().GetCurrentChangeNumberAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(42_000_500u, value);
        Assert.Equal(2, steam.Requests);
        Assert.Equal(1, steam.Renewals);
    }

    [Fact]
    public async Task ChangesSince_AsksAgainWhenSteamAnswersZero()
    {
        var steam = new AnsweringSteam(0, 42_000_500);

        (List<uint> appIds, bool isAppList) = await steam.Service()
            .EnumerateAllAppIdsAsync(incrementalOnly: true, lastChangeNumberSeen: 5)
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Empty(appIds);
        Assert.False(isAppList);
        Assert.Equal(2, steam.Requests);
    }

    [Fact]
    public async Task CurrentChangeNumber_ThrowsWhenEveryAnswerIsZero()
    {
        var steam = new AnsweringSteam(0, 0, 0);

        await Assert.ThrowsAsync<InvalidOperationException>(() => steam.Service().GetCurrentChangeNumberAsync().WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Equal(3, steam.Requests);
        Assert.Equal(2, steam.Renewals);
    }

    [Fact]
    public async Task ChangesSince_ThrowsWhenEveryAnswerIsZero()
    {
        var steam = new AnsweringSteam(0, 0, 0);

        await Assert.ThrowsAsync<InvalidOperationException>(() => steam.Service()
            .EnumerateAllAppIdsAsync(incrementalOnly: true, lastChangeNumberSeen: 5)
            .WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Equal(3, steam.Requests);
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

    // A client that counts as connected without a network. It answers each request for changes with the next of the
    // given change numbers; null stands for an answer that never comes.
    internal sealed class AnsweringSteam : IDebugNetworkListener
    {
        private readonly SteamClient _client = new();
        private readonly Queue<uint?> _changeNumbers;

        public AnsweringSteam(params uint?[] changeNumbers)
        {
            _changeNumbers = new Queue<uint?>(changeNumbers);
            typeof(CMClient).GetProperty(nameof(CMClient.IsConnected))!.SetValue(_client, true);
            _client.DebugNetworkListener = this;
        }

        public int Requests { get; private set; }
        public int Renewals { get; private set; }

        public PicsEnumerationService Service()
        {
            return new PicsEnumerationService(new SteamConnectionService(_client), RenewAsync) { AnswerLimit = TimeSpan.FromSeconds(3) };
        }

        public void OnIncomingNetworkMessage(EMsg msgType, byte[] message)
        {
        }

        public void OnOutgoingNetworkMessage(EMsg msgType, byte[] message)
        {
            Requests++;
            if (_changeNumbers.Dequeue() is not uint changeNumber)
            {
                return;
            }
            var answer = new ClientMsgProtobuf<CMsgClientPICSChangesSinceResponse>(EMsg.ClientPICSChangesSinceResponse)
            {
                TargetJobID = new PacketClientMsgProtobuf(msgType, message).SourceJobID
            };
            answer.Body.current_change_number = changeNumber;
            // SteamKit2 creates the job after the send returns, and it drops an answer that comes before that.
            _ = Task.Run(async () =>
            {
                await Task.Delay(200);
                _client.GetHandler<SteamApps>()!.HandleMsg(new PacketClientMsgProtobuf(EMsg.ClientPICSChangesSinceResponse, answer.Serialize()));
            });
        }

        private Task RenewAsync()
        {
            Renewals++;
            return Task.CompletedTask;
        }
    }
}
