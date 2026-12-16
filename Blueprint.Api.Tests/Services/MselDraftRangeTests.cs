// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Linq;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Services;
using Blueprint.Api.ViewModels;
using Xunit;

namespace Blueprint.Api.Tests.Services;

/// <summary>The indicator set's hosts become the MSEL's own networks and hosts, linked to the organization that runs them.</summary>
public class MselDraftRangeTests
{
    private static MselEntity Msel() => new()
    {
        Id = Guid.NewGuid(),
        Organizations = [new() { Id = Guid.NewGuid(), Name = "Lakeshore Credit Union", ShortName = "LCU" }, new() { Id = Guid.NewGuid(), Name = "Harbour Herald", ShortName = "NEWS" }],
        Teams = [],
        Networks = [],
        Hosts = []
    };

    private static MselIndicatorAsset Asset(string name, string address, string network, string organization) =>
        new() { HostName = name, Role = "DomainController", IpAddress = address, Network = network, Organization = organization };

    [Fact]
    public void SetRange_MakesANetworkPerSubnetAndAHostPerAsset_LinkedToTheOrganization()
    {
        var msel = Msel();

        MselDraftBuilder.SetRange(msel, new MselIndicatorSet { Assets = [Asset("dc01", "10.20.1.5", "10.20.1.0/24", "lcu"), Asset("ws01", "10.20.1.9", "10.20.1.0/24", "LCU")] });

        var network = Assert.Single(msel.Networks);
        Assert.Equal("10.20.1.0/24", network.Range);
        Assert.Equal("Lakeshore Credit Union network", network.Name);
        Assert.Equal(msel.Organizations.First().Id, Assert.Single(network.Links).OrganizationId);
        Assert.Equal(2, msel.Hosts.Count);
        var host = msel.Hosts.First(h => h.Name == "dc01");
        Assert.Equal("Domain Controller", host.Role);
        Assert.Equal("10.20.1.5", Assert.Single(host.Interfaces).Address);
        Assert.Equal(network.Id, host.Interfaces.Single().NetworkId);
        Assert.Equal(msel.Organizations.First().Id, Assert.Single(host.Links).OrganizationId);
    }

    [Fact]
    public void SetRange_LeavesAnExistingRangeAndHostAlone_AndIgnoresBadAddresses()
    {
        var msel = Msel();
        msel.Networks.Add(new NetworkEntity { Id = Guid.NewGuid(), Name = "Template", Range = "10.20.1.0/24" });
        msel.Hosts.Add(new HostEntity { Id = Guid.NewGuid(), Name = "dc01" });

        MselDraftBuilder.SetRange(msel, new MselIndicatorSet
        {
            Assets = [Asset("dc01", "10.20.1.5", "10.20.1.0/24", "LCU"), Asset("web01", "10.30.1.5", "10.30.1.0/24", null), Asset("bad", "10.99.9.9", "10.30.1.0/24", null), Asset("x", "nope", "10.40.0.0/24", null)]
        });

        Assert.Equal(["Network 10.30.1.0/24", "Template"], msel.Networks.Select(n => n.Name).Order().ToArray());
        Assert.Equal(["dc01", "web01"], msel.Hosts.Select(h => h.Name).Order().ToArray());
        Assert.Empty(msel.Networks.Single(n => n.Range == "10.30.1.0/24").Links);
    }
}
