using PicsDataCollector.Models;
using SteamKit2;
using System.Collections.Concurrent;
using System.Net;

namespace PicsDataCollector.Services;

public class DepotMappingService
{
    // One app of a PICS answer: its ID, its text, and the hash by which Steam names that text.
    internal sealed record PicsApp(uint ID, KeyValue KeyValues, byte[]? SHAHash);
    public sealed record FetchResult(List<uint> UnfetchedAppIds, List<uint> LeftOutAppIds);

    private readonly Func<IReadOnlyCollection<uint>, Task<(bool Complete, List<PicsApp>? Apps)>> _sendPicsRequest;
    private readonly Func<Task> _renewSession;
    private readonly TextWriter _output;
    private readonly ConcurrentDictionary<uint, HashSet<uint>> _depotToAppMappings = new();
    private readonly ConcurrentDictionary<uint, uint> _depotOwners = new();
    private readonly ConcurrentDictionary<uint, ConcurrentDictionary<uint, PicsDepotRelationship>> _depotRelationships = new();
    private readonly ConcurrentDictionary<uint, string> _appNames = new();
    private readonly ConcurrentDictionary<uint, string> _appTypes = new();
    private readonly ConcurrentDictionary<uint, string> _appHeaderImages = new();
    private readonly ConcurrentDictionary<uint, byte> _scannedApps = new();  // Track scanned apps to avoid rescanning
    // Every depot that each scanned app's answer lists, also the depots the scan skips.
    private readonly Dictionary<uint, HashSet<uint>> _listedDepots = [];
    // Apps whose answer in the current phase carried public_only (Steam refused their token); cleared at each phase's start.
    private readonly HashSet<uint> _tokenRefusedApps = [];
    // The same apps of every phase, so a full run can restore what the last map knew of them.
    private readonly HashSet<uint> _refusedAppsThisRun = [];
    // Apps Steam could not answer for during this run; kept across phases so no later phase asks again.
    private readonly HashSet<uint> _leftOutApps = [];
    // Apps holding a generated "App N" placeholder name written during this scan.
    private readonly HashSet<uint> _placeholderAppNames = [];
    // Apps whose header link came from the last map and has not yet been replaced or cleared in this run.
    private readonly HashSet<uint> _carriedHeaderImageApps = [];
    // Apps the last map named without a header link; a plain header.jpg from Steam waits for the check.
    private readonly HashSet<uint> _knownAppsWithoutHeaderImage = [];
    // Apps the last map named with the plain header.jpg link; it stays when the check gets no answer.
    private readonly HashSet<uint> _knownAppsWithPlainHeaderImage = [];

    private const int AppBatchSize = 500;

    // Steam strips depots from answers after about 40,000 apps in one anonymous
    // session while still answering, so a session is renewed well before that.
    private const int AppsPerSession = 25_000;
    private const int MaxFetchAttempts = 3;
    private const int NarrowPartSize = 20;
    private const int MaxLeftOutApps = 20;
    private const uint CanaryAppId = 730; // Counter-Strike 2 always lists depots
    private int _appsThisSession;

    private readonly HttpClient HeaderImageHttpClient;

    private static readonly string[] CdnDomains =
    [
        "shared.akamai.steamstatic.com"
    ];

    private const string CdnBasePath = "/store_item_assets/steam/apps";
    private const int MaxCarriedLinksToCheck = 5_000;
    private const int MinHeaderImageBytes = 5_000;

    private enum HeaderImageCheckResult
    {
        Picture,
        NoPicture,
        NoAnswer
    }

    private static string HeaderImageUrl(uint appId, string path)
    {
        return $"https://{CdnDomains[0]}{CdnBasePath}/{appId}/{path}";
    }

    public IReadOnlyDictionary<uint, HashSet<uint>> DepotMappings => _depotToAppMappings;
    public IReadOnlyDictionary<uint, uint> DepotOwners => _depotOwners;
    public IReadOnlyDictionary<uint, Dictionary<uint, PicsDepotRelationship>> DepotRelationships =>
        _depotRelationships.ToDictionary(
            kvp => kvp.Key,
            kvp => kvp.Value.ToDictionary(inner => inner.Key, inner => inner.Value));
    public IReadOnlyDictionary<uint, string> AppNames => _appNames;
    public IReadOnlyDictionary<uint, string> AppTypes => _appTypes;
    public IReadOnlyDictionary<uint, string> AppHeaderImages => _appHeaderImages;

    public DepotMappingService(SteamConnectionService connectionService)
        : this(
            appIds => SendPicsRequestAsync(connectionService.Apps, appIds),
            connectionService.RenewSessionAsync,
            new HttpClient { Timeout = TimeSpan.FromSeconds(10) },
            Console.Out)
    {
    }

    internal DepotMappingService(
        Func<IReadOnlyCollection<uint>, Task<(bool Complete, List<PicsApp>? Apps)>> sendPicsRequest,
        Func<Task> renewSession,
        HttpClient headerImageHttpClient,
        TextWriter output)
    {
        _sendPicsRequest = sendPicsRequest;
        _renewSession = renewSession;
        HeaderImageHttpClient = headerImageHttpClient;
        _output = output;
    }

