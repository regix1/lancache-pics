using PicsDataCollector.Models;
using PicsDataCollector.Services;

namespace PicsDataCollector.Tests;

internal static class SeedText
{
    // Reads the text the way a run reads its seed, so the tests use the collector's own JSON options.
    internal static async Task<PicsJsonData?> LoadJsonAsync(string json)
    {
        string path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, json);
            (PicsJsonData? seed, uint _) = await new DataPersistenceService(path).LoadExistingDataAsync();
            return seed;
        }
        finally
        {
            File.Delete(path);
        }
    }
}
