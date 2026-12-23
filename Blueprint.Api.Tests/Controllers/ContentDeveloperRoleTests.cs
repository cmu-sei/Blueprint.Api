// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Tests.Support;
using Blueprint.Api.ViewModels;
using Xunit;

namespace Blueprint.Api.Tests.Controllers;

/// <summary>The seeded Content Developer role: all of the user's own MSELs, none of anyone else's.</summary>
public class ContentDeveloperRoleTests(DatabaseFixture fixture, BlueprintAppFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<BlueprintAppFactory>
{
    private async Task<HttpClient> Developer() =>
        Client(await Actor().WithRole(SystemRoleDefaults.ContentDeveloperRoleId).SeedAsync());

    private async Task<Msel> CreateMsel(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("api/msels", new { name = "Mine", description = "Mine", status = "Pending" }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<Msel>(JsonOptions, Ct);
    }

    [Fact]
    public async Task Creates_exports_and_deletes_their_own_msel()
    {
        var client = await Developer();
        var msel = await CreateMsel(client);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"api/msels/{msel.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"api/msels/{msel.Id}/json", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"api/msels/{msel.Id}", Ct)).StatusCode);
    }

    [Fact]
    public async Task Cannot_view_export_push_or_delete_anyone_elses()
    {
        var msel = await CreateMsel(await Developer());
        var client = await Developer();
        var route = $"api/msels/{msel.Id}";

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(route, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(route + "/json", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(route + "/integrations", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync(route, Ct)).StatusCode);
    }

    /// <summary>
    /// A template is there to be looked over and copied, so everything the MSEL page loads for one is open to
    /// whoever can create MSELs, along with the template libraries. The caller has no MSEL of their own yet.
    /// </summary>
    [Fact]
    public async Task Views_all_of_anyone_elses_template()
    {
        var template = TestData.Msel(isTemplate: true);
        var user = TestData.User();
        await Seed(template);
        await Seed(user);
        var team = TestData.Team(template.Id);
        var move = TestData.Move(template.Id);
        var field = TestData.DataField(template.Id);
        var scenarioEvent = TestData.ScenarioEvent(template.Id);
        var card = TestData.Card(template.Id);
        var organization = TestData.Organization(template.Id);
        var application = TestData.PlayerApplication(template.Id);
        await Seed(team, move, field, scenarioEvent, card, organization, application);
        var action = TestData.CiteAction(template.Id, team.Id);
        var duty = TestData.CiteDuty(template.Id, team.Id);
        var value = TestData.DataValue(field.Id, scenarioEvent.Id);
        var teamUser = TestData.TeamUser(user.Id, team.Id);
        var page = TestData.MselPage(template.Id, "notes");
        var openPage = TestData.MselPage(template.Id, "briefing", allCanView: true);
        await Seed(action, duty, value, teamUser, page, openPage);
        var client = await Developer();

        foreach (var route in new[]
        {
            $"msels/{template.Id}", $"msels/{template.Id}/datavalues", $"msels/{template.Id}/moves",
            $"msels/{template.Id}/teamusers", $"msels/{template.Id}/teamcompetencies", $"teams/{team.Id}/teamusers",
            $"teams/{team.Id}/teamcompetencies", $"teams/{team.Id}/users", $"dataValues/{value.Id}", $"moves/{move.Id}",
            $"teamusers/{teamUser.Id}", $"cards/{card.Id}", $"citeActions/{action.Id}", $"citeDuties/{duty.Id}",
            $"organizations/{organization.Id}", $"playerApplications/{application.Id}", $"dataFields/{field.Id}",
            $"msels/{template.Id}/mselpages", $"mselpages/{page.Id}", $"mselpages/{openPage.Id}",
            "cards/templates", "citeActions/templates", "citeDuties/templates", "dataFields/templates",
            "playerApplications/templates", "organizations/templates",
        })
        {
            var response = await client.GetAsync("api/" + route, Ct);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{route} answered {(int)response.StatusCode}");
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync($"api/moves/{move.Id}", Ct)).StatusCode);
    }

    /// <summary>The same reads stay closed on a MSEL that is not a template.</summary>
    [Fact]
    public async Task Cannot_view_the_parts_of_anyone_elses_msel()
    {
        var msel = TestData.Msel();
        await Seed(msel);
        var team = TestData.Team(msel.Id);
        var move = TestData.Move(msel.Id);
        var card = TestData.Card(msel.Id);
        var page = TestData.MselPage(msel.Id, "briefing", allCanView: true);
        await Seed(team, move, card, page);
        var client = await Developer();

        foreach (var route in new[]
        {
            $"msels/{msel.Id}/datavalues", $"msels/{msel.Id}/moves", $"msels/{msel.Id}/teamusers",
            $"msels/{msel.Id}/teamcompetencies", $"teams/{team.Id}/teamusers", $"teams/{team.Id}/users",
            $"moves/{move.Id}", $"cards/{card.Id}", $"mselpages/{page.Id}",
        })
        {
            var response = await client.GetAsync("api/" + route, Ct);
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{route} answered {(int)response.StatusCode}");
        }
    }

    /// <summary>A value written before the two had to be on one MSEL: the template's field doesn't open the other MSEL's cell.</summary>
    [Fact]
    public async Task Cannot_view_a_value_that_joins_a_template_field_to_anyone_elses_msel()
    {
        var template = TestData.Msel(isTemplate: true);
        var msel = TestData.Msel();
        await Seed(template, msel);
        var field = TestData.DataField(template.Id);
        var scenarioEvent = TestData.ScenarioEvent(msel.Id);
        await Seed(field, scenarioEvent);
        var value = TestData.DataValue(field.Id, scenarioEvent.Id);
        await Seed(value);

        var response = await (await Developer()).GetAsync($"api/dataValues/{value.Id}", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Lists_their_own_archived_msel_and_no_one_elses()
    {
        var actorId = Guid.NewGuid();
        var mine = TestData.Msel(status: MselItemStatus.Archived, createdBy: actorId);
        await Seed(mine, TestData.Msel(status: MselItemStatus.Archived), TestData.Msel(status: MselItemStatus.Archived, isTemplate: true));
        var client = Client(await Actor().WithId(actorId).WithRole(SystemRoleDefaults.ContentDeveloperRoleId).SeedAsync());

        var listed = await client.GetFromJsonAsync<List<Msel>>("api/my-msels", JsonOptions, Ct);

        Assert.Equal(mine.Id, Assert.Single(listed).Id);
    }

    /// <summary>
    /// An assignment written before the two had to be on one MSEL. Changing it changes both, so an Owner of only
    /// one of them is refused.
    /// </summary>
    [Theory]
    [InlineData("teamcards")]
    [InlineData("teamplayerApplications")]
    public async Task Cannot_change_an_assignment_that_reaches_into_anyone_elses_msel(string kind)
    {
        var actorId = Guid.NewGuid();
        var mine = TestData.Msel(createdBy: actorId);
        var theirs = TestData.Msel();
        await Seed(mine, theirs);
        var team = TestData.Team(theirs.Id);
        var card = TestData.Card(mine.Id);
        var application = TestData.PlayerApplication(mine.Id);
        await Seed(team, card, application);
        var cardTeam = TestData.CardTeam(card.Id, team.Id);
        var applicationTeam = TestData.PlayerApplicationTeam(application.Id, team.Id);
        await Seed(cardTeam, applicationTeam);
        var client = Client(await Actor().WithId(actorId).WithRole(SystemRoleDefaults.ContentDeveloperRoleId).SeedAsync());
        var isCard = kind == "teamcards";
        var route = $"api/{kind}/{(isCard ? cardTeam.Id : applicationTeam.Id)}";
        var byIds = isCard ? $"api/teams/{team.Id}/cards/{card.Id}" : $"api/teams/{team.Id}/playerApplications/{application.Id}";

        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(route, new { displayOrder = 1 }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync(route, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync(byIds, Ct)).StatusCode);
    }
}