    public void LoadExistingMappings(
        Dictionary<uint, HashSet<uint>> mappings,
        Dictionary<uint, string> names,
        Dictionary<uint, uint>? depotOwners = null,
        Dictionary<uint, string>? types = null,
        Dictionary<uint, string>? headerImages = null,
        Dictionary<uint, List<PicsDepotRelationship>>? relationships = null)
    {
        foreach (var (depotId, appIds) in mappings)
        {
            foreach (var appId in appIds)
            {
                AddAppToDepot(depotId, appId);
            }
        }

        foreach (var (appId, name) in names)
        {
            _appNames.TryAdd(appId, name);
        }

        if (depotOwners != null)
        {
            foreach (var (depotId, ownerId) in depotOwners)
            {
                _depotOwners.TryAdd(depotId, ownerId);
            }
        }

        if (types != null)
        {
            foreach (var (appId, type) in types)
            {
                _appTypes.TryAdd(appId, type);
            }
        }

        if (headerImages != null)
        {
            foreach (var (appId, url) in headerImages)
            {
                if (_appHeaderImages.TryAdd(appId, url))
                {
                    _carriedHeaderImageApps.Add(appId);
                }
            }
        }

        NoteAppsWithoutHeaderImage(names, headerImages);

        if (relationships != null)
        {
            foreach (var (depotId, depotRelationships) in relationships)
            {
                var bySource = _depotRelationships.GetOrAdd(depotId, _ => new ConcurrentDictionary<uint, PicsDepotRelationship>());
                foreach (var relationship in depotRelationships)
                {
                    // Recompute derived IDs when loading so files written by older identity rules heal immediately.
                    bySource[relationship.SourceAppId] = DepotIdentity.CreateRelationship(
                        relationship.SourceAppId,
                        depotId,
                        relationship.DepotFromAppId,
                        relationship.DlcAppId,
                        relationship.HasPublicManifest);
                }
            }
        }

        RebuildDerivedOwners();
    }

    // Also notes the apps with a plain link: a full run does not load the last map's links, and an answer can drop one.
    internal void NoteAppsWithoutHeaderImage(
        IReadOnlyDictionary<uint, string> names,
        IReadOnlyDictionary<uint, string>? headerImages)
    {
        foreach (uint appId in names.Keys)
        {
            if (headerImages == null || !headerImages.TryGetValue(appId, out string? url))
            {
                _knownAppsWithoutHeaderImage.Add(appId);
            }
            else if (string.Equals(url, HeaderImageUrl(appId, "header.jpg"), StringComparison.Ordinal))
            {
                _knownAppsWithPlainHeaderImage.Add(appId);
            }
        }
    }

    internal void RestoreLeftOutApps(
        IReadOnlyCollection<uint> leftOutAppIds,
        Dictionary<uint, string> names,
        Dictionary<uint, string> types,
        Dictionary<uint, string> headerImages,
        Dictionary<uint, List<PicsDepotRelationship>> relationships)
    {
        // A refused token hides an app's depots, so such an app is restored like one Steam could not answer for.
        HashSet<uint> leftOut = [.. leftOutAppIds, .. _refusedAppsThisRun];
        // An app that another answer of this run listed depots for keeps that answer.
        leftOut.ExceptWith(_depotRelationships.Values.SelectMany(bySource => bySource.Keys));
        var filteredMappings = new Dictionary<uint, HashSet<uint>>();
        var filteredRelationships = new Dictionary<uint, List<PicsDepotRelationship>>();
        foreach (KeyValuePair<uint, List<PicsDepotRelationship>> depot in relationships)
        {
            List<PicsDepotRelationship> matching = depot.Value
                .Where(relationship => leftOut.Contains(relationship.SourceAppId))
                .ToList();
            if (matching.Count == 0)
            {
                continue;
            }

            filteredRelationships[depot.Key] = matching;
            // Restore only the left-out source apps on a shared depot, never other apps that also listed it.
            filteredMappings[depot.Key] = matching
                .Select(relationship => relationship.SourceAppId)
                .ToHashSet();
        }

        var filteredNames = new Dictionary<uint, string>();
        var filteredHeaderImages = new Dictionary<uint, string>();
        // An app without a name in this run's answers can hold a generated "App N". Drop it so LoadExistingMappings can
        // restore the last map's name, and its picture link unless an answer brought one.
        foreach (uint appId in _placeholderAppNames.Where(names.ContainsKey).ToList())
        {
            _placeholderAppNames.Remove(appId);
            _appNames.TryRemove(appId, out _);
        }
        // An answer without a type stored "unknown", and an app that no answer contained has no type at all.
        foreach ((uint appId, string type) in types)
        {
            if (_appTypes.GetValueOrDefault(appId, "unknown") == "unknown")
            {
                _appTypes[appId] = type;
            }
        }
        // A restored depot also lists the app that lends it, and that app can be missing from every answer.
        foreach (uint appId in leftOut.Union(names.Keys.Where(appId => !_appNames.ContainsKey(appId))))
        {
            if (names.TryGetValue(appId, out string? name))
            {
                filteredNames[appId] = name;
            }
            if (headerImages.TryGetValue(appId, out string? headerImage))
            {
                filteredHeaderImages[appId] = headerImage;
            }
        }

        LoadExistingMappings(
            filteredMappings,
            filteredNames,
            depotOwners: null,
            types: null,
            filteredHeaderImages,
            filteredRelationships);
    }

