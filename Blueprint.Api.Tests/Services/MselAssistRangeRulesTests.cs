// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Services;
using Blueprint.Api.ViewModels;
using Xunit;

namespace Blueprint.Api.Tests.Services;

/// <summary>What Ask AI may do to a MSEL's networks and hosts: add and edit them, link them to organizations and teams, nothing outside the MSEL's range rules.</summary>
public class MselAssistRangeRulesTests
{
    private static MselAssistState State()
    {
        var msel = new MselEntity { Id = Guid.NewGuid(), Name = "Open Gate" };
        msel.Organizations.Add(new OrganizationEntity { Id = Guid.NewGuid(), MselId = msel.Id, ShortName = "LCU", Name = "Lakeshore Credit Union" });
        msel.Teams.Add(new TeamEntity { Id = Guid.NewGuid(), MselId = msel.Id, ShortName = "BLUE", Name = "Blue team" });
        msel.Networks.Add(new NetworkEntity { Id = Guid.NewGuid(), MselId = msel.Id, Name = "Corporate", Range = "10.20.1.0/24" });
        msel.Networks.Add(new NetworkEntity { Id = Guid.NewGuid(), MselId = msel.Id, Name = "Lab", Range = "10.99.0.0/24", CasterId = "node-1" });
        msel.Hosts.Add(new HostEntity { Id = Guid.NewGuid(), MselId = msel.Id, Name = "dc01" });
        return new MselAssistState(msel);
    }

    private static (List<MselChange> Kept, List<string> Warnings) Review(params MselChange[] changes)
    {
        var warnings = new List<string>();
        var kept = MselAssistRules.Review(State(), changes, warnings);
        return (kept, warnings);
    }

    [Fact]
    public void ANetworkAndAHostOnIt_AreKept_InOrder_WithTheirLinks()
    {
        var (kept, warnings) = Review(
            new MselChange { Op = "network.add", Name = "DMZ", Range = "192.168.5.9/24", Description = "Public services", LinkedTo = ["lcu", "BLUE"] },
            new MselChange { Op = "host.add", Name = "web01", Role = "Web Server", Network = "dmz", Address = "192.168.5.10", LinkedTo = ["LCU"] });

        Assert.Empty(warnings);
        Assert.Equal(2, kept.Count);
        Assert.Equal("192.168.5.0/24", kept[0].Range);
        Assert.Equal(["LCU", "BLUE"], kept[0].LinkedTo);
        Assert.Equal("DMZ", kept[1].Network);
    }

    [Theory]
    [InlineData("network.add", "Corporate", "10.30.0.0/24", "there is already a network")]
    [InlineData("network.add", "Public", "8.8.8.0/24", "not a private range")]
    [InlineData("network.add", "Odd", "ten", "CIDR form")]
    // a private first address with a prefix wider than its block reaches public space
    [InlineData("network.add", "Wide", "10.0.0.0/7", "not a private range")]
    [InlineData("network.add", "Wider", "192.168.0.0/13", "not a private range")]
    [InlineData("network.add", "Spill", "172.16.0.0/11", "not a private range")]
    [InlineData("network.update", null, null, "there is no network")]
    public void ABadNetwork_IsLeftOut_WithTheReason(string op, string name, string range, string reason)
    {
        var (kept, warnings) = Review(new MselChange { Op = op, Name = name, Range = range, Target = op == "network.update" ? "Missing" : null });

        Assert.Empty(kept);
        Assert.Contains(reason, Assert.Single(warnings));
    }

    [Fact]
    public void AHostNeedsItsNetworkAndAnAddressInsideIt_AndOnlyLinksToWhatExists()
    {
        var (kept, warnings) = Review(
            new MselChange { Op = "host.add", Name = "ws01", Network = "Corporate", Address = "10.20.2.5" },
            new MselChange { Op = "host.add", Name = "ws02", Network = "Nowhere", Address = "10.20.1.6" },
            new MselChange { Op = "host.add", Name = "ws03", Network = "Corporate" },
            new MselChange { Op = "host.add", Name = "ws04", Network = "Corporate", Address = "10.20.1.7", LinkedTo = ["GHOST"] },
            new MselChange { Op = "host.add", Name = "DC01", Network = "Corporate", Address = "10.20.1.8" },
            new MselChange { Op = "host.add", Name = "ws05", Network = "Corporate", Address = "10.20.1.9" });

        Assert.Equal(["ws05"], kept.Select(k => k.Name));
        Assert.Equal(5, warnings.Count);
    }

    [Fact]
    public void ANetworkOrHostFromCaster_IsNotEditedHere()
    {
        var state = State();
        state.Msel.Hosts.Add(new HostEntity { Id = Guid.NewGuid(), MselId = state.Msel.Id, Name = "caster-vm", CasterId = "node-2" });
        var warnings = new List<string>();

        var kept = MselAssistRules.Review(state, [new MselChange { Op = "network.update", Target = "lab", Range = "10.99.1.0/24" },
            new MselChange { Op = "host.update", Target = "caster-vm", Role = "Server" }], warnings);

        Assert.Empty(kept);
        Assert.All(warnings, w => Assert.Contains("comes from Caster", w));
    }

    [Fact]
    public void AnEdit_KeepsItsTargetSpelling_AndMayRenameOrRelink()
    {
        var (kept, warnings) = Review(
            new MselChange { Op = "network.update", Target = "corporate", Name = "Headquarters", LinkedTo = ["lcu"] },
            new MselChange { Op = "host.update", Target = "DC01", Network = "Headquarters", Address = "10.20.1.5" });

        Assert.Empty(warnings);
        Assert.Equal("Corporate", kept[0].Target);
        Assert.Equal("dc01", kept[1].Target);
    }

    [Fact]
    public void WithoutRangeAccess_TheChangesAreLeftOut()
    {
        var warnings = new List<string>();

        var kept = MselAssistRules.Review(State(), [new MselChange { Op = "network.add", Name = "DMZ", Range = "192.168.5.0/24" }],
            MselAssistAccess.All with { Range = false }, warnings);

        Assert.Empty(kept);
        Assert.Contains("owner or an editor", Assert.Single(warnings));
    }
}
