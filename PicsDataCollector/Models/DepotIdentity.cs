namespace PicsDataCollector.Models;

public static class DepotIdentity
{
    private static uint GetManifestAppId(uint sourceAppId, uint depotId, uint? depotFromAppId, uint? dlcAppId)
    {
        if (IsUsableDepotFromApp(depotId, depotFromAppId, dlcAppId) && depotFromAppId.HasValue)
        {
            return depotFromAppId.Value;
        }

        return sourceAppId;
    }

    private static uint GetLicenseAppId(uint manifestAppId, uint? dlcAppId)
    {
        return dlcAppId ?? manifestAppId;
    }

    public static bool IsInvalidDepot(bool hasPublicManifest, uint depotId, uint? depotFromAppId)
    {
        return !hasPublicManifest && (depotFromAppId == null || depotFromAppId.Value == depotId);
    }

    public static bool IsUsableDepotFromApp(uint depotId, uint? depotFromAppId, uint? dlcAppId)
    {
        return depotFromAppId is uint fromApp
               && fromApp != depotId
               && fromApp != dlcAppId;
    }

    public static uint? GetDefiningAppId(IReadOnlyCollection<PicsDepotRelationship> relationships)
    {
        return relationships
            .Where(r => r.DepotFromAppId is uint fromApp && fromApp != r.SourceAppId)
            .Select(r => r.DepotFromAppId!.Value)
            .Distinct()
            .OrderBy(id => id)
            .Cast<uint?>()
            .FirstOrDefault();
    }

    public static uint SelectOwnerId(
        IReadOnlyCollection<PicsDepotRelationship> relationships,
        IReadOnlyDictionary<uint, string> appTypes)
    {
        List<uint> gameSources = relationships
            .Select(r => r.SourceAppId)
            .Where(id => appTypes.TryGetValue(id, out string? type) &&
                         string.Equals(type, "game", StringComparison.OrdinalIgnoreCase))
            .Distinct()
            .OrderBy(id => id)
            .ToList();

        uint? explicitOwner = GetDefiningAppId(relationships);
        if (explicitOwner.HasValue)
        {
            // When the defining app is not a game, DLC or music and one game uses the depot,
            // that game names the depot while RebuildDerivedOwners keeps the defining app listed.
            appTypes.TryGetValue(explicitOwner.Value, out string? ownerType);
            bool keepsDefiningOwner =
                string.Equals(ownerType, "game", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ownerType, "dlc", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ownerType, "music", StringComparison.OrdinalIgnoreCase);
            if (!keepsDefiningOwner && gameSources.Count == 1)
            {
                return gameSources[0];
            }

            return explicitOwner.Value;
        }

        uint? gameSource = gameSources.Cast<uint?>().FirstOrDefault();
        if (gameSource.HasValue)
        {
            return gameSource.Value;
        }

        return relationships.Select(r => r.SourceAppId).DefaultIfEmpty().Min();
    }

    public static PicsDepotRelationship CreateRelationship(
        uint sourceAppId,
        uint depotId,
        uint? depotFromAppId,
        uint? dlcAppId,
        bool hasPublicManifest)
    {
        if (depotFromAppId == 0) depotFromAppId = null;
        if (dlcAppId == 0) dlcAppId = null;
        var manifestAppId = GetManifestAppId(sourceAppId, depotId, depotFromAppId, dlcAppId);
        return new PicsDepotRelationship
        {
            SourceAppId = sourceAppId,
            DepotFromAppId = depotFromAppId,
            DlcAppId = dlcAppId,
            HasPublicManifest = hasPublicManifest,
            ManifestAppId = manifestAppId,
            LicenseAppId = GetLicenseAppId(manifestAppId, dlcAppId)
        };
    }
}
