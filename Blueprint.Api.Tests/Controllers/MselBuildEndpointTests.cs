// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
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
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ClearExtensions;
using Xunit;

namespace Blueprint.Api.Tests.Controllers;

/// <summary>
/// Building a MSEL with AI in steps: a design and the planner's questions, the MSEL created from the reviewed design,
/// then its injects, each article and profile, and the finish, every step saved into the MSEL as it is written.
/// </summary>
public class MselBuildEndpointTests(DatabaseFixture fixture, AiEnabledFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<AiEnabledFactory>
{
    private static readonly Cite.Api.Client.TeamType Standard = new() { Id = Guid.NewGuid(), Name = "Standard" };
    private static readonly Cite.Api.Client.TeamType Contributor = new() { Id = Guid.NewGuid(), Name = MselDraftCite.ScoreContributorType };
    private static readonly Cite.Api.Client.TeamType Other = new() { Id = Guid.NewGuid(), Name = "Other" };
    private readonly IAiModelClient _model = factory.Model;
    private readonly List<(string System, string Prompt, string Schema)> _calls = new();
    // the outline answer, when a test gives its own
    private string _injects;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _model.ClearSubstitute();
        factory.Cite.ClearSubstitute();
        // CITE's stock types, with Standard among them, so a build that leaves teams to the import's default is caught
        factory.Cite.GetTeamTypesAsync(Arg.Any<CancellationToken>()).Returns(new List<Cite.Api.Client.TeamType> { Standard, Contributor, Other });
        factory.Cite.GetScoringModelsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool?>(), Arg.Any<CancellationToken>()).Returns(new List<Cite.Api.Client.ScoringModel>());
        // the design and inject steps share the draft tool; the step's system prompt says which is asked for
        _model.InvokeToolAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<System.Text.Json.Nodes.JsonObject>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var system = call.ArgAt<string>(0);
                _calls.Add((system, call.ArgAt<string>(1), call.ArgAt<System.Text.Json.Nodes.JsonObject>(4).ToJsonString()));
                var answer = call.ArgAt<string>(2) switch
                {
                    "submit_article" => """{"html":"<p>Cables cut, says the Herald.</p>"}""",
                    "submit_profile" => """{"html":"<h2>Security operations</h2><p>Watches the network.</p>"}""",
                    "submit_inject_text" => """{"html":"<p>Check in with each team lead.</p>"}""",
                    "submit_msel_metadata" => """{"educationalLevel":"Intermediate","educationalUse":"Instruction","courseMode":"Blended","subject":"Incident response","keywords":"cables, islands","language":"en-US"}""",
                    _ when system.Contains("first of two steps") => Design(),
                    _ => _injects ?? Injects()
                };
                return JsonDocument.Parse(answer).RootElement.Clone();
            });
    }

    /// <summary>The design step asks for the design and questions only, and saves nothing.</summary>
    [Fact]
    public async Task Design_ReturnsTheDesignAndTheQuestions()
    {
        var template = await SeedTemplate();
        var planner = await Planner();

        var result = await Read<MselDraftResult>(await Client(planner).PostAsJsonAsync("/api/msels/ai-draft/design", new MselDraftRequest { TemplateMselId = template.Id, Prompt = "Cables" }, JsonOptions, Ct));

        var schema = _calls.Single().Schema;
        Assert.Contains("\"questions\"", schema);
        Assert.DoesNotContain("\"injects\"", schema);
        // the metadata is written at the finish, from the whole MSEL; in the design it put the schema over the size strict mode takes
        Assert.DoesNotContain("\"metadata\"", schema);
        Assert.Equal([("Q1", "Should the outage reach the hospital?", "Stop at the port")], result.Questions.Select(q => (q.Id, q.Question, q.Suggested)));
        Assert.Equal(["Start", "Next day"], result.Draft.Moves.Select(m => m.Description));
        Assert.Empty(result.Draft.Injects);
        Assert.DoesNotContain(result.Warnings, w => w.StartsWith("No discussion questions"));
        Assert.NotEqual(Guid.Empty, result.Draft.DraftId);
    }

    /// <summary>
    /// The MSEL is created from the reviewed design at once, with its moves, teams and cards, and no rows; it is marked as
    /// waiting for its injects, and keeps the design and the planner's answers to write them from.
    /// </summary>
    [Fact]
    public async Task Create_MakesTheMselFromTheDesign()
    {
        var (mselId, _) = await CreateFromDesign();

        await using var db = NewContext();
        var msel = await db.Msels.Include(m => m.Moves).Include(m => m.Teams).Include(m => m.ScenarioEvents).AsSplitQuery().SingleAsync(m => m.Id == mselId, Ct);
        Assert.Equal("Deep Bite", msel.Name);
        Assert.Equal(["Pre-exercise", "Start", "Next day", "Post-exercise: hot wash"], msel.Moves.OrderBy(m => m.MoveNumber).Select(m => m.Description));
        Assert.Contains(msel.Teams, t => t.ShortName == "SOC");
        Assert.Empty(msel.ScenarioEvents);
        Assert.Equal("Injects", msel.AiDraftStage);
        // the planner sits on exercise control, which watches every team
        var role = await db.UserMselRoles.SingleAsync(r => r.MselId == mselId, Ct);
        Assert.Equal(("Facilitator", "Observer"), (role.CiteEvaluationRole, role.GalleryExhibitRole));
        var state = MselBuildState.Deserialize(msel.AiDraft);
        Assert.Equal("Cables", state.Prompt);
        Assert.Equal("Stop at the port", state.Answers.Single().Answer);
    }

    /// <summary>
    /// The inject step writes to the approved design and the planner's answers, saves the rows, CITE tasks and read-in into
    /// the MSEL, and lists the articles and profiles still to write.
    /// </summary>
    [Fact]
    public async Task Injects_AreWrittenIntoTheMsel()
    {
        var (mselId, planner) = await CreateFromDesign();

        var status = await Read<MselBuildStatus>(await Client(planner).PostAsync($"/api/msels/{mselId}/ai-draft/injects", null, Ct));

        var injectsCall = _calls.Last();
        Assert.Contains("second of two steps", injectsCall.System);
        Assert.Contains("The approved design:", injectsCall.Prompt);
        Assert.Contains("- Should the outage reach the hospital?: Stop at the port", injectsCall.Prompt);
        Assert.Equal("Articles", status.Stage);
        Assert.Equal(6, status.Parallel);
        Assert.Equal(["Cables cut"], status.Articles.Select(a => a.Name));
        Assert.Equal(["SOC"], status.Profiles.Select(p => p.Name));
        // the outline leaves out the long text, which each row then gets on its own
        Assert.DoesNotContain("\"Details\"", injectsCall.Schema);
        Assert.Contains("Check in", status.Injects.Select(i => i.Name));

        await using var db = NewContext();
        var msel = await db.Msels.Include(m => m.ScenarioEvents).Include(m => m.Pages).Include(m => m.Moves).AsSplitQuery().SingleAsync(m => m.Id == mselId, Ct);
        Assert.Equal(2, msel.ScenarioEvents.Count);
        Assert.Contains(msel.ScenarioEvents, e => e.IntegrationTarget == "Gallery");
        Assert.Contains(msel.Pages, p => p.Name == "Deep Bite Read-In");
        Assert.Equal("Articles", msel.AiDraftStage);
        var state = MselBuildState.Deserialize(msel.AiDraft);
        Assert.Equal(["Decide who leads"], state.Draft.Moves.First().ExpectedDecisions);
    }

    /// <summary>
    /// Every row gets a Gallery status color: the outline asks for one of Gallery's colors on each row, keeps the one the model
    /// chose, and makes a row the model gave none, such as a Facilitation row, Gray.
    /// </summary>
    [Fact]
    public async Task Injects_GiveEveryRowAGalleryStatusColor()
    {
        _injects = JsonSerializer.Serialize(new
        {
            moves = new object[] { new { moveNumber = 0, expectedDecisions = new[] { "Decide who leads" } } },
            injects = new object[]
            {
                new { minutes = 5, eventType = "Inject", card = "Exercise Control", values = new Dictionary<string, string> { ["Title"] = "Cables cut", ["SourceType"] = "News", ["Card Status"] = "Red" } },
                new { minutes = 70, eventType = "Facilitation", values = new Dictionary<string, string> { ["Title"] = "Check in" } }
            },
            readIn = "<p>Read this.</p>"
        });
        var (mselId, planner) = await CreateFromDesign();

        await Read<MselBuildStatus>(await Client(planner).PostAsync($"/api/msels/{mselId}/ai-draft/injects", null, Ct));

        Assert.Contains("\"enum\":[\"Gray\",\"Green\",\"Yellow\",\"Orange\",\"Red\"]", _calls.Last().Schema);
        await using var db = NewContext();
        var statusField = await db.DataFields.SingleAsync(f => f.MselId == mselId && f.GalleryArticleParameter == "Status", Ct);
        var titleField = await db.DataFields.SingleAsync(f => f.MselId == mselId && f.Name == "Title", Ct);
        var rows = await db.ScenarioEvents.Where(e => e.MselId == mselId).Include(e => e.DataValues).ToListAsync(Ct);
        string Value(string title, Guid field) =>
            rows.Single(e => e.DataValues.Any(v => v.DataFieldId == titleField.Id && v.Value == title)).DataValues.Single(v => v.DataFieldId == field).Value;
        Assert.Equal("Red", Value("Cables cut", statusField.Id));
        Assert.Equal("Gray", Value("Check in", statusField.Id));
    }

    /// <summary>
    /// The ATT&amp;CK techniques the injects show go into the MSEL's pool and its technique column as they are saved, and an
    /// unknown one is left out and reported with the step's warnings.
    /// </summary>
    [Fact]
    public async Task Injects_PutTheirTechniquesInThePoolAndTheTechniqueColumn()
    {
        var release = new TechniqueReleaseEntity
        {
            Id = Guid.NewGuid(), Domain = "attacks-" + Guid.NewGuid().ToString("N")[..8], Name = "Attack Catalog", Version = "18.0",
            ReleaseDate = new DateTime(2025, 10, 28, 0, 0, 0, DateTimeKind.Utc), IsDefensive = false
        };
        var technique = new TechniqueEntity { Id = Guid.NewGuid(), TechniqueReleaseId = release.Id, ExternalId = "T1566", Name = "Phishing" };
        var template = await SeedTemplate();
        await Seed(release, technique, TestData.DataField(template.Id, dataType: DataFieldType.AttackTechnique, name: "Techniques", displayOrder: 2));
        _injects = JsonSerializer.Serialize(new
        {
            moves = new object[] { new { moveNumber = 0, expectedDecisions = new[] { "Decide who leads" } } },
            injects = new object[]
            {
                new
                {
                    minutes = 5, eventType = "Inject", values = new Dictionary<string, string> { ["Title"] = "Phish" },
                    techniques = new[] { "T1566 Phishing", "T9999 Made up" }
                }
            },
            readIn = "<p>Read this.</p>"
        });
        var (mselId, planner) = await CreateFromDesign(template);

        var status = await Read<MselBuildStatus>(await Client(planner).PostAsync($"/api/msels/{mselId}/ai-draft/injects", null, Ct));

        await using var db = NewContext();
        Assert.Equal(["T1566"], await db.MselTechniques.Where(m => m.MselId == mselId).Select(m => m.Technique.ExternalId).ToListAsync(Ct));
        var cell = await db.DataValues.Where(v => v.ScenarioEvent.MselId == mselId && v.DataField.Name == "Techniques").Select(v => v.Value).SingleAsync(Ct);
        Assert.Equal("T1566", cell);
        Assert.Contains(status.Warnings, w => w.Contains("T9999"));
    }

    /// <summary>
    /// Each article and profile is written and saved on its own, and saved again with its graphics as PNG; the finish adds
    /// the pages and Player applications and marks the MSEL built.
    /// </summary>
    [Fact]
    public async Task ArticlesProfilesAndFinish_CompleteTheMsel()
    {
        var (mselId, planner) = await CreateFromDesign();
        var status = await Read<MselBuildStatus>(await Client(planner).PostAsync($"/api/msels/{mselId}/ai-draft/injects", null, Ct));
        var article = status.Articles.Single();
        var profile = status.Profiles.Single();

        var written = await Read<ArticleDraftResult>(await Client(planner).PostAsync($"/api/msels/{mselId}/ai-draft/articles/{article.Id}", null, Ct));
        Assert.Contains("Cables cut, says the Herald.", written.Html);
        // the template marks nothing, so the articles get the exercise banner
        Assert.Contains("EXERCISE · EXERCISE · EXERCISE", written.Html);
        var saved = await Client(planner).PutAsJsonAsync($"/api/msels/{mselId}/ai-draft/articles/{article.Id}", new MselBuildContent { Html = "<p>As PNG</p>" }, JsonOptions, Ct);
        Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
        await Read<ProfileDraftResult>(await Client(planner).PostAsync($"/api/msels/{mselId}/ai-draft/profiles/{profile.Id}", null, Ct));
        foreach (var row in status.Injects)
            await Read<MselBuildContent>(await Client(planner).PostAsync($"/api/msels/{mselId}/ai-draft/rows/{row.Id}", null, Ct));
        var rowCall = _calls.Last(c => c.Prompt.Contains("Its outline:"));
        Assert.Contains("#1, 5, Inject, , : Cables cut", rowCall.Prompt);
        Assert.Contains("Write the Details of inject #2. Its outline:", rowCall.Prompt);
        var remaining = await Read<MselBuildStatus>(await Client(planner).GetAsync($"/api/msels/{mselId}/ai-draft", Ct));
        Assert.Empty(remaining.Articles);
        Assert.Empty(remaining.Profiles);
        Assert.Empty(remaining.Injects);

        var finished = await Read<MselBuildStatus>(await Client(planner).PostAsync($"/api/msels/{mselId}/ai-draft/finish", null, Ct));

        Assert.Null(finished.Stage);
        // the finish writes the catalog metadata from the MSEL as built: the design, its teams and a passage of its material
        var metadataCall = _calls.Single(c => c.Prompt.StartsWith("Exercise: ") && c.Schema.Contains("\"educationalLevel\""));
        Assert.Contains("Teams: Security operations", metadataCall.Prompt);
        Assert.Contains("minutes; 4 moves; 2 injects", metadataCall.Prompt);
        await using var db = NewContext();
        var msel = await db.Msels.Include(m => m.Pages).Include(m => m.Teams).Include(m => m.Moves).Include(m => m.ScenarioEvents).ThenInclude(e => e.DataValues).AsSplitQuery().SingleAsync(m => m.Id == mselId, Ct);
        Assert.Null(msel.AiDraftStage);
        // the move's situation briefing is written with the injects, which know what happens in it
        Assert.Contains("The islands lose internet.", msel.Moves.Single(m => m.MoveNumber == 1).SituationDescription);
        Assert.Equal("Intermediate", msel.EducationalLevel);
        Assert.Equal("Blended", msel.CourseMode);
        Assert.Equal("en-US", msel.Language);
        Assert.Equal("cables, islands", msel.Keywords);
        Assert.Contains(msel.Pages, p => p.Name == "Exercise Overview");
        Assert.Contains(msel.Pages, p => p.Name == "Facilitator Guide");
        Assert.Contains("Watches the network.", msel.Teams.Single(t => t.ShortName == "SOC").Description);
        Assert.Contains(msel.ScenarioEvents.SelectMany(e => e.DataValues), v => v.Value != null && v.Value.Contains("As PNG"));
        Assert.Contains(msel.ScenarioEvents.SelectMany(e => e.DataValues), v => v.Value != null && v.Value.Contains("Check in with each team lead."));
        Assert.Equal(HttpStatusCode.Conflict, (await Client(planner).PostAsync($"/api/msels/{mselId}/ai-draft/finish", null, Ct)).StatusCode);
    }

    /// <summary>
    /// A Gallery article's other long columns, such as controller notes, are written as a row's are; the row step leaves the
    /// article's body to the article step, and the columns the server fills, such as the expected action, alone.
    /// </summary>
    [Fact]
    public async Task ArticleRows_GetTheirOtherLongColumnsWritten()
    {
        var template = await SeedTemplate();
        await Seed(TestData.DataField(template.Id, dataType: DataFieldType.Html, name: "Controller Notes", displayOrder: 5),
            TestData.DataField(template.Id, dataType: DataFieldType.Html, name: "Expected Actions", displayOrder: 6));
        var (mselId, planner) = await CreateFromDesign(template);
        var status = await Read<MselBuildStatus>(await Client(planner).PostAsync($"/api/msels/{mselId}/ai-draft/injects", null, Ct));
        var article = status.Articles.Single();

        Assert.Contains(status.Injects, i => i.Id == article.Id);
        await Read<MselBuildContent>(await Client(planner).PostAsync($"/api/msels/{mselId}/ai-draft/rows/{article.Id}", null, Ct));

        var rowCalls = _calls.Where(c => c.Prompt.Contains("Its outline:")).Select(c => c.Prompt).ToList();
        Assert.Contains(rowCalls, p => p.Contains("Write the Controller Notes of inject #1"));
        Assert.DoesNotContain(rowCalls, p => p.Contains("Write the Details of inject #1"));
        // the expected action is filled from the outline, so the row step does not write over it
        Assert.DoesNotContain(rowCalls, p => p.Contains("Write the Expected Actions of inject #1"));
        var remaining = await Read<MselBuildStatus>(await Client(planner).GetAsync($"/api/msels/{mselId}/ai-draft", Ct));
        Assert.DoesNotContain(remaining.Injects, i => i.Id == article.Id);
        Assert.Contains(remaining.Articles, a => a.Id == article.Id);
    }

    /// <summary>
    /// Rows, articles and profiles written at the same time are all counted as written: each saves only its own row, so none
    /// undoes another's, and the build does not write them again.
    /// </summary>
    [Fact]
    public async Task ItemsWrittenAtOnce_AreAllWritten()
    {
        var (mselId, planner) = await CreateFromDesign();
        var status = await Read<MselBuildStatus>(await Client(planner).PostAsync($"/api/msels/{mselId}/ai-draft/injects", null, Ct));

        await Task.WhenAll(
            Client(planner).PostAsync($"/api/msels/{mselId}/ai-draft/articles/{status.Articles.Single().Id}", null, Ct),
            Client(planner).PostAsync($"/api/msels/{mselId}/ai-draft/profiles/{status.Profiles.Single().Id}", null, Ct),
            Client(planner).PostAsync($"/api/msels/{mselId}/ai-draft/rows/{status.Injects.Single().Id}", null, Ct));

        var remaining = await Read<MselBuildStatus>(await Client(planner).GetAsync($"/api/msels/{mselId}/ai-draft", Ct));
        Assert.Empty(remaining.Articles);
        Assert.Empty(remaining.Profiles);
        Assert.Empty(remaining.Injects);
    }

    /// <summary>
    /// A CITE MSEL gets each drafted team's duties, and the finish gives the MSEL a picture from its scenario when the
    /// server has an image model.
    /// </summary>
    [Fact]
    public async Task CiteDutiesAndPicture_AreAddedToTheMsel()
    {
        factory.Images.ClearSubstitute();
        factory.Images.IsConfigured.Returns(true);
        factory.Images.PhotoAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("data:image/jpeg;base64,AAEC");
        try
        {
            var (mselId, planner) = await CreateFromDesign(useCite: true);
            var status = await Read<MselBuildStatus>(await Client(planner).PostAsync($"/api/msels/{mselId}/ai-draft/injects", null, Ct));
            await Read<MselBuildStatus>(await Client(planner).PostAsync($"/api/msels/{mselId}/ai-draft/finish", null, Ct));

            await using var db = NewContext();
            var duties = await db.CiteDuties.Include(d => d.Team).Where(d => d.MselId == mselId).ToListAsync(Ct);
            Assert.Equal([("SOC", "Incident Lead"), ("SOC", "Scribe")], duties.Select(d => (d.Team.ShortName, d.Name)).Order());
            var image = await db.MselImages.SingleAsync(i => i.MselId == mselId, Ct);
            Assert.Equal("image/jpeg", image.ContentType);
            Assert.Equal(new byte[] { 0, 1, 2 }, image.Data);
            await factory.Images.Received(1).PhotoAsync(Arg.Is<string>(s => s.Contains("Two cables are cut.")), Arg.Any<CancellationToken>());
        }
        finally
        {
            factory.Images.ClearSubstitute();
        }
    }

    /// <summary>
    /// A drafted team the planner renames between the create and the injects step has its CITE actions left out with a
    /// warning, and the step still writes the injects, rather than failing on every retry after the model has answered.
    /// </summary>
    [Fact]
    public async Task Injects_LeaveOutTheActionsOfATeamRenamedSinceTheDesign()
    {
        var (mselId, planner) = await CreateFromDesign(useCite: true);
        await using (var db = NewContext())
            await db.Teams.Where(t => t.MselId == mselId && t.ShortName == "SOC").ExecuteUpdateAsync(x => x.SetProperty(t => t.ShortName, "SECOPS"), Ct);
        _injects = JsonSerializer.Serialize(new
        {
            moves = new object[] { new { moveNumber = 0 }, new { moveNumber = 1 } },
            injects = new object[] { new { minutes = 5, eventType = "Inject", values = new Dictionary<string, string> { ["Title"] = "Cables cut", ["SourceType"] = "News" } } },
            citeActions = new object[] { new { moveNumber = 1, team = "SOC", description = "Choose a lead" } }
        });

        var status = await Read<MselBuildStatus>(await Client(planner).PostAsync($"/api/msels/{mselId}/ai-draft/injects", null, Ct));

        Assert.Contains(status.Warnings, w => w.Contains("SOC") && w.Contains("no longer a team"));
        await using var check = NewContext();
        Assert.True(await check.ScenarioEvents.AnyAsync(e => e.MselId == mselId, Ct));
        Assert.False(await check.CiteActions.AnyAsync(a => a.MselId == mselId, Ct));
    }

    /// <summary>
    /// A MSEL built in steps gives its teams the CITE types the one-step draft gives them: participant teams contribute to
    /// the official score and exercise control is Other, none left at the import's Standard default.
    /// </summary>
    [Fact]
    public async Task Build_GivesTheTeamsTheirCiteTeamTypes()
    {
        var (mselId, planner) = await CreateFromDesign(useCite: true);
        await Read<MselBuildStatus>(await Client(planner).PostAsync($"/api/msels/{mselId}/ai-draft/injects", null, Ct));
        await Read<MselBuildStatus>(await Client(planner).PostAsync($"/api/msels/{mselId}/ai-draft/finish", null, Ct));

        await using var db = NewContext();
        var types = await db.Teams.Where(t => t.MselId == mselId).ToDictionaryAsync(t => t.ShortName, t => t.CiteTeamTypeId, Ct);
        Assert.Equal(Contributor.Id, types["SOC"]);
        Assert.Equal(Other.Id, types["EXCON"]);
    }

    /// <summary>
    /// At the finish, a matrix chosen in the design replaces the scoring model the MSEL copied from its template, which is
    /// already saved: its row is kept and given the matrix's fields, display and categories.
    /// </summary>
    [Fact]
    public async Task Finish_WithAMatrixChosen_ReplacesTheTemplatesSavedModel()
    {
        var template = await SeedTemplate(useCite: true);
        var authored = ScoringModelPresets.Nciss();
        authored.MselId = template.Id;
        foreach (var category in authored.Categories)
        {
            category.Id = Guid.NewGuid();
            category.MselScoringModelId = template.Id;
            foreach (var option in category.Options)
            {
                option.Id = Guid.NewGuid();
                option.MselScoringCategoryId = category.Id;
            }
        }
        await Seed(authored);
        Answer(Design(citeAssessment: "Likelihood"));
        var (mselId, planner) = await CreateFromDesign(template);
        await using (var before = NewContext())
            Assert.Equal("CISA NCISS", (await before.MselScoringModels.SingleAsync(m => m.MselId == mselId, Ct)).Description);

        await Read<MselBuildStatus>(await Client(planner).PostAsync($"/api/msels/{mselId}/ai-draft/injects", null, Ct));
        await Read<MselBuildStatus>(await Client(planner).PostAsync($"/api/msels/{mselId}/ai-draft/finish", null, Ct));

        await using var db = NewContext();
        var model = await db.MselScoringModels.Include(m => m.Categories).SingleAsync(m => m.MselId == mselId, Ct);
        var likelihood = ScoringModelPresets.Likelihood();
        Assert.Equal(likelihood.Description, model.Description);
        Assert.Equal(likelihood.RightSideDisplay, model.RightSideDisplay);
        Assert.Equal(likelihood.Categories.Count, model.Categories.Count);
        Assert.Equal(likelihood.Categories.Count, await db.MselScoringCategories.CountAsync(c => c.MselScoringModelId == mselId, Ct));
    }

    /// <summary>
    /// With the assessment left to the model, the design step offers the choices as an enum (the template's own model only
    /// where it has one) and the model's choice becomes the design's; a choice it did not make falls back to questions by move.
    /// </summary>
    [Fact]
    public async Task Design_LetsTheModelChooseTheCiteAssessment()
    {
        var template = await SeedTemplate(useCite: true);
        var planner = await Planner();
        Answer(Design(citeAssessment: "Nciss"));

        var result = await Read<MselDraftResult>(await Client(planner).PostAsJsonAsync("/api/msels/ai-draft/design", new MselDraftRequest { TemplateMselId = template.Id, Prompt = "Cables" }, JsonOptions, Ct));

        var schema = JsonDocument.Parse(_calls.Single().Schema).RootElement;
        var choices = schema.GetProperty("properties").GetProperty("citeAssessment").GetProperty("enum").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(["QuestionsByMove", "MissionImpact", "Likelihood", "Nciss", "None"], choices);
        Assert.Contains("open: choose the one that fits", _calls.Single().Prompt);
        Assert.Equal("Nciss", result.Draft.Design.CiteAssessment);

        // the template's model is not a choice this template offers, so the default stands in
        _calls.Clear();
        Answer(Design(citeAssessment: "Template"));
        result = await Read<MselDraftResult>(await Client(planner).PostAsJsonAsync("/api/msels/ai-draft/design", new MselDraftRequest { TemplateMselId = template.Id, Prompt = "Cables" }, JsonOptions, Ct));
        Assert.Equal("QuestionsByMove", result.Draft.Design.CiteAssessment);
        Assert.Contains(result.Warnings, w => w.StartsWith("The model did not choose a CITE assessment; using questions by move"));

        // the planner's choice is kept, and the model is not offered one
        _calls.Clear();
        Answer(Design(citeAssessment: "Nciss"));
        result = await Read<MselDraftResult>(await Client(planner).PostAsJsonAsync("/api/msels/ai-draft/design", new MselDraftRequest { TemplateMselId = template.Id, Prompt = "Cables", Design = new MselDraftDesign { CiteAssessment = "Likelihood" } }, JsonOptions, Ct));
        Assert.DoesNotContain("\"citeAssessment\"", _calls.Single().Schema);
        Assert.Equal("Likelihood", result.Draft.Design.CiteAssessment);
    }

    /// <summary>
    /// The design plans how many injects each move needs; a plan over the cap is scaled to it, the build status carries the
    /// total while the injects are outlined, and the outline is asked to write to the plan. Every row is asked for the Gallery
    /// article columns, so a constrained answer cannot leave them out and make the row no article.
    /// </summary>
    [Fact]
    public async Task Injects_FollowThePlannedCountsAndAskForTheArticleColumns()
    {
        var template = await SeedTemplate();
        var planner = await Planner();
        Answer(Design(plannedInjects: [45, 45]));
        var design = await Read<MselDraftResult>(await Client(planner).PostAsJsonAsync("/api/msels/ai-draft/design", new MselDraftRequest { TemplateMselId = template.Id, Prompt = "Cables" }, JsonOptions, Ct));
        // 90 planned, 60 allowed: scaled move by move
        Assert.Equal([30, 30], design.Draft.Moves.Select(m => m.PlannedInjects));
        var created = await Read<MselImportResult>(await Client(planner).PostAsJsonAsync("/api/msels/ai-draft/create", new MselDesignBuild { TemplateMselId = template.Id, Prompt = "Cables", Draft = design.Draft }, JsonOptions, Ct));

        var status = await Read<MselBuildStatus>(await Client(planner).GetAsync($"/api/msels/{created.Msel.Id}/ai-draft", Ct));
        Assert.Equal("Injects", status.Stage);
        Assert.Equal(60, status.PlannedInjects);

        _calls.Clear();
        var outlined = await Read<MselBuildStatus>(await Client(planner).PostAsync($"/api/msels/{created.Msel.Id}/ai-draft/injects", null, Ct));
        var call = _calls.Single(c => c.System.Contains("second of two steps"));
        Assert.Contains("Each move's plannedInjects is the most it gets: write no more for a move than it plans, 60 in all at most.", call.Prompt);
        var values = JsonDocument.Parse(call.Schema).RootElement.GetProperty("properties").GetProperty("injects").GetProperty("items").GetProperty("properties").GetProperty("values");
        var required = values.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToList();
        // the Title is the article's name; the Description is its body, written later, so it is not asked for here
        Assert.Contains("SourceType", required);
        Assert.Contains("From Org", required);
        Assert.Contains("Title", required);
        Assert.DoesNotContain("Details", required);
        Assert.Contains("empty for a row that is not a Gallery article", values.GetProperty("properties").GetProperty("From Org").GetProperty("description").GetString());
        Assert.Null(outlined.PlannedInjects);
    }

    /// <summary>
    /// The MSEL's picture can be made again from its scenario, replacing the one it has; a server without an image model says so.
    /// </summary>
    [Fact]
    public async Task GenerateImage_MakesThePictureFromTheScenario()
    {
        var (mselId, planner) = await CreateFromDesign();
        factory.Images.IsConfigured.Returns(false);
        var refused = await Client(planner).PostAsJsonAsync($"/api/msels/{mselId}/image/generate", new MselImageRequest(), JsonOptions, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);

        factory.Images.IsConfigured.Returns(true);
        factory.Images.PhotoAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("data:image/jpeg;base64," + Convert.ToBase64String(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3 }));
        var msel = await Read<Msel>(await Client(planner).PostAsJsonAsync($"/api/msels/{mselId}/image/generate", new MselImageRequest(), JsonOptions, Ct));
        Assert.NotNull(msel.ImageDateModified);
        await factory.Images.Received().PhotoAsync(Arg.Is<string>(s => s.Contains("Two cables are cut.")), Arg.Any<CancellationToken>());

        // made again with the planner's direction, it replaces the picture rather than adding one
        await Read<Msel>(await Client(planner).PostAsJsonAsync($"/api/msels/{mselId}/image/generate", new MselImageRequest { Prompt = "Show the cable ship at night." }, JsonOptions, Ct));
        // the planner's direction leads the prompt, which an image model weights most, and the scene follows as the setting
        await factory.Images.Received().PhotoAsync(Arg.Is<string>(s =>
            s.StartsWith("An establishing shot for a cyber exercise: Show the cable ship at night. Setting: ") && s.Contains("Two cables are cut.")), Arg.Any<CancellationToken>());
        await using var db = NewContext();
        Assert.Equal(1, await db.MselImages.CountAsync(i => i.MselId == mselId, Ct));

        // the browser keeps the picture but asks whether it changed: the same bytes answer 304, new ones 200
        var first = await Client(planner).GetAsync($"/api/msels/{mselId}/image", Ct);
        Assert.True(first.Headers.CacheControl.NoCache && first.Headers.CacheControl.Private, first.Headers.CacheControl.ToString());
        var again = new HttpRequestMessage(HttpMethod.Get, $"/api/msels/{mselId}/image");
        again.Headers.IfNoneMatch.Add(first.Headers.ETag);
        Assert.Equal(HttpStatusCode.NotModified, (await Client(planner).SendAsync(again, Ct)).StatusCode);
        var stranger = await Actor().WithSystemPermissions(SystemPermission.UseAi, SystemPermission.CreateMsels).SeedAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await Client(stranger).PostAsJsonAsync($"/api/msels/{mselId}/image/generate", new MselImageRequest(), JsonOptions, Ct)).StatusCode);
    }

    /// <summary>
    /// The read-in notice is an Information row and the facilitator's notes are Facilitation rows, which show only the columns
    /// marked for them; a drafted MSEL marks its title and Expected Actions for both, where the template marks none.
    /// </summary>
    [Fact]
    public async Task Create_MarksTheColumnsInformationAndFacilitationRowsShow()
    {
        var (mselId, _) = await CreateFromDesign();

        await using var db = NewContext();
        var fields = await db.DataFields.Where(f => f.MselId == mselId).ToListAsync(Ct);
        Assert.Equal(["Expected Actions", "Title"], fields.Where(f => f.IsInformationField).Select(f => f.Name).OrderBy(n => n));
        Assert.Equal(["Expected Actions", "Title"], fields.Where(f => f.IsFacilitationField).Select(f => f.Name).OrderBy(n => n));
    }

    /// <summary>A drafted MSEL shows each row's source type on the scenario events list and its default tab.</summary>
    [Fact]
    public async Task Create_ShowsTheSourceTypeOnTheScenarioEventList()
    {
        var (mselId, _) = await CreateFromDesign();

        await using var db = NewContext();
        var sourceType = await db.DataFields.SingleAsync(f => f.MselId == mselId && f.GalleryArticleParameter == "SourceType", Ct);
        Assert.True(sourceType.OnScenarioEventList);
        Assert.True(sourceType.IsShownOnDefaultTab);
    }

    /// <summary>
    /// The Assessor View lists only the columns marked for it, so a drafted MSEL whose template marks none marks the title,
    /// Expected Actions, the competencies and the recipient, never the sender, and shows each row's move and time.
    /// </summary>
    [Fact]
    public async Task Create_MarksTheColumnsTheAssessorViewShows()
    {
        var template = await SeedTemplate();
        await Seed(
            TestData.DataField(template.Id, name: "Competencies", dataType: DataFieldType.Competency, displayOrder: 2),
            TestData.DataField(template.Id, name: "From Org", dataType: DataFieldType.Organization, displayOrder: 3),
            TestData.DataField(template.Id, name: "To Org", dataType: DataFieldType.Organization, displayOrder: 4));
        var (mselId, _) = await CreateFromDesign(template);

        await using var db = NewContext();
        var fields = await db.DataFields.Where(f => f.MselId == mselId).ToListAsync(Ct);
        Assert.Equal(["Competencies", "Expected Actions", "Title", "To Org"], fields.Where(f => f.IsAssessorVisible).Select(f => f.Name).OrderBy(n => n));
        var msel = await db.Msels.SingleAsync(m => m.Id == mselId, Ct);
        Assert.True(msel.ShowMoveOnAssessorView && msel.ShowTimeOnAssessorView);
    }

    /// <summary>
    /// A design without teams is not one to review: the planner is told to draft again, as a 400 with the reason, rather than
    /// shown an empty design.
    /// </summary>
    [Fact]
    public async Task Design_WithNoTeams_AsksThePlannerToDraftAgain()
    {
        var empty = System.Text.Json.Nodes.JsonNode.Parse(Design())!.AsObject();
        empty["teams"] = new System.Text.Json.Nodes.JsonArray();
        Answer(empty.ToJsonString());
        var template = await SeedTemplate();
        var planner = await Planner();

        var response = await Client(planner).PostAsJsonAsync("/api/msels/ai-draft/design", new MselDraftRequest { TemplateMselId = template.Id, Prompt = "Cables" }, JsonOptions, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("could not be read: it has no teams. Draft again", await response.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>
    /// A preview makes the picture as generate does but saves nothing, so the planner sees it before keeping it, and needs
    /// the same edit rights.
    /// </summary>
    [Fact]
    public async Task ImagePreview_MakesThePictureWithoutSavingIt()
    {
        var (mselId, planner) = await CreateFromDesign();
        factory.Images.IsConfigured.Returns(true);
        factory.Images.PhotoAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("data:image/jpeg;base64," + Convert.ToBase64String(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 9, 9, 9 }));

        var preview = await Read<MselImagePreview>(await Client(planner).PostAsJsonAsync($"/api/msels/{mselId}/image/preview", new MselImageRequest { Prompt = "The port at dawn." }, JsonOptions, Ct));

        Assert.StartsWith("data:image/jpeg;base64,", preview.Image);
        await factory.Images.Received().PhotoAsync(Arg.Is<string>(s => s.Contains("The port at dawn. Setting: ")), Arg.Any<CancellationToken>());
        await using var db = NewContext();
        Assert.False(await db.MselImages.AnyAsync(i => i.MselId == mselId, Ct));
        var stranger = await Actor().WithSystemPermissions(SystemPermission.UseAi, SystemPermission.CreateMsels).SeedAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await Client(stranger).PostAsJsonAsync($"/api/msels/{mselId}/image/preview", new MselImageRequest(), JsonOptions, Ct)).StatusCode);
    }

    /// <summary>A long scene is cut at a sentence end, so the image model reads all of what it is given.</summary>
    [Theory]
    [InlineData("Short scene.", 300, "Short scene.")]
    [InlineData("First sentence here. Second sentence that runs on and on.", 30, "First sentence here.")]
    [InlineData("one two three four five six seven", 15, "one two three")]
    public void ImageScene_IsCutAtASentenceEnd(string text, int length, string expected) =>
        Assert.Equal(expected, MselImageService.Shorten(text, length));

    /// <summary>
    /// A design's description longer than the 600 characters a MSEL's description holds is cut at a sentence end, with a note,
    /// so the MSEL's form can show and save it.
    /// </summary>
    [Fact]
    public async Task Design_CutsALongDescriptionToWhatTheMselHolds()
    {
        var design = System.Text.Json.Nodes.JsonNode.Parse(Design())!.AsObject();
        design["description"] = string.Concat(Enumerable.Repeat("The CPT hunts the actor across the plant network. ", 20));
        Answer(design.ToJsonString());
        var template = await SeedTemplate();
        var planner = await Planner();

        var result = await Read<MselDraftResult>(await Client(planner).PostAsJsonAsync("/api/msels/ai-draft/design", new MselDraftRequest { TemplateMselId = template.Id, Prompt = "Cables" }, JsonOptions, Ct));

        Assert.True(result.Draft.Description.Length <= MselDraftRules.MaxDescription);
        Assert.EndsWith("network.", result.Draft.Description);
        Assert.Contains(result.Warnings, w => w.StartsWith("Shortened the description"));
    }

    /// <summary>
    /// The browser may choose the new MSEL's ID, so it can open the MSEL's page before the MSEL exists; an ID already taken
    /// is not reused, and the MSEL gets a new one.
    /// </summary>
    [Fact]
    public async Task Create_TakesTheIdTheBrowserChose()
    {
        var template = await SeedTemplate();
        var planner = await Planner();
        var design = await Read<MselDraftResult>(await Client(planner).PostAsJsonAsync("/api/msels/ai-draft/design", new MselDraftRequest { TemplateMselId = template.Id, Prompt = "Cables" }, JsonOptions, Ct));
        var chosen = Guid.NewGuid();

        var created = await Read<MselImportResult>(await Client(planner).PostAsJsonAsync("/api/msels/ai-draft/create",
            new MselDesignBuild { MselId = chosen, TemplateMselId = template.Id, Prompt = "Cables", Draft = design.Draft }, JsonOptions, Ct));
        Assert.Equal(chosen, created.Msel.Id);

        var again = await Read<MselImportResult>(await Client(planner).PostAsJsonAsync("/api/msels/ai-draft/create",
            new MselDesignBuild { MselId = chosen, TemplateMselId = template.Id, Prompt = "Cables", Draft = design.Draft }, JsonOptions, Ct));
        Assert.NotEqual(chosen, again.Msel.Id);
    }

    /// <summary>Steps run in order, and only the drafting user, or an EditMsels holder, runs them.</summary>
    [Fact]
    public async Task Steps_RunInOrderForTheirOwner()
    {
        var (mselId, planner) = await CreateFromDesign();
        var stranger = await Actor().WithSystemPermissions(SystemPermission.UseAi, SystemPermission.CreateMsels).SeedAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await Client(stranger).PostAsync($"/api/msels/{mselId}/ai-draft/injects", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Client(planner).PostAsync($"/api/msels/{mselId}/ai-draft/finish", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Client(planner).PostAsync($"/api/msels/{mselId}/ai-draft/articles/{Guid.NewGuid()}", null, Ct)).StatusCode);
    }

    /// <summary>
    /// Anyone who may read the MSEL sees where its build stands, so a team member is not offered a MSEL mid-build as
    /// finished; someone who may not read it is refused, and a reader still may not take a step.
    /// </summary>
    [Fact]
    public async Task Status_IsReadByAnyoneWhoMayViewTheMsel()
    {
        var (mselId, planner) = await CreateFromDesign();
        TeamEntity team;
        await using (var db = NewContext())
            team = await db.Teams.FirstAsync(t => t.MselId == mselId, Ct);
        var member = await Actor().OnTeam(team).SeedAsync();
        var stranger = await Actor().SeedAsync();

        var status = await Read<MselBuildStatus>(await Client(member).GetAsync($"/api/msels/{mselId}/ai-draft", Ct));
        Assert.Equal(MselBuildStage.Injects, status.Stage);
        Assert.Equal(HttpStatusCode.Forbidden, (await Client(stranger).GetAsync($"/api/msels/{mselId}/ai-draft", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Client(member).PostAsync($"/api/msels/{mselId}/ai-draft/injects", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Client(member).PostAsync($"/api/msels/{mselId}/ai-draft/finish", null, Ct)).StatusCode);
    }

    /// <summary>
    /// One tab builds a MSEL at a time: another tab of the same planner, or a request that does not say which tab it is, is
    /// refused and told why, until it takes the build over; then the first tab is the one refused.
    /// </summary>
    [Fact]
    public async Task Build_RunsInOneTabAtATime_UntilAnotherTakesItOver()
    {
        Open("tab-a", "tab-b");
        var (mselId, planner) = await CreateFromDesign();
        var client = Client(planner);

        var builder = await Read<MselBuildBuilder>(await client.PostAsync($"/api/msels/{mselId}/ai-draft/claim?connectionId=tab-a", null, Ct));
        Assert.Equal(planner.Id, builder.UserId);

        var other = await client.PostAsync($"/api/msels/{mselId}/ai-draft/injects?connectionId=tab-b", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, other.StatusCode);
        Assert.Contains("You are building this MSEL with AI in another tab. Take over to build it here.", await other.Content.ReadAsStringAsync(Ct));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"/api/msels/{mselId}/ai-draft/injects", null, Ct)).StatusCode);
        Assert.Equal(planner.Id, (await Read<MselBuildStatus>(await client.GetAsync($"/api/msels/{mselId}/ai-draft", Ct))).Builder.UserId);
        // nothing was written by the refused requests
        Assert.DoesNotContain(_calls, c => !c.System.Contains("first of two steps"));

        await Read<MselBuildBuilder>(await client.PostAsync($"/api/msels/{mselId}/ai-draft/claim?connectionId=tab-b&takeOver=true", null, Ct));

        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"/api/msels/{mselId}/ai-draft/injects?connectionId=tab-a", null, Ct)).StatusCode);
        Assert.Equal("Articles", (await Read<MselBuildStatus>(await client.PostAsync($"/api/msels/{mselId}/ai-draft/injects?connectionId=tab-b", null, Ct))).Stage);
    }

    /// <summary>Another person building the MSEL is named, and an EditMsels holder may take the build over.</summary>
    [Fact]
    public async Task Build_NamesWhoElseIsBuildingIt()
    {
        Open("grace", "mine");
        var (mselId, planner) = await CreateFromDesign();
        var editor = await Actor().WithName("Grace Hopper").WithSystemPermissions(SystemPermission.UseAi, SystemPermission.EditMsels).SeedAsync();

        await Read<MselBuildBuilder>(await Client(editor).PostAsync($"/api/msels/{mselId}/ai-draft/claim?connectionId=grace", null, Ct));

        var refused = await Client(planner).PostAsync($"/api/msels/{mselId}/ai-draft/claim?connectionId=mine", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("Grace Hopper is building this MSEL with AI. Take over to build it here.", await refused.Content.ReadAsStringAsync(Ct));
        Assert.Equal("Grace Hopper", (await Read<MselBuildStatus>(await Client(planner).GetAsync($"/api/msels/{mselId}/ai-draft", Ct))).Builder.UserName);
    }

    /// <summary>A tab that stops frees the build for another; a finished build is no tab's, and cannot be claimed.</summary>
    [Fact]
    public async Task Build_IsFreedWhenItStopsOrFinishes()
    {
        Open("tab-a", "tab-b", "tab-c");
        var (mselId, planner) = await CreateFromDesign();
        var client = Client(planner);
        await Read<MselBuildBuilder>(await client.PostAsync($"/api/msels/{mselId}/ai-draft/claim?connectionId=tab-a", null, Ct));

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/msels/{mselId}/ai-draft/claim?connectionId=tab-a", Ct)).StatusCode);
        Assert.Null((await Read<MselBuildStatus>(await client.GetAsync($"/api/msels/{mselId}/ai-draft", Ct))).Builder);

        // another tab continues it, claiming it with its first step
        await Read<MselBuildStatus>(await client.PostAsync($"/api/msels/{mselId}/ai-draft/injects?connectionId=tab-b", null, Ct));
        Assert.Equal(planner.Id, (await Read<MselBuildStatus>(await client.GetAsync($"/api/msels/{mselId}/ai-draft", Ct))).Builder.UserId);
        var finished = await Read<MselBuildStatus>(await client.PostAsync($"/api/msels/{mselId}/ai-draft/finish?connectionId=tab-b", null, Ct));

        Assert.Null(finished.Stage);
        Assert.Null(finished.Builder);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"/api/msels/{mselId}/ai-draft/claim?connectionId=tab-c", null, Ct)).StatusCode);
    }

    /// <summary>
    /// A copy, or an exported and imported file, of a MSEL whose build has not finished is a MSEL as it is now: the build's
    /// state names the source's rows and teams, so it is not carried over.
    /// </summary>
    [Fact]
    public async Task CopyAndImport_OfAnUnfinishedBuild_CarryNoBuild()
    {
        var (mselId, planner) = await CreateFromDesign();
        var client = Client(planner);
        Assert.NotNull((await Read<MselBuildStatus>(await client.GetAsync($"/api/msels/{mselId}/ai-draft", Ct))).Stage);

        var copy = await Read<Msel>(await client.PostAsync($"/api/msels/{mselId}/copy", null, Ct));
        // downloading a MSEL's file is an administrator's
        var download = await RootClient.GetAsync($"/api/msels/{mselId}/json", Ct);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(await download.Content.ReadAsStringAsync(Ct), System.Text.Encoding.UTF8, "application/json"), "ToUpload", "msel.json");
        var imported = await Read<Msel>(await RootClient.PostAsync("/api/msels/json", form, Ct));

        await using var db = NewContext();
        foreach (var id in new[] { copy.Id, imported.Id })
        {
            var msel = await db.Msels.SingleAsync(m => m.Id == id, Ct);
            Assert.Null(msel.AiDraftStage);
            Assert.Null(msel.AiDraft);
        }
        Assert.NotNull((await db.Msels.SingleAsync(m => m.Id == mselId, Ct)).AiDraftStage);
    }

    // the tabs' hub connections, as the hub marks them open when they connect
    private void Open(params string[] connectionIds)
    {
        var claims = factory.Services.GetRequiredService<MselBuildClaims>();
        foreach (var id in connectionIds)
            claims.Connected(id);
    }

    /// <summary>
    /// A facilitation row the model gave Gallery article columns, such as a controller's step marked as orders, is not an
    /// article: it loses those columns and goes to no application, the draft says so, and no article is written for it.
    /// </summary>
    [Fact]
    public async Task Injects_KeepGalleryArticleColumnsOffFacilitationRows()
    {
        var template = TestData.Msel(isTemplate: true);
        template.UseGallery = true;
        var excon = TestData.Team(template.Id);
        excon.ShortName = "EXCON";
        var source = TestData.DataField(template.Id, name: "Source Type", displayOrder: 2);
        source.GalleryArticleParameter = "SourceType";
        await Seed(template, excon, TestData.DataField(template.Id, name: "Title", displayOrder: 1), source);
        _injects = JsonSerializer.Serialize(new
        {
            moves = new object[] { new { moveNumber = 0 }, new { moveNumber = 1, situationDescription = "<p>Outage.</p>" } },
            injects = new object[]
            {
                new { minutes = 5, eventType = "Inject", card = "Exercise Control", values = new Dictionary<string, string> { ["Title"] = "Cables cut", ["Source Type"] = "News" } },
                new { minutes = 70, eventType = "Facilitation", values = new Dictionary<string, string> { ["Title"] = "EXCON: collect the assessment", ["Source Type"] = "Orders" } }
            },
            readIn = "<p>Read this.</p>"
        });
        var (mselId, planner) = await CreateFromDesign(template);

        var status = await Read<MselBuildStatus>(await Client(planner).PostAsync($"/api/msels/{mselId}/ai-draft/injects", null, Ct));

        Assert.Contains(status.Warnings, w => w == "Took the Gallery article columns off 1 facilitation or information row: only injects are articles.");
        Assert.Equal(["Cables cut"], status.Articles.Select(a => a.Name));
        await using var db = NewContext();
        var events = await db.ScenarioEvents.Include(e => e.DataValues).ThenInclude(v => v.DataField)
            .Where(e => e.MselId == mselId && e.ScenarioEventType == EventType.Facilitation).ToListAsync(Ct);
        var step = events.Single(e => e.DataValues.Any(v => v.Value == "EXCON: collect the assessment"));
        Assert.Null(step.IntegrationTarget);
        Assert.DoesNotContain(step.DataValues, v => v.DataField.Name == "Source Type" && !string.IsNullOrEmpty(v.Value));
    }

    private async Task<(Guid MselId, TestActor Planner)> CreateFromDesign(bool useCite = false) => await CreateFromDesign(await SeedTemplate(useCite));

    private async Task<(Guid MselId, TestActor Planner)> CreateFromDesign(MselEntity template)
    {
        var planner = await Planner();
        var design = await Read<MselDraftResult>(await Client(planner).PostAsJsonAsync("/api/msels/ai-draft/design", new MselDraftRequest { TemplateMselId = template.Id, Prompt = "Cables" }, JsonOptions, Ct));
        var build = new MselDesignBuild
        {
            TemplateMselId = template.Id,
            Prompt = "Cables",
            Draft = design.Draft,
            Answers = design.Questions.Select(q => new MselDesignAnswer { Question = q.Question, Answer = q.Suggested }).ToList()
        };
        var created = await Read<MselImportResult>(await Client(planner).PostAsJsonAsync("/api/msels/ai-draft/create", build, JsonOptions, Ct));
        return (created.Msel.Id, planner);
    }

    private Task<TestActor> Planner() => Actor().WithSystemPermissions(SystemPermission.UseAi, SystemPermission.CreateMsels).SeedAsync();

    // a Gallery template with team EXCON and the Title column
    private async Task<MselEntity> SeedTemplate(bool useCite = false)
    {
        var template = TestData.Msel(isTemplate: true);
        template.UseGallery = true;
        template.UseCite = useCite;
        var excon = TestData.Team(template.Id);
        excon.ShortName = "EXCON";
        await Seed(template, excon, TestData.DataField(template.Id, name: "Title", displayOrder: 1));
        return template;
    }

    // answers every call with the given design, for the tests that give it something to say
    private void Answer(string design) =>
        _model.InvokeToolAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<System.Text.Json.Nodes.JsonObject>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var system = call.ArgAt<string>(0);
                _calls.Add((system, call.ArgAt<string>(1), call.ArgAt<System.Text.Json.Nodes.JsonObject>(4).ToJsonString()));
                return JsonDocument.Parse(system.Contains("first of two steps") ? design : _injects ?? Injects()).RootElement.Clone();
            });

    private static string Design(string citeAssessment = null, int[] plannedInjects = null) =>
        JsonSerializer.Serialize(new
        {
            citeAssessment,
            name = "Deep Bite",
            description = "Cables are cut.",
            durationMinutes = 120,
            scenario = new { problem = "Two cables are cut.", premise = "An anchor dragged.", environment = "Island state", escalationCeiling = "No loss of life" },
            objectives = new[] { new { id = "O1", task = "Lead the response", condition = "Outages", standard = "A lead in 30 minutes" } },
            moves = new[]
            {
                new { moveNumber = 0, description = "Start", situationDescription = "Outage", startMinutes = 0, situationTime = "2026-03-04T08:00:00Z", purpose = "Choose a lead", plannedInjects = plannedInjects?[0] },
                new { moveNumber = 1, description = "Next day", situationDescription = "Press", startMinutes = 60, situationTime = "2026-03-05T09:00:00Z", purpose = "Pressure", plannedInjects = plannedInjects?[1] }
            },
            teams = new[] { new { name = "Security operations", shortName = "SOC", description = "Watches the network.", duties = new[] { "Incident Lead", "Scribe" } } },
            organizations = Array.Empty<object>(),
            cards = new[] { new { name = "Exercise Control", description = "Read-in" } },
            questions = new[] { new { question = "Should the outage reach the hospital?", why = "Sets the stakes", suggested = "Stop at the port" } }
        });

    private static string Injects() =>
        JsonSerializer.Serialize(new
        {
            moves = new object[]
            {
                new { moveNumber = 0, expectedDecisions = new[] { "Decide who leads" } },
                new { moveNumber = 1, situationDescription = "<h4>Outage</h4><p>The islands lose internet.</p>", expectedDecisions = new[] { "Decide who leads" } }
            },
            injects = new object[]
            {
                new { minutes = 5, eventType = "Inject", card = "Exercise Control", values = new Dictionary<string, string> { ["Title"] = "Cables cut", ["SourceType"] = "News" } },
                new { minutes = 70, eventType = "Facilitation", values = new Dictionary<string, string> { ["Title"] = "Check in" } }
            },
            readIn = "<p>Read this.</p>"
        });

    private async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, Ct);
    }
}
