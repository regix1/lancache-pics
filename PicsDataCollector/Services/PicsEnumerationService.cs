using SteamKit2;

namespace PicsDataCollector.Services;

public class PicsEnumerationService
{
    private readonly SteamConnectionService _connectionService;
    private readonly Func<Task> _renewSession;

    // Each Steam call gets 3 tries. A Steam session call renews the session between tries; an app-list page
    // waits 5 s, and two waits keep the retry wait of one page under 30 s.
    private const int MaxAttempts = 3;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    // SteamKit2 stops its job timer when the connection drops, so a job created just after a drop never ends.
    // This wait ends on its own, and it is longer than DepotMappingService.PicsJobLimit.
    internal TimeSpan AnswerLimit { get; init; } = TimeSpan.FromMinutes(2);

    public PicsEnumerationService(SteamConnectionService connectionService)
        : this(connectionService, connectionService.RenewSessionAsync)
    {
    }

    internal PicsEnumerationService(SteamConnectionService connectionService, Func<Task> renewSession)
    {
        _connectionService = connectionService;
        _renewSession = renewSession;
    }

    // IsAppList is false for the list of changed apps, which names delisted games too, unlike Steam's app list.
    public async Task<(List<uint> AppIds, bool IsAppList)> EnumerateAllAppIdsAsync(bool incrementalOnly, uint lastChangeNumberSeen)
    {
        // For full update with no existing data, use Steam Web API
        if (!incrementalOnly && lastChangeNumberSeen == 0)
        {
            Console.WriteLine("Full update mode: Using Steam Web API to get all app IDs");
            List<uint> webApiApps = await GetAppListV1Async();
            Console.WriteLine($"Retrieved {webApiApps.Count} app IDs from Steam Web API");
            return (webApiApps, true);
        }

        // For TRUE incremental updates, use proper PICS change tracking
        if (incrementalOnly && lastChangeNumberSeen > 0)
        {
            Console.WriteLine($"True incremental update: Only fetching apps changed since #{lastChangeNumberSeen}");

            SteamApps.PICSChangesCallback changes = await GetChangesSinceAsync($"Reading the apps changed since #{lastChangeNumberSeen}", lastChangeNumberSeen, sendAppChangelist: true);

            if (changes.RequiresFullUpdate || changes.RequiresFullAppUpdate)
            {
                Console.WriteLine($"⚠️  PICS requires full update - change delta too large!");
                Console.WriteLine($"   Falling back to Web API for full app list");
                return (await GetAppListV1Async(), true);
            }

            // Return only the changed apps
            var changedAppIds = changes.AppChanges.Keys.ToList();
            Console.WriteLine($"Found {changedAppIds.Count} apps with changes since #{lastChangeNumberSeen}");
            Console.WriteLine($"Current change number: #{changes.CurrentChangeNumber}");

            return (changedAppIds, false);
        }

        // For partial/fallback enumeration (shouldn't normally hit this)
        Console.WriteLine("Partial enumeration mode (fallback) - using Web API");
        return (await GetAppListV1Async(), true);
    }

    public async Task<uint> GetCurrentChangeNumberAsync()
    {
        SteamApps.PICSChangesCallback changes = await GetChangesSinceAsync("Reading the current change number", 0, sendAppChangelist: false);
        return changes.CurrentChangeNumber;
    }

    // SteamKit2 fails every job sent on a dropped session at once, so the session is renewed before each new try.
    private Task<SteamApps.PICSChangesCallback> GetChangesSinceAsync(string operation, uint changeNumber, bool sendAppChangelist)
    {
        return RetryAsync(operation, async () =>
        {
            AsyncJob<SteamApps.PICSChangesCallback> job = _connectionService.Apps.PICSGetChangesSince(changeNumber, sendAppChangelist, sendPackageChangelist: false);
            // SteamKit2 cancels a job at its own 10 s default, so the wait is set on the job itself.
            job.Timeout = DepotMappingService.PicsJobLimit;
            SteamApps.PICSChangesCallback changes = await job.ToTask().WaitAsync(AnswerLimit);
            // Number 0 means the read failed. Saved in the file, it would turn the next incremental run into a scan of every app.
            if (changes.CurrentChangeNumber == 0)
            {
                throw new InvalidOperationException("Steam answered with change number 0");
            }
            return changes;
        }, _renewSession);
    }

