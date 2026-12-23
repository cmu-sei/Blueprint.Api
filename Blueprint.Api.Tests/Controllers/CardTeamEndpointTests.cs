// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Hubs;
using Blueprint.Api.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Blueprint.Api.Tests.Controllers;

/// <summary><c>CardTeamService</c> / <c>CardTeamController</c> - the eight routes over the join row that
/// puts a Gallery card in front of one team and says what that team may do with it.</summary>
public class CardTeamEndpointTests(DatabaseFixture fixture, BlueprintAppFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<BlueprintAppFactory>
{
    // ---------------------------------------------------------------------------------------------
    // GET teamcards (removed)
    // ---------------------------------------------------------------------------------------------

    /// <summary>The installation-wide list was removed: nothing called it, and it answered every MSEL's rows
    /// to any ViewMsels holder. <c>GET msels/{id}/teamcards</c> and <c>GET cards/{id}/teamcards</c> remain.</summary>
    [Fact]
    public async Task GetAll_IsNoLongerARoute()
    {
        var actor = await Actor().WithAllSystemPermissions().SeedAsync();

        var response = await Client(actor).GetAsync(TeamCards, Ct);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    // ---------------------------------------------------------------------------------------------
    // GET msels/{mselId}/teamcards
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task GetByMsel_ReturnsTheRowsForThatMselsCards()
    {
        var msel = await SeedMsel();
        var mine = await SeedCardTeam(msel);
        await SeedCardTeam(await SeedMsel());
        var actor = await Actor().OnMsel(msel, MselRole.Viewer).SeedAsync();

        var rows = await GetByMsel(Client(actor), msel.Id);

        Assert.Equal(mine.Id, Assert.Single(rows).Id);
    }

    /// <remarks>
    /// The query gathers the MSEL's card ids and then the rows pointing at them, so a row whose <em>team</em>
    /// belongs to another MSEL is still listed here. The create route now refuses such a row
    /// (<see cref="Create_ForATeamOfAnotherMsel_Is404AndCreatesNothing"/>); this is one written before it did.
    /// </remarks>
    [Fact]
    public async Task GetByMsel_ListsARowWhoseTeamBelongsToAnotherMsel()
    {
        var msel = await SeedMsel();
        var elsewhere = await SeedMsel();
        var card = await SeedCard(msel);
        var team = await SeedTeam(elsewhere);
        var row = await Seeded(TestData.CardTeam(card.Id, team.Id));
        var actor = await Actor().OnMsel(msel, MselRole.Viewer).SeedAsync();

        Assert.Equal(row.Id, Assert.Single(await GetByMsel(Client(actor), msel.Id)).Id);
    }

    [Theory]
    [InlineData(MselRole.Owner, HttpStatusCode.OK)]
    [InlineData(MselRole.Viewer, HttpStatusCode.OK)]
    [InlineData(MselRole.Evaluator, HttpStatusCode.OK)]
    public async Task GetByMsel_TheRolesThatMayListAMselsCardTeams(MselRole role, HttpStatusCode expected)
    {
        var msel = await SeedMsel();
        await SeedCardTeam(msel);
        var actor = await Actor().OnMsel(msel, role).SeedAsync();

        var response = await Client(actor).GetAsync(TeamCardsOfMsel(msel.Id), Ct);

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task GetByMsel_with_ViewMsels_and_no_role_returns_the_rows()
    {
        var msel = await SeedMsel();
        var row = await SeedCardTeam(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewMsels).SeedAsync();

        var rows = await GetByMsel(Client(actor), msel.Id);

        Assert.Equal(row.Id, Assert.Single(rows).Id);
    }

    [Fact]
    public async Task GetByMsel_is_forbidden_for_a_caller_holding_Owner_only_in_another_msel()
    {
        var msel = await SeedMsel();
        await SeedCardTeam(msel);
        var actor = await Actor().OnNewMsel(MselRole.Owner).SeedAsync();

        Assert.Equal(
            HttpStatusCode.Forbidden, (await Client(actor).GetAsync(TeamCardsOfMsel(msel.Id), Ct)).StatusCode);
    }

    /// <summary>Get by MSEL for a MSEL that is not there is answered with a 500 for a caller without ViewMsels.</summary>
    [Fact]
    public async Task GetByMsel_ForAMselThatIsNotThere_Is500()
    {
        var stranger = await Actor().SeedAsync();

        var response = await Client(stranger).GetAsync(TeamCardsOfMsel(Guid.NewGuid()), Ct);

        var failure = await AssertJsonError<Blueprint.Api.ViewModels.ApiError>(HttpStatusCode.InternalServerError, response);
        Assert.Equal("Object reference not set to an instance of an object.", failure.Title);
        Assert.Contains("CardTeamService.GetByMselAsync", failure.Detail);
    }

    // Same case as GetByMsel_ForAMselThatIsNotThere_Is500.
    [Fact]
    public async Task GetByMsel_ForAMselThatIsNotThere_WithViewMsels_IsEmpty()
    {
        var viewer = await Actor().WithSystemPermissions(SystemPermission.ViewMsels).SeedAsync();

        Assert.Empty(await GetByMsel(Client(viewer), Guid.NewGuid()));
    }

    // ---------------------------------------------------------------------------------------------
    // GET cards/{cardId}/teamcards
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task GetByCard_ReturnsTheRowsForThatCard()
    {
        var msel = await SeedMsel();
        var card = await SeedCard(msel);
        var wanted = await Seeded(TestData.CardTeam(card.Id, (await SeedTeam(msel)).Id));
        await SeedCardTeam(msel);
        var actor = await Actor().OnMsel(msel, MselRole.Viewer).SeedAsync();

        var rows = await Read<List<ViewModels.CardTeam>>(
            await Client(actor).GetAsync(TeamCardsOfCard(card.Id), Ct));

        Assert.Equal(wanted.Id, Assert.Single(rows).Id);
    }

    [Fact]
    public async Task GetByCard_ForAMselViewer_ReturnsTheRowsFlags()
    {
        var msel = await SeedMsel();
        var card = await SeedCard(msel);
        var team = await SeedTeam(msel);
        await Seeded(TestData.CardTeam(card.Id, team.Id, isShownOnWall: true, canPostArticles: true));
        var actor = await Actor().OnMsel(msel, MselRole.Viewer).SeedAsync();

        var row = Assert.Single(await Read<List<ViewModels.CardTeam>>(
            await Client(actor).GetAsync(TeamCardsOfCard(card.Id), Ct)));

        Assert.True(row.IsShownOnWall);
        Assert.True(row.CanPostArticles);
        Assert.Equal(team.Id, row.TeamId);
    }

    [Fact]
    public async Task GetByCard_with_ViewMsels_and_no_role_returns_the_rows()
    {
        var msel = await SeedMsel();
        var row = await SeedCardTeam(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewMsels).SeedAsync();

        var rows = await Read<List<ViewModels.CardTeam>>(await Client(actor).GetAsync(TeamCardsOfCard(row.CardId), Ct));

        Assert.Equal(row.Id, Assert.Single(rows).Id);
    }

    [Fact]
    public async Task GetByCard_is_forbidden_for_a_caller_holding_Owner_only_in_another_msel()
    {
        var msel = await SeedMsel();
        var card = await SeedCard(msel);
        var actor = await Actor().OnNewMsel(MselRole.Owner).SeedAsync();

        Assert.Equal(
            HttpStatusCode.Forbidden, (await Client(actor).GetAsync(TeamCardsOfCard(card.Id), Ct)).StatusCode);
    }

    /// <summary>Get by card for a card that is not there is answered with a 500 for a caller without ViewMsels.</summary>
    [Fact]
    public async Task GetByCard_ForACardThatIsNotThere_Is500()
    {
        var stranger = await Actor().SeedAsync();

        var response = await Client(stranger).GetAsync(TeamCardsOfCard(Guid.NewGuid()), Ct);

        var failure = await AssertJsonError<Blueprint.Api.ViewModels.ApiError>(HttpStatusCode.InternalServerError, response);
        Assert.Equal("Object reference not set to an instance of an object.", failure.Title);
        Assert.Contains("CardTeamService.GetByCardAsync", failure.Detail);
    }

    // Same case as GetByCard_ForACardThatIsNotThere_Is500.
    [Fact]
    public async Task GetByCard_ForACardThatIsNotThere_WithViewMsels_IsAnEmptyList()
    {
        var viewer = await Actor().WithSystemPermissions(SystemPermission.ViewMsels).SeedAsync();

        var response = await Client(viewer).GetAsync(TeamCardsOfCard(Guid.NewGuid()), Ct);

        Assert.Empty(await Read<List<ViewModels.CardTeam>>(response));
    }

    /// <summary>Get by card for a template card is answered with a 500 for a caller without ViewMsels.</summary>
    [Fact]
    public async Task GetByCard_ForATemplateCard_Is500ForAnOrdinaryCaller()
    {
        var card = await SeedCard(null, isTemplate: true);
        var team = await SeedTeam(await SeedMsel());
        await Seed(TestData.CardTeam(card.Id, team.Id));
        var stranger = await Actor().SeedAsync();

        var response = await Client(stranger).GetAsync(TeamCardsOfCard(card.Id), Ct);

        var failure = await AssertJsonError<Blueprint.Api.ViewModels.ApiError>(HttpStatusCode.InternalServerError, response);
        Assert.Equal("Object reference not set to an instance of an object.", failure.Title);
        Assert.Contains("CardTeamService.GetByCardAsync", failure.Detail);
    }

    [Fact]
    public async Task GetByCard_ForATemplateCard_WithViewMsels_ReturnsTheRows()
    {
        var card = await SeedCard(null, isTemplate: true);
        var team = await SeedTeam(await SeedMsel());
        var row = await Seeded(TestData.CardTeam(card.Id, team.Id));
        var viewer = await Actor().WithSystemPermissions(SystemPermission.ViewMsels).SeedAsync();

        var response = await Client(viewer).GetAsync(TeamCardsOfCard(card.Id), Ct);

        Assert.Equal(row.Id, Assert.Single(await Read<List<ViewModels.CardTeam>>(response)).Id);
    }

    // ---------------------------------------------------------------------------------------------
    // GET teamcards/{id}
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Get_ReturnsTheRow()
    {
        var msel = await SeedMsel();
        var row = await SeedCardTeam(msel, isShownOnWall: true);
        var actor = await Actor().OnMsel(msel, MselRole.Viewer).SeedAsync();

        var answer = await Read<ViewModels.CardTeam>(await Client(actor).GetAsync(TeamCard(row.Id), Ct));

        Assert.Equal(row.Id, answer.Id);
        Assert.Equal(row.CardId, answer.CardId);
        Assert.Equal(row.TeamId, answer.TeamId);
        Assert.True(answer.IsShownOnWall);
    }

    /// <remarks>
    /// <c>ViewModels.CardTeam</c> is not a <c>Base</c>, so nothing about who showed this card to this team,
    /// or when, exists to be returned - <c>CardTeamEntity</c> has no audit columns at all. The card it points
    /// at has them; the decision to show it does not.
    /// </remarks>
    [Fact]
    public async Task Get_AnswersNoAuditFieldsBecauseTheEntityHasNone()
    {
        var msel = await SeedMsel();
        var row = await SeedCardTeam(msel);
        var actor = await Actor().OnMsel(msel, MselRole.Viewer).SeedAsync();

        var body = await (await Client(actor).GetAsync(TeamCard(row.Id), Ct)).Content.ReadAsStringAsync(Ct);

        Assert.DoesNotContain("dateCreated", body);
        Assert.DoesNotContain("createdBy", body);
    }

    [Fact]
    public async Task Get_with_ViewMsels_and_no_role_returns_the_row()
    {
        var msel = await SeedMsel();
        var row = await SeedCardTeam(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewMsels).SeedAsync();

        var answer = await Read<ViewModels.CardTeam>(await Client(actor).GetAsync(TeamCard(row.Id), Ct));

        Assert.Equal(row.Id, answer.Id);
    }

    [Fact]
    public async Task Get_is_forbidden_for_a_caller_holding_Owner_only_in_another_msel()
    {
        var msel = await SeedMsel();
        var row = await SeedCardTeam(msel);
        var actor = await Actor().OnNewMsel(MselRole.Owner).SeedAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await Client(actor).GetAsync(TeamCard(row.Id), Ct)).StatusCode);
    }

    /// <summary>Get for an id that is not there is answered with a 500 for a caller without ViewMsels.</summary>
    [Fact]
    public async Task Get_ForAnIdThatIsNotThere_Is500()
    {
        var stranger = await Actor().SeedAsync();

        var response = await Client(stranger).GetAsync(TeamCard(Guid.NewGuid()), Ct);

        var failure = await AssertJsonError<Blueprint.Api.ViewModels.ApiError>(HttpStatusCode.InternalServerError, response);
        Assert.Equal("Object reference not set to an instance of an object.", failure.Title);
        Assert.Contains("CardTeamService.GetAsync", failure.Detail);
    }

    [Fact]
    public async Task Get_ForAnIdThatIsNotThere_WithViewMsels_Is404()
    {
        var viewer = await Actor().WithSystemPermissions(SystemPermission.ViewMsels).SeedAsync();

        var response = await Client(viewer).GetAsync(TeamCard(Guid.NewGuid()), Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("Card Team not found", await Title(response));
    }

    /// <summary>Get for a row on a template card is answered with a 500 for a caller without ViewMsels.</summary>
    [Fact]
    public async Task Get_ForARowOnATemplateCard_Is500ForAnOrdinaryCaller()
    {
        var card = await SeedCard(null, isTemplate: true);
        var team = await SeedTeam(await SeedMsel());
        var row = await Seeded(TestData.CardTeam(card.Id, team.Id));
        var stranger = await Actor().SeedAsync();

        var response = await Client(stranger).GetAsync(TeamCard(row.Id), Ct);

        var failure = await AssertJsonError<Blueprint.Api.ViewModels.ApiError>(HttpStatusCode.InternalServerError, response);
        Assert.Equal("Object reference not set to an instance of an object.", failure.Title);
        Assert.Contains("CardTeamService.GetAsync", failure.Detail);
    }

    [Fact]
    public async Task Get_ForARowOnATemplateCard_WithViewMsels_ReturnsTheRow()
    {
        var card = await SeedCard(null, isTemplate: true);
        var team = await SeedTeam(await SeedMsel());
        var row = await Seeded(TestData.CardTeam(card.Id, team.Id));
        var viewer = await Actor().WithSystemPermissions(SystemPermission.ViewMsels).SeedAsync();

        var response = await Client(viewer).GetAsync(TeamCard(row.Id), Ct);

        Assert.Equal(row.Id, (await Read<ViewModels.CardTeam>(response)).Id);
    }

    // ---------------------------------------------------------------------------------------------
    // POST teamcards
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Create_WithEditMsels_Is201AndStoresTheRow()
    {
        var msel = await SeedMsel();
        var card = await SeedCard(msel);
        var team = await SeedTeam(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Post(Client(actor), Body(card.Id, team.Id, isShownOnWall: true));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await Read<ViewModels.CardTeam>(response);
        var stored = await Stored(created.Id);
        Assert.Equal(card.Id, stored.CardId);
        Assert.Equal(team.Id, stored.TeamId);
        Assert.True(stored.IsShownOnWall);
        Assert.False(stored.CanPostArticles);
    }

    [Fact]
    public async Task Create_AnswersALocationHeaderNamingTheRow()
    {
        var msel = await SeedMsel();
        var card = await SeedCard(msel);
        var team = await SeedTeam(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Post(Client(actor), Body(card.Id, team.Id));

        var created = await Read<ViewModels.CardTeam>(response);
        Assert.EndsWith($"/api/teamcards/{created.Id}", response.Headers.Location.ToString());
    }

    [Fact]
    public async Task Create_StoresBothFlags()
    {
        var msel = await SeedMsel();
        var card = await SeedCard(msel);
        var team = await SeedTeam(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var created = await Read<ViewModels.CardTeam>(await Post(
            Client(actor), Body(card.Id, team.Id, isShownOnWall: true, canPostArticles: true)));

        var stored = await Stored(created.Id);
        Assert.True(stored.IsShownOnWall);
        Assert.True(stored.CanPostArticles);
    }

    /// <summary>The roles that edit the MSEL's cards also put them in front of its teams.</summary>
    [Theory]
    [InlineData(MselRole.Owner, HttpStatusCode.Created)]
    [InlineData(MselRole.Editor, HttpStatusCode.Created)]
    [InlineData(MselRole.Approver, HttpStatusCode.Forbidden)]
    [InlineData(MselRole.Viewer, HttpStatusCode.Forbidden)]
    public async Task Create_TheRolesThatMay(MselRole role, HttpStatusCode expected)
    {
        var msel = await SeedMsel();
        var card = await SeedCard(msel);
        var team = await SeedTeam(msel);
        var actor = await Actor().OnMsel(msel, role).SeedAsync();

        var response = await Post(Client(actor), Body(card.Id, team.Id));

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(expected == HttpStatusCode.Created ? 1 : 0, await CountOn(card.Id));
    }

    /// <summary>A role counts on its own MSEL only, for every write.</summary>
    [Fact]
    public async Task Writes_are_forbidden_for_a_caller_holding_Owner_only_in_another_msel()
    {
        var msel = await SeedMsel();
        var row = await SeedCardTeam(msel);
        var team = await SeedTeam(msel);
        var client = Client(await Actor().OnMsel(await SeedMsel(), MselRole.Owner).SeedAsync());

        Assert.Equal(HttpStatusCode.Forbidden, (await Post(client, Body(row.CardId, team.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Put(client, row.Id, BodyFor(row) with { IsShownOnWall = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync(TeamCard(row.Id), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync(CardOfTeam(row.TeamId, row.CardId), Ct)).StatusCode);
        Assert.NotNull(await Stored(row.Id));
    }

    /// <summary>
    /// The card and the team must belong to the same MSEL, even for an <c>EditMsels</c> holder. Another
    /// MSEL's team is answered as a team that is not there, and nothing is written.
    /// </summary>
    [Fact]
    public async Task Create_ForATeamOfAnotherMsel_Is404AndCreatesNothing()
    {
        var msel = await SeedMsel();
        var elsewhere = await SeedMsel();
        var card = await SeedCard(msel);
        var team = await SeedTeam(elsewhere);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();
        // Data-row gate: the card and the team are on different MSELs.

        var response = await Post(Client(actor), Body(card.Id, team.Id));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0, await CountOn(card.Id));
    }

    /// <summary>
    /// A template card belongs to no MSEL, so no team can be in the same MSEL as it.
    /// </summary>
    [Fact]
    public async Task Create_OnATemplateCard_Is404AndCreatesNothing()
    {
        var card = await SeedCard(null, isTemplate: true);
        var team = await SeedTeam(await SeedMsel());
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();
        // Data-row gate: a template card belongs to no MSEL, so no team row shares its MSEL.

        var response = await Post(Client(actor), Body(card.Id, team.Id));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0, await CountOn(card.Id));
    }

    /// <summary>Create for a pair that already exists is answered with a 500.</summary>
    [Fact]
    public async Task Create_ForAPairThatAlreadyExists_Is500RatherThanA409()
    {
        var msel = await SeedMsel();
        var row = await SeedCardTeam(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Post(Client(actor), Body(row.CardId, row.TeamId));

        var failure = await AssertJsonError<Blueprint.Api.ViewModels.ApiError>(HttpStatusCode.InternalServerError, response);
        Assert.Equal("An error occurred while saving the entity changes. See the inner exception for details.", failure.Title);
        Assert.Contains("CardTeamService.CreateAsync", failure.Detail);
        Assert.Equal(1, await CountOn(row.CardId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Create_ForAnIdThatIsNotThere_Is404(bool cardIsMissing)
    {
        var msel = await SeedMsel();
        var card = await SeedCard(msel);
        var team = await SeedTeam(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Post(Client(actor), cardIsMissing
            ? Body(Guid.NewGuid(), team.Id)
            : Body(card.Id, Guid.NewGuid()));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0, await CountOn(card.Id));
    }

    [Fact]
    public async Task Create_BroadcastsToTheMselGroupAndTheAdminGroup()
    {
        var msel = await SeedMsel();
        var card = await SeedCard(msel);
        var team = await SeedTeam(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var created = await Read<ViewModels.CardTeam>(await Post(Client(actor), Body(card.Id, team.Id)));

        Assert.Equal(
            [msel.Id.ToString(), MainHub.ADMIN_DATA_GROUP],
            Hub.Recipients(MainHubMethods.CardTeamCreated, msel.Id));
        Assert.Equal(created.Id, Assert.IsType<ViewModels.CardTeam>(Hub.Of(MainHubMethods.CardTeamCreated, msel.Id)[0].Payload).Id);
    }

    /// <remarks>
    /// A refused pairing writes no row, so nothing is broadcast - not even to the empty-string group
    /// <c>CardTeamHandler.GetGroups</c> derives from a template card's null <c>MselId</c>.
    /// </remarks>
    [Fact]
    public async Task Create_OnATemplateCard_BroadcastsNothing()
    {
        var card = await SeedCard(null, isTemplate: true);
        var team = await SeedTeam(await SeedMsel());
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        await Post(Client(actor), Body(card.Id, team.Id));

        Assert.Empty(Hub.Recipients(MainHubMethods.CardTeamCreated));
    }

    /// <remarks>
    /// No card-team operation marks the MSEL modified either - the service holds no
    /// <c>ServiceUtilities</c> call, exactly as <c>CardService</c> does not.
    /// </remarks>
    [Fact]
    public async Task Create_DoesNotMarkTheMselModified()
    {
        var msel = await SeedMsel();
        var card = await SeedCard(msel);
        var team = await SeedTeam(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        await Post(Client(actor), Body(card.Id, team.Id));

        Assert.Null((await StoredMsel(msel.Id)).DateModified);
    }

    [Fact]
    public async Task Create_WithNoBody_Is400()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Client(actor).PostAsync(TeamCards, EmptyJson(), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // ---------------------------------------------------------------------------------------------
    // PUT teamcards/{id}
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Update_WithEditMsels_Is200AndStoresTheFlags()
    {
        var msel = await SeedMsel();
        var row = await SeedCardTeam(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Put(Client(actor), row.Id, BodyFor(row) with
        {
            IsShownOnWall = true,
            CanPostArticles = true
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var stored = await Stored(row.Id);
        Assert.True(stored.IsShownOnWall);
        Assert.True(stored.CanPostArticles);
    }

    /// <summary>
    /// The update first shipped at <c>cardteams/{id}</c>, the one route the other seven do not share;
    /// clients generated from that document still use it, so it still updates the row, and it says it is
    /// deprecated and which route replaces it.
    /// </summary>
    [Fact]
    public async Task Update_AtTheFormerRoute_StillUpdatesTheRowAndNamesItsSuccessor()
    {
        var msel = await SeedMsel();
        var row = await SeedCardTeam(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Client(actor).PutAsJsonAsync(FormerCardTeam(row.Id), BodyFor(row) with { IsShownOnWall = true }, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True((await Stored(row.Id)).IsShownOnWall);
        Assert.Equal(["@1795392000"], response.Headers.GetValues("Deprecation"));
        Assert.Equal([$"</api/teamcards/{row.Id}>; rel=\"successor-version\""], response.Headers.GetValues("Link"));
    }

    /// <summary>The update at the former route refuses the same callers.</summary>
    [Fact]
    public async Task Update_AtTheFormerRoute_ForAViewer_Is403()
    {
        var msel = await SeedMsel();
        var row = await SeedCardTeam(msel);
        var viewer = await Actor().OnMsel(msel, MselRole.Viewer).SeedAsync();

        var response = await Client(viewer).PutAsJsonAsync(FormerCardTeam(row.Id), BodyFor(row) with { IsShownOnWall = true }, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False((await Stored(row.Id)).IsShownOnWall);
    }

    /// <summary>
    /// The API document names the update at the route the other seven share (routes are lowercased), once,
    /// so a generated client or a script reading the document is not sent to the former route.
    /// </summary>
    [Fact]
    public async Task TheApiDocument_PublishesTheUpdateAtTheSharedRouteOnly()
    {
        var response = await Client().GetAsync("/swagger/v1/swagger.json", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var paths = document.RootElement.GetProperty("paths");
        Assert.True(paths.GetProperty("/api/teamcards/{id}").TryGetProperty("put", out var put));
        Assert.Equal("updateCardTeam", put.GetProperty("operationId").GetString());
        Assert.False(paths.TryGetProperty("/api/cardteams/{id}", out _));
    }

    /// <summary>
    /// The edit request has no id, so a missing or different one in the body is ignored and the route's
    /// row is written.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Update_WithABodyIdThatIsNotTheRoutes_UpdatesTheRoutesRow(bool omitted)
    {
        var msel = await SeedMsel();
        var row = await SeedCardTeam(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Put(Client(actor), row.Id, BodyFor(row) with
        {
            Id = omitted ? Guid.Empty : Guid.NewGuid(),
            CanPostArticles = true
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True((await Stored(row.Id)).CanPostArticles);
    }

    /// <summary>
    /// The edit request carries only the flags, so a body naming another MSEL's card or team leaves the
    /// row's pairing alone.
    /// </summary>
    [Fact]
    public async Task Update_WithAnotherMselsCardAndTeamInTheBody_LeavesThePairingAlone()
    {
        var msel = await SeedMsel();
        var elsewhere = await SeedMsel();
        var row = await SeedCardTeam(msel);
        var otherCard = await SeedCard(elsewhere);
        var otherTeam = await SeedTeam(elsewhere);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Put(Client(actor), row.Id, BodyFor(row) with { CardId = otherCard.Id, TeamId = otherTeam.Id });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var stored = await Stored(row.Id);
        Assert.Equal(row.CardId, stored.CardId);
        Assert.Equal(row.TeamId, stored.TeamId);
    }

    [Theory]
    [InlineData(MselRole.Owner, HttpStatusCode.OK)]
    [InlineData(MselRole.Editor, HttpStatusCode.OK)]
    [InlineData(MselRole.Approver, HttpStatusCode.Forbidden)]
    [InlineData(MselRole.Viewer, HttpStatusCode.Forbidden)]
    public async Task Update_TheRolesThatMay(MselRole role, HttpStatusCode expected)
    {
        var msel = await SeedMsel();
        var row = await SeedCardTeam(msel);
        var actor = await Actor().OnMsel(msel, role).SeedAsync();

        var response = await Put(Client(actor), row.Id, BodyFor(row) with { IsShownOnWall = true });

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(expected == HttpStatusCode.OK, (await Stored(row.Id)).IsShownOnWall);
    }

    /// <remarks>
    /// The permission check is the controller's and runs before the lookup, so an unknown id is a 404 for a
    /// caller holding <c>EditMsels</c> and a 403 for anybody else - the same order-of-operations asymmetry the
    /// card update route has.
    /// </remarks>
    [Theory]
    [InlineData(true, HttpStatusCode.NotFound)]
    [InlineData(false, HttpStatusCode.Forbidden)]
    public async Task Update_ForAnIdThatIsNotThere_Is404OrA403(bool mayEdit, HttpStatusCode expected)
    {
        var msel = await SeedMsel();
        var row = await SeedCardTeam(msel);
        var builder = Actor();
        var actor = await (mayEdit ? builder.WithSystemPermissions(SystemPermission.EditMsels) : builder)
            .SeedAsync();
        var unknown = Guid.NewGuid();

        var response = await Put(Client(actor), unknown, BodyFor(row) with { Id = unknown });

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task Update_BroadcastsWhatChangedToTheMselGroup()
    {
        var msel = await SeedMsel();
        var row = await SeedCardTeam(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        await Put(Client(actor), row.Id, BodyFor(row) with { IsShownOnWall = true });

        var send = Hub.ToGroup(msel.Id).Single(x => x.Method == MainHubMethods.CardTeamUpdated);
        Assert.Contains("isShownOnWall", Assert.IsType<string[]>(send.Arguments[1]));
    }

    // ---------------------------------------------------------------------------------------------
    // DELETE teamcards/{id}
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Delete_WithEditMsels_Is204AndRemovesTheRow()
    {
        var msel = await SeedMsel();
        var row = await SeedCardTeam(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Client(actor).DeleteAsync(TeamCard(row.Id), Ct);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Null(await Stored(row.Id));
    }

    [Fact]
    public async Task Delete_ForAMselOwner_Is204()
    {
        var msel = await SeedMsel();
        var row = await SeedCardTeam(msel);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        Assert.Equal(
            HttpStatusCode.NoContent, (await Client(actor).DeleteAsync(TeamCard(row.Id), Ct)).StatusCode);
        Assert.Equal(0, await CountOn(row.CardId));
    }

    /// <remarks>
    /// Existence is checked after permission here as well, so an unknown id is a 403 for a stranger - the
    /// opposite of <c>CardService.DeleteAsync</c>, which is the one method in the unit that looks the row up
    /// first.
    /// </remarks>
    [Theory]
    [InlineData(true, HttpStatusCode.NotFound)]
    [InlineData(false, HttpStatusCode.Forbidden)]
    public async Task Delete_ForAnIdThatIsNotThere_Is404OrA403(bool mayEdit, HttpStatusCode expected)
    {
        var builder = Actor();
        var actor = await (mayEdit ? builder.WithSystemPermissions(SystemPermission.EditMsels) : builder)
            .SeedAsync();

        var response = await Client(actor).DeleteAsync(TeamCard(Guid.NewGuid()), Ct);

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task Delete_BroadcastsTheIdToTheMselGroup()
    {
        var msel = await SeedMsel();
        var row = await SeedCardTeam(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        await Client(actor).DeleteAsync(TeamCard(row.Id), Ct);

        Assert.Equal(
            [msel.Id.ToString(), MainHub.ADMIN_DATA_GROUP],
            Hub.Recipients(MainHubMethods.CardTeamDeleted, msel.Id));
        Assert.Equal(row.Id, Assert.IsType<Guid>(Hub.Of(MainHubMethods.CardTeamDeleted, msel.Id)[0].Payload));
    }

    // ---------------------------------------------------------------------------------------------
    // DELETE teams/{teamId}/cards/{cardId}
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task DeleteByIds_DeletesTheRowTheRouteNames()
    {
        var msel = await SeedMsel();
        var row = await SeedCardTeam(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Client(actor).DeleteAsync(CardOfTeam(row.TeamId, row.CardId), Ct);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Null(await Stored(row.Id));
    }

    [Fact]
    public async Task DeleteByIds_WithTheIdsTransposed_Is404AndKeepsTheRow()
    {
        var msel = await SeedMsel();
        var row = await SeedCardTeam(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Client(actor).DeleteAsync(CardOfTeam(row.CardId, row.TeamId), Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.NotNull(await Stored(row.Id));
    }

    [Fact]
    public async Task DeleteByIds_ForAMselOwner_Is204()
    {
        var msel = await SeedMsel();
        var row = await SeedCardTeam(msel);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).DeleteAsync(CardOfTeam(row.TeamId, row.CardId), Ct);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(0, await CountOn(row.CardId));
    }

    [Fact]
    public async Task DeleteByIds_BroadcastsToTheMselGroup()
    {
        var msel = await SeedMsel();
        var row = await SeedCardTeam(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        await Client(actor).DeleteAsync(CardOfTeam(row.TeamId, row.CardId), Ct);

        Assert.Equal(
            [msel.Id.ToString(), MainHub.ADMIN_DATA_GROUP],
            Hub.Recipients(MainHubMethods.CardTeamDeleted, msel.Id));
    }

    // ---------------------------------------------------------------------------------------------
    // Authentication
    // ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("GET", "msels/00000000-0000-0000-0000-000000000001/teamcards")]
    [InlineData("GET", "cards/00000000-0000-0000-0000-000000000001/teamcards")]
    [InlineData("GET", "teamcards/00000000-0000-0000-0000-000000000001")]
    [InlineData("POST", "teamcards")]
    [InlineData("PUT", "teamcards/00000000-0000-0000-0000-000000000001")]
    [InlineData("PUT", "cardteams/00000000-0000-0000-0000-000000000001")]
    [InlineData("DELETE", "teamcards/00000000-0000-0000-0000-000000000001")]
    [InlineData("DELETE", "teams/00000000-0000-0000-0000-000000000001/cards/00000000-0000-0000-0000-000000000002")]
    public async Task EveryRouteRefusesAnUnauthenticatedRequest(string method, string route)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), $"/api/{route}")
        {
            Content = JsonContent.Create(new { })
        };

        var response = await Client().SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // ---------------------------------------------------------------------------------------------
    // Harness
    // ---------------------------------------------------------------------------------------------

    private const string TeamCards = "/api/teamcards";

    private static string TeamCard(Guid id) => $"{TeamCards}/{id}";

    /// <summary>The route the update was first published under, still accepted for older clients.</summary>
    private static string FormerCardTeam(Guid id) => $"/api/cardteams/{id}";

    private static string TeamCardsOfMsel(Guid mselId) => $"/api/msels/{mselId}/teamcards";

    private static string TeamCardsOfCard(Guid cardId) => $"/api/cards/{cardId}/teamcards";

    private static string CardOfTeam(Guid teamId, Guid cardId) => $"/api/teams/{teamId}/cards/{cardId}";

    /// <summary>
    /// The wire shape of a card team. No audit fields, because <c>CardTeamEntity</c> is not a
    /// <c>BaseEntity</c> and <c>ViewModels.CardTeam</c> is not a <c>Base</c>.
    /// </summary>
    private sealed record CardTeamBody
    {
        public Guid Id { get; init; }
        public Guid CardId { get; init; }
        public Guid TeamId { get; init; }
        public bool IsShownOnWall { get; init; }
        public bool CanPostArticles { get; init; }
    }

    private static CardTeamBody Body(
        Guid cardId, Guid teamId, bool isShownOnWall = false, bool canPostArticles = false) => new()
    {
        CardId = cardId,
        TeamId = teamId,
        IsShownOnWall = isShownOnWall,
        CanPostArticles = canPostArticles
    };

    private static CardTeamBody BodyFor(CardTeamEntity row) => new()
    {
        Id = row.Id,
        CardId = row.CardId,
        TeamId = row.TeamId,
        IsShownOnWall = row.IsShownOnWall,
        CanPostArticles = row.CanPostArticles
    };

    private async Task<MselEntity> SeedMsel()
    {
        var msel = TestData.Msel();
        await Seed(msel);

        return msel;
    }

    private async Task<CardEntity> SeedCard(Guid? mselId, bool isTemplate = false)
    {
        var card = TestData.Card(mselId, isTemplate: isTemplate);
        await Seed(card);

        return card;
    }

    private Task<CardEntity> SeedCard(MselEntity msel) => SeedCard(msel.Id);

    private async Task<TeamEntity> SeedTeam(MselEntity msel)
    {
        var team = TestData.Team(msel.Id);
        await Seed(team);

        return team;
    }

    /// <summary>
    /// A fresh card, a fresh team and the row joining them, all on <paramref name="msel"/>.
    /// </summary>
    private async Task<CardTeamEntity> SeedCardTeam(
        MselEntity msel, bool isShownOnWall = false, bool canPostArticles = false)
    {
        var card = await SeedCard(msel);
        var team = await SeedTeam(msel);

        return await Seeded(TestData.CardTeam(card.Id, team.Id, isShownOnWall, canPostArticles));
    }

    /// <summary>
    /// <c>DatabaseTestBase.Seed</c> takes a <c>params object[]</c> and returns nothing; this hands the entity
    /// back so a seeded join row can be named in the same expression that writes it.
    /// </summary>
    private async Task<T> Seeded<T>(T entity)
    {
        await Seed(entity);

        return entity;
    }

    private Task<HttpResponseMessage> Post(HttpClient client, CardTeamBody body) =>
        client.PostAsJsonAsync(TeamCards, body, Ct);

    private Task<HttpResponseMessage> Put(HttpClient client, Guid id, CardTeamBody body) =>
        client.PutAsJsonAsync(TeamCard(id), body, Ct);

    private async Task<List<ViewModels.CardTeam>> GetByMsel(HttpClient client, Guid mselId)
    {
        var response = await client.GetAsync(TeamCardsOfMsel(mselId), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return await Read<List<ViewModels.CardTeam>>(response);
    }

    private async Task<CardTeamEntity> Stored(Guid id)
    {
        await using var context = NewContext();

        return await context.CardTeams.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, Ct);
    }

    private async Task<MselEntity> StoredMsel(Guid id)
    {
        await using var context = NewContext();

        return await context.Msels.AsNoTracking().SingleAsync(x => x.Id == id, Ct);
    }

    private async Task<int> CountOn(Guid cardId)
    {
        await using var context = NewContext();

        return await context.CardTeams.CountAsync(x => x.CardId == cardId, Ct);
    }

    private static StringContent EmptyJson() =>
        new(string.Empty, Encoding.UTF8, "application/json");

    private async Task<string> Title(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ViewModels.ApiError>(JsonOptions, Ct))?.Title;

    private async Task<T> Read<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);

        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {body}");

        return JsonSerializer.Deserialize<T>(body, JsonOptions);
    }
}