    // Returns the apps this phase did not reach and the apps it left out after Steam could not answer for them.
    public async Task<FetchResult> BuildDepotIndexAsync(List<uint> appIds, CancellationToken ct)
    {
        _tokenRefusedApps.Clear();
        var allAppIds = new HashSet<uint>(appIds); // For fast DLC dedup
        var batches = appIds.Chunk(AppBatchSize).ToList();
        var unfetchedFollowUps = new List<uint>();
        List<uint> phaseLeftOut = [];
        List<uint> unfetched = [];

        // Batches run one at a time so a session renewal never cuts off another batch.
        Console.WriteLine($"Processing {batches.Count} batches of apps...");

        for (int i = 0; i < batches.Count; i++)
        {
            uint[] batch = batches[i].Where(id => !_leftOutApps.Contains(id)).ToArray();
            if (batch.Length == 0)
            {
                continue;
            }

            List<uint> unfetchedFromBatch = [];
            try
            {
                ct.ThrowIfCancellationRequested();
                await ProcessBatchAsync(batch, allAppIds, i + 1, unfetchedFromBatch, unfetchedFollowUps, phaseLeftOut, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                List<uint> currentUnfetched = unfetchedFromBatch.Count > 0 ? unfetchedFromBatch : batch.ToList();
                unfetched = currentUnfetched
                    .Concat(batches.Skip(i + 1).SelectMany(later => later))
                    .Concat(unfetchedFollowUps)
                    .Where(id => !_leftOutApps.Contains(id))
                    .Distinct()
                    .ToList();
                break;
            }
            catch (Exception ex)
            {
                // Steam could not answer (Counter-Strike 2 failed too), the 20-app cap was hit, or the run limit expired;
                // return the unanswered apps of this batch, every later batch, and unfetched follow-ups for the next run.
                Console.WriteLine($"Error: batch {i + 1} failed: {ex.Message}");
                List<uint> currentUnfetched = unfetchedFromBatch.Count > 0 ? unfetchedFromBatch : batch.ToList();
                unfetched = currentUnfetched
                    .Concat(batches.Skip(i + 1).SelectMany(later => later))
                    .Concat(unfetchedFollowUps)
                    .Where(id => !_leftOutApps.Contains(id))
                    .Distinct()
                    .ToList();
                break;
            }
            if ((i + 1) % 10 == 0)
            {
                Console.WriteLine($"Progress: {i + 1}/{batches.Count} batches ({(i + 1) * 100.0 / batches.Count:F1}%) - {_depotToAppMappings.Count} depot mappings found");
            }
            if (!ct.IsCancellationRequested)
            {
                await Task.Delay(50); // Small rate limit
            }
        }

        RebuildDerivedOwners();
        Console.WriteLine($"Completed! Found {_depotToAppMappings.Count} depot mappings");
        WriteTokenRefusedApps();
        WriteLeftOutApps(phaseLeftOut);
        return new FetchResult(unfetched, phaseLeftOut);
    }

    // Returns the follow-up apps not fetched and the follow-up apps left out; an orphan candidate is returned only when an answer names it.
    public async Task<FetchResult> ResolveOrphanDepotsAsync(List<uint> orphanDepotIds, CancellationToken ct)
    {
        _tokenRefusedApps.Clear();
        // Filter out depot IDs that are already resolved
        var unresolvedDepots = orphanDepotIds
            .Where(depotId => !_depotOwners.ContainsKey(depotId) && !_depotToAppMappings.ContainsKey(depotId))
            .Distinct()
            .ToList();

        if (unresolvedDepots.Count == 0)
        {
            Console.WriteLine("No unresolved orphan depots to process.");
            return new FetchResult([], []);
        }

        Console.WriteLine($"Attempting to resolve {unresolvedDepots.Count} orphan depots...");

        // Generate candidate parent app IDs for each orphan depot
        var candidateAppIds = new HashSet<uint>();
        foreach (var depotId in unresolvedDepots)
        {
            // Common Steam patterns: depot is often appId+1, same as appId, or appId+2
            var candidates = new uint[] { depotId - 1, depotId, depotId - 2 };
            foreach (var candidate in candidates)
            {
                // depotId - 1 and depotId - 2 wrap to near uint.MaxValue for depots 0 and 1.
                if (candidate > 0 && candidate <= depotId && !_scannedApps.ContainsKey(candidate) && !_leftOutApps.Contains(candidate))
                {
                    candidateAppIds.Add(candidate);
                }
            }
        }

        if (candidateAppIds.Count == 0)
        {
            Console.WriteLine("All candidate apps already scanned, no new apps to query.");
            return new FetchResult([], []);
        }

        Console.WriteLine($"Querying PICS for {candidateAppIds.Count} candidate parent apps...");

        var resolvedBefore = unresolvedDepots.Count(d => _depotOwners.ContainsKey(d) || _depotToAppMappings.ContainsKey(d));
        var batches = candidateAppIds.Chunk(AppBatchSize).ToList();
        int processedBatches = 0;
        var unfetchedFollowUps = new List<uint>();
        List<uint> phaseLeftOut = [];
        List<uint> followUpLeftOut = [];
        string? stopReason = null;

        foreach (var batch in batches)
        {
            List<PicsApp> apps = [];
            List<uint> batchUnfetched = [];
            Exception? batchFailure = null;
            try
            {
                ct.ThrowIfCancellationRequested();
                await FetchWithNarrowingAsync(batch, apps, batchUnfetched, phaseLeftOut, followUpLeftOut: null, ct);
            }
            catch (Exception ex)
            {
                batchFailure = ex;
            }

            // An orphan's app can name a depotfromapp owner or DLC that no other run scans,
            // which would otherwise be published as "App N". Keep answered parts even when narrowing stopped early.
            var followUps = new List<uint>();
            foreach (PicsApp app in apps)
            {
                followUps.AddRange(ProcessAppDepots(app.ID, app.KeyValues));
            }

            // An app that an answer names is returned even when this batch left it out as a guessed candidate.
            followUpLeftOut.AddRange(followUps.Where(_leftOutApps.Contains));

            if (batchFailure != null)
            {
                unfetchedFollowUps.AddRange(followUps.Where(id => !_scannedApps.ContainsKey(id)));
                // A stop condition or the phase's deadline ends only this phase: the run still saves what it resolved,
                // and unresolved orphans are asked about again next run.
                stopReason = batchFailure.Message;
                break;
            }

            try
            {
                await FetchFollowUpsAsync(followUps.Where(id => !_scannedApps.ContainsKey(id)), allAppIds: [], unfetchedFollowUps, phaseLeftOut, followUpLeftOut, ct);
                processedBatches++;
                Console.WriteLine($"  Orphan resolution batch {processedBatches}/{batches.Count} complete");
                await Task.Delay(50, ct); // Small rate limit
            }
            catch (Exception ex)
            {
                stopReason = ex.Message;
                break;
            }
        }

        if (processedBatches < batches.Count)
        {
            _output.WriteLine($"::warning::Orphan resolution stopped with {batches.Count - processedBatches} of {batches.Count} orphan batches not finished: {stopReason}");
        }

        var resolvedAfter = unresolvedDepots.Count(d => _depotOwners.ContainsKey(d) || _depotToAppMappings.ContainsKey(d));
        var newlyResolved = resolvedAfter - resolvedBefore;

        RebuildDerivedOwners();
        Console.WriteLine($"Orphan resolution complete: {newlyResolved}/{unresolvedDepots.Count} depots resolved");
        WriteTokenRefusedApps();
        WriteLeftOutApps(phaseLeftOut);
        return new FetchResult(unfetchedFollowUps.Where(id => !_leftOutApps.Contains(id)).Distinct().ToList(), followUpLeftOut);
    }

    private async Task ProcessBatchAsync(
        uint[] batch,
        HashSet<uint> allAppIds,
        int batchNumber,
        List<uint> unfetchedFromBatch,
        List<uint> unfetchedFollowUps,
        List<uint> phaseLeftOut,
        CancellationToken ct)
    {
        List<PicsApp> apps = [];
        List<uint> batchUnfetched = [];
        Exception? batchFailure = null;
        try
        {
            await FetchWithNarrowingAsync(batch, apps, batchUnfetched, phaseLeftOut, followUpLeftOut: null, ct);
        }
        catch (Exception ex)
        {
            batchFailure = ex;
        }

        // Process apps and collect DLC apps to scan, keeping answered parts when narrowing stopped early.
        var dlcAppsToScan = new List<uint>();
        foreach (PicsApp app in apps)
        {
            var dlcList = ProcessAppDepots(app.ID, app.KeyValues);
            // Only scan DLC apps that aren't already in the main processing list
            dlcAppsToScan.AddRange(dlcList.Where(dlcId => !allAppIds.Contains(dlcId)));
        }

        if (batchFailure != null)
        {
            unfetchedFromBatch.AddRange(batchUnfetched);
            unfetchedFollowUps.AddRange(dlcAppsToScan.Where(id => !_leftOutApps.Contains(id)));
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(batchFailure).Throw();
        }

        // Process DLC apps found in this batch
        if (dlcAppsToScan.Count > 0)
        {
            Console.WriteLine($"  Found {dlcAppsToScan.Count} DLC apps to scan in batch {batchNumber}");
            try
            {
                await FetchFollowUpsAsync(dlcAppsToScan, allAppIds, unfetchedFollowUps, phaseLeftOut, followUpLeftOut: null, ct);
            }
            catch
            {
                // Keep the whole batch unfetched when a follow-up stops the phase.
                unfetchedFromBatch.AddRange(batch);
                throw;
            }
        }
    }

    // Fetches the apps queued from an answer (depotfromapp owners, DLC, the other apps of a newly listed depot), 100 at
    // a time, then the apps that those answers queue, until an answer queues no app that is new to this call. Apps
    // already left out are skipped, and apps in allAppIds are left to their own batch. Answered parts are kept when
    // narrowing stops early; unanswered apps, later chunks and the apps named so far go to unfetchedFollowUps.
    private async Task FetchFollowUpsAsync(
        IEnumerable<uint> followUps,
        HashSet<uint> allAppIds,
        List<uint> unfetchedFollowUps,
        List<uint> phaseLeftOut,
        List<uint>? followUpLeftOut,
        CancellationToken ct)
    {
        HashSet<uint> seen = [.. followUps];
        List<uint> toFetch = seen.Where(id => !_leftOutApps.Contains(id)).ToList();
        while (toFetch.Count > 0)
        {
            List<uint> named = [];
            List<uint[]> chunks = toFetch.Chunk(100).ToList();
            for (int i = 0; i < chunks.Count; i++)
            {
                List<PicsApp> apps = [];
                List<uint> chunkUnfetched = [];
                Exception? chunkFailure = null;
                try
                {
                    await FetchWithNarrowingAsync(chunks[i], apps, chunkUnfetched, phaseLeftOut, followUpLeftOut, ct);
                }
                catch (Exception ex)
                {
                    chunkFailure = ex;
                }
                foreach (PicsApp app in apps)
                {
                    foreach (uint id in ProcessAppDepots(app.ID, app.KeyValues))
                    {
                        if (allAppIds.Contains(id) || !seen.Add(id))
                        {
                            continue;
                        }
                        if (_leftOutApps.Contains(id))
                        {
                            followUpLeftOut?.Add(id);
                        }
                        else
                        {
                            named.Add(id);
                        }
                    }
                }
                if (chunkFailure != null)
                {
                    unfetchedFollowUps.AddRange(
                        chunkUnfetched
                            .Concat(chunks.Skip(i + 1).SelectMany(chunk => chunk))
                            .Concat(named)
                            .Where(id => !_leftOutApps.Contains(id)));
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(chunkFailure).Throw();
                }
                if (i + 1 < chunks.Count && !ct.IsCancellationRequested)
                {
                    await Task.Delay(25); // Small delay between follow-up chunks
                }
            }
            toFetch = named;
        }
    }

    // Narrows a failed request down to isolate apps Steam cannot answer for: parts of 20 above 20 apps, then single apps.
    private async Task FetchWithNarrowingAsync(
        IReadOnlyCollection<uint> appIds,
        List<PicsApp> answered,
        List<uint> unfetched,
        List<uint> phaseLeftOut,
        List<uint>? followUpLeftOut,
        CancellationToken ct)
    {
        uint[] pending = appIds.Where(id => !_leftOutApps.Contains(id)).ToArray();
        if (pending.Length == 0)
        {
            return;
        }

        try
        {
            List<PicsApp> apps = await FetchAppsAsync(pending, ct);
            answered.AddRange(apps.Where(app => !IsUnread(app)));
            // Steam named these apps without their text on every try. They are not in _leftOutApps, whose limit stops a run
            // that Steam no longer answers: these requests were answered, and the next run asks for the apps again.
            List<uint> unread = apps.Where(IsUnread).Select(app => app.ID).ToList();
            phaseLeftOut.AddRange(unread.Except(phaseLeftOut).ToList());
            followUpLeftOut?.AddRange(unread);
            return;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            unfetched.AddRange(pending);
            throw;
        }
        catch (Exception ex)
        {
            if (_leftOutApps.Count >= MaxLeftOutApps)
            {
                unfetched.AddRange(pending);
                throw;
            }

            bool canaryHasDepots;
            try
            {
                await RenewSessionAsync(ct);
                canaryHasDepots = await CanaryHasDepotsAsync(ct);
            }
            catch
            {
                unfetched.AddRange(pending);
                throw;
            }
            if (!canaryHasDepots)
            {
                unfetched.AddRange(pending);
                throw new InvalidOperationException("Counter-Strike 2 did not return depots", ex);
            }

            if (pending.Length == 1)
            {
                uint leftOutId = pending[0];
                if (_leftOutApps.Add(leftOutId))
                {
                    phaseLeftOut.Add(leftOutId);
                    followUpLeftOut?.Add(leftOutId);
                }
                return;
            }

            List<uint[]> parts = pending.Length > NarrowPartSize
                ? pending.Chunk(NarrowPartSize).ToList()
                : pending.Select(id => new[] { id }).ToList();
            for (int i = 0; i < parts.Count; i++)
            {
                try
                {
                    await FetchWithNarrowingAsync(parts[i], answered, unfetched, phaseLeftOut, followUpLeftOut, ct);
                }
                catch
                {
                    unfetched.AddRange(parts.Skip(i + 1).SelectMany(part => part).Where(id => !_leftOutApps.Contains(id)));
                    throw;
                }
            }
        }
    }

    // PICS keeps header_image per language, e.g. { english "31bac6b2.../header.jpg" }.
    // Newer games have a hash folder in the path, so the plain header.jpg 404s for them.
    internal static string? HeaderImagePath(KeyValue? common)
    {
        var image = common?["header_image"];
        if (image == null || image == KeyValue.Invalid) return null;

        var english = image["english"]?.AsString();
        if (!string.IsNullOrEmpty(english)) return english;

        // A game sold only in other languages has no English entry, and its plain header.jpg 404s too.
        string? other = image.Children.Select(language => language.AsString()).FirstOrDefault(path => !string.IsNullOrEmpty(path));
        return other ?? image.AsString();
    }

    internal List<uint> ProcessAppDepots(uint appId, KeyValue kv)
    {
        var dlcAppIdsToScan = new List<uint>();

        try
        {
            var appinfo = kv["appinfo"];
            var common = appinfo != KeyValue.Invalid ? appinfo["common"] : kv["common"];
            var depots = appinfo != KeyValue.Invalid ? appinfo["depots"] : kv["depots"];

            string? answerName = common?["name"]?.AsString();
            string? answerType = common?["type"]?.AsString()?.ToLower();
            // A missing common block, or a common block missing name or type, keeps what an earlier answer stored.
            bool hasAnswerName = !string.IsNullOrEmpty(answerName);
            string appName = hasAnswerName
                ? answerName!
                : _appNames.GetValueOrDefault(appId, $"App {appId}");
            if (hasAnswerName)
            {
                _placeholderAppNames.Remove(appId);
            }
            else if (!_appNames.ContainsKey(appId))
            {
                _placeholderAppNames.Add(appId);
            }
            string appType = !string.IsNullOrEmpty(answerType)
                ? answerType
                : _appTypes.GetValueOrDefault(appId, "unknown");
            _appNames[appId] = appName;
            _appTypes[appId] = appType;

            KeyValue publicOnly = appinfo != KeyValue.Invalid ? appinfo["public_only"] : kv["public_only"];
            // An answer without a common block keeps the seeded link intact.
            if (common != KeyValue.Invalid)
            {
                string? headerImage = HeaderImagePath(common);
                if (!string.IsNullOrEmpty(headerImage))
                {
                    string imageUrl = HeaderImageUrl(appId, headerImage);
                    bool isPlainLink = string.Equals(imageUrl, HeaderImageUrl(appId, "header.jpg"), StringComparison.Ordinal);
                    if (isPlainLink && _knownAppsWithoutHeaderImage.Contains(appId))
                    {
                        // A plain link for an app the last map knew without one can be a placeholder, so leave it for the check.
                        _appHeaderImages.TryRemove(appId, out _);
                    }
                    else
                    {
                        _appHeaderImages[appId] = imageUrl;
                        _carriedHeaderImageApps.Remove(appId);
                    }
                }
                else if (publicOnly == KeyValue.Invalid)
                {
                    // This answer has a common block with no header_image, so a seeded link goes back through the check.
                    // A refused answer leaves things out, so it says nothing about the picture and the link stays.
                    _appHeaderImages.TryRemove(appId, out _);
                    _carriedHeaderImageApps.Remove(appId);
                }
            }

            if (publicOnly != KeyValue.Invalid)
            {
                _tokenRefusedApps.Add(appId);
                _refusedAppsThisRun.Add(appId);
            }

            QueueDlcApps(common?["listofdlc"], dlcAppIdsToScan);
            var extended = appinfo != KeyValue.Invalid ? appinfo["extended"] : kv["extended"];
            QueueDlcApps(extended?["listofdlc"], dlcAppIdsToScan);

            if (depots == KeyValue.Invalid || depots.Children == null)
            {
                // RemoveAppsFromUnlistedDepots skips the apps whose token Steam refused, so an empty list is safe for them.
                _listedDepots[appId] = [];
                return dlcAppIdsToScan;
            }

            var listedDepots = new HashSet<uint>();
            foreach (var child in depots.Children)
            {
                // LANCache Manager refuses a whole map that lists depot 0.
                if (!uint.TryParse(child.Name, out uint depotId) || depotId == 0)
                    continue;

                listedDepots.Add(depotId);

                var depotFromApp = AsUInt(child["depotfromapp"]);
                var dlcAppId = AsUInt(child["dlcappid"]);
                if (dlcAppId == null && appType == "dlc")
                {
                    dlcAppId = appId;
                }

                var hasPublicManifest = HasPublicManifest(child);
                if (HasExplicitlyEmptyPublicManifest(child) ||
                    DepotIdentity.IsInvalidDepot(hasPublicManifest, depotId, depotFromApp))
                {
                    continue;
                }

                if (depotId == appId && appType == "dlc")
                {
                    Console.WriteLine($"  Found DLC depot {depotId} for DLC app {appId} ({appName})");
                }

                var relationship = DepotIdentity.CreateRelationship(
                    appId,
                    depotId,
                    depotFromApp,
                    dlcAppId,
                    hasPublicManifest);
                var bySource = _depotRelationships.GetOrAdd(depotId, _ => new ConcurrentDictionary<uint, PicsDepotRelationship>());
                // Steam can take a depot from its old app hours before or after it gives it to a new one, and an incremental
                // run reads changed apps only. So the depot's other apps are read when an app newly lists it. A lent
                // depot has not moved and can have thousands of apps.
                if (depotFromApp == null && !bySource.ContainsKey(appId))
                {
                    dlcAppIdsToScan.AddRange(bySource.Values
                        .Where(other => other.DepotFromAppId == null && !_scannedApps.ContainsKey(other.SourceAppId))
                        .Select(other => other.SourceAppId));
                }
                bySource[appId] = relationship;

                AddAppToDepot(depotId, appId);

                if (depotFromApp.HasValue && !_appNames.ContainsKey(depotFromApp.Value) && !_scannedApps.ContainsKey(depotFromApp.Value))
                {
                    dlcAppIdsToScan.Add(depotFromApp.Value);
                    _appNames[depotFromApp.Value] = $"App {depotFromApp.Value}";
                    _placeholderAppNames.Add(depotFromApp.Value);
                }
            }

            _listedDepots[appId] = listedDepots;
            _scannedApps.TryAdd(appId, 0);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Warning: Error processing app {appId}: {ex.Message}");
        }

        return dlcAppIdsToScan;
    }

    // Steam answers an app whose token it refused with public_only and no depots, so the app adds no depot.
    private void WriteTokenRefusedApps()
    {
        if (_tokenRefusedApps.Count > 0)
        {
            _output.WriteLine($"::warning::{_tokenRefusedApps.Count} apps were refused an access token: {string.Join(", ", _tokenRefusedApps.Take(20))}");
        }
    }

    private void WriteLeftOutApps(List<uint> leftOutApps)
    {
        if (leftOutApps.Count > 0)
        {
            _output.WriteLine($"::warning::{leftOutApps.Count} apps were left out because Steam did not answer: {string.Join(", ", leftOutApps.Take(MaxLeftOutApps))}");
        }
    }

    public void RebuildDerivedOwners()
    {
        foreach (var (depotId, bySource) in _depotRelationships)
        {
            if (bySource.IsEmpty)
            {
                continue;
            }

            List<PicsDepotRelationship> relationships = bySource.Values.ToList();
            uint ownerId = DepotIdentity.SelectOwnerId(relationships, _appTypes);
            _depotOwners[depotId] = ownerId;
            AddAppToDepot(depotId, ownerId);
            if (DepotIdentity.GetDefiningAppId(relationships) is uint definingAppId)
            {
                AddAppToDepot(depotId, definingAppId);
            }
        }
    }

    // Takes each app this run read off the depots it no longer lists, so a depot that Steam moved to another app names
    // that app. Runs after every fetch of the run, since the new app can be read after the old one. A depot that no
    // app would be left on keeps its apps, and an answer whose token Steam refused can leave depots out, so it counts for nothing.
    internal void RemoveAppsFromUnlistedDepots()
    {
        foreach ((uint depotId, ConcurrentDictionary<uint, PicsDepotRelationship> bySource) in _depotRelationships)
        {
            List<uint> dropped = bySource.Keys
                .Where(appId => !_refusedAppsThisRun.Contains(appId) &&
                                _listedDepots.TryGetValue(appId, out HashSet<uint>? listed) &&
                                !listed.Contains(depotId))
                .ToList();
            if (dropped.Count == 0 || dropped.Count == bySource.Count)
            {
                continue;
            }

            foreach (uint appId in dropped)
            {
                bySource.TryRemove(appId, out _);
            }
            // The app list also holds apps that only lent the depot to a dropped app; the rebuild adds those still needed.
            _depotToAppMappings[depotId] = [.. bySource.Keys];
        }

        RebuildDerivedOwners();
    }

    private void AddAppToDepot(uint depotId, uint appId)
    {
        if (appId == 0) return;
        HashSet<uint> set = _depotToAppMappings.GetOrAdd(depotId, _ => new HashSet<uint>());
        set.Add(appId);
    }

    private void QueueDlcApps(KeyValue? listOfDlc, List<uint> dlcAppIdsToScan)
    {
        if (listOfDlc == null || listOfDlc == KeyValue.Invalid)
        {
            return;
        }

        if (listOfDlc.Children != null)
        {
            foreach (var dlcChild in listOfDlc.Children)
            {
                QueueDlcAppId(dlcChild.AsString(), dlcAppIdsToScan);
            }
        }

        var raw = listOfDlc.AsString();
        if (!string.IsNullOrWhiteSpace(raw))
        {
            foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                QueueDlcAppId(part, dlcAppIdsToScan);
            }
        }
    }

