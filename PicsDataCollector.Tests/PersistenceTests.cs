using System.Text.Json;
using System.Text.Json.Nodes;
using PicsDataCollector.Models;
using PicsDataCollector.Services;
using Xunit;
using static PicsDataCollector.Tests.SeedText;

namespace PicsDataCollector.Tests;

// The published file's format: what LANCache Manager and the next run read back.
public sealed class PersistenceTests : IDisposable
{
    private const string SeedWithOneDepot = """
        {
          "metadata": { "version": "1.1", "lastChangeNumber": 3 },
          "depotMappings": {
            "71": {
              "ownerId": 70,
              "appIds": [70, 75],
              "appNames": ["Half-Life", "Half-Life Demo"],
              "appTypes": ["game", "demo"],
              "appHeaderImages": ["https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/70/header.jpg", ""],
              "discoveredAt": "2026-12-20T17:21:36Z"
            }
          }
        }
        """;

    private readonly string _folder = Directory.CreateTempSubdirectory().FullName;

    public void Dispose()
    {
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task SavedFile_HasNoSourceKey()
    {
        string path = Path.Combine(_folder, "out.json");
        await SaveOneDepotAsync(path);

        JsonNode root = JsonNode.Parse(await File.ReadAllTextAsync(path))!;

        Assert.Empty(KeysNamed(root, "source"));
        Assert.Single(KeysNamed(root, "discoveredAt"));
    }

    [Fact]
    public async Task SeededDepot_KeepsSeedDiscoveredAt_AndNewDepotGetsWriteTime()
    {
        var output = new DataPersistenceService(Path.Combine(_folder, "out.json"));
        PicsJsonData? seed = await LoadJsonAsync(SeedWithOneDepot);
        (Dictionary<uint, HashSet<uint>> depotMappings, Dictionary<uint, string> appNames, _, _, _, _, Dictionary<uint, DateTime> discoveredAt, _) =
            output.ExtractMappingsFromData(seed);
        depotMappings[72] = [70];
        DateTime before = DateTime.UtcNow;

        await output.SaveToJsonAsync(depotMappings, appNames, 3, depotDiscoveredAt: discoveredAt);
        (PicsJsonData? saved, uint _) = await output.LoadExistingDataAsync();

        DateTime seeded = saved!.DepotMappings!["71"].DiscoveredAt;
        Assert.Equal(new DateTime(2026, 12, 20, 17, 21, 36, DateTimeKind.Utc), seeded);
        Assert.Equal(DateTimeKind.Utc, seeded.Kind);
        DateTime added = saved.DepotMappings["72"].DiscoveredAt;
        Assert.InRange(added, before, DateTime.UtcNow);
        Assert.Equal(DateTimeKind.Utc, added.Kind);
    }

    [Fact]
    public async Task SameInputSavedTwice_HasTheSameDigest()
    {
        string firstPath = Path.Combine(_folder, "first.json");
        string secondPath = Path.Combine(_folder, "second.json");
        await SaveOneDepotAsync(firstPath);
        await Task.Delay(20);
        await SaveOneDepotAsync(secondPath);

        Assert.Equal(await DigestAsync(firstPath), await DigestAsync(secondPath));
    }

    [Fact]
    public void AppWithoutLink_IsWrittenAsEmpty_AndEveryListMatchesAppIds()
    {
        var persistence = new DataPersistenceService(Path.Combine(_folder, "out.json"));

        PicsJsonData built = persistence.BuildPicsData(
            new Dictionary<uint, HashSet<uint>> { [71] = [70, 75] },
            new Dictionary<uint, string> { [70] = "Half-Life" },
            3,
            new Dictionary<uint, uint> { [71] = 70 },
            new Dictionary<uint, string> { [70] = "game" },
            new Dictionary<uint, string> { [70] = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/70/header.jpg" });

        PicsDepotMapping mapping = built.DepotMappings!["71"];
        Assert.Equal(["https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/70/header.jpg", ""], mapping.AppHeaderImages!);
        Assert.Equal(mapping.AppIds!.Count, mapping.AppNames!.Count);
        Assert.Equal(mapping.AppIds.Count, mapping.AppTypes!.Count);
        Assert.Equal(mapping.AppIds.Count, mapping.AppHeaderImages!.Count);
    }

    [Fact]
    public async Task EmptyHeaderLink_IsNotLoaded()
    {
        PicsJsonData? seed = await LoadJsonAsync(SeedWithOneDepot);

        (_, _, _, _, Dictionary<uint, string> appHeaderImages, _, _, _) = new DataPersistenceService(Path.Combine(_folder, "out.json")).ExtractMappingsFromData(seed);

        Assert.Equal([70u], appHeaderImages.Keys);
    }

    [Fact]
    public async Task SeedWithDepotZero_LoadsOnlyTheOtherDepots()
    {
        PicsJsonData? seed = await LoadJsonAsync("""
            {
              "metadata": { "version": "1.1", "lastChangeNumber": 3 },
              "depotMappings": {
                "0": {
                  "ownerId": 70,
                  "appIds": [70],
                  "appNames": ["Half-Life"],
                  "appTypes": ["game"],
                  "relationships": [{ "sourceAppId": 70, "hasPublicManifest": true }]
                },
                "71": {
                  "ownerId": 70,
                  "appIds": [70],
                  "appNames": ["Half-Life"],
                  "appTypes": ["game"],
                  "relationships": [{ "sourceAppId": 70, "hasPublicManifest": true }]
                }
              }
            }
            """);

        (Dictionary<uint, HashSet<uint>> depotMappings, _, Dictionary<uint, uint> depotOwners, _, _, Dictionary<uint, List<PicsDepotRelationship>> relationships, _, _) =
            new DataPersistenceService(Path.Combine(_folder, "out.json")).ExtractMappingsFromData(seed);

        Assert.Equal([71u], depotMappings.Keys);
        Assert.Equal([71u], depotOwners.Keys);
        Assert.Equal([71u], relationships.Keys);
    }

    [Fact]
    public async Task PendingAppIds_RoundTripThroughSaveAndLoad()
    {
        var persistence = new DataPersistenceService(Path.Combine(_folder, "out.json"));
        await persistence.SaveToJsonAsync(
            new Dictionary<uint, HashSet<uint>> { [71] = [70] },
            new Dictionary<uint, string> { [70] = "Half-Life" },
            3,
            pendingAppIds: [440, 570]);

        (PicsJsonData? saved, uint _) = await persistence.LoadExistingDataAsync();
        (_, _, _, _, _, _, _, List<uint> pendingAppIds) = persistence.ExtractMappingsFromData(saved);

        Assert.Equal([440u, 570u], pendingAppIds);
    }

    [Fact]
    public async Task FileWithoutPendingAppIds_LoadsAnEmptyList()
    {
        PicsJsonData? seed = await LoadJsonAsync(SeedWithOneDepot);

        (_, _, _, _, _, _, _, List<uint> pendingAppIds) = new DataPersistenceService(Path.Combine(_folder, "out.json")).ExtractMappingsFromData(seed);

        Assert.Empty(pendingAppIds);
    }

    [Fact]
    public async Task SavedFile_HasNoIndentation_AndLeavesNoTempFile()
    {
        string path = Path.Combine(_folder, "out.json");
        await File.WriteAllTextAsync(path, SeedWithOneDepot);
        await SaveOneDepotAsync(path);

        string text = await File.ReadAllTextAsync(path);

        Assert.DoesNotContain("\n", text);
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public async Task SeedThatIsNotValidJson_Throws()
    {
        string path = Path.Combine(_folder, "seed.json");
        await File.WriteAllTextAsync(path, "{\"metadata\": {\"version\": ");

        await Assert.ThrowsAnyAsync<JsonException>(() => new DataPersistenceService(path).LoadExistingDataAsync());
    }

    [Fact]
    public async Task MissingSeed_LoadsNothing()
    {
        (PicsJsonData? seed, uint changeNumber) = await new DataPersistenceService(Path.Combine(_folder, "absent.json")).LoadExistingDataAsync();

        Assert.Null(seed);
        Assert.Equal(0u, changeNumber);
    }

    [Fact]
    public async Task MissingSeedFolder_LoadsNothing()
    {
        (PicsJsonData? seed, uint changeNumber) = await new DataPersistenceService(Path.Combine(_folder, "absent", "seed.json")).LoadExistingDataAsync();

        Assert.Null(seed);
        Assert.Equal(0u, changeNumber);
    }

    // A folder in the file's place stands for every seed that exists and cannot be opened.
    [Fact]
    public async Task SeedThatCannotBeOpened_Throws()
    {
        string path = Path.Combine(_folder, "seed.json");
        Directory.CreateDirectory(path);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => new DataPersistenceService(path).LoadExistingDataAsync());

        Assert.Empty(Directory.GetFiles(_folder));
    }

    private static Task SaveOneDepotAsync(string path)
    {
        var persistence = new DataPersistenceService(path);
        return persistence.SaveToJsonAsync(
            new Dictionary<uint, HashSet<uint>> { [71] = [70] },
            new Dictionary<uint, string> { [70] = "Half-Life" },
            3,
            new Dictionary<uint, uint> { [71] = 70 },
            new Dictionary<uint, string> { [70] = "game" },
            new Dictionary<uint, string> { [70] = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/70/header.jpg" });
    }

    // The workflow compares runs by this digest: the file without metadata and without each depot's discoveredAt.
    internal static async Task<string> DigestAsync(string path)
    {
        JsonObject root = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        root.Remove("metadata");
        foreach (KeyValuePair<string, JsonNode?> depot in root["depotMappings"]!.AsObject())
        {
            depot.Value!.AsObject().Remove("discoveredAt");
        }
        return root.ToJsonString();
    }

    private static List<string> KeysNamed(JsonNode? node, string name)
    {
        List<string> found = [];
        if (node is JsonObject jsonObject)
        {
            foreach (KeyValuePair<string, JsonNode?> property in jsonObject)
            {
                if (property.Key == name)
                {
                    found.Add(property.Key);
                }
                found.AddRange(KeysNamed(property.Value, name));
            }
        }
        else if (node is JsonArray jsonArray)
        {
            foreach (JsonNode? item in jsonArray)
            {
                found.AddRange(KeysNamed(item, name));
            }
        }
        return found;
    }
}
