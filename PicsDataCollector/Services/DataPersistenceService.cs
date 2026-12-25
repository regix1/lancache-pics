using System.Text.Json;
using PicsDataCollector.Models;

namespace PicsDataCollector.Services;

public class DataPersistenceService
{
    private readonly string _outputFilePath;

    // Unindented: readers parse JSON, not lines, and indentation added about 80 MB to a full map.
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public DataPersistenceService(string? outputFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(outputFilePath))
        {
            _outputFilePath = outputFilePath;
            return;
        }

        // Save to output directory in repository root
        var baseDir = AppContext.BaseDirectory;
        var projectDir = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", ".."));
        var outputDir = Path.Combine(projectDir, "output");
        _outputFilePath = Path.Combine(outputDir, "pics_depot_mappings.json");
    }

    public async Task<(PicsJsonData? data, uint lastChangeNumber)> LoadExistingDataAsync()
    {
        // A seed that exists but cannot be opened or does not parse throws: treating it as missing would start a
        // full scan from change number 0 and publish its result over the last good map. File.Exists answers false
        // for a file it may not read too, so the file is opened to find out.
        string json;
        try
        {
            json = await File.ReadAllTextAsync(_outputFilePath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            Console.WriteLine($"No existing data file found at: {_outputFilePath}");
            return (null, 0);
        }
        PicsJsonData? loaded = JsonSerializer.Deserialize<PicsJsonData>(json, JsonOptions);

        uint lastChangeNumber = loaded?.Metadata?.LastChangeNumber ?? 0;

        if (loaded?.DepotMappings != null)
        {
            Console.WriteLine($"Loaded {loaded.Metadata?.TotalMappings ?? 0} existing mappings from {_outputFilePath}");
            Console.WriteLine($"Last change number: {lastChangeNumber}");
        }

        return (loaded, lastChangeNumber);
    }

    public async Task SaveToJsonAsync(
        Dictionary<uint, HashSet<uint>> depotMappings,
        Dictionary<uint, string> appNames,
        uint lastChangeNumber,
        Dictionary<uint, uint>? depotOwners = null,
        Dictionary<uint, string>? appTypes = null,
        Dictionary<uint, string>? appHeaderImages = null,
        Dictionary<uint, List<PicsDepotRelationship>>? depotRelationships = null,
        Dictionary<uint, DateTime>? depotDiscoveredAt = null,
        List<uint>? pendingAppIds = null)
    {
        Console.WriteLine();
        Console.WriteLine("Saving to JSON...");

        var picsData = BuildPicsData(
            depotMappings,
            appNames,
            lastChangeNumber,
            depotOwners,
            appTypes,
            appHeaderImages,
            depotRelationships,
            depotDiscoveredAt,
            pendingAppIds);

        string jsonContent = JsonSerializer.Serialize(picsData, JsonOptions);

        // Ensure directory exists
        var directory = Path.GetDirectoryName(_outputFilePath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // The load reads this same path, so a run killed mid-write must never leave a cut-short file there.
        string tempPath = _outputFilePath + ".tmp";
        await File.WriteAllTextAsync(tempPath, jsonContent);
        File.Move(tempPath, _outputFilePath, overwrite: true);

        Console.WriteLine($"Saved to {_outputFilePath}");
        Console.WriteLine($"Total mappings: {picsData.Metadata!.TotalMappings}");
    }

    // Copies the scan's state out of its concurrent collections and saves it.
    internal Task SaveMappingsAsync(
        DepotMappingService mappingService,
        uint lastChangeNumber,
        Dictionary<uint, DateTime> depotDiscoveredAt,
        List<uint> pendingAppIds)
    {
        Dictionary<uint, List<PicsDepotRelationship>> depotRelationships = mappingService.DepotRelationships.ToDictionary(
            (KeyValuePair<uint, Dictionary<uint, PicsDepotRelationship>> depot) => depot.Key,
            (KeyValuePair<uint, Dictionary<uint, PicsDepotRelationship>> depot) => depot.Value.Values.ToList());
        return SaveToJsonAsync(
            new Dictionary<uint, HashSet<uint>>(mappingService.DepotMappings),
            new Dictionary<uint, string>(mappingService.AppNames),
            lastChangeNumber,
            new Dictionary<uint, uint>(mappingService.DepotOwners),
            new Dictionary<uint, string>(mappingService.AppTypes),
            new Dictionary<uint, string>(mappingService.AppHeaderImages),
            depotRelationships,
            depotDiscoveredAt,
            pendingAppIds);
    }

    public PicsJsonData BuildPicsData(
        Dictionary<uint, HashSet<uint>> depotMappings,
        Dictionary<uint, string> appNames,
        uint lastChangeNumber,
        Dictionary<uint, uint>? depotOwners = null,
        Dictionary<uint, string>? appTypes = null,
        Dictionary<uint, string>? appHeaderImages = null,
        Dictionary<uint, List<PicsDepotRelationship>>? depotRelationships = null,
        Dictionary<uint, DateTime>? depotDiscoveredAt = null,
        List<uint>? pendingAppIds = null)
    {
        DateTime writtenAt = DateTime.UtcNow;
        var picsData = new PicsJsonData
        {
            Metadata = new PicsMetadata
            {
                LastUpdated = writtenAt,
                TotalMappings = depotMappings.Sum(kvp => kvp.Value.Count),
                Version = "1.1",
                NextUpdateDue = writtenAt.AddDays(2),
                LastChangeNumber = lastChangeNumber,
                PendingAppIds = pendingAppIds ?? []
            },
            DepotMappings = new Dictionary<string, PicsDepotMapping>()
        };

        foreach (var (depotId, appIds) in depotMappings)
        {
            var appIdsList = new List<uint>();
            uint? ownerId = null;

            // A loaded file can carry an ownerId that is absent from its own appIds, and listing an app the depot
            // does not map to would invent a name, a type and a header image for it.
            if (depotOwners != null && depotOwners.TryGetValue(depotId, out var ownerAppId) && appIds.Contains(ownerAppId))
            {
                ownerId = ownerAppId;
                // The owner keeps index 0 and the other apps follow in ID order, so the list depends only on
                // its entries and not on the order Steam answered.
                appIdsList.Add(ownerAppId);
                appIdsList.AddRange(appIds.Where(id => id != ownerAppId).OrderBy(id => id));
            }
            else
            {
                appIdsList = appIds.ToList();
            }

            var appNamesList = appIdsList.Select(appId =>
                appNames.TryGetValue(appId, out var name) ? name : $"App {appId}"
            ).ToList();

            var appTypesList = appIdsList.Select(appId =>
                appTypes != null && appTypes.TryGetValue(appId, out var type) ? type : "unknown"
            ).ToList();

            // "" marks an app whose link the check did not accept; the list keeps one entry per app ID.
            List<string> appHeaderImagesList = appIdsList.Select(appId =>
                appHeaderImages != null && appHeaderImages.TryGetValue(appId, out string? picsUrl)
                    ? picsUrl
                    : ""
            ).ToList();

            List<PicsDepotRelationship>? relationships = null;
            depotRelationships?.TryGetValue(depotId, out relationships);
            // The relationships come from a hash table whose order shifts between runs, so they are written by source app.
            relationships = relationships?.OrderBy((PicsDepotRelationship relationship) => relationship.SourceAppId).ToList();

            // A depot the seed already listed keeps its first-seen time, so only new depots change it.
            DateTime discoveredAt = depotDiscoveredAt != null && depotDiscoveredAt.TryGetValue(depotId, out DateTime seenAt)
                ? seenAt
                : writtenAt;

            picsData.DepotMappings[depotId.ToString()] = new PicsDepotMapping
            {
                OwnerId = ownerId,
                AppIds = appIdsList,
                AppNames = appNamesList,
                AppTypes = appTypesList,
                AppHeaderImages = appHeaderImagesList,
                Relationships = relationships,
                DiscoveredAt = discoveredAt
            };
        }

        return picsData;
    }

    public (Dictionary<uint, HashSet<uint>> depotMappings, Dictionary<uint, string> appNames, Dictionary<uint, uint> depotOwners, Dictionary<uint, string> appTypes, Dictionary<uint, string> appHeaderImages, Dictionary<uint, List<PicsDepotRelationship>> relationships, Dictionary<uint, DateTime> discoveredAt, List<uint> pendingAppIds) ExtractMappingsFromData(PicsJsonData? data)
    {
        var depotMappings = new Dictionary<uint, HashSet<uint>>();
        var appNames = new Dictionary<uint, string>();
        var depotOwners = new Dictionary<uint, uint>();
        var appTypes = new Dictionary<uint, string>();
        var appHeaderImages = new Dictionary<uint, string>();
        var relationships = new Dictionary<uint, List<PicsDepotRelationship>>();
        var discoveredAt = new Dictionary<uint, DateTime>();
        // A file older than the field has no pendingAppIds and loads with none.
        List<uint> pendingAppIds = data?.Metadata?.PendingAppIds ?? [];

        if (data?.DepotMappings == null)
        {
            return (depotMappings, appNames, depotOwners, appTypes, appHeaderImages, relationships, discoveredAt, pendingAppIds);
        }

        foreach (var (depotIdStr, mapping) in data.DepotMappings)
        {
            if (!uint.TryParse(depotIdStr, out uint depotId) || depotId == 0)
                continue;

            var set = new HashSet<uint>();
            if (mapping.AppIds != null)
            {
                foreach (var appId in mapping.AppIds)
                {
                    set.Add(appId);
                }
            }
            depotMappings[depotId] = set;

            // Extract owner ID if available. A file with no ownerId keeps none, so the next scan derives it
            // from the relationships instead of inheriting whatever app happened to be first in the list.
            if (mapping.OwnerId.HasValue)
            {
                depotOwners[depotId] = mapping.OwnerId.Value;
            }

            if (mapping.AppNames != null && mapping.AppIds != null)
            {
                for (int i = 0; i < Math.Min(mapping.AppIds.Count, mapping.AppNames.Count); i++)
                {
                    appNames.TryAdd(mapping.AppIds[i], mapping.AppNames[i]);
                }
            }

            // Extract app types if available
            if (mapping.AppTypes != null && mapping.AppIds != null)
            {
                for (int i = 0; i < Math.Min(mapping.AppIds.Count, mapping.AppTypes.Count); i++)
                {
                    appTypes.TryAdd(mapping.AppIds[i], mapping.AppTypes[i]);
                }
            }

            // Extract header images if available. An unchecked "" is left out, so this run checks that app again.
            if (mapping.AppHeaderImages != null && mapping.AppIds != null)
            {
                for (int i = 0; i < Math.Min(mapping.AppIds.Count, mapping.AppHeaderImages.Count); i++)
                {
                    if (!string.IsNullOrEmpty(mapping.AppHeaderImages[i]))
                    {
                        appHeaderImages.TryAdd(mapping.AppIds[i], mapping.AppHeaderImages[i]);
                    }
                }
            }

            if (mapping.Relationships is { Count: > 0 })
            {
                relationships[depotId] = mapping.Relationships;
            }

            // A hand-written or older file can omit discoveredAt; such a depot gets the next write time.
            if (mapping.DiscoveredAt != default)
            {
                discoveredAt[depotId] = mapping.DiscoveredAt;
            }
        }

        return (depotMappings, appNames, depotOwners, appTypes, appHeaderImages, relationships, discoveredAt, pendingAppIds);
    }
}
