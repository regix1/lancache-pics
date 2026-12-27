using PicsDataCollector.Models;
using PicsDataCollector.Services;
using SteamKit2;
using Xunit;
using static PicsDataCollector.Tests.FetchAppsTests;

namespace PicsDataCollector.Tests;

public sealed class AppWithoutDepotBlockTests
{
    private const uint OldGame = 50;
    private const uint NewGame = 100;
    private const uint MovedDepot = 101;
    private const uint SoleDepot = 51;

    [Theory]
    [InlineData("""
        "50" { "common" { "name" "Game 50" "type" "Game" } }
        """)]
    [InlineData("""
        "50" { "appinfo" { "common" { "name" "Game 50" "type" "Game" } } }
        """)]
    public async Task AppWithoutDepotBlock_GivesUpDepotListedByAnotherApp_AndKeepsSoleDepot(string oldGameAnswer)
    {
        FakeSteam steam = new()
        {
            Answer = id => id switch
            {
                OldGame => KeyValueText.Parse(oldGameAnswer),
                NewGame => WithDepot(NewGame, MovedDepot),
                _ => WithDepots(id)
            }
        };
        DepotMappingService service = SeedService(steam);

        await service.BuildDepotIndexAsync([OldGame, NewGame], CancellationToken.None);
        service.RemoveAppsFromUnlistedDepots();

        Assert.Equal<uint>([NewGame], service.DepotMappings[MovedDepot]);
        Assert.Equal(NewGame, service.DepotOwners[MovedDepot]);
        Assert.Equal<uint>([NewGame], service.DepotRelationships[MovedDepot].Keys);
        Assert.Equal<uint>([OldGame], service.DepotMappings[SoleDepot]);
        Assert.Equal(OldGame, service.DepotOwners[SoleDepot]);
    }

    [Theory]
    [InlineData("""
        "50" { "appid" "50" "public_only" "1" "common" { "name" "Game 50" "type" "Game" } }
        """)]
    [InlineData("""
        "50" { "appinfo" { "public_only" "1" "common" { "name" "Game 50" "type" "Game" } } }
        """)]
    public async Task RefusedAppWithoutDepotBlock_KeepsItsDepot(string oldGameAnswer)
    {
        FakeSteam steam = new()
        {
            Answer = id => id switch
            {
                OldGame => KeyValueText.Parse(oldGameAnswer),
                NewGame => WithDepot(NewGame, MovedDepot),
                _ => WithDepots(id)
            }
        };
        DepotMappingService service = SeedService(steam);

        await service.BuildDepotIndexAsync([OldGame, NewGame], CancellationToken.None);
        service.RemoveAppsFromUnlistedDepots();

        Assert.Equal<uint>([OldGame, NewGame], service.DepotMappings[MovedDepot].Order());
        Assert.Equal(OldGame, service.DepotOwners[MovedDepot]);
        Assert.Equal<uint>([OldGame], service.DepotMappings[SoleDepot]);
    }

    private static DepotMappingService SeedService(FakeSteam steam)
    {
        DepotMappingService service = steam.Service();
        service.LoadExistingMappings(
            new Dictionary<uint, HashSet<uint>>
            {
                [SoleDepot] = [OldGame],
                [MovedDepot] = [OldGame]
            },
            new Dictionary<uint, string>
            {
                [OldGame] = "Game 50",
                [NewGame] = "Game 100"
            },
            new Dictionary<uint, uint>
            {
                [SoleDepot] = OldGame,
                [MovedDepot] = OldGame
            },
            new Dictionary<uint, string>
            {
                [OldGame] = "game",
                [NewGame] = "game"
            },
            headerImages: null,
            new Dictionary<uint, List<PicsDepotRelationship>>
            {
                [SoleDepot] = [DepotIdentity.CreateRelationship(OldGame, SoleDepot, null, null, true)],
                [MovedDepot] = [DepotIdentity.CreateRelationship(OldGame, MovedDepot, null, null, true)]
            });
        return service;
    }

    private static KeyValue WithDepot(uint appId, uint depotId)
    {
        return KeyValueText.Parse($$"""
            "{{appId}}" { "common" { "name" "Game {{appId}}" "type" "Game" } "depots" { "{{depotId}}" { "manifests" { "public" { "gid" "1" } } } } }
            """);
    }
}
