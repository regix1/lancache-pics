using PicsDataCollector.Services;
using Xunit;
using static PicsDataCollector.Tests.KeyValueText;

namespace PicsDataCollector.Tests;

public sealed class StrippedAnswerTests
{
    [Fact]
    public void AppWithDepotsHasDepots()
    {
        Assert.True(DepotMappingService.HasDepots(Parse("""
            "appinfo" { "common" { "name" "Game" } "depots" { "2767031" { "manifests" { } } "branches" { } } }
            """)));
    }

    [Fact]
    public void AppWithDepotsAtTheRootHasDepots()
    {
        Assert.True(DepotMappingService.HasDepots(Parse("""
            "2767030" { "common" { "name" "Game" } "depots" { "2767031" { } } }
            """)));
    }

    [Fact]
    public void AppWithDepotsUnderAppinfoHasDepots()
    {
        // ReadAsText names the root after the first key, so the appinfo section needs an outer key to sit below the root.
        Assert.True(DepotMappingService.HasDepots(Parse("""
            "2767030" { "appinfo" { "common" { "name" "Game" } "depots" { "2767031" { } } } }
            """)));
    }

    [Fact]
    public void StrippedAnswerHasNoDepots()
    {
        Assert.False(DepotMappingService.HasDepots(Parse("""
            "appinfo" { "common" { "name" "Game" } }
            """)));
        Assert.False(DepotMappingService.HasDepots(Parse("""
            "appinfo" { "common" { "name" "Game" } "depots" { "branches" { "public" { } } } }
            """)));
    }

    [Fact]
    public void DepotNumberedZeroIsNoDepot()
    {
        Assert.False(DepotMappingService.HasDepots(Parse("""
            "2767030" { "common" { "name" "Game" } "depots" { "0" { "manifests" { "public" { "gid" "1" } } } } }
            """)));
    }

    [Fact]
    public void DepotNumberedZero_IsIgnored()
    {
        var service = new DepotMappingService(new SteamConnectionService());

        service.ProcessAppDepots(70, Parse("""
            "70" { "common" { "name" "Game" "type" "game" } "depots" { "0" { "manifests" { "public" { "gid" "1" } } } "71" { "manifests" { "public" { "gid" "1" } } } } }
            """));

        Assert.Equal<uint>([71], service.DepotMappings.Keys);
        Assert.Equal<uint>([71], service.DepotRelationships.Keys);
    }
}
