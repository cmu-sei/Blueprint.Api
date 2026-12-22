// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Blueprint.Api.Tests.Controllers;

/// <summary>
/// <c>MselPageService</c> / <c>MselPageController</c> - the five routes over the free-text pages a MSEL
/// carries alongside its timeline. Reads resolve <c>ViewMsels</c> and <c>CreateMsels</c>; writes want
/// <c>EditMsels</c> or the MSEL's <c>Owner</c> role.
/// </summary>
/// <remarks>
/// 401 and 403 for these routes live in <see cref="RouteAuthorizationTests"/>; this file covers the happy
/// path and the not-found path per route, per the thin protocol.
/// <para />
/// Three requirement helpers are asked here, one per method: listing a MSEL's pages asks
/// <c>MselOwnerRequirement</c>, reading one page <c>MselViewRequirement</c>, and reading an
/// <c>AllCanView</c> page <c>MselUserRequirement</c>, where the only system permission consulted is
/// <c>CreateMsels</c>, on a template.
/// </remarks>
public class MselPageEndpointTests(DatabaseFixture fixture, BlueprintAppFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<BlueprintAppFactory>
{
    // ---------------------------------------------------------------------------------------------
    // GET msels/{mselId}/mselpages
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task GetByMsel_ForAnOwnerOfTheMsel_ReturnsOnlyThatMselsPages()
    {
        var msel = await SeedMsel();
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();
        var otherMsel = await SeedMsel();
        await Seed(
            TestData.MselPage(msel.Id, "mine"),
            TestData.MselPage(otherMsel.Id, "theirs"));

        var response = await Client(actor).GetAsync($"api/msels/{msel.Id}/mselpages", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var list = await response.Content.ReadFromJsonAsync<List<ViewModels.MselPage>>(JsonOptions, Ct);
        Assert.Single(list);
        Assert.Equal("mine", list[0].Name);
    }

    /// <summary>Get by MSEL for a viewer of the MSEL is answered with a 403 though they may read the same page by id.</summary>
    [Fact]
    public async Task GetByMsel_ForAViewerOfTheMsel_Is403_ThoughTheyMayReadTheSamePageById()
    {
        var msel = await SeedMsel();
        var actor = await Actor().OnMsel(msel, MselRole.Viewer).SeedAsync();
        var page = TestData.MselPage(msel.Id);
        await Seed(page);

        var listed = await Client(actor).GetAsync($"api/msels/{msel.Id}/mselpages", Ct);
        Assert.Equal(HttpStatusCode.Forbidden, listed.StatusCode);

        var read = await Client(actor).GetAsync($"api/mselpages/{page.Id}", Ct);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
    }

    [Fact]
    public async Task GetByMsel_ForAMselThatIsNotThere_Is404()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewMsels).SeedAsync();

        var response = await Client(actor)
            .GetAsync($"api/msels/{Guid.NewGuid()}/mselpages", Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ---------------------------------------------------------------------------------------------
    // GET mselpages/{id}
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Get_ForAViewerOfTheMsel_Is200()
    {
        var msel = await SeedMsel();
        var actor = await Actor().OnMsel(msel, MselRole.Viewer).SeedAsync();
        var page = TestData.MselPage(msel.Id, "briefing", "<p>read me</p>");
        await Seed(page);

        var response = await Client(actor).GetAsync($"api/mselpages/{page.Id}", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var answered = await response.Content.ReadFromJsonAsync<ViewModels.MselPage>(JsonOptions, Ct);
        Assert.Equal(page.Id, answered.Id);
        Assert.Equal(msel.Id, answered.MselId);
        Assert.Equal("briefing", answered.Name);
        Assert.Equal("<p>read me</p>", answered.Content);
        Assert.False(answered.AllCanView);
    }

    /// <summary>
    /// A page not open to all MSEL users is for its contributors: a participant on one of the MSEL's teams is refused
    /// it, though they can read the pages open to all.
    /// </summary>
    [Fact]
    public async Task Get_ForAContributorsOnlyPage_Is403ForATeamMember()
    {
        var msel = await SeedMsel();
        var team = TestData.Team(msel.Id);
        await Seed(team);
        var actor = await Actor().OnTeam(team).SeedAsync();
        var notes = TestData.MselPage(msel.Id, "planning notes");
        var open = TestData.MselPage(msel.Id, "briefing", allCanView: true);
        await Seed(notes, open);

        var refused = await Client(actor).GetAsync($"api/mselpages/{notes.Id}", Ct);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

        var allowed = await Client(actor).GetAsync($"api/mselpages/{open.Id}", Ct);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    /// <summary>
    /// A page carries its MSEL's marking and name, so a reader who may read the page but not the MSEL, such as a member
    /// of one of its units, still sees the banner.
    /// </summary>
    [Fact]
    public async Task Get_CarriesTheMselsMarking_ForAReaderTheMselIsRefused()
    {
        var msel = TestData.Msel();
        msel.Name = "Deep Bite";
        msel.ArticleMarking = "Classification";
        msel.ArticleMarkingText = "SECRET//NOFORN";
        await Seed(msel);
        // a member of one of the MSEL's units: a MSEL user for its open pages, but not one who may view the MSEL
        var actor = await Actor().InUnitOf(msel).SeedAsync();
        var page = TestData.MselPage(msel.Id, "briefing", allCanView: true);
        await Seed(page);

        var answered = await (await Client(actor).GetAsync($"api/mselpages/{page.Id}", Ct)).Content.ReadFromJsonAsync<ViewModels.MselPage>(JsonOptions, Ct);
        var mselResponse = await Client(actor).GetAsync($"api/msels/{msel.Id}", Ct);

        Assert.Equal("Classification", answered.ArticleMarking);
        Assert.Equal("SECRET//NOFORN", answered.ArticleMarkingText);
        Assert.Equal("Deep Bite", answered.MselName);
        Assert.Equal(HttpStatusCode.Forbidden, mselResponse.StatusCode);
    }

    /// <summary>A contributors-only page is answered for every contributor, such as an Evaluator, and for the MSEL's creator.</summary>
    [Fact]
    public async Task Get_ForAContributorsOnlyPage_Is200ForAnEvaluatorAndTheCreator()
    {
        var creator = await Actor().SeedAsync();
        var msel = TestData.Msel(createdBy: creator.Id);
        await Seed(msel);
        var evaluator = await Actor().OnMsel(msel, MselRole.Evaluator).SeedAsync();
        var notes = TestData.MselPage(msel.Id, "planning notes");
        await Seed(notes);

        Assert.Equal(HttpStatusCode.OK, (await Client(evaluator).GetAsync($"api/mselpages/{notes.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Client(creator).GetAsync($"api/mselpages/{notes.Id}", Ct)).StatusCode);
    }

    /// <summary>Get for an all can view page is answered with a 403 for a view MSELs holder who is not on the MSEL.</summary>
    [Fact]
    public async Task Get_ForAnAllCanViewPage_Is403ForAViewMselsHolderWhoIsNotOnTheMsel()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewMsels).SeedAsync();
        var msel = await SeedMsel();
        var open = TestData.MselPage(msel.Id, "open", allCanView: true);
        var ordinary = TestData.MselPage(msel.Id, "ordinary");
        await Seed(open, ordinary);

        var refused = await Client(actor).GetAsync($"api/mselpages/{open.Id}", Ct);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

        var allowed = await Client(actor).GetAsync($"api/mselpages/{ordinary.Id}", Ct);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    /// <summary>Get for an id that is not there is answered with a 404 that names the MSEL.</summary>
    [Fact]
    public async Task Get_ForAnIdThatIsNotThere_Is404_ThatNamesTheMselRatherThanThePage()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewMsels).SeedAsync();

        var response = await Client(actor).GetAsync($"api/mselpages/{Guid.NewGuid()}", Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ApiErrorBody>(JsonOptions, Ct);
        Assert.Equal("Msel Entity not found", error.title);
    }

    // ---------------------------------------------------------------------------------------------
    // POST mselpages
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Create_ForAnOwnerOfTheMsel_Is201()
    {
        var msel = await SeedMsel();
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).PostAsJsonAsync(
            "api/mselpages", Body(msel.Id) with { name = "created" }, Ct);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<ViewModels.MselPage>(JsonOptions, Ct);
        Assert.Equal(msel.Id, created.MselId);
        Assert.EndsWith($"/api/mselpages/{created.Id}", response.Headers.Location.ToString());

        var stored = await ReadBack(rb => rb.MselPages.SingleAsync(x => x.Id == created.Id, Ct));
        Assert.Equal("created", stored.Name);
    }

    /// <summary>Create of an all can view page with edit MSELs is answered with a 403 with the row already saved.</summary>
    [Fact]
    public async Task Create_OfAnAllCanViewPage_WithEditMsels_Is403_WithTheRowAlreadySaved()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();
        var msel = await SeedMsel();

        var response = await Client(actor).PostAsJsonAsync(
            "api/mselpages", Body(msel.Id) with { name = "open", allCanView = true }, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var stored = Assert.Single(await ReadBack(rb => rb.MselPages.ToListAsync(Ct)));
        Assert.Equal("open", stored.Name);
        Assert.True(stored.AllCanView);
    }

    [Fact]
    public async Task Create_ForAMselThatIsNotThere_Is404()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Client(actor).PostAsJsonAsync(
            "api/mselpages", Body(Guid.NewGuid()), Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ---------------------------------------------------------------------------------------------
    // PUT mselpages/{id}
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Update_ForAnOwnerOfTheMsel_Is200()
    {
        var msel = await SeedMsel();
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();
        var page = TestData.MselPage(msel.Id, "before");
        await Seed(page);

        var response = await Client(actor).PutAsJsonAsync(
            $"api/mselpages/{page.Id}",
            Body(msel.Id) with { id = page.Id, name = "after", includeInPlaybook = true },
            Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var stored = await ReadBack(rb => rb.MselPages.SingleAsync(x => x.Id == page.Id, Ct));
        Assert.Equal("after", stored.Name);
        Assert.True(stored.IncludeInPlaybook);
    }

    [Fact]
    public async Task Update_ForAnIdThatIsNotThere_Is404()
    {
        var msel = await SeedMsel();
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();
        var id = Guid.NewGuid();

        var response = await Client(actor).PutAsJsonAsync(
            $"api/mselpages/{id}", Body(msel.Id) with { id = id }, Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    /// <summary>
    /// The decision is made on the stored MSEL, so owning the MSEL named in the body buys nothing.
    /// </summary>
    [Fact]
    public async Task Update_AsTheOwnerOfAnotherMsel_NamingItInTheBody_Is403AndLeavesTheRowAlone()
    {
        var mine = await SeedMsel();
        var actor = await Actor().OnMsel(mine, MselRole.Owner).SeedAsync();
        var theirs = await SeedMsel();
        var page = TestData.MselPage(theirs.Id);
        await Seed(page);

        var response = await Client(actor).PutAsJsonAsync(
            $"api/mselpages/{page.Id}",
            Body(mine.Id) with { id = page.Id, name = "stolen" },
            Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var stored = await ReadBack(db => db.MselPages.SingleAsync(x => x.Id == page.Id, Ct));
        Assert.Equal(theirs.Id, stored.MselId);
        Assert.Equal(page.Name, stored.Name);
    }

    /// <summary>
    /// An owner's edit that names another MSEL changes the row and leaves it in its MSEL.
    /// </summary>
    [Fact]
    public async Task Update_AsAnOwner_NamingAnotherMselInTheBody_KeepsTheRowInItsMsel()
    {
        var msel = await SeedMsel();
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();
        var other = await SeedMsel();
        var page = TestData.MselPage(msel.Id);
        await Seed(page);

        var response = await Client(actor).PutAsJsonAsync(
            $"api/mselpages/{page.Id}",
            Body(other.Id) with { id = page.Id, name = "renamed" },
            Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var stored = await ReadBack(db => db.MselPages.SingleAsync(x => x.Id == page.Id, Ct));
        Assert.Equal(msel.Id, stored.MselId);
        Assert.Equal("renamed", stored.Name);
    }

    // ---------------------------------------------------------------------------------------------
    // DELETE mselpages/{id}
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Delete_ForAnOwnerOfTheMsel_Is204()
    {
        var msel = await SeedMsel();
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();
        var page = TestData.MselPage(msel.Id);
        await Seed(page);

        var response = await Client(actor).DeleteAsync($"api/mselpages/{page.Id}", Ct);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(await ReadBack(rb => rb.MselPages.ToListAsync(Ct)));
    }

    [Fact]
    public async Task Delete_ForAnIdThatIsNotThere_Is404()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Client(actor).DeleteAsync($"api/mselpages/{Guid.NewGuid()}", Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ---------------------------------------------------------------------------------------------
    // CreateMsels: the reads of a template MSEL
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task GetByMsel_of_a_template_with_CreateMsels_returns_its_pages()
    {
        var msel = await SeedMsel(isTemplate: true);
        var page = TestData.MselPage(msel.Id);
        await Seed(page);
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();

        var response = await Client(actor).GetAsync($"api/msels/{msel.Id}/mselpages", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var list = await response.Content.ReadFromJsonAsync<List<ViewModels.MselPage>>(JsonOptions, Ct);
        Assert.Equal(page.Id, Assert.Single(list).Id);
    }

    [Fact]
    public async Task GetByMsel_of_a_template_is_forbidden_for_a_caller_holding_only_EditMsels()
    {
        var msel = await SeedMsel(isTemplate: true);
        await Seed(TestData.MselPage(msel.Id));
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Client(actor).GetAsync($"api/msels/{msel.Id}/mselpages", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task GetByMsel_of_a_msel_that_is_not_a_template_is_forbidden_for_a_caller_holding_only_CreateMsels()
    {
        var msel = await SeedMsel();
        await Seed(TestData.MselPage(msel.Id));
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();

        var response = await Client(actor).GetAsync($"api/msels/{msel.Id}/mselpages", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Get_of_a_template_page_with_CreateMsels_returns_it()
    {
        var msel = await SeedMsel(isTemplate: true);
        var page = TestData.MselPage(msel.Id);
        await Seed(page);
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();

        var response = await Client(actor).GetAsync($"api/mselpages/{page.Id}", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(page.Id, (await response.Content.ReadFromJsonAsync<ViewModels.MselPage>(JsonOptions, Ct)).Id);
    }

    [Fact]
    public async Task Get_of_a_template_page_is_forbidden_for_a_caller_holding_only_EditMsels()
    {
        var msel = await SeedMsel(isTemplate: true);
        var page = TestData.MselPage(msel.Id);
        await Seed(page);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Client(actor).GetAsync($"api/mselpages/{page.Id}", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Get_of_a_page_on_a_msel_that_is_not_a_template_is_forbidden_for_a_caller_holding_only_CreateMsels()
    {
        var msel = await SeedMsel();
        var page = TestData.MselPage(msel.Id);
        await Seed(page);
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();

        var response = await Client(actor).GetAsync($"api/mselpages/{page.Id}", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private async Task<MselEntity> SeedMsel(bool isTemplate = false)
    {
        var msel = TestData.Msel(isTemplate: isTemplate);
        await Seed(msel);

        return msel;
    }

    /// <remarks>
    /// <c>ViewModels.MselPage</c> does not derive from <c>Base</c> and <c>MselPageEntity</c> has no audit
    /// columns, so nothing records who wrote a MSEL's briefing pages or when.
    /// </remarks>
    private static MselPageBody Body(Guid mselId) =>
        new() { mselId = mselId, name = "seeded", content = "<p>seeded</p>" };

    private record MselPageBody
    {
        public Guid id { get; init; }
        public Guid mselId { get; init; }
        public string name { get; init; }
        public string content { get; init; }
        public bool allCanView { get; init; }
        public bool includeInPlaybook { get; init; }
    }

    /// <remarks>
    /// The shape <c>JsonExceptionFilter</c> answers with - <c>ViewModels.ApiError</c>, read here as a
    /// record so a test can assert which entity a 404 names.
    /// </remarks>
    private record ApiErrorBody
    {
        public int status { get; init; }
        public string title { get; init; }
        public string detail { get; init; }
    }
}
