using PicsDataCollector.Services;
using SteamKit2;
using Xunit;
using static PicsDataCollector.Services.DepotMappingService;
using static PicsDataCollector.Tests.KeyValueText;

namespace PicsDataCollector.Tests;

public sealed class FetchAppsTests
{
    private const uint Deadlock = 1422450;

    [Fact]
    public async Task FailedBatch_StopsTheFetchAndReturnsItAndEveryLaterBatch()
    {
        var steam = new FakeSteam { Fails = ids => ids.Contains(1u) || ids.Contains(730u) };
        List<uint> appIds = [.. Range(1, 1500)];

        FetchResult result = await steam.Service().BuildDepotIndexAsync(appIds, CancellationToken.None);

        Assert.Equal(appIds, result.UnfetchedAppIds);
        Assert.Empty(result.LeftOutAppIds);
        // 3 tries of batch 1 plus 1 canary check for Counter-Strike 2.
        Assert.Equal(4, steam.Requests.Count);
        Assert.All(steam.Requests, request => Assert.True(request.Max() <= 730));
        Assert.Equal(3, steam.Renewals);
    }

    [Fact]
    public async Task FailedFollowUp_IsReturnedByTheFetchPhase()
    {
        var steam = new FakeSteam
        {
            Answer = id => id == 10 ? DepotFromApp(10, 11, 900) : WithDepots(id),
            Fails = ids => ids.Contains(900u) || ids.Contains(730u)
        };

        FetchResult result = await steam.Service().BuildDepotIndexAsync([10, 20], CancellationToken.None);

        Assert.Equal<uint>([10, 20, 900], result.UnfetchedAppIds);
        Assert.Empty(result.LeftOutAppIds);
    }

    [Fact]
    public async Task FailedFollowUp_IsReturnedByTheOrphanPhase()
    {
        var steam = new FakeSteam
        {
            Answer = id => id == 4999 ? DepotFromApp(4999, 5000, 901) : WithDepots(id),
            Fails = ids => ids.Contains(901u) || ids.Contains(730u)
        };

        FetchResult result = await steam.Service().ResolveOrphanDepotsAsync([5000], CancellationToken.None);

        Assert.Equal<uint>([901], result.UnfetchedAppIds);
        Assert.Empty(result.LeftOutAppIds);
    }

    [Fact]
    public async Task EveryBatchFetched_ReturnsAnEmptyList()
    {
        var steam = new FakeSteam();

        FetchResult result = await steam.Service().BuildDepotIndexAsync([.. Range(1, 1000)], CancellationToken.None);

        Assert.Empty(result.UnfetchedAppIds);
        Assert.Empty(result.LeftOutAppIds);
        Assert.Equal(2, steam.Requests.Count);
    }

    [Fact]
    public async Task SessionRenewsBeforePassing25000Apps_CountingTheCanary()
    {
        var steam = new FakeSteam { Answer = id => id == 730 ? WithDepots(id) : Empty(id) };
        DepotMappingService service = steam.Service();

        // 500 apps plus the canary
        await service.FetchAppsAsync(Range(1, 500), CancellationToken.None);
        steam.Answer = WithDepots;
        // 501 + 24,499 = 25,000: still inside the session
        await service.FetchAppsAsync(Range(1001, 24_499), CancellationToken.None);
        Assert.Equal(0, steam.Renewals);

        await service.FetchAppsAsync(Range(30_000, 1), CancellationToken.None);

        Assert.Equal(1, steam.Renewals);
    }

    [Fact]
    public async Task EmptyAnswer_IsAcceptedWhenTheCanaryHasDepots()
    {
        var steam = new FakeSteam { Answer = id => id == 730 ? WithDepots(id) : Empty(id) };

        List<PicsApp> apps = await steam.Service().FetchAppsAsync([1, 2], CancellationToken.None);

        Assert.Equal(2, apps.Count);
        Assert.Equal(2, steam.Requests.Count);
        Assert.Equal(0, steam.Renewals);
    }

