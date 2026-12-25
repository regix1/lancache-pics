using PicsDataCollector.Services;

namespace PicsDataCollector;

class Program
{
    static async Task<int> Main(string[] args)
    {
        Console.WriteLine("Steam PICS Depot Mapping Collector");
        Console.WriteLine("===================================");
        Console.WriteLine();

        // Parse arguments
        bool incrementalOnly = args.Contains("--incremental");
        bool fullUpdate = args.Contains("--full");
        string? resolveDepotsArg = GetArgValue(args, "--resolve-depots");
        string? resolveDepotsFileArg = GetArgValue(args, "--resolve-depots-file");

        if (incrementalOnly && fullUpdate)
        {
            Console.WriteLine("Error: Cannot specify both --incremental and --full");
            return 1;
        }

        // Parse orphan depot IDs from --resolve-depots and/or --resolve-depots-file
        var orphanDepotIds = new List<uint>();

        if (resolveDepotsArg != null)
        {
            foreach (var part in resolveDepotsArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (uint.TryParse(part, out uint depotId) && depotId != 0)
                {
                    orphanDepotIds.Add(depotId);
                }
                else
                {
                    Console.WriteLine($"Warning: Ignoring invalid depot ID '{part}'");
                }
            }
        }

        if (resolveDepotsFileArg != null)
        {
            if (!File.Exists(resolveDepotsFileArg))
            {
                Console.WriteLine($"Error: Resolve depots file not found: {resolveDepotsFileArg}");
                return 1;
            }

            var lines = await File.ReadAllLinesAsync(resolveDepotsFileArg);
            foreach (var line in lines)
            {
                var trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
                    continue;

                if (uint.TryParse(trimmed, out uint depotId) && depotId != 0)
                {
                    orphanDepotIds.Add(depotId);
                }
                else
                {
                    Console.WriteLine($"Warning: Ignoring invalid depot ID '{trimmed}' in file");
                }
            }
        }

        if (orphanDepotIds.Count > 0)
        {
            orphanDepotIds = orphanDepotIds.Distinct().ToList();
            Console.WriteLine($"Orphan depots to resolve: {orphanDepotIds.Count}");
        }

        // Initialize services
        var persistenceService = new DataPersistenceService();
        var connectionService = new SteamConnectionService();
        var enumerationService = new PicsEnumerationService(connectionService);
        var mappingService = new DepotMappingService(connectionService);

        try
        {
            // Load existing data. A seed that exists but cannot be opened or does not parse throws here, before Steam is contacted.
            (Models.PicsJsonData? seed, uint seedChangeNumber) = await persistenceService.LoadExistingDataAsync();
            (Dictionary<uint, HashSet<uint>> depotMappings, Dictionary<uint, string> appNames, Dictionary<uint, uint> depotOwners, Dictionary<uint, string> appTypes, Dictionary<uint, string> headerImages, Dictionary<uint, List<Models.PicsDepotRelationship>> relationships, Dictionary<uint, DateTime> seedDiscoveredAt, List<uint> seedPendingAppIds) = persistenceService.ExtractMappingsFromData(seed);

            uint lastChangeNumber = 0;
            bool seedHasDepots = depotMappings.Count > 0;
            if (incrementalOnly)
            {
                Console.WriteLine("Mode: Incremental update");
                lastChangeNumber = seedChangeNumber;

                if (seed != null)
                {
                    mappingService.LoadExistingMappings(depotMappings, appNames, depotOwners, appTypes, headerImages, relationships);
                }
            }
            else if (fullUpdate)
            {
                Console.WriteLine("Mode: Full update");
                // Steam leaves delisted games out of its app list, so a full run also asks about every app the
                // last map knew, notes which apps had no picture link, and restores what that map knew of apps
                // that Steam left out or refused a token for.
                mappingService.NoteAppsWithoutHeaderImage(appNames, headerImages);
            }
            else if (seed != null)
            {
                // Auto-detect based on existing file
                Console.WriteLine("Mode: Incremental update (auto-detected)");
                lastChangeNumber = seedChangeNumber;
                mappingService.LoadExistingMappings(depotMappings, appNames, depotOwners, appTypes, headerImages, relationships);
                incrementalOnly = true;
            }
            else
            {
                Console.WriteLine("Mode: Full update (no existing data found)");
            }

            Console.WriteLine();

            // An incremental run whose seed holds depots stops sending new Steam requests 35 minutes after connect starts.
            using var runCts = incrementalOnly && seedHasDepots
                ? new CancellationTokenSource(TimeSpan.FromMinutes(35))
                : new CancellationTokenSource();

            // Connect to Steam
            await connectionService.ConnectAndLoginAsync();

            Console.WriteLine();

            (uint finalChangeNumber, List<uint> appIds) = await ReadAppListAsync(
                enumerationService.GetCurrentChangeNumberAsync,
                () => enumerationService.EnumerateAllAppIdsAsync(incrementalOnly, lastChangeNumber),
                seedPendingAppIds,
                appNames.Keys);

            // Build depot mappings (this collects app types from PICS)
            DepotMappingService.FetchResult mainResult = await mappingService.BuildDepotIndexAsync(appIds, runCts.Token);

            // A full run, or any run whose seed held no depots, saves a complete map or nothing; left-out apps do not block saving.
            if (!CanSaveRun(incrementalOnly, seedHasDepots, mainResult.UnfetchedAppIds))
            {
                Console.WriteLine($"::error::{mainResult.UnfetchedAppIds.Count} apps were not fetched, so this run saves nothing");
                return 1;
            }

            DepotMappingService.FetchResult orphanResult = new([], []);

            // Resolve orphan depots if requested. Skipped when the main fetch left apps unfetched.
            if (orphanDepotIds.Count > 0 && mainResult.UnfetchedAppIds.Count == 0)
            {
                Console.WriteLine();
                Console.WriteLine($"Resolving {orphanDepotIds.Count} orphan depots from delisted games...");
                using var orphanCts = CancellationTokenSource.CreateLinkedTokenSource(runCts.Token);
                orphanCts.CancelAfter(TimeSpan.FromMinutes(10));
                orphanResult = await mappingService.ResolveOrphanDepotsAsync(orphanDepotIds, orphanCts.Token);
                Console.WriteLine($"Orphan depot resolution: {orphanResult.UnfetchedAppIds.Count} follow-up apps not fetched");
                Console.WriteLine();
            }
            else if (orphanDepotIds.Count > 0)
            {
                Console.WriteLine($"Skipping orphan depot resolution: {mainResult.UnfetchedAppIds.Count} apps of the main fetch were not fetched");
            }

            if (!incrementalOnly)
            {
                List<uint> leftOutAppIds = mainResult.LeftOutAppIds.Union(orphanResult.LeftOutAppIds).ToList();
                mappingService.RestoreLeftOutApps(leftOutAppIds, appNames, appTypes, headerImages, relationships);
            }
            else
            {
                mappingService.RemoveAppsFromUnlistedDepots();
            }

            List<uint> pendingAppIds = CombinePendingAppIds(mainResult, orphanResult);

            Console.WriteLine();
            Console.WriteLine("Validating header image URLs...");
            await mappingService.ValidateHeaderImagesAsync();

            // Save depot mappings to JSON (now includes app types and header images)
            await persistenceService.SaveMappingsAsync(mappingService, finalChangeNumber, seedDiscoveredAt, pendingAppIds);

            if (pendingAppIds.Count > 0)
            {
                Console.WriteLine($"::warning::{pendingAppIds.Count} apps were not fetched and carry over to the next run");
            }

            Console.WriteLine();
            Console.WriteLine("Collection complete!");
            Console.WriteLine($"Total depot mappings: {mappingService.DepotMappings.Count}");
            Console.WriteLine($"Total unique apps: {mappingService.AppNames.Count}");

            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error: {ex}");
            return 1;
        }
        finally
        {
            // Every exit after the client exists disconnects: on Linux a connection left open after a failed
            // connect kept the process running after Main returned.
            connectionService.Disconnect();
        }
    }

