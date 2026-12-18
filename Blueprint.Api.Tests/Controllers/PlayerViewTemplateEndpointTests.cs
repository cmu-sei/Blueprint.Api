// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Tests.Support;
using Blueprint.Api.ViewModels;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

using P = Player.Api.Client;
using SystemPermission = Blueprint.Api.Data.Enumerations.SystemPermission;

namespace Blueprint.Api.Tests.Controllers;

/// <summary>
/// <c>PlayerViewTemplateService</c> - a MSEL's Player view template, which a push clones instead of building a view
/// from the MSEL's own applications and files. Covers the template and team role lists, the template's contents
/// (<c>GET msels/{id}/player/template</c>, open to whoever reads the MSEL's Player applications), Store in Blueprint
/// (<c>POST msels/{id}/player/store</c>, open to <c>EditMsels</c> and the MSEL's <c>Owner</c> and <c>Editor</c>, and
/// refused while the MSEL is pushed), and the template's checks on MSEL create, update and JSON import.
/// </summary>
/// <remarks>
/// Player is <see cref="BlueprintAppFactory.PlayerApi"/>, the client called with the caller's own token. 401 and 403
/// for these routes live in <see cref="RouteAuthorizationTests"/>.
/// </remarks>
public class PlayerViewTemplateEndpointTests(DatabaseFixture fixture, BlueprintAppFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<BlueprintAppFactory>
{
    // ---------------------------------------------------------------------------------------------
    // GET player/viewtemplates, GET player/teamroles
    // ---------------------------------------------------------------------------------------------

    /// <summary>Only the views Player marks as templates are listed, by name.</summary>
    [Fact]
    public async Task Templates_AnswersTheViewsMarkedAsTemplates_ByName()
    {
        Factory.PlayerApi.GetViewsAsync(Arg.Any<CancellationToken>()).Returns(
        [
            View("zulu", isTemplate: true),
            View("a running exercise", isTemplate: false),
            View("Alpha", isTemplate: true),
        ]);

        var templates = await ReadAsync<List<PlayerViewTemplate>>(await RootClient.GetAsync("api/player/viewtemplates", Ct), JsonOptions);

        Assert.Equal(["Alpha", "zulu"], templates.Select(t => t.Name));
        await Factory.PlayerApi.DidNotReceive().GetMyViewsAsync(Arg.Any<CancellationToken>());
    }

    /// <summary>A caller Player will not show every view gets the templates among the views they belong to.</summary>
    [Fact]
    public async Task Templates_WhenPlayerRefusesTheCallerEveryView_ListsTheTemplatesOfTheirOwnViews()
    {
        var actor = await Actor().SeedAsync();
        Factory.PlayerApi.GetViewsAsync(Arg.Any<CancellationToken>()).Throws(Answering(HttpStatusCode.Forbidden));
        Factory.PlayerApi.GetMyViewsAsync(Arg.Any<CancellationToken>()).Returns(
            [View("Mine", isTemplate: true), View("Running", isTemplate: false)]);

        var templates = await ReadAsync<List<PlayerViewTemplate>>(await Client(actor).GetAsync("api/player/viewtemplates", Ct), JsonOptions);

        Assert.Equal("Mine", Assert.Single(templates).Name);
    }

    [Fact]
    public async Task TeamRoles_AnswersPlayersTeamRolesByName()
    {
        Factory.PlayerApi.GetTeamRolesAsync(Arg.Any<CancellationToken>()).Returns(
        [
            new P.TeamRole { Id = Guid.NewGuid(), Name = "View Admin" },
            new P.TeamRole { Id = Guid.NewGuid(), Name = "Member" },
            new P.TeamRole { Id = Guid.NewGuid(), Name = "Observer" },
        ]);

        var roles = await ReadAsync<List<PlayerTeamRole>>(await RootClient.GetAsync("api/player/teamroles", Ct), JsonOptions);

        Assert.Equal(["Member", "Observer", "View Admin"], roles.Select(r => r.Name));
    }

    // ---------------------------------------------------------------------------------------------
    // GET msels/{id}/player/template
    // ---------------------------------------------------------------------------------------------

    /// <summary>A MSEL that links no template answers 204, and Player is not asked.</summary>
    [Fact]
    public async Task Contents_ForAMselWithNoTemplate_Is204()
    {
        var msel = await SeedMsel();

        var response = await RootClient.GetAsync(ContentsRoute(msel), Ct);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(Factory.PlayerApi.ReceivedCalls());
    }

    /// <summary>
    /// The contents carry the template's teams, matched to the MSEL's by name; its applications, filled in from their
    /// Player application templates, with each team's display order; and its files. Members and bytes are not read.
    /// </summary>
    [Fact]
    public async Task Contents_AnswersTheTemplatesTeamsApplicationsAndFiles()
    {
        var template = ArrangeTemplate();
        var msel = await SeedMsel(template.View.Id);
        var red = TestData.Team(msel.Id);
        red.Name = " red team ";
        await Seed(red);

        var contents = await ReadAsync<PlayerViewTemplateContents>(await RootClient.GetAsync(ContentsRoute(msel), Ct), JsonOptions);

        Assert.Equal(template.View.Id, contents.TemplateId);
        Assert.Equal("Exercise Template", contents.TemplateName);
        Assert.Equal(
            [("Blue Team", null, (Guid?)null), ("Red Team", "Observer", red.Id)],
            contents.Teams.Select(t => (t.Name, t.RoleName, t.MselTeamId)));
        Assert.Equal(["Briefing", "Mail"], contents.Applications.Select(a => a.Name));
        var mail = contents.Applications.Single(a => a.Name == "Mail");
        Assert.Equal("https://mail.example/{viewId}", mail.Url);
        Assert.Equal("mail.png", mail.Icon);
        Assert.Equal([("Blue Team", 0), ("Red Team", 1)], mail.Teams.Select(t => (t.TeamName, t.DisplayOrder)));
        var file = Assert.Single(contents.Files);
        Assert.Equal((template.FileId, "briefing.pdf"), (file.Id, file.Name));
        Assert.Equal(new[] { template.Blue.Id, template.Red.Id }.Order(), file.TeamIds.Order());
        await Factory.PlayerApi.DidNotReceive().DownloadAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await Factory.PlayerApi.DidNotReceive().GetTeamUsersAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Contents_ForAViewerOfTheMsel_AnswersTheContents()
    {
        var template = ArrangeTemplate();
        var msel = await SeedMsel(template.View.Id);
        var actor = await Actor().OnMsel(msel, MselRole.Viewer).SeedAsync();

        var response = await Client(actor).GetAsync(ContentsRoute(msel), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Contents_WithViewMsels_AnswersTheContents()
    {
        var template = ArrangeTemplate();
        var msel = await SeedMsel(template.View.Id);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewMsels).SeedAsync();

        var response = await Client(actor).GetAsync(ContentsRoute(msel), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>A viewer of another MSEL is refused, and Player is not asked.</summary>
    [Fact]
    public async Task Contents_ForAViewerOfAnotherMsel_Is403()
    {
        var template = ArrangeTemplate();
        var msel = await SeedMsel(template.View.Id);
        var actor = await Actor().OnNewMsel(MselRole.Viewer).SeedAsync();

        var response = await Client(actor).GetAsync(ContentsRoute(msel), Ct);

        await AssertJsonError<ApiError>(HttpStatusCode.Forbidden, response);
        Assert.Empty(Factory.PlayerApi.ReceivedCalls());
    }

    /// <summary>A template Player stopped showing the caller is a 403 with the template's id.</summary>
    [Fact]
    public async Task Contents_WhenPlayerNoLongerShowsTheTemplate_Is403()
    {
        var templateId = Guid.NewGuid();
        Factory.PlayerApi.GetViewAsync(templateId, Arg.Any<CancellationToken>()).Throws(Answering(HttpStatusCode.NotFound));
        var msel = await SeedMsel(templateId);

        var response = await RootClient.GetAsync(ContentsRoute(msel), Ct);

        Assert.Equal(
            $"Player view template {templateId} does not exist or you cannot view it in Player.",
            (await AssertJsonError<ApiError>(HttpStatusCode.Forbidden, response)).Title);
    }

    /// <summary>A view unmarked as a template since it was linked is a 409 that says so.</summary>
    [Fact]
    public async Task Contents_WhenTheViewIsNoLongerATemplate_Is409()
    {
        var template = ArrangeTemplate(isTemplate: false);
        var msel = await SeedMsel(template.View.Id);

        var response = await RootClient.GetAsync(ContentsRoute(msel), Ct);

        Assert.Contains("is no longer a template",
            (await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response)).Title);
    }

    // ---------------------------------------------------------------------------------------------
    // POST msels/{id}/player/store
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// The template's teams become the MSEL teams of the same names, ignoring case and spaces, with their Player
    /// roles; a team the MSEL lacks is added; a MSEL team the template lacks is kept.
    /// </summary>
    [Fact]
    public async Task Store_MatchesTeamsByName_AddsTheMissingOnes_AndKeepsTheRest()
    {
        var template = ArrangeTemplate();
        var msel = await SeedMsel(template.View.Id);
        var red = TestData.Team(msel.Id);
        red.Name = "red team ";
        var green = TestData.Team(msel.Id);
        green.Name = "Green Team";
        await Seed(red, green);

        await Store(RootClient, msel);

        var teams = await ReadBack(db => db.Teams.Where(t => t.MselId == msel.Id).OrderBy(t => t.Name).ToListAsync(Ct));
        Assert.Equal(
            [("Blue Team", null), ("Green Team", null), ("red team ", "Observer")],
            teams.Select(t => (t.Name, t.PlayerTeamRoleName)));
        Assert.Equal(red.Id, teams.Single(t => t.Name == "red team ").Id);
        Assert.Equal("Blue Team", teams.Single(t => t.Name == "Blue Team").ShortName);
    }

    /// <summary>
    /// The template's members join the matching teams with their membership roles; a member Blueprint does not know
    /// is created under their Player name, and one already on the team keeps the row and takes the role.
    /// </summary>
    [Fact]
    public async Task Store_AddsTheTemplatesMembers_CreatingTheUsersBlueprintLacks()
    {
        var template = ArrangeTemplate();
        var msel = await SeedMsel(template.View.Id);
        var known = TestData.User(name: "Known Player");
        known.Id = template.KnownMemberId;
        var blue = TestData.Team(msel.Id);
        blue.Name = "Blue Team";
        await Seed(known, blue, TestData.TeamUser(known.Id, blue.Id));

        await Store(RootClient, msel);

        var created = await ReadBack(db => db.Users.SingleAsync(u => u.Id == template.NewMemberId, Ct));
        Assert.Equal("Pat Player", created.Name);
        var teamUsers = await ReadBack(db => db.TeamUsers
            .Where(tu => tu.Team.MselId == msel.Id)
            .Select(tu => new { tu.UserId, TeamName = tu.Team.Name, tu.PlayerTeamRoleName })
            .ToListAsync(Ct));
        Assert.Equal(
            [("Blue Team", template.KnownMemberId, "View Admin"), ("Red Team", template.NewMemberId, null)],
            teamUsers.Select(tu => (tu.TeamName, tu.UserId, tu.PlayerTeamRoleName)).Order());
    }

    /// <summary>
    /// The MSEL's Player applications and files are replaced by the template's: each application with its teams and
    /// display orders, and each file with its bytes, its teams and the template file's id, so a url naming it still
    /// finds it.
    /// </summary>
    [Fact]
    public async Task Store_ReplacesTheMselsApplicationsAndFiles()
    {
        var template = ArrangeTemplate();
        var msel = await SeedMsel(template.View.Id);
        var team = TestData.Team(msel.Id);
        var old = TestData.PlayerApplication(msel.Id, "Old");
        var oldFile = File(msel.Id, team.Id, "old.txt");
        await Seed(team, old, oldFile);

        await Store(RootClient, msel);

        var applications = await ReadBack(db => db.PlayerApplications
            .Where(a => a.MselId == msel.Id)
            .Include(a => a.PlayerApplicationTeams).ThenInclude(t => t.Team)
            .OrderBy(a => a.Name)
            .ToListAsync(Ct));
        Assert.Equal(["Briefing", "Mail"], applications.Select(a => a.Name));
        Assert.Equal($"https://player.example/file?id={template.FileId}&name=briefing.pdf", applications[0].Url);
        Assert.Equal(("Red Team", 0), applications[0].PlayerApplicationTeams.Select(t => (t.Team.Name, t.DisplayOrder)).Single());
        Assert.Equal(("https://mail.example/{viewId}", "mail.png", true, false),
            (applications[1].Url, applications[1].Icon, applications[1].Embeddable, applications[1].LoadInBackground));
        Assert.Equal([("Blue Team", 0), ("Red Team", 1)],
            applications[1].PlayerApplicationTeams.Select(t => (t.Team.Name, t.DisplayOrder)).Order());

        var file = await ReadBack(db => db.PlayerFiles
            .Include(f => f.PlayerFileTeams).ThenInclude(t => t.Team)
            .SingleAsync(f => f.MselId == msel.Id, Ct));
        Assert.Equal((template.FileId, "briefing.pdf", "application/pdf", 5L), (file.Id, file.Name, file.ContentType, file.Size));
        Assert.Equal("%PDF-"u8.ToArray(), file.Data);
        Assert.Equal(["Blue Team", "Red Team"], file.PlayerFileTeams.Select(t => t.Team.Name).Order());
        Assert.False(await ReadBack(db => db.PlayerApplications.AnyAsync(a => a.Id == old.Id, Ct)));
    }

    /// <summary>
    /// A template file another MSEL already stored under its id is stored under a new one, and the template's
    /// application urls naming it are rewritten to match.
    /// </summary>
    [Fact]
    public async Task Store_OfAFileAnotherMselHolds_GivesItANewIdAndRewritesTheUrls()
    {
        var template = ArrangeTemplate();
        var other = await SeedMsel();
        var otherTeam = TestData.Team(other.Id);
        var taken = File(other.Id, otherTeam.Id, "briefing.pdf");
        taken.Id = template.FileId;
        await Seed(otherTeam, taken);
        var msel = await SeedMsel(template.View.Id);

        await Store(RootClient, msel);

        var file = await ReadBack(db => db.PlayerFiles.SingleAsync(f => f.MselId == msel.Id, Ct));
        Assert.NotEqual(template.FileId, file.Id);
        var briefing = await ReadBack(db => db.PlayerApplications.SingleAsync(a => a.MselId == msel.Id && a.Name == "Briefing", Ct));
        Assert.Equal($"https://player.example/file?id={file.Id}&name=briefing.pdf", briefing.Url);
        Assert.True(await ReadBack(db => db.PlayerFiles.AnyAsync(f => f.Id == template.FileId && f.MselId == other.Id, Ct)));
    }

    /// <summary>The template is unlinked and the stored view recorded, and the answer is the MSEL as it now is.</summary>
    [Fact]
    public async Task Store_UnlinksTheTemplate_AndRecordsWhereTheViewCameFrom()
    {
        var template = ArrangeTemplate();
        var msel = await SeedMsel(template.View.Id);

        var answered = await Store(RootClient, msel);

        Assert.Null(answered.PlayerViewTemplateId);
        Assert.Null(answered.PlayerViewTemplateName);
        Assert.Equal("Exercise Template", answered.PlayerViewStoredFromName);
        Assert.Equal(Root.Id, answered.PlayerViewStoredBy);
        Assert.NotNull(answered.PlayerViewStoredDate);
        var stored = await ReadBack(db => db.Msels.SingleAsync(m => m.Id == msel.Id, Ct));
        Assert.Null(stored.PlayerViewTemplateId);
        Assert.Equal("Exercise Template", stored.PlayerViewStoredFromName);
    }

    [Fact]
    public async Task Store_ForAMselThatLinksNoTemplate_Is409()
    {
        var msel = await SeedMsel();

        var response = await RootClient.PostAsync(StoreRoute(msel), null, Ct);

        Assert.Equal("The MSEL links no Player view template to store. Select one first.",
            (await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response)).Title);
    }

    /// <summary>A pushed MSEL cannot take the template's contents, and Player is not asked.</summary>
    [Fact]
    public async Task Store_WhileTheMselIsPushed_Is409AndAsksPlayerNothing()
    {
        var template = ArrangeTemplate();
        var msel = await SeedMsel(template.View.Id, m => m.PlayerViewId = Guid.NewGuid());
        Factory.PlayerApi.ClearReceivedCalls();

        var response = await RootClient.PostAsync(StoreRoute(msel), null, Ct);

        Assert.Contains("Remove Integrations first",
            (await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response)).Title);
        Assert.Empty(Factory.PlayerApi.ReceivedCalls());
    }

    /// <summary>A template application with a url a push could not send is refused, and nothing is stored.</summary>
    [Fact]
    public async Task Store_OfAnApplicationWithAUrlBlueprintRefuses_Is409AndStoresNothing()
    {
        var template = ArrangeTemplate(mailUrl: "javascript:alert(1)");
        var msel = await SeedMsel(template.View.Id);
        var old = TestData.PlayerApplication(msel.Id, "Old");
        await Seed(old);

        var response = await RootClient.PostAsync(StoreRoute(msel), null, Ct);

        Assert.StartsWith("The template's application Mail cannot be stored.",
            (await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response)).Title);
        Assert.True(await ReadBack(db => db.PlayerApplications.AnyAsync(a => a.Id == old.Id, Ct)));
        Assert.Equal(template.View.Id, (await ReadBack(db => db.Msels.SingleAsync(m => m.Id == msel.Id, Ct))).PlayerViewTemplateId);
    }

    /// <summary>A template file larger than a MSEL stores is refused before anything is stored.</summary>
    [Fact]
    public async Task Store_OfAFileOverTheLimit_Is409AndStoresNothing()
    {
        var template = ArrangeTemplate(fileBytes: new byte[Blueprint.Api.Services.PlayerFileService.MaxFileBytes + 1]);
        var msel = await SeedMsel(template.View.Id);

        var response = await RootClient.PostAsync(StoreRoute(msel), null, Ct);

        Assert.Equal("The template's file briefing.pdf is larger than 25 MB, more than a MSEL can store.",
            (await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response)).Title);
        Assert.Empty(await ReadBack(db => db.Teams.Where(t => t.MselId == msel.Id).ToListAsync(Ct)));
    }

    /// <summary>Part of the template Player will not show the caller makes the store a 403, not a partial copy.</summary>
    [Fact]
    public async Task Store_WhenPlayerRefusesPartOfTheTemplate_Is403AndStoresNothing()
    {
        var template = ArrangeTemplate();
        Factory.PlayerApi.GetTeamUsersAsync(template.Red.Id, Arg.Any<CancellationToken>()).Throws(Answering(HttpStatusCode.Forbidden));
        var msel = await SeedMsel(template.View.Id);

        var response = await RootClient.PostAsync(StoreRoute(msel), null, Ct);

        Assert.Equal("Player does not let you read all of view template Exercise Template.",
            (await AssertJsonError<ApiError>(HttpStatusCode.Forbidden, response)).Title);
        Assert.Empty(await ReadBack(db => db.Teams.Where(t => t.MselId == msel.Id).ToListAsync(Ct)));
    }

    [Theory]
    [InlineData(MselRole.Owner)]
    [InlineData(MselRole.Editor)]
    public async Task Store_ForAnOwnerOrEditorOfTheMsel_Stores(MselRole role)
    {
        var template = ArrangeTemplate();
        var msel = await SeedMsel(template.View.Id);
        var actor = await Actor().OnMsel(msel, role).SeedAsync();

        var answered = await Store(Client(actor), msel);

        Assert.Equal("Exercise Template", answered.PlayerViewStoredFromName);
    }

    [Fact]
    public async Task Store_WithEditMsels_Stores()
    {
        var template = ArrangeTemplate();
        var msel = await SeedMsel(template.View.Id);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var answered = await Store(Client(actor), msel);

        Assert.Equal("Exercise Template", answered.PlayerViewStoredFromName);
    }

    [Theory]
    [InlineData(MselRole.Approver)]
    [InlineData(MselRole.MoveEditor)]
    [InlineData(MselRole.Viewer)]
    public async Task Store_ForAContributorWhoIsNotAnOwnerOrEditor_Is403(MselRole role)
    {
        var template = ArrangeTemplate();
        var msel = await SeedMsel(template.View.Id);
        var actor = await Actor().OnMsel(msel, role).SeedAsync();

        var response = await Client(actor).PostAsync(StoreRoute(msel), null, Ct);

        await AssertJsonError<ApiError>(HttpStatusCode.Forbidden, response);
        Assert.Empty(Factory.PlayerApi.ReceivedCalls());
    }

    [Fact]
    public async Task Store_ForAnOwnerOfAnotherMsel_Is403()
    {
        var template = ArrangeTemplate();
        var msel = await SeedMsel(template.View.Id);
        var actor = await Actor().OnNewMsel(MselRole.Owner).SeedAsync();

        var response = await Client(actor).PostAsync(StoreRoute(msel), null, Ct);

        await AssertJsonError<ApiError>(HttpStatusCode.Forbidden, response);
    }

    // ---------------------------------------------------------------------------------------------
    // the template on MSEL create, update and JSON import
    // ---------------------------------------------------------------------------------------------

    /// <summary>A template the caller can see in Player is stored with the new MSEL, with its name.</summary>
    [Fact]
    public async Task Create_WithATemplateTheCallerCanSee_StoresItAndItsName()
    {
        var template = ArrangeTemplate();
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();

        var response = await Client(actor).PostAsJsonAsync(
            "api/msels", new Msel { Name = "Hurricane response", UsePlayer = true, PlayerViewTemplateId = template.View.Id }, JsonOptions, Ct);

        var created = await ReadAsync<Msel>(response, JsonOptions);
        var stored = await ReadBack(db => db.Msels.SingleAsync(m => m.Id == created.Id, Ct));
        Assert.Equal((template.View.Id, "Exercise Template"), (stored.PlayerViewTemplateId, stored.PlayerViewTemplateName));
    }

    [Fact]
    public async Task Update_ToAViewThatIsNotATemplate_Is409AndKeepsTheOldOne()
    {
        var template = ArrangeTemplate();
        var running = ArrangeTemplate(isTemplate: false);
        var msel = await SeedMsel(template.View.Id);

        var response = await RootClient.PutAsJsonAsync($"api/msels/{msel.Id}", Edit(msel, running.View.Id), JsonOptions, Ct);

        Assert.Equal("Player view Exercise Template is not a template. Mark it as one in Player first.",
            (await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response)).Title);
        Assert.Equal(template.View.Id, (await ReadBack(db => db.Msels.SingleAsync(m => m.Id == msel.Id, Ct))).PlayerViewTemplateId);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task Update_ToATemplatePlayerWillNotShowTheCaller_Is403(HttpStatusCode playerAnswer)
    {
        var templateId = Guid.NewGuid();
        Factory.PlayerApi.GetViewAsync(templateId, Arg.Any<CancellationToken>()).Throws(Answering(playerAnswer));
        var msel = await SeedMsel();

        var response = await RootClient.PutAsJsonAsync($"api/msels/{msel.Id}", Edit(msel, templateId), JsonOptions, Ct);

        Assert.Equal($"Player view template {templateId} does not exist or you cannot view it in Player.",
            (await AssertJsonError<ApiError>(HttpStatusCode.Forbidden, response)).Title);
    }

    /// <summary>An edit that keeps the linked template does not ask Player again.</summary>
    [Fact]
    public async Task Update_KeepingTheTemplate_AsksPlayerNothing()
    {
        var templateId = Guid.NewGuid();
        var msel = await SeedMsel(templateId);

        var response = await RootClient.PutAsJsonAsync($"api/msels/{msel.Id}", Edit(msel, templateId), JsonOptions, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(Factory.PlayerApi.ReceivedCalls());
        Assert.Equal("Exercise Template", (await ReadBack(db => db.Msels.SingleAsync(m => m.Id == msel.Id, Ct))).PlayerViewTemplateName);
    }

    [Fact]
    public async Task Update_ClearingTheTemplate_ClearsItsName()
    {
        var msel = await SeedMsel(Guid.NewGuid());

        var response = await RootClient.PutAsJsonAsync($"api/msels/{msel.Id}", Edit(msel, null), JsonOptions, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var stored = await ReadBack(db => db.Msels.SingleAsync(m => m.Id == msel.Id, Ct));
        Assert.Equal((null, null), (stored.PlayerViewTemplateId, stored.PlayerViewTemplateName));
    }

    /// <summary>A pushed MSEL's template is locked with its other integration settings.</summary>
    [Fact]
    public async Task Update_OfThePushedMselsTemplate_Is409()
    {
        var template = ArrangeTemplate();
        var msel = await SeedMsel(adjust: m => m.PlayerViewId = Guid.NewGuid());

        var response = await RootClient.PutAsJsonAsync($"api/msels/{msel.Id}", Edit(msel, template.View.Id), JsonOptions, Ct);

        await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response);
    }

    /// <summary>
    /// An imported MSEL's template the importer cannot see in Player is dropped with a change message, rather than
    /// failing the import.
    /// </summary>
    [Fact]
    public async Task Import_OfATemplateTheImporterCannotSee_DropsItAndSaysSo()
    {
        var templateId = Guid.NewGuid();
        Factory.PlayerApi.GetViewAsync(templateId, Arg.Any<CancellationToken>()).Throws(Answering(HttpStatusCode.NotFound));

        var result = await ImportFile(FileOf(m =>
        {
            m.PlayerViewTemplateId = templateId;
            m.PlayerViewTemplateName = "Their Template";
        }));

        var stored = await ReadBack(db => db.Msels.SingleAsync(m => m.Id == result.Msel.Id, Ct));
        Assert.Equal((null, null), (stored.PlayerViewTemplateId, stored.PlayerViewTemplateName));
        var change = Assert.Single(result.Changes, c => c.Field == "playerViewTemplateId");
        Assert.StartsWith("The Player view template \"Their Template\" is not in this Player", change.Message);
    }

    [Fact]
    public async Task Import_OfATemplateTheImporterCanSee_KeepsIt()
    {
        var template = ArrangeTemplate();

        var result = await ImportFile(FileOf(m => m.PlayerViewTemplateId = template.View.Id));

        var stored = await ReadBack(db => db.Msels.SingleAsync(m => m.Id == result.Msel.Id, Ct));
        Assert.Equal((template.View.Id, "Exercise Template"), (stored.PlayerViewTemplateId, stored.PlayerViewTemplateName));
        Assert.DoesNotContain(result.Changes, c => c.Field == "playerViewTemplateId");
    }

    // ---------------------------------------------------------------------------------------------
    // POST msels/{id}/player/store?templateId=
    // ---------------------------------------------------------------------------------------------

    /// <summary>A template named in the request is stored into a MSEL that links none, which still links none.</summary>
    [Fact]
    public async Task Store_OfANamedTemplate_StoresItIntoAMselThatLinksNone()
    {
        var template = ArrangeTemplate();
        var msel = await SeedMsel();

        var answered = await Store(RootClient, msel, template.View.Id);

        Assert.Null(answered.PlayerViewTemplateId);
        Assert.Equal("Exercise Template", answered.PlayerViewStoredFromName);
        Assert.Equal(["Briefing", "Mail"], await ReadBack(db => db.PlayerApplications
            .Where(a => a.MselId == msel.Id).OrderBy(a => a.Name).Select(a => a.Name).ToListAsync(Ct)));
    }

    /// <summary>A template named in the request is stored in place of the linked one, and the link is cleared.</summary>
    [Fact]
    public async Task Store_OfANamedTemplate_StoresItInsteadOfTheLinkedOne_AndUnlinks()
    {
        var template = ArrangeTemplate();
        var linkedId = Guid.NewGuid();
        var msel = await SeedMsel(linkedId);

        var answered = await Store(RootClient, msel, template.View.Id);

        Assert.Null(answered.PlayerViewTemplateId);
        Assert.Null((await ReadBack(db => db.Msels.SingleAsync(m => m.Id == msel.Id, Ct))).PlayerViewTemplateId);
        await Factory.PlayerApi.DidNotReceive().GetViewAsync(linkedId, Arg.Any<CancellationToken>());
        await Factory.PlayerApi.Received().GetViewAsync(template.View.Id, Arg.Any<CancellationToken>());
    }

    /// <summary>A named view that is not a template is refused, and the MSEL keeps its link and its view.</summary>
    [Fact]
    public async Task Store_OfANamedViewThatIsNotATemplate_Is409AndChangesNothing()
    {
        var running = ArrangeTemplate(isTemplate: false);
        var linkedId = Guid.NewGuid();
        var msel = await SeedMsel(linkedId);
        var old = TestData.PlayerApplication(msel.Id, "Old");
        await Seed(old);

        var response = await RootClient.PostAsync(StoreRoute(msel, running.View.Id), null, Ct);

        Assert.Contains("is no longer a template", (await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response)).Title);
        var stored = await ReadBack(db => db.Msels.SingleAsync(m => m.Id == msel.Id, Ct));
        Assert.Equal(linkedId, stored.PlayerViewTemplateId);
        Assert.True(await ReadBack(db => db.PlayerApplications.AnyAsync(a => a.Id == old.Id, Ct)));
    }

    // ---------------------------------------------------------------------------------------------
    // DELETE msels/{id}/player/store
    // ---------------------------------------------------------------------------------------------

    private sealed record StoredView(MselEntity Msel, TeamEntity Team, PlayerApplicationEntity Application, PlayerFileEntity File, UserEntity Member);

    /// <summary>A MSEL with a view stored from a template: a team with a member, an application on it and a file.</summary>
    private async Task<StoredView> SeedStoredView(Action<MselEntity> adjust = null)
    {
        var msel = await SeedMsel(adjust: m =>
        {
            m.PlayerViewStoredFromName = "Exercise Template";
            m.PlayerViewStoredDate = DateTime.UtcNow;
            m.PlayerViewStoredBy = Root.Id;
            adjust?.Invoke(m);
        });
        var team = TestData.Team(msel.Id);
        var member = TestData.User(name: "Stored Member");
        var application = TestData.PlayerApplication(msel.Id, "Mail");
        var file = File(msel.Id, team.Id, "briefing.txt");
        await Seed(team, member, TestData.TeamUser(member.Id, team.Id), application,
            TestData.PlayerApplicationTeam(application.Id, team.Id), file);
        return new StoredView(msel, team, application, file, member);
    }

    private async Task<(bool Applications, bool Files, bool Teams, bool TeamUsers, string StoredFrom)> WhatRemains(StoredView view) =>
        await ReadBack(async db => (
            await db.PlayerApplications.AnyAsync(a => a.MselId == view.Msel.Id, Ct),
            await db.PlayerFiles.AnyAsync(f => f.MselId == view.Msel.Id, Ct),
            await db.Teams.AnyAsync(t => t.MselId == view.Msel.Id, Ct),
            await db.TeamUsers.AnyAsync(tu => tu.TeamId == view.Team.Id, Ct),
            (await db.Msels.SingleAsync(m => m.Id == view.Msel.Id, Ct)).PlayerViewStoredFromName));

    /// <summary>
    /// With no flags, the applications and files go and the teams stay; the record of the stored view goes with
    /// them, and the answer is the MSEL as it now is.
    /// </summary>
    [Fact]
    public async Task DeleteStored_ByDefault_DeletesTheApplicationsAndFiles_AndKeepsTheTeams()
    {
        var view = await SeedStoredView();

        var response = await RootClient.DeleteAsync(DeleteStoredRoute(view.Msel), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var answered = await ReadAsync<Msel>(response, JsonOptions);
        Assert.Equal(view.Msel.Id, answered.Id);
        Assert.Null(answered.PlayerViewStoredFromName);
        Assert.Equal((false, false, true, true, (string)null), await WhatRemains(view));
        var stored = await ReadBack(db => db.Msels.SingleAsync(m => m.Id == view.Msel.Id, Ct));
        Assert.Equal((null, null), (stored.PlayerViewStoredDate, stored.PlayerViewStoredBy));
    }

    /// <summary>
    /// Each flag deletes only its own part. The record of the stored view stays unless both the applications and
    /// the files go, since what is left still came from it.
    /// </summary>
    [Theory]
    [InlineData(true, false, false, false, true, true, true, "Exercise Template")]
    [InlineData(false, true, false, true, false, true, true, "Exercise Template")]
    [InlineData(false, false, false, true, true, true, true, "Exercise Template")]
    [InlineData(true, true, true, false, false, false, false, null)]
    public async Task DeleteStored_DeletesOnlyWhatItIsAskedTo(
        bool applications, bool files, bool teams,
        bool applicationsLeft, bool filesLeft, bool teamsLeft, bool teamUsersLeft, string storedFromLeft)
    {
        var view = await SeedStoredView();

        var response = await RootClient.DeleteAsync(DeleteStoredRoute(view.Msel, applications, files, teams), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal((applicationsLeft, filesLeft, teamsLeft, teamUsersLeft, storedFromLeft), await WhatRemains(view));
    }

    /// <summary>The teams go with their members and their application placements; the users themselves stay.</summary>
    [Fact]
    public async Task DeleteStored_OfTheTeams_DeletesTheirMembersAndPlacements_ButNotTheUsers()
    {
        var view = await SeedStoredView();

        var response = await RootClient.DeleteAsync(DeleteStoredRoute(view.Msel, applications: false, files: false, teams: true), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(await ReadBack(db => db.Teams.AnyAsync(t => t.Id == view.Team.Id, Ct)));
        Assert.False(await ReadBack(db => db.TeamUsers.AnyAsync(tu => tu.TeamId == view.Team.Id, Ct)));
        Assert.False(await ReadBack(db => db.PlayerApplicationTeams.AnyAsync(t => t.TeamId == view.Team.Id, Ct)));
        Assert.False(await ReadBack(db => db.PlayerFileTeams.AnyAsync(t => t.TeamId == view.Team.Id, Ct)));
        Assert.True(await ReadBack(db => db.Users.AnyAsync(u => u.Id == view.Member.Id, Ct)));
        Assert.True(await ReadBack(db => db.PlayerApplications.AnyAsync(a => a.Id == view.Application.Id, Ct)));
    }

    /// <summary>An editor may delete the stored applications and files, but not the MSEL's teams.</summary>
    [Fact]
    public async Task DeleteStored_ByAnEditor_DeletesTheApplicationsAndFiles()
    {
        var view = await SeedStoredView();
        var actor = await Actor().OnMsel(view.Msel, MselRole.Editor).SeedAsync();

        var response = await Client(actor).DeleteAsync(DeleteStoredRoute(view.Msel), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal((false, false, true, true, (string)null), await WhatRemains(view));
    }

    [Fact]
    public async Task DeleteStored_OfTheTeams_ByAnEditorWhoIsNotTheOwner_Is403AndDeletesNothing()
    {
        var view = await SeedStoredView();
        var actor = await Actor().OnMsel(view.Msel, MselRole.Editor).SeedAsync();

        var response = await Client(actor).DeleteAsync(DeleteStoredRoute(view.Msel, teams: true), Ct);

        Assert.Equal("Only the MSEL's owner, or a user who can edit all MSELs, can delete its teams.",
            (await AssertJsonError<ApiError>(HttpStatusCode.Forbidden, response)).Title);
        Assert.Equal((true, true, true, true, "Exercise Template"), await WhatRemains(view));
    }

    [Fact]
    public async Task DeleteStored_OfTheTeams_ByTheOwner_DeletesThem()
    {
        var view = await SeedStoredView();
        var actor = await Actor().OnMsel(view.Msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).DeleteAsync(DeleteStoredRoute(view.Msel, teams: true), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False((await WhatRemains(view)).Teams);
    }

    [Fact]
    public async Task DeleteStored_OfTheTeams_WithEditMsels_DeletesThem()
    {
        var view = await SeedStoredView();
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Client(actor).DeleteAsync(DeleteStoredRoute(view.Msel, teams: true), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False((await WhatRemains(view)).Teams);
    }

    [Theory]
    [InlineData(MselRole.Approver)]
    [InlineData(MselRole.Viewer)]
    public async Task DeleteStored_ByAContributorWhoIsNotAnOwnerOrEditor_Is403(MselRole role)
    {
        var view = await SeedStoredView();
        var actor = await Actor().OnMsel(view.Msel, role).SeedAsync();

        var response = await Client(actor).DeleteAsync(DeleteStoredRoute(view.Msel), Ct);

        await AssertJsonError<ApiError>(HttpStatusCode.Forbidden, response);
        Assert.Equal((true, true, true, true, "Exercise Template"), await WhatRemains(view));
    }

    /// <summary>A pushed MSEL's stored view is what was pushed, so it cannot be deleted until the integrations go.</summary>
    [Fact]
    public async Task DeleteStored_WhileTheMselIsPushed_Is409AndDeletesNothing()
    {
        var view = await SeedStoredView(m => m.PlayerViewId = Guid.NewGuid());

        var response = await RootClient.DeleteAsync(DeleteStoredRoute(view.Msel, teams: true), Ct);

        Assert.Contains("Remove Integrations first", (await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response)).Title);
        Assert.Equal((true, true, true, true, "Exercise Template"), await WhatRemains(view));
    }

    // ---------------------------------------------------------------------------------------------

    private sealed record Arranged(P.View View, P.Team Red, P.Team Blue, Guid FileId, Guid NewMemberId, Guid KnownMemberId);

    /// <summary>
    /// A template with a Red Team (role Observer, with Pat Player) and a Blue Team (no role, with a known member as
    /// View Admin); a Mail application on both teams, its name, url and icon from a Player application template; a
    /// Briefing application on Red naming the template's one file, which both teams have.
    /// </summary>
    private Arranged ArrangeTemplate(bool isTemplate = true, string mailUrl = "https://mail.example/{viewId}", byte[] fileBytes = null)
    {
        var view = View("Exercise Template", isTemplate);
        var red = new P.Team { Id = Guid.NewGuid(), Name = "Red Team", ViewId = view.Id, RoleName = "Observer" };
        var blue = new P.Team { Id = Guid.NewGuid(), Name = "Blue Team", ViewId = view.Id };
        var fileId = Guid.NewGuid();
        var newMember = Guid.NewGuid();
        var knownMember = Guid.NewGuid();
        var mailTemplate = new P.ApplicationTemplate
        {
            Id = Guid.NewGuid(), Name = "Mail", Url = new Uri(mailUrl, UriKind.RelativeOrAbsolute), Icon = "mail.png",
            Embeddable = true, LoadInBackground = false,
        };
        var mail = new P.Application { Id = Guid.NewGuid(), ViewId = view.Id, ApplicationTemplateId = mailTemplate.Id };
        var briefing = new P.Application
        {
            Id = Guid.NewGuid(), ViewId = view.Id, Name = "Briefing",
            Url = new Uri($"https://player.example/file?id={fileId}&name=briefing.pdf"), Embeddable = true, LoadInBackground = true,
        };
        var file = new P.FileModel { Id = fileId, Name = "briefing.pdf", ViewId = view.Id, TeamIds = [red.Id, blue.Id] };

        Factory.PlayerApi.GetViewAsync(view.Id, Arg.Any<CancellationToken>()).Returns(view);
        Factory.PlayerApi.GetViewTeamsAsync(view.Id, Arg.Any<CancellationToken>()).Returns([red, blue]);
        Factory.PlayerApi.GetViewApplicationsAsync(view.Id, Arg.Any<CancellationToken>()).Returns([mail, briefing]);
        Factory.PlayerApi.GetApplicationTemplatesAsync(Arg.Any<CancellationToken>()).Returns([mailTemplate]);
        Factory.PlayerApi.GetTeamApplicationInstancesAsync(red.Id, Arg.Any<CancellationToken>()).Returns(
        [
            new P.ApplicationInstance { Id = Guid.NewGuid(), ApplicationId = mail.Id, DisplayOrder = 1 },
            new P.ApplicationInstance { Id = Guid.NewGuid(), ApplicationId = briefing.Id, DisplayOrder = 0 },
        ]);
        Factory.PlayerApi.GetTeamApplicationInstancesAsync(blue.Id, Arg.Any<CancellationToken>()).Returns(
            [new P.ApplicationInstance { Id = Guid.NewGuid(), ApplicationId = mail.Id, DisplayOrder = 0 }]);
        Factory.PlayerApi.GetTeamFilesAsync(red.Id, Arg.Any<CancellationToken>()).Returns([file]);
        Factory.PlayerApi.GetTeamFilesAsync(blue.Id, Arg.Any<CancellationToken>()).Returns([file]);
        Factory.PlayerApi.GetTeamUsersAsync(red.Id, Arg.Any<CancellationToken>()).Returns([new P.User { Id = newMember, Name = "Pat Player" }]);
        Factory.PlayerApi.GetTeamUsersAsync(blue.Id, Arg.Any<CancellationToken>()).Returns([new P.User { Id = knownMember, Name = "Known in Player" }]);
        Factory.PlayerApi.GetTeamMembershipsAsync(newMember, view.Id, Arg.Any<CancellationToken>()).Returns(
            [new P.TeamMembership { Id = Guid.NewGuid(), TeamId = red.Id, UserId = newMember, ViewId = view.Id }]);
        Factory.PlayerApi.GetTeamMembershipsAsync(knownMember, view.Id, Arg.Any<CancellationToken>()).Returns(
            [new P.TeamMembership { Id = Guid.NewGuid(), TeamId = blue.Id, UserId = knownMember, ViewId = view.Id, RoleId = Guid.NewGuid(), RoleName = "View Admin" }]);
        Factory.PlayerApi.DownloadAsync(fileId, Arg.Any<CancellationToken>()).Returns(_ => new P.FileResponse(
            200, new Dictionary<string, IEnumerable<string>>(), new MemoryStream(fileBytes ?? "%PDF-"u8.ToArray()), null, null));

        return new Arranged(view, red, blue, fileId, newMember, knownMember);
    }

    private static P.View View(string name, bool isTemplate) =>
        new() { Id = Guid.NewGuid(), Name = name, Description = $"{name} view", IsTemplate = isTemplate };

    private static P.ApiException Answering(HttpStatusCode status) =>
        new($"Player answered {(int)status}.", (int)status, "", new Dictionary<string, IEnumerable<string>>(), null);

    private async Task<MselEntity> SeedMsel(Guid? templateId = null, Action<MselEntity> adjust = null)
    {
        var msel = TestData.Msel();
        msel.UsePlayer = true;
        msel.PlayerViewTemplateId = templateId;
        msel.PlayerViewTemplateName = templateId == null ? null : "Exercise Template";
        adjust?.Invoke(msel);
        await Seed(msel);
        return msel;
    }

    private static PlayerFileEntity File(Guid mselId, Guid teamId, string name)
    {
        var file = Blueprint.Api.Services.PlayerFileService.NewFile(mselId, name, "text"u8.ToArray(), Guid.NewGuid());
        file.Id = Guid.NewGuid();
        file.PlayerFileTeams.Add(new PlayerFileTeamEntity { Id = Guid.NewGuid(), TeamId = teamId });
        return file;
    }

    private async Task<Msel> Store(HttpClient client, MselEntity msel, Guid? templateId = null)
    {
        var response = await client.PostAsync(StoreRoute(msel, templateId), null, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ReadAsync<Msel>(response, JsonOptions);
    }

    private static Msel Edit(MselEntity entity, Guid? templateId) => new()
    {
        Id = entity.Id,
        Name = entity.Name,
        Description = entity.Description,
        Status = entity.Status,
        UsePlayer = entity.UsePlayer,
        PlayerViewId = entity.PlayerViewId,
        PlayerViewTemplateId = templateId,
    };

    private static string ContentsRoute(MselEntity msel) => $"api/msels/{msel.Id}/player/template";

    private static string StoreRoute(MselEntity msel, Guid? templateId = null) =>
        $"api/msels/{msel.Id}/player/store" + (templateId == null ? "" : $"?templateId={templateId}");

    private static string DeleteStoredRoute(MselEntity msel) => $"api/msels/{msel.Id}/player/store";

    private static string DeleteStoredRoute(MselEntity msel, bool applications = true, bool files = true, bool teams = false) =>
        $"api/msels/{msel.Id}/player/store?applications={applications}&files={files}&teams={teams}".ToLowerInvariant();

    private static string FileOf(Action<MselEntity> arrange)
    {
        var msel = TestData.Msel();
        msel.Name = "Imported " + Guid.NewGuid();
        msel.UsePlayer = true;
        arrange(msel);
        return JsonSerializer.Serialize(msel, new JsonSerializerOptions { ReferenceHandler = ReferenceHandler.Preserve });
    }

    private async Task<MselImportResult> ImportFile(string file)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(file, Encoding.UTF8, "application/json"), "ToUpload", "msel.json");
        var response = await RootClient.PostAsync("api/msels/json/import", form, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<MselImportResult>(JsonOptions, Ct);
    }
}