    [Fact]
    public async Task EmptyAnswerAndEmptyCanary_RenewsAndRetries()
    {
        var steam = new FakeSteam();
        steam.Answer = id => steam.Renewals > 0 ? WithDepots(id) : Empty(id);

        List<PicsApp> apps = await steam.Service().FetchAppsAsync([1, 2], CancellationToken.None);

        Assert.True(HasDepots(apps[0].KeyValues));
        Assert.Equal(3, steam.Requests.Count);
        Assert.Equal(1, steam.Renewals);
    }

    [Fact]
    public async Task EmptyAnswerAndEmptyCanary_ThrowsAfterThreeAttempts()
    {
        var steam = new FakeSteam { Answer = Empty };

        await Assert.ThrowsAsync<InvalidOperationException>(() => steam.Service().FetchAppsAsync([1, 2], CancellationToken.None));

        Assert.Equal(6, steam.Requests.Count);
        Assert.Equal(2, steam.Renewals);
    }

    [Fact]
    public async Task OrphanCandidatesForDepot1_DoNotWrap()
    {
        var steam = new FakeSteam();

        await steam.Service().ResolveOrphanDepotsAsync([1], CancellationToken.None);

        Assert.All(steam.Requests.SelectMany(request => request), id => Assert.True(id <= 1));
    }

    [Fact]
    public async Task FailedOrphanBatch_StopsThePhaseWithOneWarning()
    {
        var steam = new FakeSteam { Fails = ids => ids.Count == 500 || ids.Contains(730u) };
        var output = new StringWriter();

        // 200 depots three apart give 600 candidate apps: one batch of 500, one of 100.
        FetchResult result = await steam.Service(output).ResolveOrphanDepotsAsync(OrphanDepots(200), CancellationToken.None);

        Assert.Empty(result.UnfetchedAppIds);
        Assert.Empty(result.LeftOutAppIds);
        // 3 tries of the 500-app batch plus 1 canary check for Counter-Strike 2.
        Assert.Equal(4, steam.Requests.Count);
        Assert.DoesNotContain(steam.Requests, request => request.Length == 100);
        string warning = Assert.Single(Warnings(output));
        Assert.Contains("2 of 2 orphan batches", warning);
    }

    [Fact]
    public async Task OrphanDeadline_EndsThePhaseWithOneWarning()
    {
        using var deadline = new CancellationTokenSource();
        var steam = new FakeSteam { OnRequest = deadline.Cancel };
        var output = new StringWriter();

        await steam.Service(output).ResolveOrphanDepotsAsync(OrphanDepots(200), deadline.Token);

        Assert.Single(steam.Requests);
        string warning = Assert.Single(Warnings(output));
        Assert.Contains("1 of 2 orphan batches", warning);
    }

    [Fact]
    public async Task RefusedApp_IsCountedAtTheEndOfTheFetchPhase_AndChangesNoDepot()
    {
        var steam = new FakeSteam { Answer = id => id == Deadlock ? Refused(id) : WithDepots(id) };
        var output = new StringWriter();
        DepotMappingService service = steam.Service(output);
        DepotMappingService withoutRefused = new FakeSteam().Service();

        await service.BuildDepotIndexAsync([730, Deadlock], CancellationToken.None);
        await withoutRefused.BuildDepotIndexAsync([730], CancellationToken.None);

        Assert.Equal([$"::warning::1 apps were refused an access token: {Deadlock}"], Warnings(output));
        Assert.Equal(
            withoutRefused.DepotMappings.OrderBy(depot => depot.Key).Select(depot => (depot.Key, string.Join(",", depot.Value.Order()))),
            service.DepotMappings.OrderBy(depot => depot.Key).Select(depot => (depot.Key, string.Join(",", depot.Value.Order()))));
    }

