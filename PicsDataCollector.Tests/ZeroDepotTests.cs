using PicsDataCollector.Models;
using PicsDataCollector.Services;
using SteamKit2;
using Xunit;
using static PicsDataCollector.Tests.KeyValueText;
using static PicsDataCollector.Tests.SeedText;

namespace PicsDataCollector.Tests;

public sealed class ZeroDepotTests
{
    [Fact]
    public void ZeroDepot_IsIgnoredByProcessingAndHasDepots()
    {
        KeyValue appWithZeroAndValid = Parse("""
            "70" { "common" { "name" "Game 70" "type" "game" } "depots" { "0" { "manifests" { "public" { "gid" "1" } } } "71" { "manifests" { "public" { "gid" "1" } } } } }
            """);
        KeyValue appWithOnlyZero = Parse("""
            "70" { "common" { "name" "Game 70" "type" "game" } "depots" { "0" { "manifests" { "public" { "gid" "1" } } } } }
            """);
        var service = new DepotMappingService(new SteamConnectionService());

        service.ProcessAppDepots(70, appWithZeroAndValid);
        service.RebuildDerivedOwners();

        Assert.False(
            service.DepotMappings.ContainsKey(0u),
            "ProcessAppDepots stored depot 0, which causes LANCache Manager to reject the map.");
        Assert.False(
            service.DepotRelationships.ContainsKey(0u),
            "ProcessAppDepots stored a relationship for depot 0.");
        Assert.False(
            service.DepotOwners.ContainsKey(0u),
            "RebuildDerivedOwners stored an owner for depot 0.");
        Assert.Contains(70u, service.DepotMappings[71u]);
        Assert.False(
            DepotMappingService.HasDepots(appWithOnlyZero),
            "HasDepots treated depot 0 as a depot.");
    }

    [Fact]
    public async Task SeedWithZeroDepot_IsDroppedWhenLoadedAndRebuilt()
    {
        const string seedJson = """
            {
              "metadata": { "version": "1.1", "lastChangeNumber": 3 },
              "depotMappings": {
                "0": {
                  "ownerId": 80,
                  "appIds": [80],
                  "appNames": ["Zero Depot App"],
                  "appTypes": ["game"],
                  "appHeaderImages": ["https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/80/header.jpg"],
                  "discoveredAt": "2026-12-20T17:21:36Z",
                  "relationships": [
                    {
                      "sourceAppId": 80,
                      "hasPublicManifest": true,
                      "manifestAppId": 80,
                      "licenseAppId": 80
                    }
                  ]
                },
                "71": {
                  "ownerId": 70,
                  "appIds": [70],
                  "appNames": ["Half-Life"],
                  "appTypes": ["game"],
                  "appHeaderImages": ["https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/70/header.jpg"],
                  "discoveredAt": "2026-12-20T17:21:36Z"
                }
              }
            }
            """;
        var persistence = new DataPersistenceService(Path.Combine(Path.GetTempPath(), "unused-zero-depot.json"));
        PicsJsonData? seed = await LoadJsonAsync(seedJson);

        (Dictionary<uint, HashSet<uint>> depotMappings, Dictionary<uint, string> appNames, Dictionary<uint, uint> depotOwners, Dictionary<uint, string> appTypes, Dictionary<uint, string> headerImages, Dictionary<uint, List<PicsDepotRelationship>> relationships, Dictionary<uint, DateTime> discoveredAt, _) =
            persistence.ExtractMappingsFromData(seed);
        PicsJsonData rebuilt = persistence.BuildPicsData(
            depotMappings,
            appNames,
            lastChangeNumber: 3,
            depotOwners,
            appTypes,
            headerImages,
            relationships,
            discoveredAt);

        Assert.False(
            depotMappings.ContainsKey(0u),
            "ExtractMappingsFromData loaded depot 0 from the previous map, so the next run would publish it again.");
        Assert.False(
            depotOwners.ContainsKey(0u),
            "ExtractMappingsFromData loaded an owner for depot 0.");
        Assert.False(
            relationships.ContainsKey(0u),
            "ExtractMappingsFromData loaded relationships for depot 0.");
        Assert.False(
            discoveredAt.ContainsKey(0u),
            "ExtractMappingsFromData loaded discoveredAt for depot 0.");
        Assert.False(
            rebuilt.DepotMappings!.ContainsKey("0"),
            "BuildPicsData kept depot 0 when rebuilding from the previous map.");
        Assert.True(rebuilt.DepotMappings.ContainsKey("71"));
    }
}
