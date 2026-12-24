using SteamKit2;
using Xunit;

namespace PicsDataCollector.Tests;

internal static class KeyValueText
{
    internal static KeyValue Parse(string text)
    {
        var kv = new KeyValue();
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
        Assert.True(kv.ReadAsText(stream));
        return kv;
    }
}