    [Fact]
    public async Task ManyRefusedApps_ListTwentyIdsAndTheFullCount()
    {
        List<uint> refused = Range(2000, 25).ToList();
        var steam = new FakeSteam { Answer = id => refused.Contains(id) ? Refused(id) : WithDepots(id) };
        var output = new StringWriter();

        await steam.Service(output).BuildDepotIndexAsync(refused, CancellationToken.None);

        string warning = Assert.Single(Warnings(output));
        const string prefix = "::warning::25 apps were refused an access token: ";
        Assert.StartsWith(prefix, warning);
        List<uint> listed = warning[prefix.Length..].Split(", ").Select(uint.Parse).ToList();
        Assert.Equal(20, listed.Distinct().Count());
        Assert.Equal(20, listed.Count);
        Assert.All(listed, id => Assert.Contains(id, refused));
    }

    [Fact]
    public async Task RefusedApps_AreCountedWhenALaterBatchFails()
    {
        List<uint> appIds = [Deadlock, .. Range(1, 499), .. Range(1001, 500)];
        var steam = new FakeSteam
        {
            Answer = id => id == Deadlock ? Refused(id) : WithDepots(id),
            Fails = ids => ids.Contains(1001u) || ids.Contains(730u)
        };
        var output = new StringWriter();

        FetchResult result = await steam.Service(output).BuildDepotIndexAsync(appIds, CancellationToken.None);

        Assert.Equal(Range(1001, 500), result.UnfetchedAppIds);
        Assert.Equal([$"::warning::1 apps were refused an access token: {Deadlock}"], Warnings(output));
    }

    [Fact]
    public async Task RefusedOrphanApp_IsCountedByTheOrphanPhaseOnly()
    {
        var steam = new FakeSteam { Answer = id => id is Deadlock or 2999 ? Refused(id) : WithDepots(id) };
        var output = new StringWriter();
        DepotMappingService service = steam.Service(output);

        await service.BuildDepotIndexAsync([730, Deadlock], CancellationToken.None);
        await service.ResolveOrphanDepotsAsync([3000], CancellationToken.None);

        Assert.Equal(
            [
                $"::warning::1 apps were refused an access token: {Deadlock}",
                "::warning::1 apps were refused an access token: 2999"
            ],
            Warnings(output));
    }

    [Fact]
    public async Task BadAppInMainBatch_LeavesOutOnlyThatAppAndFetchesTheRest()
    {
        var steam = new FakeSteam { Fails = ids => ids.Contains(250u) };
        var output = new StringWriter();
        DepotMappingService service = steam.Service(output);
        List<uint> appIds = [.. Range(1, 1500)];

        FetchResult result = await service.BuildDepotIndexAsync(appIds, CancellationToken.None);

        Assert.Empty(result.UnfetchedAppIds);
        Assert.Equal<uint>([250], result.LeftOutAppIds);
        Assert.Equal(1499, service.AppNames.Count);
        Assert.False(service.AppNames.ContainsKey(250));
        Assert.InRange(steam.Requests.Count(request => request.Contains(250u)), 1, 9);
        string warning = Assert.Single(Warnings(output));
        Assert.Contains("250", warning);
    }

    [Fact]
    public async Task BadAppInRequestOfOne_LeavesOutThatApp()
    {
        var steam = new FakeSteam { Fails = ids => ids.Contains(250u) };
        var output = new StringWriter();

        FetchResult result = await steam.Service(output).BuildDepotIndexAsync([250], CancellationToken.None);

        Assert.Empty(result.UnfetchedAppIds);
        Assert.Equal<uint>([250], result.LeftOutAppIds);
        Assert.Equal(3, steam.Requests.Count(request => request.Contains(250u)));
        string warning = Assert.Single(Warnings(output));
        Assert.Contains("250", warning);
    }

