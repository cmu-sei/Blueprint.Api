// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Services;
using Blueprint.Api.Tests.Support;
using Blueprint.Api.ViewModels;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using NSubstitute.ClearExtensions;
using Xunit;

namespace Blueprint.Api.Tests.Controllers;

/// <summary>
/// What creating a drafted MSEL sets up so the planner can run it at once: the Info page's metadata, every Gallery
/// column, briefings as HTML, the planner's units and a seat on exercise control, and the Player applications each
/// team needs.
/// </summary>
public class MselDraftSetupEndpointTests(DatabaseFixture fixture, AiEnabledFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<AiEnabledFactory>
{
    private readonly Cite.Api.Client.ICiteApiClient _cite = factory.Cite;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _cite.ClearSubstitute();
        _cite.GetTeamTypesAsync(Arg.Any<CancellationToken>()).Returns(new List<Cite.Api.Client.TeamType>());
        _cite.GetScoringModelsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool?>(), Arg.Any<CancellationToken>()).Returns(new List<Cite.Api.Client.ScoringModel>());
    }

    /// <summary>
    /// The Info page gets the draft's metadata, only from the page's choices, with the format among the keywords;
    /// a plain-text briefing becomes a paragraph and an HTML one keeps its structure; every Gallery parameter has a column.
    /// </summary>
    [Fact]
    public async Task Import_FillsTheInfoPageAndEveryGalleryColumn()
    {
        var (template, _) = await SeedTemplate(usePlayer: false);
        var planner = await Actor().WithSystemPermissions(SystemPermission.UseAI, SystemPermission.CreateMsels).SeedAsync();

        var (mselId, _) = await Import(planner, template);

        await using var db = NewContext();
        var msel = await db.Msels.SingleAsync(m => m.Id == mselId, Ct);
        Assert.Equal("Intermediate", msel.EducationalLevel);
        Assert.Equal("Instruction", msel.EducationalUse);
        Assert.Null(msel.CourseMode);
        Assert.Equal("Incident response", msel.Subject);
        Assert.Equal("ransomware, tabletop exercise", msel.Keywords);
        var situations = await db.Moves.Where(m => m.MselId == mselId).OrderBy(m => m.MoveNumber).Select(m => m.SituationDescription).ToListAsync(Ct);
        // move 0 is the pre-exercise; play starts at move 1
        Assert.Contains("<h4>Pre-exercise</h4>", situations[0]);
        Assert.Equal("<p>The islands lose internet &amp; phone.</p>", situations[1]);
        Assert.Contains("<h4>Press pressure</h4>", situations[2]);
        Assert.DoesNotContain("style", situations[2]);
        var parameters = await db.DataFields.Where(f => f.MselId == mselId && f.GalleryArticleParameter != null).Select(f => f.GalleryArticleParameter).ToListAsync(Ct);
        Assert.Equal(Enum.GetNames<GalleryArticleParameter>().Order(), parameters.Order());
    }

    /// <summary>The planner's units become contributors and the planner joins EXCON; the report says both.</summary>
    [Fact]
    public async Task Import_SharesTheMselWithThePlannersUnitsAndPutsThemOnExcon()
    {
        var (template, _) = await SeedTemplate(usePlayer: false);
        var unit = TestData.Unit(name: "Cyber Range Team");
        unit.ShortName = "CRT";
        await Seed(unit);
        var planner = await Actor().WithSystemPermissions(SystemPermission.UseAI, SystemPermission.CreateMsels).InUnit(unit).SeedAsync();

        var (mselId, result) = await Import(planner, template);

        await using var db = NewContext();
        Assert.Equal([unit.Id], await db.MselUnits.Where(mu => mu.MselId == mselId).Select(mu => mu.UnitId).ToListAsync(Ct));
        var seat = await db.TeamUsers.Include(tu => tu.Team).SingleAsync(tu => tu.UserId == planner.Id && tu.Team.MselId == mselId, Ct);
        Assert.Equal("EXCON", seat.Team.ShortName);
        Assert.Contains(result.Changes, c => c.Message == "Added your unit CRT to the contributors.");
        Assert.Contains(result.Changes, c => c.Message == "Put you on EXCON, the exercise control team.");
    }

    /// <summary>
    /// Every team gets CITE, the Gallery wall and archive, the pages and the live MSEL view; exercise control also gets
    /// the Facilitator View; the template's applications reach the drafted teams of the same kind, and none is added twice.
    /// </summary>
    [Fact]
    public async Task Import_GivesEveryTeamItsPlayerApplications()
    {
        var (template, _) = await SeedTemplate(usePlayer: true);
        var planner = await Actor().WithSystemPermissions(SystemPermission.UseAI, SystemPermission.CreateMsels).SeedAsync();

        var (mselId, _) = await Import(planner, template);

        await using var db = NewContext();
        var teams = await db.Teams.Where(t => t.MselId == mselId).ToDictionaryAsync(t => t.Id, t => t.ShortName, Ct);
        var apps = await db.PlayerApplications.Include(a => a.PlayerApplicationTeams).Where(a => a.MselId == mselId)
            .ToDictionaryAsync(a => a.Name, a => a.PlayerApplicationTeams.Select(pt => teams[pt.TeamId]).Order().ToArray(), Ct);
        string[] everyone = ["BLUE", "EXCON", "SOC"];
        Assert.Equal(everyone, apps["CITE Dashboard"]);
        Assert.Equal(everyone, apps["Gallery Wall"]);
        Assert.Equal(everyone, apps["Read-In"]);
        Assert.Equal(everyone, apps["Exercise Timeline"]);
        Assert.Equal(everyone, apps["Team Profiles"]);
        Assert.Equal(["EXCON"], apps["Facilitator View"]);
        Assert.DoesNotContain(apps.Keys, name => name.StartsWith("Steamfitter"));
        // Blueprint's own page, with Blueprint's icon rather than Player's alert icon
        await using (var urls = NewContext())
        {
            var facilitator = await urls.PlayerApplications.SingleAsync(a => a.MselId == mselId && a.Name == "Facilitator View", Ct);
            Assert.Equal("{blueprintUrl}/facilitate?msel={blueprintMselId}{theme}", facilitator.Url);
            Assert.Equal("{blueprintUrl}/assets/img/pencil-ruler-blue.png", facilitator.Icon);
        }
        // the template's archive application is Gallery Archive already, and reaches the drafted team SOC
        Assert.False(apps.ContainsKey("Gallery Archive"));
        Assert.Equal(everyone, apps["Gallery"]);
        // the template's EXCON-only application stays with exercise control
        Assert.Equal(["EXCON"], apps["Range Admin"]);
    }

    /// <summary>
    /// CITE opens on its dashboard when the URL names no section, so a template's CITE application is the dashboard
    /// already: the draft adds no CITE Dashboard beside it, and the template's reaches every team.
    /// </summary>
    [Fact]
    public async Task Import_AddsNoSecondApplicationForAViewTheTemplateHasUnderAnotherName()
    {
        var (template, excon) = await SeedTemplate(usePlayer: true);
        var cite = TestData.PlayerApplication(template.Id, name: "CITE", url: "{citeUrl}?evaluation={citeEvaluationId}{theme}");
        await Seed(cite, TestData.PlayerApplicationTeam(cite.Id, excon.Id));
        var planner = await Actor().WithSystemPermissions(SystemPermission.UseAI, SystemPermission.CreateMsels).SeedAsync();

        var (mselId, _) = await Import(planner, template);

        await using var db = NewContext();
        var names = await db.PlayerApplications.Where(a => a.MselId == mselId).Select(a => a.Name).ToListAsync(Ct);
        Assert.Contains("CITE", names);
        Assert.DoesNotContain("CITE Dashboard", names);
        // the Gallery wall is another view, so it is still added
        Assert.Contains("Gallery Wall", names);
    }

    /// <summary>
    /// Player opens on a team's first tab, so every team's first is CITE's dashboard, the template's own CITE application
    /// here, which came with the template's number 3 and none for the drafted team; the others follow, numbered 1 up with no ties.
    /// </summary>
    [Fact]
    public async Task Import_PutsCitesDashboardFirstForEveryTeam()
    {
        var (template, excon) = await SeedTemplate(usePlayer: true);
        var cite = TestData.PlayerApplication(template.Id, name: "CITE", url: "{citeUrl}?evaluation={citeEvaluationId}{theme}");
        var link = TestData.PlayerApplicationTeam(cite.Id, excon.Id);
        link.DisplayOrder = 3;
        await Seed(cite, link);
        var planner = await Actor().WithSystemPermissions(SystemPermission.UseAI, SystemPermission.CreateMsels).SeedAsync();

        var (mselId, _) = await Import(planner, template);

        await using var db = NewContext();
        var tabs = await db.PlayerApplicationTeams.Include(pt => pt.Team).Include(pt => pt.PlayerApplication)
            .Where(pt => pt.PlayerApplication.MselId == mselId).ToListAsync(Ct);
        foreach (var team in tabs.GroupBy(t => t.Team.ShortName))
        {
            var ordered = team.OrderBy(t => t.DisplayOrder).ToList();
            Assert.Equal("CITE", ordered[0].PlayerApplication.Name);
            Assert.Equal(Enumerable.Range(1, ordered.Count), ordered.Select(t => t.DisplayOrder));
        }
        // the template's CITE was exercise control's alone; every team gets it, the drafted team SOC too, and no second one
        Assert.Equal(["BLUE", "EXCON", "SOC"], tabs.Where(t => t.PlayerApplication.Name == "CITE").Select(t => t.Team.ShortName).Order());
        Assert.DoesNotContain(tabs, t => t.PlayerApplication.Name == "CITE Dashboard");
    }

    /// <summary>A MSEL without CITE opens on its read-in.</summary>
    [Fact]
    public async Task Import_PutsTheReadInFirstWithoutCite()
    {
        var (template, _) = await SeedTemplate(usePlayer: true);
        template.UseCite = false;
        await using (var edit = NewContext())
        {
            edit.Msels.Update(template);
            await edit.SaveChangesAsync(Ct);
        }
        var planner = await Actor().WithSystemPermissions(SystemPermission.UseAI, SystemPermission.CreateMsels).SeedAsync();

        var (mselId, _) = await Import(planner, template);

        await using var db = NewContext();
        var firsts = await db.PlayerApplicationTeams.Where(pt => pt.PlayerApplication.MselId == mselId && pt.DisplayOrder == 1)
            .Select(pt => pt.PlayerApplication.Name).Distinct().ToListAsync(Ct);
        Assert.Equal(["Read-In"], firsts);
    }

    /// <summary>Applications for the same view compare equal: a section's default, a trailing slash, other parameters.</summary>
    [Theory]
    [InlineData("{citeUrl}?evaluation={citeEvaluationId}{theme}", "{citeUrl}?section=dashboard&evaluation={citeEvaluationId}{theme}", true)]
    [InlineData("{citeUrl}?section=scoresheet&evaluation={citeEvaluationId}", "{citeUrl}?section=dashboard&evaluation={citeEvaluationId}", false)]
    [InlineData("{galleryUrl}/?exhibit={galleryExhibitId}", "{galleryUrl}?section=archive&exhibit={galleryExhibitId}{theme}", true)]
    [InlineData("{galleryUrl}/?section=wall&exhibit={galleryExhibitId}", "{galleryUrl}?section=archive&exhibit={galleryExhibitId}", false)]
    [InlineData("{blueprintUrl}/mselpage/a{theme}", "{blueprintUrl}/mselpage/b{theme}", false)]
    [InlineData("https://range.example/admin/", "https://range.example/admin", true)]
    public void ApplicationView_TreatsTheSameViewAsOne(string a, string b, bool same) =>
        Assert.Equal(same, PlayerApplicationViews.Same(a, b));

    /// <summary>
    /// A MSEL that is not a template is a source only for someone the ordinary copy would let copy it: a member of one
    /// of its teams may view it, but drafting from it is refused.
    /// </summary>
    [Fact]
    public async Task Import_RefusesANonTemplateTheCallerOnlyViewsAsATeamMember()
    {
        var (template, excon) = await SeedTemplate(usePlayer: false);
        await using (var db = NewContext())
        {
            var msel = await db.Msels.SingleAsync(m => m.Id == template.Id, Ct);
            msel.IsTemplate = false;
            await db.SaveChangesAsync(Ct);
        }
        var planner = await Actor().WithSystemPermissions(SystemPermission.UseAI, SystemPermission.CreateMsels).OnTeam(excon).SeedAsync();

        var draft = JsonSerializer.Deserialize<MselDraft>(Draft(), JsonOptions);
        var response = await Client(planner).PostAsJsonAsync("/api/msels/ai-draft/import", new MselDraftImport { TemplateMselId = template.Id, Draft = draft }, JsonOptions, Ct);

        Assert.Equal(System.Net.HttpStatusCode.Forbidden, response.StatusCode);
    }

    /// <summary>
    /// As with the ordinary copy, the template's copy of its Caster directory reaches the draft only for a caller who
    /// may read its files: a planner who merely drafts from the template gets none, an editor of it gets it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_CarriesTheCasterCopyOnlyForACallerWhoMayReadIt(bool editsTemplate)
    {
        var (template, _) = await SeedTemplate(usePlayer: false);
        await Seed(TestData.MselCasterExport(template.Id, template.CreatedBy));
        var builder = Actor().WithSystemPermissions(SystemPermission.UseAI, SystemPermission.CreateMsels);
        if (editsTemplate)
            builder = builder.OnMsel(template, MselRole.Editor);
        var planner = await builder.SeedAsync();

        var (mselId, _) = await Import(planner, template);

        await using var db = NewContext();
        Assert.Equal(editsTemplate, await db.MselCasterExports.AnyAsync(e => e.MselId == mselId, Ct));
    }

    /// <summary>A template that was itself built with AI, even one left mid-build, hands no build state to the draft.</summary>
    [Fact]
    public async Task Import_DropsTheSourcesAiBuild()
    {
        var (template, _) = await SeedTemplate(usePlayer: false);
        await using (var db = NewContext())
        {
            var msel = await db.Msels.SingleAsync(m => m.Id == template.Id, Ct);
            msel.AiDraft = "{\"templateMselId\":\"" + Guid.NewGuid() + "\"}";
            msel.AiDraftStage = MselBuildStage.Injects;
            await db.SaveChangesAsync(Ct);
        }
        var planner = await Actor().WithSystemPermissions(SystemPermission.UseAI, SystemPermission.CreateMsels).SeedAsync();

        var (mselId, _) = await Import(planner, template);

        await using var check = NewContext();
        var drafted = await check.Msels.SingleAsync(m => m.Id == mselId, Ct);
        Assert.Null(drafted.AiDraft);
        Assert.Null(drafted.AiDraftStage);
    }

    /// <summary>
    /// A template team and organization without a short name, and two columns whose names differ only in case, do not stop
    /// a draft: the MSEL is still created.
    /// </summary>
    [Fact]
    public async Task Import_WorksWithUnnamedTeamsAndColumnsThatDifferOnlyInCase()
    {
        var (template, _) = await SeedTemplate(usePlayer: true);
        var unnamedTeam = TestData.Team(template.Id);
        unnamedTeam.ShortName = null;
        var unnamedOrganization = TestData.Organization(template.Id);
        unnamedOrganization.ShortName = null;
        await Seed(unnamedTeam, unnamedOrganization, TestData.DataField(template.Id, name: "title", displayOrder: 2));
        var planner = await Actor().WithSystemPermissions(SystemPermission.UseAI, SystemPermission.CreateMsels).SeedAsync();

        var (mselId, _) = await Import(planner, template);

        await using var db = NewContext();
        Assert.True(await db.Msels.AnyAsync(m => m.Id == mselId, Ct));
    }

    private async Task<(Guid MselId, MselImportResult Result)> Import(TestActor planner, MselEntity template)
    {
        var draft = JsonSerializer.Deserialize<MselDraft>(Draft(), JsonOptions);
        draft.Design = new MselDraftDesign { Format = "Discussion", CiteAssessment = "None" };
        var response = await Client(planner).PostAsJsonAsync("/api/msels/ai-draft/import", new MselDraftImport { TemplateMselId = template.Id, Draft = draft }, JsonOptions, Ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        var result = await response.Content.ReadFromJsonAsync<MselImportResult>(JsonOptions, Ct);
        return (result.Msel.Id, result);
    }

    // a template with every integration, teams BLUE and EXCON, a Title column, and with Player a Gallery archive
    // application for both teams and a Range Admin application for EXCON
    private async Task<(MselEntity, TeamEntity)> SeedTemplate(bool usePlayer)
    {
        var template = TestData.Msel(isTemplate: true);
        template.UsePlayer = usePlayer;
        template.UseGallery = true;
        template.UseCite = true;
        var blue = TestData.Team(template.Id);
        blue.ShortName = "BLUE";
        var excon = TestData.Team(template.Id);
        excon.ShortName = "EXCON";
        var entities = new List<object> { template, blue, excon, TestData.DataField(template.Id, name: "Title", displayOrder: 1) };
        if (usePlayer)
        {
            var gallery = TestData.PlayerApplication(template.Id, name: "Gallery", url: "{galleryUrl}?section=archive&exhibit={galleryExhibitId}{theme}");
            var admin = TestData.PlayerApplication(template.Id, name: "Range Admin", url: "https://range.example/admin");
            entities.AddRange([gallery, admin,
                TestData.PlayerApplicationTeam(gallery.Id, blue.Id), TestData.PlayerApplicationTeam(gallery.Id, excon.Id),
                TestData.PlayerApplicationTeam(admin.Id, excon.Id)]);
        }
        await Seed(entities.ToArray());
        return (template, excon);
    }

    private static string Draft() =>
        JsonSerializer.Serialize(new
        {
            name = "Deep Bite",
            description = "Cables are cut.",
            durationMinutes = 120,
            metadata = new { educationalLevel = "intermediate", educationalUse = "Instruction", courseMode = "Hybrid", subject = "Incident response", keywords = "ransomware" },
            moves = new object[]
            {
                new { moveNumber = 0, description = "Start", situationDescription = "The islands lose internet & phone.", startMinutes = 0 },
                new { moveNumber = 1, description = "Press", situationDescription = "<h4>Press pressure</h4><p style=\"color:red\">Reporters call.</p>", startMinutes = 60 }
            },
            teams = new[] { new { name = "Security operations", shortName = "SOC", description = "Watches the network." } },
            organizations = Array.Empty<object>(),
            injects = new object[] { new { minutes = 5, eventType = "Inject", values = new Dictionary<string, string> { ["Title"] = "Outage" } } },
            readIn = "<p>Read this.</p>"
        });
}