    private void QueueDlcAppId(string? value, List<uint> dlcAppIdsToScan)
    {
        if (!uint.TryParse(value, out var dlcAppId))
        {
            return;
        }

        if (!_appNames.ContainsKey(dlcAppId))
        {
            dlcAppIdsToScan.Add(dlcAppId);
        }
    }

    public static bool HasPublicManifest(KeyValue depotKey)
    {
        var manifests = depotKey["manifests"];
        if (manifests == KeyValue.Invalid)
        {
            return false;
        }

        var publicManifest = manifests["public"];
        if (publicManifest == KeyValue.Invalid)
        {
            return false;
        }

        return AsUInt64(publicManifest["gid"]) != null || AsUInt64(publicManifest) != null;
    }

    public static bool HasExplicitlyEmptyPublicManifest(KeyValue depotKey)
    {
        var publicManifest = depotKey["manifests"]["public"];
        return publicManifest != KeyValue.Invalid &&
               AsUInt64(publicManifest["gid"]) != null &&
               AsUInt64(publicManifest["size"]) == 0 &&
               AsUInt64(publicManifest["download"]) == 0;
    }

    private static uint? AsUInt(KeyValue kv)
    {
        if (kv == KeyValue.Invalid || kv.Value == null) return null;
        if (uint.TryParse(kv.AsString() ?? string.Empty, out var v) && v != 0) return v;
        return null;
    }