    // Tries a call up to 3 times, running beforeNextTry between tries; every exception counts, a timed-out job's
    // TaskCanceledException included. The last failure is rethrown, and so is a failure of beforeNextTry.
    internal static async Task<T> RetryAsync<T>(string operation, Func<Task<T>> call, Func<Task> beforeNextTry)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await call();
            }
            catch (Exception ex) when (attempt < MaxAttempts)
            {
                Console.WriteLine($"{operation}: attempt {attempt} of {MaxAttempts} failed: {ex.Message}");
                await beforeNextTry();
            }
        }
    }

    private async Task<List<uint>> GetAppListV1Async()
    {
        // Get Steam API key from environment variable
        var apiKey = Environment.GetEnvironmentVariable("STEAM_API_KEY");
        if (string.IsNullOrEmpty(apiKey))
        {
            throw new InvalidOperationException("STEAM_API_KEY environment variable not set. Required for IStoreService/GetAppList/v1");
        }

        using (var storeService = WebAPI.GetAsyncInterface("IStoreService", apiKey))
        {
            storeService.Timeout = DepotMappingService.PicsJobLimit;
            var allIds = new HashSet<uint>();
            uint? lastAppId = null;
            bool haveMoreResults = true;
            int pageCount = 0;

            while (haveMoreResults)
            {
                pageCount++;
                Console.WriteLine($"Fetching page {pageCount} (starting from appid: {lastAppId?.ToString() ?? "0"})...");

                // Build parameters
                var parameters = new Dictionary<string, object?>
                {
                    { "include_games", "true" },
                    { "include_dlc", "true" },
                    { "include_software", "true" },
                    { "include_videos", "true" },
                    { "include_hardware", "true" },
                    { "max_results", "50000" }
                };

                if (lastAppId.HasValue)
                {
                    parameters["last_appid"] = lastAppId.Value.ToString();
                }

                // Call GetAppList v1 with pagination
                KeyValue response = await GetAppListPageAsync(
                    $"App list page {pageCount}",
                    () => storeService.CallAsync(
                        System.Net.Http.HttpMethod.Get,
                        "GetAppList",
                        version: 1,
                        args: parameters),
                    () => Task.Delay(RetryDelay),
                    isFirstPage: pageCount == 1);

                // Parse response
                var apps = response["apps"];
                foreach (var app in apps.Children)
                {
                    uint appId = app["appid"].AsUnsignedInteger();
                    if (appId > 0)
                    {
                        allIds.Add(appId);
                    }
                }

                // Check for more results
                haveMoreResults = response["have_more_results"].AsBoolean();
                if (haveMoreResults)
                {
                    // A missing last_appid reads as 0, which would fetch page 1 again and never finish.
                    uint nextAppId = response["last_appid"].AsUnsignedInteger();
                    if (nextAppId <= (lastAppId ?? 0))
                    {
                        throw new InvalidOperationException($"IStoreService/GetAppList/v1 page {pageCount} has more results but its last_appid {nextAppId} does not move past {lastAppId ?? 0}");
                    }
                    lastAppId = nextAppId;
                }

                Console.WriteLine($"Page {pageCount}: Retrieved {apps.Children.Count} apps (total so far: {allIds.Count})");
            }

            var ids = allIds.ToList();
            ids.Sort();
            Console.WriteLine($"Successfully retrieved {ids.Count} apps from IStoreService/GetAppList/v1");
            return ids;
        }
    }

    internal static async Task<KeyValue> GetAppListPageAsync(
        string operation,
        Func<Task<KeyValue>> fetchPage,
        Func<Task> beforeNextTry,
        bool isFirstPage)
    {
        KeyValue? lastEmptyPage = null;
        try
        {
            return await RetryAsync(operation, async () =>
            {
                lastEmptyPage = null;
                KeyValue response = await fetchPage();
                if (response["apps"].Children.Count == 0)
                {
                    lastEmptyPage = response;
                    throw new InvalidOperationException($"{operation} returned no apps");
                }
                return response;
            }, beforeNextTry);
        }
        catch (InvalidOperationException) when (!isFirstPage && lastEmptyPage != null && !lastEmptyPage["have_more_results"].AsBoolean())
        {
            return lastEmptyPage;
        }
    }
}
