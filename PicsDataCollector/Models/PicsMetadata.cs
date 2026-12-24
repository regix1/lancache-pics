namespace PicsDataCollector.Models;

public class PicsMetadata
{
    public DateTime LastUpdated { get; set; }
    public int TotalMappings { get; set; }
    public string Version { get; set; } = "1.1";
    public DateTime NextUpdateDue { get; set; }
    public uint LastChangeNumber { get; set; }
    // Apps a run could not fetch; the next run asks for them again.
    public List<uint> PendingAppIds { get; set; } = [];
}
