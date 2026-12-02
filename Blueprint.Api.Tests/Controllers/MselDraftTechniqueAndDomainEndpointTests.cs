// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Tests.Support;
using Blueprint.Api.ViewModels;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Blueprint.Api.Tests.Controllers;

/// <summary>
/// What a drafted MSEL keeps of the scenario data the model writes beyond its text: the organizations' and teams' domains
/// from the indicator set, and the ATT&amp;CK techniques the injects show, which go into the MSEL's pool and its technique column.
/// </summary>
public class MselDraftTechniqueAndDomainEndpointTests(DatabaseFixture fixture, AiEnabledFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<AiEnabledFactory>
{
    /// <summary>An organization gets the domain the indicator set wrote for it, one set by hand is kept, and a domain anyone could register is refused.</summary>
    [Fact]
    public async Task Import_FillsEmptyDomainsFromTheIndicatorSet()
    {
        var template = TestData.Msel(isTemplate: true);
        var kept = TestData.Organization(template.Id);
        kept.ShortName = "HAND";
        kept.Domain = "hand.example.com";
        var team = TestData.Team(template.Id);
        team.ShortName = "SOC";
        await Seed(template, kept, team, TestData.DataField(template.Id, name: "Title", displayOrder: 1));
        var planner = await Actor().WithSystemPermissions(SystemPermission.CreateMsels, SystemPermission.UseAi).SeedAsync();
        var draft = Draft(new { organization = "ACME", domain = "Acme.Example.COM" }, new { organization = "HAND", domain = "other.example.com" },
            new { organization = "BAD", domain = "real-company.com" }, new { organization = "SOC", domain = "soc.example.org" });

        var result = await Import(planner, template, draft);

        await using var db = NewContext();
        var organizations = await db.Organizations.Where(o => o.MselId == result.Msel.Id).ToDictionaryAsync(o => o.ShortName, o => o.Domain, Ct);
        Assert.Equal("acme.example.com", organizations["ACME"]);
        Assert.Equal("hand.example.com", organizations["HAND"]);
        Assert.Null(organizations["BAD"]);
        Assert.Equal("soc.example.org", await db.Teams.Where(t => t.MselId == result.Msel.Id && t.ShortName == "SOC").Select(t => t.Domain).SingleAsync(Ct));
    }

    /// <summary>A technique a loaded release has goes into the pool and the inject's technique column; one it lacks is left out and reported.</summary>
    [Fact]
    public async Task Import_PutsKnownTechniquesInThePoolAndTheInjectsColumn()
    {
        var (template, release) = await SeedTemplate(withColumn: true, withRelease: true);
        var planner = await Actor().WithSystemPermissions(SystemPermission.CreateMsels, SystemPermission.UseAi).SeedAsync();

        var result = await Import(planner, template, Draft(techniques: ["T1059 Command and Scripting Interpreter", "T9999 Made up"]));

        await using var db = NewContext();
        var pooled = await db.MselTechniques.Where(m => m.MselId == result.Msel.Id).Select(m => m.Technique.ExternalId).ToListAsync(Ct);
        Assert.Equal(["T1059"], pooled);
        var value = await db.DataValues
            .Where(v => v.ScenarioEvent.MselId == result.Msel.Id && v.DataField.DataType == DataFieldType.AttackTechnique)
            .Select(v => v.Value).SingleAsync(Ct);
        Assert.Equal("T1059", value);
        var note = Assert.Single(result.Changes, c => c.Field == "techniques");
        Assert.Contains("T9999", note.Message);
        Assert.DoesNotContain("T1059", note.Message);
    }

    /// <summary>A MSEL's pool takes each domain from one release, the one it already has.</summary>
    [Fact]
    public async Task Import_KeepsToTheReleaseTheTemplatesPoolUses()
    {
        var (template, release) = await SeedTemplate(withColumn: true, withRelease: true);
        // a newer release of the same domain that the template's pool does not use
        var newer = new TechniqueReleaseEntity
        {
            Id = Guid.NewGuid(), Domain = release.Domain, Name = "Attack Catalog", Version = "19.0", ReleaseDate = release.ReleaseDate.Value.AddYears(1), IsDefensive = false
        };
        var newerTechnique = new TechniqueEntity { Id = Guid.NewGuid(), TechniqueReleaseId = newer.Id, ExternalId = "T1059", Name = "Command and Scripting Interpreter" };
        var old = release.Techniques.Single();
        await Seed(newer, newerTechnique, new MselTechniqueEntity(template.Id, old.Id) { Id = Guid.NewGuid() });
        var planner = await Actor().WithSystemPermissions(SystemPermission.CreateMsels, SystemPermission.UseAi).SeedAsync();

        var result = await Import(planner, template, Draft(techniques: ["T1059 Command and Scripting Interpreter"]));

        await using var db = NewContext();
        var pooled = await db.MselTechniques.Where(m => m.MselId == result.Msel.Id).Select(m => m.TechniqueId).ToListAsync(Ct);
        Assert.Equal([old.Id], pooled);
        Assert.DoesNotContain(result.Changes, c => c.Field == "techniques");
    }

    /// <summary>With no technique release loaded nothing is added, and the planner is told why.</summary>
    [Fact]
    public async Task Import_WithNoReleaseLoaded_SaysSoAndAddsNothing()
    {
        var (template, _) = await SeedTemplate(withColumn: true, withRelease: false);
        var planner = await Actor().WithSystemPermissions(SystemPermission.CreateMsels, SystemPermission.UseAi).SeedAsync();

        var result = await Import(planner, template, Draft(techniques: ["T1059 Command and Scripting Interpreter"]));

        await using var db = NewContext();
        Assert.Empty(await db.MselTechniques.Where(m => m.MselId == result.Msel.Id).ToListAsync(Ct));
        Assert.Contains(result.Changes, c => c.Field == "techniques" && c.Message.Contains("No technique release is loaded"));
    }

    /// <summary>
    /// A template with no attack technique column still gets the techniques in the MSEL's pool; no column is added, so each
    /// inject keeps them in its text.
    /// </summary>
    [Fact]
    public async Task Import_WithoutATechniqueColumn_PoolsTheTechniquesAndKeepsThemInTheText()
    {
        var (template, release) = await SeedTemplate(withColumn: false, withRelease: true);
        var planner = await Actor().WithSystemPermissions(SystemPermission.CreateMsels, SystemPermission.UseAi).SeedAsync();

        var result = await Import(planner, template, Draft(techniques: ["T1059 Command and Scripting Interpreter"]));

        await using var db = NewContext();
        var pooled = await db.MselTechniques.Where(m => m.MselId == result.Msel.Id).Select(m => m.Technique).ToListAsync(Ct);
        Assert.Equal("T1059", Assert.Single(pooled).ExternalId);
        Assert.Equal(release.Id, pooled[0].TechniqueReleaseId);
        Assert.DoesNotContain(await db.DataFields.Where(f => f.MselId == result.Msel.Id).ToListAsync(Ct), f => f.DataType == DataFieldType.AttackTechnique);
        Assert.Contains(result.Changes, c => c.Field == "techniques" && c.Message.Contains("no attack technique column"));
    }

    // a template with a Title column, optionally a technique column, and optionally a loaded release with T1059
    private async Task<(MselEntity, TechniqueReleaseEntity)> SeedTemplate(bool withColumn, bool withRelease)
    {
        var template = TestData.Msel(isTemplate: true);
        var entities = new List<object> { template, TestData.DataField(template.Id, name: "Title", displayOrder: 1) };
        if (withColumn)
            entities.Add(TestData.DataField(template.Id, dataType: DataFieldType.AttackTechnique, name: "Techniques", displayOrder: 2));
        TechniqueReleaseEntity release = null;
        if (withRelease)
        {
            release = new TechniqueReleaseEntity
            {
                Id = Guid.NewGuid(), Domain = "attacks-" + Guid.NewGuid().ToString("N")[..8], Name = "Attack Catalog", Version = "18.0",
                ReleaseDate = new DateTime(2025, 10, 28, 0, 0, 0, DateTimeKind.Utc), IsDefensive = false
            };
            var technique = new TechniqueEntity { Id = Guid.NewGuid(), TechniqueReleaseId = release.Id, ExternalId = "T1059", Name = "Command and Scripting Interpreter" };
            entities.AddRange([release, technique]);
            release.Techniques.Add(technique);
        }
        await Seed([.. entities]);
        return (template, release);
    }

    private async Task<MselImportResult> Import(TestActor planner, MselEntity template, string draftJson)
    {
        var draft = JsonSerializer.Deserialize<MselDraft>(draftJson, JsonOptions);
        draft.Design = new MselDraftDesign { Format = "Discussion", CiteAssessment = "None" };
        var response = await Client(planner).PostAsJsonAsync("/api/msels/ai-draft/import", new MselDraftImport { TemplateMselId = template.Id, Draft = draft }, JsonOptions, Ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<MselImportResult>(JsonOptions, Ct);
    }

    private static string Draft(params object[] domains) => Draft(domains, null);

    private static string Draft(object[] domains = null, string[] techniques = null) =>
        JsonSerializer.Serialize(new
        {
            name = "Deep Bite",
            description = "Cables are cut.",
            durationMinutes = 120,
            moves = new object[]
            {
                new { moveNumber = 0, description = "Start", situationDescription = "The islands lose internet.", startMinutes = 0 },
                new { moveNumber = 1, description = "Press", situationDescription = "Reporters call.", startMinutes = 60 }
            },
            teams = Array.Empty<object>(),
            organizations = new[]
            {
                new { name = "Acme", shortName = "ACME", description = "A company." },
                new { name = "Bad", shortName = "BAD", description = "A company." }
            },
            injects = new object[]
            {
                new
                {
                    minutes = 5, eventType = "Inject", values = new Dictionary<string, string> { ["Title"] = "Outage" },
                    techniques = techniques ?? Array.Empty<string>()
                }
            },
            readIn = "<p>Read this.</p>",
            indicators = new { domains = domains ?? Array.Empty<object>() }
        });
}