    internal static async Task<(uint FinalChangeNumber, List<uint> AppIds)> ReadAppListAsync(
        Func<Task<uint>> getCurrentChangeNumberAsync,
        Func<Task<(List<uint> AppIds, bool IsAppList)>> enumerateAppIdsAsync,
        IReadOnlyCollection<uint> seedPendingAppIds,
        IReadOnlyCollection<uint> knownAppIds)
    {
        // Read before the scan, so a change made while it runs is fetched again by the next run, not skipped.
        uint finalChangeNumber = await getCurrentChangeNumberAsync();

        // Enumerate app IDs
        Console.WriteLine("Enumerating app IDs via PICS...");
        (List<uint> appIds, bool isAppList) = await enumerateAppIdsAsync();
        if (!isAppList)
        {
            // Only Steam's app list leaves delisted games out, so a run on the changed apps asks about those alone.
            knownAppIds = [];
        }
        if (seedPendingAppIds.Count > 0 || knownAppIds.Count > 0)
        {
            int listed = appIds.Count;
            HashSet<uint> listedSet = [.. appIds];
            // Pending apps named by this list run first so unanswered ones stay at the back of the next run.
            appIds = seedPendingAppIds.Where(listedSet.Contains)
                .Union(appIds)
                .Union(knownAppIds)
                .Union(seedPendingAppIds)
                .ToList();
            Console.WriteLine($"Added {appIds.Count - listed} apps the last map knew or did not fetch that this run's app list left out");
        }
        Console.WriteLine($"Found {appIds.Count} app IDs to process");
        Console.WriteLine();
        return (finalChangeNumber, appIds);
    }

    internal static bool CanSaveRun(bool incrementalOnly, bool seedHasDepots, IReadOnlyCollection<uint> unfetchedAppIds)
    {
        return unfetchedAppIds.Count == 0 || (incrementalOnly && seedHasDepots);
    }

    internal static List<uint> CombinePendingAppIds(
        DepotMappingService.FetchResult mainResult,
        DepotMappingService.FetchResult orphanResult)
    {
        return mainResult.UnfetchedAppIds
            .Union(orphanResult.UnfetchedAppIds)
            .Union(mainResult.LeftOutAppIds)
            .Union(orphanResult.LeftOutAppIds)
            .ToList();
    }

    private static string? GetArgValue(string[] args, string argName)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == argName && i + 1 < args.Length)
            {
                return args[i + 1];
            }

            if (args[i].StartsWith(argName + "=", StringComparison.Ordinal))
            {
                return args[i][(argName.Length + 1)..];
            }
        }
        return null;
    }
}
