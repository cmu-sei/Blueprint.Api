// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Blueprint.Api.Tests.Controllers;

/// <summary>
/// <c>NetworkService</c> / <c>HostService</c> - a MSEL's range: its networks, the hosts on them, and the teams
/// and organizations linked to each. Those who may view the MSEL read them; its owners and editors change them.
/// </summary>
public class RangeEndpointTests(DatabaseFixture fixture, BlueprintAppFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<BlueprintAppFactory>
{
    // ---------------------------------------------------------------------------------------------
    // networks
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task CreateNetwork_StoresItWithItsLinks_AndTheMselListsIt()
    {
        var (msel, team, organization) = await SeedMsel();
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).PostAsJsonAsync("api/networks", new ViewModels.Network
        {
            MselId = msel.Id,
            Name = " bank-lan ",
            Range = "10.20.0.7/24",
            Purpose = "Office LAN",
            TeamIds = [team.Id],
            OrganizationIds = [organization.Id]
        }, Ct);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await Read<ViewModels.Network>(response);
        Assert.Equal("bank-lan", created.Name);
        Assert.Equal("10.20.0.0/24", created.Range);
        Assert.Equal(new[] { team.Id }, created.TeamIds);
        Assert.Equal(new[] { organization.Id }, created.OrganizationIds);

        var listed = Assert.Single(await GetList<ViewModels.Network>(Client(actor), $"api/msels/{msel.Id}/networks"));
        Assert.Equal(created.Id, listed.Id);
        Assert.Equal(new[] { team.Id }, listed.TeamIds);
    }

    /// <summary>An editor changes networks, as with organizations; a viewer and a caller with no role don't.</summary>
    [Theory]
    [InlineData(MselRole.Owner, HttpStatusCode.Created)]
    [InlineData(MselRole.Editor, HttpStatusCode.Created)]
    [InlineData(MselRole.Viewer, HttpStatusCode.Forbidden)]
    public async Task CreateNetwork_ForEachMselRole(MselRole role, HttpStatusCode expected)
    {
        var (msel, _, _) = await SeedMsel();
        var actor = await Actor().OnMsel(msel, role).SeedAsync();

        var response = await Client(actor).PostAsJsonAsync("api/networks", new ViewModels.Network { MselId = msel.Id, Name = "lan" }, Ct);

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task CreateNetwork_WithNoRoleOnTheMsel_Is403_AndWithEditMsels_Is201()
    {
        var (msel, _, _) = await SeedMsel();
        var stranger = await Actor().SeedAsync();
        var privileged = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await Client(stranger).PostAsJsonAsync("api/networks", new ViewModels.Network { MselId = msel.Id, Name = "lan" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await Client(privileged).PostAsJsonAsync("api/networks", new ViewModels.Network { MselId = msel.Id, Name = "lan" }, Ct)).StatusCode);
    }

    [Fact]
    public async Task GetNetworks_ForACallerWithNoRole_Is403()
    {
        var (msel, _, _) = await SeedMsel();
        var stranger = await Actor().SeedAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await Client(stranger).GetAsync($"api/msels/{msel.Id}/networks", Ct)).StatusCode);
    }

    /// <summary>
    /// A network needs a name unique within the MSEL, whatever its case; a range must be CIDR; a link must be to
    /// one of the MSEL's teams or organizations.
    /// </summary>
    [Fact]
    public async Task CreateNetwork_RefusesWhatASaveCannotStore()
    {
        var (msel, _, _) = await SeedMsel();
        var (other, otherTeam, _) = await SeedMsel();
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();
        var client = Client(actor);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("api/networks", new ViewModels.Network { MselId = msel.Id, Name = "lan" }, Ct)).StatusCode);

        foreach (var bad in new[]
        {
            new ViewModels.Network { MselId = msel.Id, Name = " " },
            new ViewModels.Network { MselId = msel.Id, Name = "LAN" },
            new ViewModels.Network { MselId = msel.Id, Name = "dmz", Range = "10.20.0.0" },
            new ViewModels.Network { MselId = msel.Id, Name = "dmz", Range = "10.20.0.0/33" },
            new ViewModels.Network { MselId = msel.Id, Name = "dmz", TeamIds = [otherTeam.Id] }
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("api/networks", bad, Ct)).StatusCode);

        Assert.Equal(1, await ReadBack(db => db.Networks.CountAsync(n => n.MselId == msel.Id, Ct)));
    }

    /// <summary>An update replaces the links with its lists, and the body cannot move the network to another MSEL.</summary>
    [Fact]
    public async Task UpdateNetwork_ReplacesTheLinks_AndKeepsItsMsel()
    {
        var (msel, team, organization) = await SeedMsel();
        var (other, _, _) = await SeedMsel();
        var actor = await Actor().OnMsel(msel, MselRole.Editor).SeedAsync();
        var client = Client(actor);
        var network = await Read<ViewModels.Network>(await client.PostAsJsonAsync("api/networks",
            new ViewModels.Network { MselId = msel.Id, Name = "lan", TeamIds = [team.Id] }, Ct));

        var response = await client.PutAsJsonAsync($"api/networks/{network.Id}",
            new ViewModels.Network { MselId = other.Id, Name = "lan", OrganizationIds = [organization.Id] }, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var updated = await Read<ViewModels.Network>(response);
        Assert.Equal(msel.Id, updated.MselId);
        Assert.Empty(updated.TeamIds);
        Assert.Equal(new[] { organization.Id }, updated.OrganizationIds);
        Assert.Equal(1, await ReadBack(db => db.NetworkLinks.CountAsync(l => l.NetworkId == network.Id, Ct)));
    }

    /// <summary>Deleting a network removes its links and the host interfaces on it, and leaves the hosts.</summary>
    [Fact]
    public async Task DeleteNetwork_RemovesItsLinksAndInterfaces_AndKeepsTheHosts()
    {
        var (msel, team, _) = await SeedMsel();
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();
        var client = Client(actor);
        var network = await Read<ViewModels.Network>(await client.PostAsJsonAsync("api/networks",
            new ViewModels.Network { MselId = msel.Id, Name = "lan", TeamIds = [team.Id] }, Ct));
        var host = await Read<ViewModels.Host>(await client.PostAsJsonAsync("api/hosts",
            new ViewModels.Host { MselId = msel.Id, Name = "ws", Interfaces = [new() { NetworkId = network.Id }] }, Ct));

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"api/networks/{network.Id}", Ct)).StatusCode);

        Assert.False(await ReadBack(db => db.NetworkLinks.AnyAsync(l => l.NetworkId == network.Id, Ct)));
        Assert.False(await ReadBack(db => db.HostInterfaces.AnyAsync(i => i.NetworkId == network.Id, Ct)));
        Assert.True(await ReadBack(db => db.Hosts.AnyAsync(h => h.Id == host.Id, Ct)));
    }

    /// <summary>Deleting a team removes its links, and the network stays, shared.</summary>
    [Fact]
    public async Task DeleteTeam_RemovesItsLinks_AndKeepsTheNetwork()
    {
        var (msel, team, _) = await SeedMsel();
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();
        var network = await Read<ViewModels.Network>(await Client(actor).PostAsJsonAsync("api/networks",
            new ViewModels.Network { MselId = msel.Id, Name = "lan", TeamIds = [team.Id] }, Ct));

        Assert.Equal(HttpStatusCode.NoContent, (await Client(actor).DeleteAsync($"api/teams/{team.Id}", Ct)).StatusCode);

        var listed = Assert.Single(await GetList<ViewModels.Network>(Client(actor), $"api/msels/{msel.Id}/networks"));
        Assert.Equal(network.Id, listed.Id);
        Assert.Empty(listed.TeamIds);
    }

    // ---------------------------------------------------------------------------------------------
    // hosts
    // ---------------------------------------------------------------------------------------------

    /// <summary>A host row can stand for several hosts, sit on several networks, and link to teams and organizations.</summary>
    [Fact]
    public async Task CreateHost_StoresItsInterfacesAndLinks()
    {
        var (msel, team, organization) = await SeedMsel();
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();
        var client = Client(actor);
        var lan = await CreateNetwork(client, msel.Id, "lan", "10.20.0.0/24");
        var dmz = await CreateNetwork(client, msel.Id, "dmz", "10.20.9.0/28");

        var response = await client.PostAsJsonAsync("api/hosts", new ViewModels.Host
        {
            MselId = msel.Id,
            Name = "fw01",
            Role = "Firewall",
            OperatingSystem = "pfSense",
            Interfaces = [new() { NetworkId = lan.Id, Address = "10.20.0.1" }, new() { NetworkId = dmz.Id, Address = " 10.20.9.1 " }],
            TeamIds = [team.Id],
            OrganizationIds = [organization.Id]
        }, Ct);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await Read<ViewModels.Host>(response);
        Assert.Equal(new[] { "10.20.0.1", "10.20.9.1" }, created.Interfaces.Select(i => i.Address).Order());
        Assert.Equal(new[] { team.Id }, created.TeamIds);

        var listed = Assert.Single(await GetList<ViewModels.Host>(client, $"api/msels/{msel.Id}/hosts"));
        Assert.Equal(2, listed.Interfaces.Count);
        Assert.Equal("Firewall", listed.Role);
    }

    /// <summary>
    /// A host needs a unique name; an interface must be on one of the MSEL's networks,
    /// once per network, with a single address inside the network's range.
    /// </summary>
    [Fact]
    public async Task CreateHost_RefusesWhatASaveCannotStore()
    {
        var (msel, _, _) = await SeedMsel();
        var (other, _, _) = await SeedMsel();
        var actor = await Actor().OnMsel(msel, MselRole.Owner).WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();
        var client = Client(actor);
        var lan = await CreateNetwork(client, msel.Id, "lan", "10.20.0.0/24");
        var elsewhere = await CreateNetwork(client, other.Id, "lan", null);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("api/hosts", new ViewModels.Host { MselId = msel.Id, Name = "ws" }, Ct)).StatusCode);

        foreach (var bad in new[]
        {
            new ViewModels.Host { MselId = msel.Id, Name = "" },
            new ViewModels.Host { MselId = msel.Id, Name = "WS" },
            new ViewModels.Host { MselId = msel.Id, Name = "mail", Interfaces = [new() { NetworkId = elsewhere.Id }] },
            new ViewModels.Host { MselId = msel.Id, Name = "mail", Interfaces = [new() { NetworkId = lan.Id }, new() { NetworkId = lan.Id }] },
            new ViewModels.Host { MselId = msel.Id, Name = "mail", Interfaces = [new() { NetworkId = lan.Id, Address = "10.20.0.0/24" }] },
            new ViewModels.Host { MselId = msel.Id, Name = "mail", Interfaces = [new() { NetworkId = lan.Id, Address = "10.30.0.5" }] }
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("api/hosts", bad, Ct)).StatusCode);

        Assert.Equal(1, await ReadBack(db => db.Hosts.CountAsync(h => h.MselId == msel.Id, Ct)));
    }

    /// <summary>An update replaces the interfaces and links with its lists.</summary>
    [Fact]
    public async Task UpdateHost_ReplacesTheInterfacesAndLinks()
    {
        var (msel, team, organization) = await SeedMsel();
        var actor = await Actor().OnMsel(msel, MselRole.Editor).SeedAsync();
        var client = Client(actor);
        var lan = await CreateNetwork(client, msel.Id, "lan", "10.20.0.0/24");
        var dmz = await CreateNetwork(client, msel.Id, "dmz", null);
        var host = await Read<ViewModels.Host>(await client.PostAsJsonAsync("api/hosts", new ViewModels.Host
        {
            MselId = msel.Id, Name = "mail01", Interfaces = [new() { NetworkId = lan.Id, Address = "10.20.0.25" }], TeamIds = [team.Id]
        }, Ct));

        var response = await client.PutAsJsonAsync($"api/hosts/{host.Id}", new ViewModels.Host
        {
            Name = "mail01", Interfaces = [new() { NetworkId = dmz.Id, Address = "2001:db8::25" }], OrganizationIds = [organization.Id]
        }, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var updated = await Read<ViewModels.Host>(response);
        var only = Assert.Single(updated.Interfaces);
        Assert.Equal(dmz.Id, only.NetworkId);
        Assert.Equal("2001:db8::25", only.Address);
        Assert.Empty(updated.TeamIds);
        Assert.Equal(new[] { organization.Id }, updated.OrganizationIds);
        Assert.Equal(1, await ReadBack(db => db.HostInterfaces.CountAsync(i => i.HostId == host.Id, Ct)));
    }

    [Fact]
    public async Task DeleteHost_RemovesItsInterfacesAndLinks()
    {
        var (msel, team, _) = await SeedMsel();
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();
        var client = Client(actor);
        var lan = await CreateNetwork(client, msel.Id, "lan", null);
        var host = await Read<ViewModels.Host>(await client.PostAsJsonAsync("api/hosts", new ViewModels.Host
        {
            MselId = msel.Id, Name = "ws", Interfaces = [new() { NetworkId = lan.Id }], TeamIds = [team.Id]
        }, Ct));

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"api/hosts/{host.Id}", Ct)).StatusCode);

        Assert.False(await ReadBack(db => db.HostInterfaces.AnyAsync(i => i.HostId == host.Id, Ct)));
        Assert.False(await ReadBack(db => db.HostLinks.AnyAsync(l => l.HostId == host.Id, Ct)));
    }

    // ---------------------------------------------------------------------------------------------
    // copy and JSON
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Copy_CarriesTheRange_OntoTheCopysTeamsAndNetworks()
    {
        var (msel, team, organization) = await SeedRange();

        var response = await RootClient.PostAsync($"api/msels/{msel.Id}/copy", null, Ct);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var copy = await response.Content.ReadFromJsonAsync<ViewModels.Msel>(JsonOptions, Ct);
        await AssertCarried(copy.Id, msel.Id);
    }

    [Fact]
    public async Task DownloadAndImportJson_CarryTheRange()
    {
        var (msel, _, _) = await SeedRange();

        var download = await RootClient.GetAsync($"api/msels/{msel.Id}/json", Ct);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        var json = await download.Content.ReadAsStringAsync(Ct);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(json, Encoding.UTF8, "application/json"), "ToUpload", "msel.json");

        var response = await RootClient.PostAsync("api/msels/json", form, Ct);

        Assert.True(response.IsSuccessStatusCode, $"import answered {response.StatusCode}");
        var imported = await response.Content.ReadFromJsonAsync<ViewModels.Msel>(JsonOptions, Ct);
        await AssertCarried(imported.Id, msel.Id);
    }

    private async Task AssertCarried(Guid copyId, Guid sourceId)
    {
        var teams = await ReadBack(db => db.Teams.Where(t => t.MselId == copyId).Select(t => t.Id).ToListAsync(Ct));
        var organizations = await ReadBack(db => db.Organizations.Where(o => o.MselId == copyId).Select(o => o.Id).ToListAsync(Ct));
        var networks = await ReadBack(db => db.Networks.Include(n => n.Links).Where(n => n.MselId == copyId).ToListAsync(Ct));
        var hosts = await ReadBack(db => db.Hosts.Include(h => h.Interfaces).Include(h => h.Links).AsSplitQuery().Where(h => h.MselId == copyId).ToListAsync(Ct));

        var lan = Assert.Single(networks);
        Assert.Equal("10.20.0.0/24", lan.Range);
        Assert.Equal(teams.Single(), Assert.Single(lan.Links).TeamId);
        var host = Assert.Single(hosts);
        Assert.Equal("ws", host.Name);
        Assert.Equal(lan.Id, Assert.Single(host.Interfaces).NetworkId);
        Assert.Equal(organizations.Single(), Assert.Single(host.Links).OrganizationId);
        // the source keeps its own
        Assert.Equal(1, await ReadBack(db => db.Networks.CountAsync(n => n.MselId == sourceId, Ct)));
        Assert.Equal(1, await ReadBack(db => db.HostInterfaces.CountAsync(i => i.Host.MselId == sourceId, Ct)));
    }

    private async Task<(MselEntity, TeamEntity, OrganizationEntity)> SeedRange()
    {
        var (msel, team, organization) = await SeedMsel();
        var network = new NetworkEntity { Id = Guid.NewGuid(), MselId = msel.Id, Name = "lan", Range = "10.20.0.0/24", CreatedBy = Guid.NewGuid() };
        network.Links.Add(new NetworkLinkEntity { Id = Guid.NewGuid(), TeamId = team.Id });
        var host = new HostEntity { Id = Guid.NewGuid(), MselId = msel.Id, Name = "ws", CreatedBy = Guid.NewGuid() };
        host.Interfaces.Add(new HostInterfaceEntity { Id = Guid.NewGuid(), NetworkId = network.Id, Address = "10.20.0.10" });
        host.Links.Add(new HostLinkEntity { Id = Guid.NewGuid(), OrganizationId = organization.Id });
        await Seed(network);
        await Seed(host);

        return (msel, team, organization);
    }

    // ---------------------------------------------------------------------------------------------

    private async Task<(MselEntity, TeamEntity, OrganizationEntity)> SeedMsel()
    {
        var msel = TestData.Msel();
        await Seed(msel);
        var team = TestData.Team(msel.Id);
        var organization = TestData.Organization(mselId: msel.Id);
        await Seed(team);
        await Seed(organization);

        return (msel, team, organization);
    }

    private async Task<ViewModels.Network> CreateNetwork(HttpClient client, Guid mselId, string name, string range)
    {
        var response = await client.PostAsJsonAsync("api/networks", new ViewModels.Network { MselId = mselId, Name = name, Range = range }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        return await Read<ViewModels.Network>(response);
    }

    private async Task<List<T>> GetList<T>(HttpClient client, string route)
    {
        var response = await client.GetAsync(route, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return await Read<List<T>>(response);
    }

    private async Task<T> Read<T>(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<T>(JsonOptions, Ct);
}