    [Fact]
    public async Task BadAppInRequestOfTwentyOrFewer_NarrowsAppByApp()
    {
        var steam = new FakeSteam { Fails = ids => ids.Contains(7u) };
        var output = new StringWriter();
        DepotMappingService service = steam.Service(output);

        FetchResult result = await service.BuildDepotIndexAsync([.. Range(1, 15)], CancellationToken.None);

        Assert.Empty(result.UnfetchedAppIds);
        Assert.Equal<uint>([7], result.LeftOutAppIds);
        Assert.Equal(14, service.AppNames.Count);
        Assert.Equal(6, steam.Requests.Count(request => request.Contains(7u)));
        string warning = Assert.Single(Warnings(output));
        Assert.Contains("7", warning);
    }

    [Fact]
    public async Task BadFollowUpInTwoBatches_IsNarrowedOnceAndLeftOutOnce()
    {
        var steam = new FakeSteam
        {
            Answer = id => id is 10 or 600 ? DepotFromApp(id, id + 1, 900) : WithDepots(id),
            Fails = ids => ids.Contains(900u)
        };
        var output = new StringWriter();
        List<uint> appIds = [10, .. Range(100, 499), 600];

        FetchResult result = await steam.Service(output).BuildDepotIndexAsync(appIds, CancellationToken.None);

        Assert.Empty(result.UnfetchedAppIds);
        Assert.Equal<uint>([900], result.LeftOutAppIds);
        Assert.Equal(3, steam.Requests.Count(request => request.Contains(900u)));
        string warning = Assert.Single(Warnings(output));
        Assert.Contains("900", warning);
    }

    [Fact]
    public async Task BadOrphanCandidate_IsLeftOutAndNotReturned()
    {
        var steam = new FakeSteam { Fails = ids => ids.Contains(4999u) };
        var output = new StringWriter();
        DepotMappingService service = steam.Service(output);

        FetchResult result = await service.ResolveOrphanDepotsAsync([5000], CancellationToken.None);

        Assert.Empty(result.UnfetchedAppIds);
        Assert.Empty(result.LeftOutAppIds);
        Assert.True(service.DepotOwners.ContainsKey(4999));
        Assert.True(service.DepotOwners.ContainsKey(5001));
        Assert.False(service.AppNames.ContainsKey(4999));
        Assert.InRange(steam.Requests.Count(request => request.Contains(4999u)), 1, 9);
        string warning = Assert.Single(Warnings(output));
        Assert.Contains("4999", warning);
    }

    [Fact]
    public async Task BadOrphanFollowUp_IsLeftOutAndReturnedInLeftOutAppIds()
    {
        var steam = new FakeSteam
        {
            Answer = id => id == 4999 ? DepotFromApp(4999, 5000, 901) : WithDepots(id),
            Fails = ids => ids.Contains(901u)
        };
        var output = new StringWriter();

        FetchResult result = await steam.Service(output).ResolveOrphanDepotsAsync([5000], CancellationToken.None);

        Assert.Empty(result.UnfetchedAppIds);
        Assert.Equal<uint>([901], result.LeftOutAppIds);
        Assert.Equal(3, steam.Requests.Count(request => request.Contains(901u)));
        string warning = Assert.Single(Warnings(output));
        Assert.Contains("901", warning);
    }