    private static ulong? AsUInt64(KeyValue kv)
    {
        if (kv == KeyValue.Invalid || kv.Value == null) return null;
        if (ulong.TryParse(kv.AsString() ?? string.Empty, out var v)) return v;
        return null;
    }

    internal static readonly TimeSpan PicsJobLimit = TimeSpan.FromSeconds(30);

    // FetchAppsAsync asks Steam about appIds. When Steam leaves depots out of
    // every app and also out of the canary, the session is cut off, so it logs
    // in again and retries. It throws if the answers stay stripped. An answer that
    // leaves an app unread is retried too, and the last one is returned as it is.
    internal async Task<List<PicsApp>> FetchAppsAsync(IReadOnlyCollection<uint> appIds, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (_appsThisSession + appIds.Count > AppsPerSession)
            {
                await RenewSessionAsync(ct);
            }
            string problem;
            try
            {
                List<PicsApp> apps = await RequestAppsAsync(appIds, ct);
                bool depotsSent = apps.Any(a => HasDepots(a.KeyValues)) || await CanaryHasDepotsAsync(ct);
                if (depotsSent && (attempt == MaxFetchAttempts || !apps.Any(IsUnread)))
                {
                    return apps;
                }
                problem = depotsSent ? "Steam named some of them without their text" : "Steam left out their depots";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                problem = ex.Message;
            }
            if (attempt == MaxFetchAttempts)
            {
                throw new InvalidOperationException($"Fetching {appIds.Count} apps failed {attempt} times: {problem}");
            }
            Console.WriteLine($"  Fetching {appIds.Count} apps failed (attempt {attempt}/{MaxFetchAttempts}): {problem}");
            await RenewSessionAsync(ct);
        }
    }

    internal static AsyncJob<SteamApps.PICSTokensCallback> CreateAccessTokenJob(SteamApps steamApps, IReadOnlyCollection<uint> appIds)
    {
        AsyncJob<SteamApps.PICSTokensCallback> job = steamApps.PICSGetAccessTokens(appIds, []);
        // SteamKit2 cancels a job at its own 10 s default, so the wait is set on the job itself.
        job.Timeout = PicsJobLimit;
        return job;
    }

    internal static AsyncJobMultiple<SteamApps.PICSProductInfoCallback> CreateProductJob(SteamApps steamApps, IReadOnlyCollection<SteamApps.PICSRequest> requests)
    {
        AsyncJobMultiple<SteamApps.PICSProductInfoCallback> job = steamApps.PICSGetProductInfo(requests, []);
        job.Timeout = PicsJobLimit;
        return job;
    }

    private async Task<List<PicsApp>> RequestAppsAsync(IReadOnlyCollection<uint> appIds, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _appsThisSession += appIds.Count;
        (bool complete, List<PicsApp>? apps) = await _sendPicsRequest(appIds);
        // A timeout between the parts of a split answer ends the job with Complete false and Failed false,
        // holding only the parts that arrived, so Failed alone would accept a batch with apps missing.
        if (!complete || apps == null)
        {
            throw new TimeoutException("Steam did not finish answering");
        }
        return apps;
    }

    private static async Task<(bool Complete, List<PicsApp>? Apps)> SendPicsRequestAsync(SteamApps steamApps, IReadOnlyCollection<uint> appIds)
    {
        SteamApps.PICSTokensCallback tokens = await CreateAccessTokenJob(steamApps, appIds).ToTask().WaitAsync(TimeSpan.FromMinutes(2));
        List<SteamApps.PICSRequest> requests = appIds.Select(id => tokens.AppTokens.TryGetValue(id, out ulong token)
            ? new SteamApps.PICSRequest(id, token)
            : new SteamApps.PICSRequest(id)).ToList();
        AsyncJobMultiple<SteamApps.PICSProductInfoCallback>.ResultSet results =
            await CreateProductJob(steamApps, requests).ToTask().WaitAsync(TimeSpan.FromMinutes(5));
        return (results.Complete, results.Results?
            .SelectMany(callback => callback.Apps.Values)
            .Select(app => new PicsApp(app.ID, app.KeyValues, app.SHAHash))
            .ToList());
    }

    private async Task<bool> CanaryHasDepotsAsync(CancellationToken ct)
    {
        List<PicsApp> apps = await RequestAppsAsync([CanaryAppId], ct);
        return apps.Any(a => HasDepots(a.KeyValues));
    }

    private async Task RenewSessionAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await _renewSession();
        _appsThisSession = 0;
    }

    // Steam names the hash of a text it did not send. An app without a hash has no text to read.
    private static bool IsUnread(PicsApp app) => app.KeyValues.Children.Count == 0 && app.SHAHash is { Length: > 0 };

    internal static bool HasDepots(KeyValue kv)
    {
        var appinfo = kv["appinfo"];
        var depots = appinfo != KeyValue.Invalid ? appinfo["depots"] : kv["depots"];
        return depots != KeyValue.Invalid && depots.Children.Any(d => uint.TryParse(d.Name, out uint depotId) && depotId != 0);
    }

    /// <summary>
    /// For apps some depot lists that have no header link (none seeded, a common block with no
    /// header_image, or a plain link for an app previously without one), tries header.jpg and keeps
    /// it only when it is full-size art; also re-checks a random sample of carried plain links.
    /// Without an answer, a plain link of the last map stays.
    /// </summary>
    public async Task ValidateHeaderImagesAsync()
    {
        using var checkCts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await ValidateHeaderImagesAsync(checkCts.Token);
    }

    internal async Task ValidateHeaderImagesAsync(CancellationToken ct)
    {
        // Only apps a depot lists are shown with art, so only they are worth a request.
        HashSet<uint> depotApps = _depotToAppMappings.Values
            .SelectMany(apps => apps)
            .ToHashSet();
        List<uint> appsWithoutImages = depotApps
            .Where(appId => !_appHeaderImages.ContainsKey(appId))
            .ToList();
        List<uint> carriedPlainApps = depotApps
            .Where(appId =>
                _carriedHeaderImageApps.Contains(appId) &&
                _appHeaderImages.TryGetValue(appId, out string? url) &&
                string.Equals(url, HeaderImageUrl(appId, "header.jpg"), StringComparison.Ordinal))
            .Shuffle()
            .Take(MaxCarriedLinksToCheck)
            .ToList();
        if (appsWithoutImages.Count == 0 && carriedPlainApps.Count == 0)
        {
            Console.WriteLine("All apps have PICS header image data — no header checks needed.");
            return;
        }

        Console.WriteLine($"Testing header images for {appsWithoutImages.Count} missing apps and {carriedPlainApps.Count} carried plain links...");
        using var semaphore = new SemaphoreSlim(50);
        int found = 0;
        int dropped = 0;
        int noAnswer = 0;

        void KeepPlainLinkWithoutAnswer(uint appId)
        {
            Interlocked.Increment(ref noAnswer);
            if (_knownAppsWithPlainHeaderImage.Contains(appId))
            {
                _appHeaderImages[appId] = HeaderImageUrl(appId, "header.jpg");
            }
        }

        async Task CheckAppsAsync(List<uint> appIds, bool isCarried)
        {
            List<Task> tasks = appIds.Select(appId => Task.Run(async () =>
            {
                try
                {
                    await semaphore.WaitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    KeepPlainLinkWithoutAnswer(appId);
                    return;
                }
                try
                {
                    string url = HeaderImageUrl(appId, "header.jpg");
                    HeaderImageCheckResult result = await TestUrlAsync(url, ct);
                    if (result == HeaderImageCheckResult.Picture && !isCarried)
                    {
                        _appHeaderImages[appId] = url;
                        Interlocked.Increment(ref found);
                    }
                    else if (result == HeaderImageCheckResult.NoPicture && isCarried)
                    {
                        _appHeaderImages.TryRemove(appId, out _);
                        Interlocked.Increment(ref dropped);
                    }
                    else if (result == HeaderImageCheckResult.NoAnswer)
                    {
                        KeepPlainLinkWithoutAnswer(appId);
                    }
                }
                finally
                {
                    semaphore.Release();
                }
            })).ToList();

            await Task.WhenAll(tasks);
        }

        if (appsWithoutImages.Count > 0)
        {
            await CheckAppsAsync(appsWithoutImages, isCarried: false);
        }
        if (carriedPlainApps.Count > 0 && !ct.IsCancellationRequested)
        {
            await CheckAppsAsync(carriedPlainApps, isCarried: true);
        }

        if (noAnswer > 0)
        {
            _output.WriteLine($"::warning::Header image check got no answer for {noAnswer} requests");
        }
        Console.WriteLine($"Header image validation: {found} found out of {appsWithoutImages.Count} missing, {dropped} dropped out of {carriedPlainApps.Count} carried, {noAnswer} without an answer");
    }

    private async Task<HeaderImageCheckResult> TestUrlAsync(string url, CancellationToken ct)
    {
        try
        {
            using (var headRequest = new HttpRequestMessage(HttpMethod.Head, url))
            using (HttpResponseMessage headResponse = await HeaderImageHttpClient.SendAsync(headRequest, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                if (!headResponse.IsSuccessStatusCode)
                {
                    return headResponse.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone
                        ? HeaderImageCheckResult.NoPicture
                        : HeaderImageCheckResult.NoAnswer;
                }

                if (headResponse.Content.Headers.ContentLength is long contentLength)
                {
                    // Steam answers 200 with a 1,441-byte gray placeholder for some apps (Battlefield 6), while full
                    // header art measures 39,851-45,357 bytes; LANCache Manager drops art under the same 5,000-byte floor.
                    return contentLength >= MinHeaderImageBytes
                        ? HeaderImageCheckResult.Picture
                        : HeaderImageCheckResult.NoPicture;
                }
            }

            using var getRequest = new HttpRequestMessage(HttpMethod.Get, url);
            using HttpResponseMessage getResponse = await HeaderImageHttpClient.SendAsync(getRequest, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!getResponse.IsSuccessStatusCode)
            {
                return getResponse.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone
                    ? HeaderImageCheckResult.NoPicture
                    : HeaderImageCheckResult.NoAnswer;
            }

            await using Stream stream = await getResponse.Content.ReadAsStreamAsync(ct);
            byte[] buffer = new byte[MinHeaderImageBytes];
            int bytesRead = await stream.ReadAtLeastAsync(buffer, MinHeaderImageBytes, throwOnEndOfStream: false, ct);
            return bytesRead >= MinHeaderImageBytes
                ? HeaderImageCheckResult.Picture
                : HeaderImageCheckResult.NoPicture;
        }
        catch
        {
            return HeaderImageCheckResult.NoAnswer;
        }
    }
}