    [Theory]
    [InlineData(50, false)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public async Task OrphanBatchCutShort_ReturnsTheAppsItsAnswersNamed(int depots, bool canceled)
    {
        using var deadline = new CancellationTokenSource();
        bool named = false;
        var steam = new FakeSteam
        {
            // The request for all candidates fails, and after the answer of app 99999 Steam is silent.
            Fails = ids => ids.Count == depots * 3 || (named && !canceled)
        };
        steam.Answer = id =>
        {
            if (id != 99_999)
            {
                return WithDepots(id);
            }
            named = true;
            if (canceled)
            {
                deadline.Cancel();
            }
            return DepotFromApp(99_999, 100_000, 77_777);
        };

        FetchResult result = await steam.Service().ResolveOrphanDepotsAsync(OrphanDepots(depots), deadline.Token);

        Assert.Equal<uint>([77_777], result.UnfetchedAppIds);
        Assert.Empty(result.LeftOutAppIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BadOrphanCandidateNamedByAnAnswer_IsReturnedInLeftOutAppIds(bool namedByAFollowUp)
    {
        var steam = new FakeSteam
        {
            Answer = id => id switch
            {
                4998 => DepotFromApp(4998, 5000, namedByAFollowUp ? 901u : 4999u),
                901 => DepotFromApp(901, 9010, 4999),
                _ => WithDepots(id)
            },
            Fails = ids => ids.Contains(4999u)
        };

        FetchResult result = await steam.Service().ResolveOrphanDepotsAsync([5000], CancellationToken.None);

        Assert.Equal<uint>([4999], result.LeftOutAppIds);
        Assert.Empty(result.UnfetchedAppIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AppNamedByAFollowUp_IsAskedForOnceInTheSameRun(bool hourly)
    {
        var steam = new FakeSteam
        {
            Answer = id => id switch
            {
                10 => Parse("""
                    "10" { "common" { "name" "Game 10" "type" "Game" } "extended" { "listofdlc" "900,901" } }
                    """),
                900 => Parse("""
                    "900" { "common" { "name" "Game 900" "type" "DLC" } "extended" { "listofdlc" "901,902" } }
                    """),
                902 => Parse("""
                    "902" { "common" { "name" "Game 902" "type" "DLC" } "extended" { "listofdlc" "20,950" } "depots" { "9020" { "manifests" { "public" { "gid" "1" } } "depotfromapp" "903" } } }
                    """),
                _ => WithDepots(id)
            }
        };
        DepotMappingService service = steam.Service();
        List<uint> appIds = [10];
        if (hourly)
        {
            service.LoadExistingMappings(new Dictionary<uint, HashSet<uint>> { [951] = [950] }, new Dictionary<uint, string> { [950] = "Game 950" });
        }
        else
        {
            // App 20 is in the second batch, so its own request comes after app 902 named it.
            appIds = [10, .. Range(2000, 499), 20];
        }

        FetchResult result = await service.BuildDepotIndexAsync(appIds, CancellationToken.None);

        Assert.All<uint>([20, 900, 901, 902, 903], id => Assert.Single(steam.Requests, request => request.Contains(id)));
        Assert.Equal(hourly ? 0 : 1, steam.Requests.Count(request => request.Contains(950u)));
        Assert.Equal("Game 903", service.AppNames[903]);
        Assert.True(Program.CanSaveRun(incrementalOnly: false, seedHasDepots: true, result.UnfetchedAppIds));
        Assert.Empty(result.LeftOutAppIds);
    }

    [Fact]
    public async Task BadAppNamedByAFollowUp_IsLeftOutAndDoesNotStopTheSave()
    {
        var steam = new FakeSteam
        {
            Answer = id => id switch
            {
                10 => DepotFromApp(10, 11, 900),
                900 => DepotFromApp(900, 9000, 901),
                _ => WithDepots(id)
            },
            Fails = ids => ids.Contains(901u)
        };

        FetchResult result = await steam.Service().BuildDepotIndexAsync([10], CancellationToken.None);

        Assert.Equal<uint>([901], result.LeftOutAppIds);
        Assert.True(Program.CanSaveRun(incrementalOnly: false, seedHasDepots: true, result.UnfetchedAppIds));
    }

    [Theory]
    [InlineData(false, false, new uint[] { 10, 20, 901 })]
    [InlineData(false, true, new uint[] { 10, 20, 901, 902 })]
    [InlineData(true, false, new uint[] { 902 })]
    public async Task FollowUpsCutShort_ReturnTheNamedApps(bool orphanPhase, bool narrowed, uint[] expected)
    {
        using var deadline = new CancellationTokenSource();
        uint lastAnswered = orphanPhase ? 901u : 900u;
        var steam = new FakeSteam
        {
            Answer = id =>
            {
                if (id == lastAnswered)
                {
                    deadline.Cancel();
                }
                return id switch
                {
                    10 => DepotFromApp(10, 11, 900),
                    20 when narrowed => DepotFromApp(20, 21, 902),
                    900 => DepotFromApp(900, 9000, 901),
                    901 => DepotFromApp(901, 9010, 902),
                    4999 => DepotFromApp(4999, 5000, 901),
                    _ => WithDepots(id)
                };
            },
            Fails = ids => ids.Contains(900u) && ids.Contains(902u)
        };

        FetchResult result = orphanPhase
            ? await steam.Service().ResolveOrphanDepotsAsync([5000], deadline.Token)
            : await steam.Service().BuildDepotIndexAsync([10, 20], deadline.Token);

        Assert.Equal(expected, result.UnfetchedAppIds.Order());
        Assert.Empty(result.LeftOutAppIds);
        Assert.True(Program.CanSaveRun(incrementalOnly: true, seedHasDepots: true, result.UnfetchedAppIds));
    }

    [Fact]
    public async Task TwentyFirstBadApp_StopsAndKeepsAnsweredParts()
    {
        HashSet<uint> badApps = [.. Range(100, 20), 200];
        var steam = new FakeSteam { Fails = ids => ids.Any(badApps.Contains) };
        var output = new StringWriter();
        DepotMappingService service = steam.Service(output);
        List<uint> appIds = [.. Range(1, 20), .. Range(100, 20), 200, 500];

        FetchResult result = await service.BuildDepotIndexAsync(appIds, CancellationToken.None);

        Assert.Equal(Range(100, 20), result.LeftOutAppIds);
        Assert.Equal<uint>([200, 500], result.UnfetchedAppIds);
        Assert.All(Range(1, 20), id => Assert.True(service.AppNames.ContainsKey(id)));
        string warning = Assert.Single(Warnings(output));
        Assert.Contains("20 apps", warning);
    }

    [Fact]
    public async Task AppThatNeverHasAText_IsAskedThreeTimesAndLeftOut()
    {
        var steam = new FakeSteam { Answer = id => id == 2 ? new KeyValue() : WithDepots(id) };
        var output = new StringWriter();
        DepotMappingService service = steam.Service(output);

        FetchResult result = await service.BuildDepotIndexAsync([1, 2, 3], CancellationToken.None);

        Assert.Equal<uint>([2], result.LeftOutAppIds);
        Assert.Empty(result.UnfetchedAppIds);
        Assert.Equal(3, steam.Requests.Count);
        Assert.Equal(2, steam.Renewals);
        Assert.False(service.AppNames.ContainsKey(2));
        Assert.Equal("Game 1", service.AppNames[1]);
        Assert.Equal("Game 3", service.AppNames[3]);
        string warning = Assert.Single(Warnings(output));
        Assert.Contains("1 apps were left out", warning);
    }

    [Fact]
    public async Task AppWithItsTextOnANewSession_IsReadInTheSameRun()
    {
        var steam = new FakeSteam();
        steam.Answer = id => id == 2 && steam.Renewals == 0 ? new KeyValue() : WithDepots(id);
        DepotMappingService service = steam.Service();

        FetchResult result = await service.BuildDepotIndexAsync([1, 2], CancellationToken.None);

        Assert.Equal("Game 2", service.AppNames[2]);
        Assert.Equal<uint>([2], service.DepotMappings[3]);
        Assert.Empty(result.LeftOutAppIds);
        Assert.Equal(2, steam.Requests.Count);
        Assert.Equal(1, steam.Renewals);
    }

    [Fact]
    public async Task AppThatHoldsNothingAtSteam_IsAskedOnceAndNotLeftOut()
    {
        var steam = new FakeSteam
        {
            Answer = id => id == 2 ? new KeyValue() : WithDepots(id),
            Hash = id => id == 2 ? null : new byte[20]
        };
        var output = new StringWriter();
        DepotMappingService service = steam.Service(output);

        FetchResult result = await service.BuildDepotIndexAsync([1, 2, 3], CancellationToken.None);

        Assert.Single(steam.Requests);
        Assert.Equal(0, steam.Renewals);
        Assert.Empty(result.LeftOutAppIds);
        Assert.Empty(result.UnfetchedAppIds);
        Assert.Empty(Warnings(output));
        Assert.Equal("unknown", service.AppTypes[2]);
    }

    [Fact]
    public async Task ManyAppsWithoutText_DoNotStopTheRunWhenARequestFails()
    {
        // Steam answers for the 30 apps, so they do not count toward the 20 it could not answer for.
        var steam = new FakeSteam
        {
            Answer = id => id <= 30 ? new KeyValue() : WithDepots(id),
            Fails = ids => ids.Contains(550u)
        };
        var output = new StringWriter();
        DepotMappingService service = steam.Service(output);

        FetchResult result = await service.BuildDepotIndexAsync([.. Range(1, 600)], CancellationToken.None);

        Assert.Equal<uint>([.. Range(1, 30), 550], result.LeftOutAppIds);
        Assert.True(Program.CanSaveRun(incrementalOnly: false, seedHasDepots: true, result.UnfetchedAppIds));
        Assert.Equal("Game 600", service.AppNames[600]);
        string warning = Assert.Single(Warnings(output));
        Assert.Contains("31 apps", warning);
    }

    [Fact]
    public async Task BuildDepotIndex_StopsAtDeadline_WithoutCanaryOrRenewal()
    {
        using var deadline = new CancellationTokenSource();
        var steam = new FakeSteam
        {
            Answer = Empty,
            OnRequest = deadline.Cancel
        };

        FetchResult result = await steam.Service().BuildDepotIndexAsync([.. Range(1, 1000)], deadline.Token);

        Assert.Single(steam.Requests);
        Assert.Equal(0, steam.Renewals);
        Assert.Equal(Range(1, 1000), result.UnfetchedAppIds);
    }

    [Fact]
    public async Task OrphanPhase_StopsAtDeadline_MidBatch_WithoutCanaryOrRenewal()
    {
        using var deadline = new CancellationTokenSource();
        var steam = new FakeSteam
        {
            Fails = ids => ids.Count == 500,
            OnRequest = deadline.Cancel
        };
        var output = new StringWriter();

        await steam.Service(output).ResolveOrphanDepotsAsync(OrphanDepots(200), deadline.Token);

        Assert.Single(steam.Requests);
        Assert.Equal(0, steam.Renewals);
        string warning = Assert.Single(Warnings(output));
        Assert.Contains("2 of 2 orphan batches", warning);
    }

    [Fact]
    public void PicsJobs_UseThirtySecondTimeout()
    {
        var connection = new SteamConnectionService();

        AsyncJob<SteamApps.PICSTokensCallback> tokenJob = CreateAccessTokenJob(connection.Apps, [730]);
        AsyncJobMultiple<SteamApps.PICSProductInfoCallback> productJob = CreateProductJob(connection.Apps, [new SteamApps.PICSRequest(730)]);

        Assert.Equal(TimeSpan.FromSeconds(30), tokenJob.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(30), productJob.Timeout);
    }

    [Fact]
    public async Task AnswerCutOffPartway_IsRetriedAndNotAccepted()
    {
        int calls = 0;
        var retried = new FakeSteam
        {
            CutOff = _ => ++calls <= 2
        };

        List<PicsApp> apps = await retried.Service().FetchAppsAsync([1, 2], CancellationToken.None);

        Assert.Equal(2, apps.Count);
        Assert.Equal(3, retried.Requests.Count);
        Assert.Equal(2, retried.Renewals);

        var alwaysCutOff = new FakeSteam { CutOff = _ => true };

        await Assert.ThrowsAsync<InvalidOperationException>(() => alwaysCutOff.Service().FetchAppsAsync([1, 2], CancellationToken.None));

        Assert.Equal(3, alwaysCutOff.Requests.Count);
        Assert.Equal(2, alwaysCutOff.Renewals);
    }

    internal static uint[] Range(uint first, int count)
    {
        return Enumerable.Range(0, count).Select(offset => first + (uint)offset).ToArray();
    }

    private static List<uint> OrphanDepots(int count)
    {
        return Enumerable.Range(0, count).Select(index => 100_000 + (uint)index * 3).ToList();
    }

    internal static List<string> Warnings(StringWriter output)
    {
        return output.ToString()
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.StartsWith("::warning::", StringComparison.Ordinal))
            .ToList();
    }

    internal static KeyValue WithDepots(uint id)
    {
        return Parse($$"""
            "{{id}}" { "common" { "name" "Game {{id}}" "type" "Game" } "depots" { "{{id + 1}}" { "manifests" { "public" { "gid" "1" } } } } }
            """);
    }

    internal static KeyValue DepotFromApp(uint id, uint depotId, uint ownerId)
    {
        return Parse($$"""
            "{{id}}" { "common" { "name" "Game {{id}}" "type" "Game" } "depots" { "{{depotId}}" { "manifests" { "public" { "gid" "1" } } "depotfromapp" "{{ownerId}}" } } }
            """);
    }

    private static KeyValue Empty(uint id)
    {
        return Parse($$"""
            "{{id}}" { "common" { "name" "Game {{id}}" "type" "Game" } }
            """);
    }

    // The answer Steam gave app 1422450 when it refused its token: public_only and common, no depots.
    internal static KeyValue Refused(uint id)
    {
        return Parse($$"""
            "{{id}}" { "appid" "{{id}}" "public_only" "1" "common" { "name" "Deadlock" "type" "Game" } }
            """);
    }

    // Answers every app it is asked about through the internal Steam-call seam and records each request.
    internal sealed class FakeSteam
    {
        public List<uint[]> Requests { get; } = [];
        public int Renewals { get; private set; }
        public Func<uint, KeyValue> Answer { get; set; } = WithDepots;
        // Steam names the hash of every text, also of one it leaves out. Only an app that holds nothing has none.
        public Func<uint, byte[]?> Hash { get; set; } = _ => new byte[20];
        // Steam splits a large answer into parts that can arrive in any order, so the apps come back in that order.
        public Func<IReadOnlyCollection<uint>, IEnumerable<uint>> ArrivalOrder { get; set; } = appIds => appIds;
        // A request holding such an app times out, as Steam does when it stops answering.
        public Func<IReadOnlyCollection<uint>, bool> Fails { get; set; } = _ => false;
        // A split answer cut off partway ends with Complete false while holding partial apps.
        public Func<IReadOnlyCollection<uint>, bool> CutOff { get; set; } = _ => false;
        public Action? OnRequest { get; set; }

        public DepotMappingService Service(TextWriter? output = null)
        {
            return new DepotMappingService(SendAsync, RenewAsync, new HttpClient(), output ?? TextWriter.Null);
        }

        private Task<(bool Complete, List<PicsApp>? Apps)> SendAsync(IReadOnlyCollection<uint> appIds)
        {
            Requests.Add(appIds.ToArray());
            OnRequest?.Invoke();
            if (Fails(appIds))
            {
                throw new TimeoutException("Steam did not answer");
            }
            List<PicsApp> apps = ArrivalOrder(appIds).Select(id => new PicsApp(id, Answer(id), Hash(id))).ToList();
            return Task.FromResult<(bool Complete, List<PicsApp>? Apps)>((!CutOff(appIds), apps));
        }

        private Task RenewAsync()
        {
            Renewals++;
            return Task.CompletedTask;
        }
    }
}
