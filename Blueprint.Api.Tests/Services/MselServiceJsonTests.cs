// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Blueprint.Api.Automation;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Tests.Support;
using Blueprint.Api.ViewModels;
using Cite.Api.Client;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

// Cite.Api.Client declares a SystemPermission of its own, so the name is ambiguous in any file that
// reaches for CITE as well as blueprint's own permissions - as the import tests do.
using SystemPermission = Blueprint.Api.Data.Enumerations.SystemPermission;

namespace Blueprint.Api.Tests.Services;

/// <summary><c>GET api/msels/{id}/json</c>, <c>POST api/msels/json</c> and <c>POST api/msels/json/import</c> - how a MSEL is
/// moved between installations, and the report of what an import changed.</summary>
public class MselServiceJsonTests(DatabaseFixture fixture, BlueprintAppFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<BlueprintAppFactory>
{
    // ---------------------------------------------------------------------------------------------
    // Download
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Download_ReturnsTheMselAsAFileNamedAfterIt()
    {
        var msel = TestData.Msel();
        await Seed(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Client(actor).GetAsync($"/api/msels/{msel.Id}/json", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/octet-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal($"{msel.Name}.json", response.Content.Headers.ContentDisposition?.FileName?.Trim('"'));

        var exported = await ReadExport(response);
        Assert.Equal(msel.Id, exported.GetProperty("Id").GetGuid());
        Assert.Equal(msel.Name, exported.GetProperty("Name").GetString());
    }

    /// <summary>
    /// A MSEL whose name already ends in <c>.json</c> is not given a second suffix.
    /// </summary>
    [Fact]
    public async Task Download_OfAMselAlreadyNamedDotJson_DoesNotAppendASecondSuffix()
    {
        var msel = TestData.Msel();
        msel.Name = "already-named.json";
        await Seed(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Client(actor).GetAsync($"/api/msels/{msel.Id}/json", Ct);

        Assert.Equal("already-named.json", response.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
    }

    /// <summary>
    /// The export carries the graph, not just the MSEL row - that is what makes it a transfer format.
    /// </summary>
    [Fact]
    public async Task Download_CarriesTheWholeGraph()
    {
        var msel = TestData.Msel();
        await Seed(msel);
        var team = TestData.Team(msel.Id);
        var move = new MoveEntity { Id = Guid.NewGuid(), MselId = msel.Id, MoveNumber = 3, Description = "move three" };
        var organization = TestData.Organization(msel.Id);
        var dataField = new DataFieldEntity
        {
            Id = Guid.NewGuid(),
            MselId = msel.Id,
            Name = "Headline",
            DataType = DataFieldType.String,
            DisplayOrder = 1
        };
        await Seed(team, move, organization, dataField);
        var scenarioEvent = new ScenarioEventEntity { Id = Guid.NewGuid(), MselId = msel.Id, GroupOrder = 1 };
        await Seed(scenarioEvent);
        var dataValue = new DataValueEntity
        {
            Id = Guid.NewGuid(),
            ScenarioEventId = scenarioEvent.Id,
            DataFieldId = dataField.Id,
            Value = "the headline"
        };
        await Seed(dataValue);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var exported = await ReadExport(await Client(actor).GetAsync($"/api/msels/{msel.Id}/json", Ct));

        Assert.Equal(team.Id, Single(exported, "Teams").GetProperty("Id").GetGuid());
        Assert.Equal(3, Single(exported, "Moves").GetProperty("MoveNumber").GetInt32());
        Assert.Equal(organization.Id, Single(exported, "Organizations").GetProperty("Id").GetGuid());
        Assert.Equal("Headline", Single(exported, "DataFields").GetProperty("Name").GetString());

        var exportedEvent = Single(exported, "ScenarioEvents");
        Assert.Equal("the headline", Single(exportedEvent, "DataValues").GetProperty("Value").GetString());
    }

    /// <summary>A file carries a MSEL's automation tasks, chained as they were, and none of their secrets.</summary>
    [Fact]
    public async Task Download_ThenUpload_CarriesTheAutomationTasks_WithoutTheirSecrets()
    {
        var msel = TestData.Msel();
        await Seed(msel);
        var scenarioEvent = TestData.ScenarioEvent(msel.Id);
        await Seed(scenarioEvent);
        var first = TestData.AutomationTask(msel.Id, scenarioEvent.Id, AutomationAction.core_remote);
        first.Name = "first";
        first.ActionParameters = new() { ["Hosts"] = "h", ["Username"] = "u", ["Cmd"] = "ls" };
        first.SecretParameters = "{\"PrivateKey\":\"enc:v1:test:abc\"}";
        var second = TestData.AutomationTask(msel.Id, scenarioEvent.Id, trigger: AutomationTrigger.OnSuccess, triggerTaskId: first.Id, displayOrder: 1);
        second.Name = "second";
        second.Score = 15;
        second.UserExecutable = true;
        await Seed(first, second);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels, SystemPermission.CreateMsels).SeedAsync();
        var file = (await ReadExport(await Client(actor).GetAsync($"/api/msels/{msel.Id}/json", Ct))).GetRawText();

        var result = await Import(Client(actor), file);

        Assert.DoesNotContain("enc:v1", file);
        // the file names the secret, so the import can say the task needs it again
        var named = JsonDocument.Parse(file).RootElement.GetProperty("ScenarioEvents")[0].GetProperty("AutomationTasks")
            .EnumerateArray().Single(t => t.GetProperty("Name").GetString() == "first").GetProperty("SecretParameters").GetString();
        Assert.Equal(new Dictionary<string, string> { ["PrivateKey"] = "" }, JsonSerializer.Deserialize<Dictionary<string, string>>(named));
        var tasks = await ReadBack(db => db.AutomationTasks.Where(t => t.MselId == result.Msel.Id).ToListAsync(Ct));
        var copiedFirst = Assert.Single(tasks, t => t.Name == "first");
        var copiedSecond = Assert.Single(tasks, t => t.Name == "second");
        Assert.NotEqual(first.Id, copiedFirst.Id);
        Assert.Equal(copiedFirst.Id, copiedSecond.TriggerTaskId);
        Assert.Equal((15, true), (copiedSecond.Score, copiedSecond.UserExecutable));
        Assert.Null(copiedFirst.SecretParameters);
        Assert.Contains(result.Changes, c => c.Field == "automationTasks" && c.Message.Contains("password or key"));
    }

    /// <summary>
    /// A secret a hand-edited file carries is not stored, in the clear or as another installation's ciphertext: secrets
    /// are entered in Blueprint, which encrypts them.
    /// </summary>
    [Fact]
    public async Task Upload_OfAFileWithSecretValues_StoresNone()
    {
        var msel = TestData.Msel();
        await Seed(msel);
        var scenarioEvent = TestData.ScenarioEvent(msel.Id);
        await Seed(scenarioEvent);
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id, AutomationAction.http_get);
        task.ActionParameters = new() { ["Url"] = "http://localhost:4720/api/health" };
        await Seed(task);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels, SystemPermission.CreateMsels).SeedAsync();
        var file = System.Text.Json.Nodes.JsonNode.Parse(
            (await ReadExport(await Client(actor).GetAsync($"/api/msels/{msel.Id}/json", Ct))).GetRawText())!.AsObject();
        foreach (var exported in file["ScenarioEvents"]!.AsArray().SelectMany(e => e!["AutomationTasks"]!.AsArray()))
            exported!["SecretParameters"] = "{\"Headers\":\"{\\\"Authorization\\\":\\\"Bearer plain\\\"}\"}";

        var result = await Import(Client(actor), file.ToJsonString());

        var stored = await ReadBack(db => db.AutomationTasks.SingleAsync(t => t.MselId == result.Msel.Id, Ct));
        Assert.Null(stored.SecretParameters);
        Assert.Contains(result.Changes, c => c.Field == "automationTasks" && c.Message.StartsWith("1 automation task(s) need a password or key"));
    }

    /// <summary>
    /// A secret a hand-edited file puts among a task's own parameters is dropped as one in its secrets is, so it is not
    /// stored, shown or run in the clear; and so is any parameter the action does not have.
    /// </summary>
    [Fact]
    public async Task Upload_OfASecretAmongTheActionParameters_DropsIt()
    {
        var (actor, file, msel) = await ExportedWithOneHttpTask();
        var exported = file["ScenarioEvents"]![0]!["AutomationTasks"]![0]!;
        exported["ActionParameters"]!["Headers"] = "{\"Authorization\":\"Bearer plain\"}";
        exported["ActionParameters"]!["Unknown"] = "x";

        var result = await Import(Client(actor), file.ToJsonString());

        var stored = await ReadBack(db => db.AutomationTasks.SingleAsync(t => t.MselId == result.Msel.Id, Ct));
        Assert.Equal(new Dictionary<string, string> { ["Url"] = "http://localhost:4720/api/health" }, stored.ActionParameters);
        Assert.Null(stored.SecretParameters);
        Assert.Contains(result.Changes, c => c.Field == "automationTasks" && c.Message.StartsWith("1 automation task(s) need a password or key"));
        Assert.NotEqual(msel.Id, result.Msel.Id);
    }

    /// <summary>
    /// Tasks a hand-edited file chains in a loop would run each other over and over, so each one on the loop runs by hand
    /// instead, and the import says so; a task that only leads into the loop keeps its trigger.
    /// </summary>
    [Fact]
    public async Task Upload_OfTasksWhoseTriggersLoop_MakesThemManual()
    {
        var (actor, file, _) = await ExportedWithOneHttpTask();
        var tasks = file["ScenarioEvents"]![0]!["AutomationTasks"]!.AsArray();
        var a = tasks[0]!.AsObject();
        var b = System.Text.Json.Nodes.JsonNode.Parse(a.ToJsonString())!.AsObject();
        var c = System.Text.Json.Nodes.JsonNode.Parse(a.ToJsonString())!.AsObject();
        (b["Id"], b["Name"]) = (Guid.NewGuid().ToString(), "b");
        (c["Id"], c["Name"]) = (Guid.NewGuid().ToString(), "c");
        a["Name"] = "a";
        a["TriggerCondition"] = (int)AutomationTrigger.OnSuccess;
        a["TriggerTaskId"] = b["Id"]!.GetValue<string>();
        b["TriggerCondition"] = (int)AutomationTrigger.OnCompletion;
        b["TriggerTaskId"] = a["Id"]!.GetValue<string>();
        c["TriggerCondition"] = (int)AutomationTrigger.OnSuccess;
        c["TriggerTaskId"] = a["Id"]!.GetValue<string>();
        tasks.Add(b);
        tasks.Add(c);

        var result = await Import(Client(actor), file.ToJsonString());

        var stored = await ReadBack(db => db.AutomationTasks.Where(t => t.MselId == result.Msel.Id).ToDictionaryAsync(t => t.Name, Ct));
        Assert.Equal((AutomationTrigger.Manual, null), (stored["a"].TriggerCondition, stored["a"].TriggerTaskId));
        Assert.Equal((AutomationTrigger.Manual, null), (stored["b"].TriggerCondition, stored["b"].TriggerTaskId));
        Assert.Equal((AutomationTrigger.OnSuccess, stored["a"].Id), (stored["c"].TriggerCondition, stored["c"].TriggerTaskId));
        Assert.Contains(result.Changes, ch => ch.Message == "a now runs by hand: its triggers led back to it.");
        Assert.Contains(result.Changes, ch => ch.Message == "b now runs by hand: its triggers led back to it.");
    }

    /// <summary>A task whose action this Blueprint does not have is imported disabled, and the import says so.</summary>
    [Fact]
    public async Task Upload_OfATaskWithAnUnknownAction_DisablesIt()
    {
        var (actor, file, _) = await ExportedWithOneHttpTask();
        var exported = file["ScenarioEvents"]![0]!["AutomationTasks"]![0]!;
        exported["Action"] = 9999;
        exported["ActionParameters"]!["Headers"] = "{\"Authorization\":\"Bearer plain\"}";
        exported["SecretParameters"] = "{\"Headers\":\"{\\\"Authorization\\\":\\\"Bearer plain\\\"}\"}";

        var result = await Import(Client(actor), file.ToJsonString());

        var stored = await ReadBack(db => db.AutomationTasks.SingleAsync(t => t.MselId == result.Msel.Id, Ct));
        Assert.False(stored.Enabled);
        // nothing an unknown action carries is kept, secrets least of all
        Assert.Empty(stored.ActionParameters);
        Assert.Null(stored.SecretParameters);
        Assert.Contains(result.Changes, c => c.Field == "automationTasks" && c.Message.Contains("is not one this Blueprint has"));
    }

    /// <summary>
    /// A file's task numbers are brought within what a task can hold, as the editor's save would refuse them, and the
    /// import says so; the Tasks page then reads, rather than overflowing the score.
    /// </summary>
    [Fact]
    public async Task Upload_OfATaskOutsideTheLimits_BringsItWithinThem()
    {
        var (actor, file, _) = await ExportedWithOneHttpTask();
        var exported = file["ScenarioEvents"]![0]!["AutomationTasks"]![0]!;
        exported["Score"] = int.MaxValue;
        exported["Iterations"] = 0;
        exported["DelaySeconds"] = -5;
        exported["TriggerCondition"] = 999;
        var second = System.Text.Json.Nodes.JsonNode.Parse(exported.ToJsonString())!.AsObject();
        second["Id"] = Guid.NewGuid().ToString();
        file["ScenarioEvents"]![0]!["AutomationTasks"]!.AsArray().Add(second);

        var result = await Import(Client(actor), file.ToJsonString());

        var stored = await ReadBack(db => db.AutomationTasks.Where(t => t.MselId == result.Msel.Id).ToListAsync(Ct));
        Assert.All(stored, t => Assert.Equal(
            (AutomationTaskWriter.MaxScore, 1, 0, AutomationTrigger.Manual),
            (t.Score, t.Iterations, t.DelaySeconds, t.TriggerCondition)));
        Assert.Contains(result.Changes, c => c.Message.Contains("brought within its limits"));
        await AssertStatus(System.Net.HttpStatusCode.OK, await Client(actor).GetAsync($"/api/msels/{result.Msel.Id}/participantTasks", Ct));
    }

    private async Task<(TestActor Actor, System.Text.Json.Nodes.JsonObject File, MselEntity Msel)> ExportedWithOneHttpTask()
    {
        var msel = TestData.Msel();
        await Seed(msel);
        var scenarioEvent = TestData.ScenarioEvent(msel.Id);
        await Seed(scenarioEvent);
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id, AutomationAction.http_get);
        task.ActionParameters = new() { ["Url"] = "http://localhost:4720/api/health" };
        await Seed(task);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels, SystemPermission.CreateMsels).SeedAsync();
        var file = System.Text.Json.Nodes.JsonNode.Parse(
            (await ReadExport(await Client(actor).GetAsync($"/api/msels/{msel.Id}/json", Ct))).GetRawText())!.AsObject();
        return (actor, file, msel);
    }

    /// <summary>
    /// A file from before Blueprint ran automation tasks has Steamfitter tasks: they become automation tasks, as the
    /// migration converts stored ones. A group's enabled tasks run one after another, the first by hand, and only
    /// the tasks of events that targeted Steamfitter are enabled.
    /// </summary>
    [Fact]
    public async Task Upload_OfAFileWithSteamfitterTasks_ConvertsThemToAutomationTasks()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var file = System.Text.Json.Nodes.JsonNode.Parse(Exported(m =>
        {
            for (var i = 0; i < 3; i++)
                m.ScenarioEvents.Add(TestData.ScenarioEvent(m.Id, deltaSeconds: 60, groupOrder: i));
        })).AsObject();
        file["UseSteamfitter"] = true;
        file["SteamfitterScenarioStartMode"] = 10;
        var events = file["ScenarioEvents"]!["$values"]!.AsArray().Select(e => e!.AsObject()).OrderBy(e => (int)e["GroupOrder"]!).ToList();
        events[0]["IntegrationTarget"] = "Gallery, Steamfitter";
        events[0]["SteamfitterTask"] = Legacy(1, "notify", new() { ["notificationText"] = "Move 2", ["Url"] = "computed by the push" });
        events[1]["IntegrationTarget"] = "Steamfitter";
        events[1]["SteamfitterTask"] = Legacy(12, "post", new() { ["Url"] = "http://localhost:4720/api", ["Body"] = "{}", ["Headers"] = "{\"X\":\"y\"}" });
        events[2]["IntegrationTarget"] = "Gallery";
        events[2]["SteamfitterTask"] = Legacy(3, "situation", new() { ["situationTime"] = "2026-05-25T18:00:00Z", ["situationDescription"] = "calm" });

        var result = await Import(Client(actor), file.ToJsonString());

        var tasks = (await ReadBack(db => db.AutomationTasks.Where(t => t.MselId == result.Msel.Id).ToListAsync(Ct))).ToDictionary(t => t.Name);
        Assert.Equal(AutomationAction.player_notification, tasks["notify"].Action);
        Assert.Equal(new Dictionary<string, string> { ["Text"] = "Move 2" }, tasks["notify"].ActionParameters);
        Assert.Equal(AutomationTrigger.Manual, tasks["notify"].TriggerCondition);
        Assert.Equal(AutomationAction.http_post, tasks["post"].Action);
        Assert.Equal(tasks["notify"].Id, tasks["post"].TriggerTaskId);
        Assert.Equal(AutomationTrigger.OnCompletion, tasks["post"].TriggerCondition);
        Assert.Null(tasks["post"].SecretParameters);
        Assert.Equal(AutomationAction.cite_situation_update, tasks["situation"].Action);
        Assert.False(tasks["situation"].Enabled);
        Assert.Null(tasks["situation"].TriggerTaskId);
        var targets = await ReadBack(db => db.ScenarioEvents.Where(e => e.MselId == result.Msel.Id).Select(e => e.IntegrationTarget).ToListAsync(Ct));
        Assert.DoesNotContain(targets, t => t != null && t.Contains("Steamfitter"));
        Assert.Contains(result.Changes, c => c.Message.StartsWith("3 Steamfitter task(s) became automation tasks"));
        Assert.Contains(result.Changes, c => c.Message.StartsWith("1 task(s) had http headers"));
    }

    private static System.Text.Json.Nodes.JsonObject Legacy(int taskType, string name, Dictionary<string, string> parameters) => new()
    {
        ["Id"] = Guid.NewGuid().ToString(),
        ["TaskType"] = taskType,
        ["Name"] = name,
        ["Action"] = 12,
        ["ActionParameters"] = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(parameters)),
        ["ExpectedOutput"] = "Message was sent",
        ["ExpirationSeconds"] = 120,
        ["Iterations"] = 0,
        ["TriggerCondition"] = 6,
        ["UserExecutable"] = true,
        ["Repeatable"] = false,
    };

    [Fact]
    public async Task Download_ThenUpload_KeepsHidingNamesOnTheAssessorView()
    {
        var msel = TestData.Msel();
        msel.HideNamesOnAssessorView = true;
        await Seed(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels, SystemPermission.CreateMsels).SeedAsync();
        var response = await Client(actor).GetAsync($"/api/msels/{msel.Id}/json", Ct);
        var file = (await ReadExport(response)).GetRawText();

        var imported = await Upload(Client(actor), file);

        Assert.True(JsonDocument.Parse(file).RootElement.GetProperty("HideNamesOnAssessorView").GetBoolean());
        Assert.True(imported.HideNamesOnAssessorView);
    }

    [Fact]
    public async Task Download_ThenUpload_KeepsTheFacilitatorViewsColumns()
    {
        var msel = TestData.Msel();
        msel.ShowGroupOnFacilitatorView = false;
        msel.ShowIntegrationTargetOnFacilitatorView = true;
        await Seed(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels, SystemPermission.CreateMsels).SeedAsync();
        var response = await Client(actor).GetAsync($"/api/msels/{msel.Id}/json", Ct);
        var file = (await ReadExport(response)).GetRawText();

        var imported = await Upload(Client(actor), file);

        Assert.False(imported.ShowGroupOnFacilitatorView);
        Assert.True(imported.ShowIntegrationTargetOnFacilitatorView);
    }

    /// <summary>A file from before the Facilitator View existed imports showing its move, group and time columns.</summary>
    [Fact]
    public async Task Upload_OfAFileWithoutTheFacilitatorViewsColumns_ShowsMoveGroupAndTime()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var file = System.Text.Json.Nodes.JsonNode.Parse(Exported(m => m.ShowMoveOnFacilitatorView = false)).AsObject();
        foreach (var flag in new[] { "ShowMoveOnFacilitatorView", "ShowGroupOnFacilitatorView", "ShowTimeOnFacilitatorView", "ShowIntegrationTargetOnFacilitatorView" })
            file.Remove(flag);

        var imported = await Upload(Client(actor), file.ToJsonString());

        Assert.True(imported.ShowMoveOnFacilitatorView);
        Assert.True(imported.ShowGroupOnFacilitatorView);
        Assert.True(imported.ShowTimeOnFacilitatorView);
        Assert.False(imported.ShowIntegrationTargetOnFacilitatorView);
    }

    /// <summary>A file from before the setting existed imports with names shown, as every MSEL had them.</summary>
    [Fact]
    public async Task Upload_OfAFileWithoutHideNamesOnTheAssessorView_ShowsTheNames()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var file = System.Text.Json.Nodes.JsonNode.Parse(Exported(m => m.HideNamesOnAssessorView = true)).AsObject();
        file.Remove("HideNamesOnAssessorView");

        var imported = await Upload(Client(actor), file.ToJsonString());

        Assert.False(imported.HideNamesOnAssessorView);
    }

    /// <summary>
    /// A file's marking is cleaned as a create or save cleans it: a hand-edited file's lower-case TLP becomes the
    /// marking and level the Info tab offers, and one Blueprint does not know is none.
    /// </summary>
    [Theory]
    [InlineData("tlp", "green", "Tlp", "GREEN")]
    [InlineData("Bogus", "x", "None", null)]
    public async Task Upload_CleansTheFilesMarking(string marking, string text, string savedMarking, string savedText)
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var file = System.Text.Json.Nodes.JsonNode.Parse(Exported(m => { })).AsObject();
        file["ArticleMarking"] = marking;
        file["ArticleMarkingText"] = text;

        var imported = await Upload(Client(actor), file.ToJsonString());

        Assert.Equal(savedMarking, imported.ArticleMarking);
        Assert.Equal(savedText, imported.ArticleMarkingText);
    }

    /// <summary>A file whose TLP level is not one is refused, rather than imported as CLEAR, the least restrictive level.</summary>
    [Fact]
    public async Task Upload_WithATlpLevelItDoesNotKnow_Is400()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var file = System.Text.Json.Nodes.JsonNode.Parse(Exported(m => { })).AsObject();
        file["ArticleMarking"] = "Tlp";
        file["ArticleMarkingText"] = "AMBER STRICT";

        var response = await Post(Client(actor), file.ToJsonString(), UploadRoute);

        var title = (await AssertJsonError<Blueprint.Api.ViewModels.ApiError>(HttpStatusCode.BadRequest, response)).Title;
        Assert.Equal("\"AMBER STRICT\" is not a TLP level. Use CLEAR, GREEN, AMBER, AMBER+STRICT, RED.", title);
    }

    /// <summary>Text outside ASCII survives the export, as <c>\uXXXX</c> escapes in an ASCII file.</summary>
    [Fact]
    public async Task Download_KeepsTextOutsideAscii()
    {
        var msel = TestData.Msel();
        msel.Description = "Rüdiger’s brief — 20°C";
        await Seed(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Client(actor).GetAsync($"/api/msels/{msel.Id}/json", Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var bytes = await response.Content.ReadAsByteArrayAsync(Ct);

        Assert.Equal(
            "Rüdiger’s brief — 20°C",
            JsonDocument.Parse(bytes).RootElement.GetProperty("Description").GetString());

        // The file is pure ASCII on the wire: every one of those characters was escaped, which is the
        // only reason Encoding.ASCII did not eat them.
        Assert.DoesNotContain(bytes, b => b > 127);
    }

    /// <summary>
    /// The export records the scoring model's name as CITE has it now, because that name is what an
    /// import on another installation looks the model up by - the id is local to this CITE.
    /// </summary>
    /// <remarks>
    /// A MSEL whose model was picked in the UI has no stored name, so without this the importing side
    /// would have nothing to remap with. A stored name is replaced too: the model may have been renamed in
    /// CITE since.
    /// </remarks>
    [Fact]
    public async Task Download_OfACiteMsel_RecordsTheScoringModelNameFromCite()
    {
        var scoringModelId = Guid.NewGuid();
        var msel = TestData.Msel();
        msel.UseCite = true;
        msel.CiteScoringModelId = scoringModelId;
        msel.CiteScoringModelName = "Old Name";
        await Seed(msel);
        Factory.Cite.GetScoringModelAsync(scoringModelId, Arg.Any<CancellationToken>())
            .Returns(new ScoringModel { Id = scoringModelId, Description = "Incident Triage" });
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var exported = await ReadExport(await Client(actor).GetAsync($"/api/msels/{msel.Id}/json", Ct));

        Assert.Equal("Incident Triage", exported.GetProperty("CiteScoringModelName").GetString());
        // The name is written to the file, not to the MSEL.
        var stored = await ReadBack(rb => rb.Msels.SingleAsync(m => m.Id == msel.Id, Ct));
        Assert.Equal("Old Name", stored.CiteScoringModelName);
    }

    /// <summary>
    /// CITE being down doesn't block an export: the file carries whatever name is already stored.
    /// </summary>
    [Fact]
    public async Task Download_WhenCiteCannotBeReached_KeepsTheStoredScoringModelName()
    {
        var scoringModelId = Guid.NewGuid();
        var msel = TestData.Msel();
        msel.UseCite = true;
        msel.CiteScoringModelId = scoringModelId;
        msel.CiteScoringModelName = "Incident Triage";
        await Seed(msel);
        Factory.Cite.GetScoringModelAsync(scoringModelId, Arg.Any<CancellationToken>())
            .Throws(new HttpRequestException("Connection refused"));
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Client(actor).GetAsync($"/api/msels/{msel.Id}/json", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Incident Triage", (await ReadExport(response)).GetProperty("CiteScoringModelName").GetString());
    }

    /// <summary>
    /// Exporting a MSEL that doesn't use CITE asks CITE nothing, the same as importing one.
    /// </summary>
    [Fact]
    public async Task Download_OfANonCiteMsel_AsksCiteNothing()
    {
        var msel = TestData.Msel();
        msel.UseCite = false;
        msel.CiteScoringModelId = Guid.NewGuid();
        await Seed(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Client(actor).GetAsync($"/api/msels/{msel.Id}/json", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(Factory.Cite.ReceivedCalls());
    }

    /// <summary>A model CITE answers with a blank description leaves the stored name in the file.</summary>
    [Fact]
    public async Task Download_WhenCiteNamesTheModelWithNothing_KeepsTheStoredScoringModelName()
    {
        var scoringModelId = Guid.NewGuid();
        var msel = TestData.Msel();
        msel.UseCite = true;
        msel.CiteScoringModelId = scoringModelId;
        msel.CiteScoringModelName = "Incident Triage";
        await Seed(msel);
        Factory.Cite.GetScoringModelAsync(scoringModelId, Arg.Any<CancellationToken>())
            .Returns(new ScoringModel { Id = scoringModelId, Description = "  " });
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var exported = await ReadExport(await Client(actor).GetAsync($"/api/msels/{msel.Id}/json", Ct));

        Assert.Equal("Incident Triage", exported.GetProperty("CiteScoringModelName").GetString());
    }

    /// <summary>A CITE MSEL with no scoring model asks CITE nothing on export.</summary>
    [Fact]
    public async Task Download_OfACiteMselWithNoScoringModel_AsksCiteNothing()
    {
        var msel = TestData.Msel();
        msel.UseCite = true;
        await Seed(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Client(actor).GetAsync($"/api/msels/{msel.Id}/json", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(Factory.Cite.ReceivedCalls());
    }

    [Fact]
    public async Task Download_OfAnUnknownMsel_Is404()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Client(actor).GetAsync($"/api/msels/{Guid.NewGuid()}/json", Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    /// <summary>Download of a MSEL the caller has no role on is answered with a 200.</summary>
    [Fact]
    public async Task Download_OfAMselTheCallerHasNoRoleOn_Is200()
    {
        var msel = TestData.Msel();
        msel.Description = "somebody else's unpublished exercise";
        await Seed(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        // Proof this caller has no role on it: they cannot even list it as one of theirs.
        var mine = await Client(actor).GetAsync("/api/my-msels", Ct);
        Assert.Equal(HttpStatusCode.OK, mine.StatusCode);
        Assert.DoesNotContain(msel.Id, (await Read<List<Msel>>(mine)).Select(x => x.Id));

        var exported = await ReadExport(await Client(actor).GetAsync($"/api/msels/{msel.Id}/json", Ct));

        Assert.Equal("somebody else's unpublished exercise", exported.GetProperty("Description").GetString());
    }

    /// <summary>The export holds the whole MSEL, so of its roles only the owner gets it without EditMsels.</summary>
    [Theory]
    [InlineData(MselRole.Owner, HttpStatusCode.OK)]
    [InlineData(MselRole.Editor, HttpStatusCode.Forbidden)]
    [InlineData(MselRole.Viewer, HttpStatusCode.Forbidden)]
    public async Task Download_WithoutEditMsels_TheRolesThatMay(MselRole role, HttpStatusCode expected)
    {
        var msel = TestData.Msel();
        await Seed(msel);
        var actor = await Actor().OnMsel(msel, role).SeedAsync();

        var response = await Client(actor).GetAsync($"/api/msels/{msel.Id}/json", Ct);

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task Download_is_forbidden_for_a_caller_holding_only_ViewMsels()
    {
        var msel = TestData.Msel();
        await Seed(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewMsels).SeedAsync();

        var response = await Client(actor).GetAsync($"/api/msels/{msel.Id}/json", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    // ---------------------------------------------------------------------------------------------
    // Upload
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Upload_CreatesTheMselFromTheFile()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var file = Exported(m =>
        {
            m.Name = "imported exercise";
            m.Description = "carried over from another installation";
            m.DurationSeconds = 7200;
        });

        var imported = await Upload(Client(actor), file);

        Assert.Equal("carried over from another installation", imported.Description);
        Assert.Equal(7200, imported.DurationSeconds);
        Assert.NotNull(await ReadBack(rb => rb.Msels.SingleOrDefaultAsync(m => m.Id == imported.Id, Ct)));
    }

    /// <summary>
    /// An import keeps the file's name when no MSEL here has it, gets a new id, and makes the importer its
    /// creator - which is what gives them any hold on the MSEL at all, since an import carries no roles.
    /// </summary>
    [Fact]
    public async Task Upload_KeepsTheFileNameAndGivesItANewId()
    {
        var actor = await Actor()
            .WithName("Importing User")
            .WithSystemPermissions(SystemPermission.CreateMsels)
            .SeedAsync();
        var originalId = Guid.NewGuid();
        var name = $"imported exercise {Guid.NewGuid()}";
        var file = Exported(m => { m.Id = originalId; m.Name = name; });

        var imported = await Upload(Client(actor), file);

        Assert.Equal(name, imported.Name);
        Assert.NotEqual(originalId, imported.Id);
        Assert.Equal(actor.Id, imported.CreatedBy);
    }

    /// <summary>
    /// Only a name already in use here gets the importer's name added, so the two can be told apart
    /// in the MSEL list. The check ignores case, the way a planner reading the list would.
    /// </summary>
    /// <remarks>
    /// The name matters beyond Blueprint: every pushed app inherits it, so players would otherwise see
    /// "Exercise X - Admin User" as the CITE evaluation and Gallery exhibit. A copy
    /// (<c>POST msels/{id}/copy</c>) always collides with its source and keeps the suffix; see
    /// <see cref="MselServiceCopyTests"/>.
    /// </remarks>
    [Fact]
    public async Task Upload_OfANameAlreadyInUse_AddsTheImportersName()
    {
        var existing = TestData.Msel();
        existing.Name = $"Exercise {Guid.NewGuid()}";
        await Seed(existing);
        var actor = await Actor()
            .WithName("Importing User")
            .WithSystemPermissions(SystemPermission.CreateMsels)
            .SeedAsync();
        var file = Exported(m => m.Name = existing.Name.ToUpperInvariant());

        var imported = await Upload(Client(actor), file);

        Assert.Equal($"{existing.Name.ToUpperInvariant()} - Importing User", imported.Name);
    }

    /// <summary>
    /// An imported MSEL's applications are the MSEL's, so one the file flags as a template is stored as an
    /// ordinary application of the new MSEL rather than as a MSEL row nobody's template list shows.
    /// </summary>
    [Fact]
    public async Task Upload_StoresAnApplicationFlaggedAsATemplateAsAnApplicationOfTheMsel()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var file = Exported(m =>
        {
            var application = TestData.PlayerApplication(m.Id, "flagged");
            application.IsTemplate = true;
            m.PlayerApplications.Add(application);
        });

        var imported = await Upload(Client(actor), file);

        var stored = await ReadBack(db => db.PlayerApplications.SingleAsync(x => x.MselId == imported.Id, Ct));
        Assert.Equal("flagged", stored.Name);
        Assert.False(stored.IsTemplate);
    }

    /// <summary>
    /// An imported MSEL arrives disconnected from whatever it was deployed to at the other installation:
    /// the ids of the Player view, Gallery collection and exhibit and CITE evaluation are all cleared, and
    /// the status is reset. The integration <em>settings</em> survive, so
    /// the MSEL can be pushed again here.
    /// </summary>
    [Fact]
    public async Task Upload_ClearsTheIntegrationIdsAndResetsTheStatus()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var file = Exported(m =>
        {
            m.Status = MselItemStatus.Deployed;
            m.IsTemplate = true;
            m.UsePlayer = true;
            m.PlayerViewId = Guid.NewGuid();
            m.UseGallery = true;
            m.GalleryCollectionId = Guid.NewGuid();
            m.GalleryExhibitId = Guid.NewGuid();
            m.CiteEvaluationId = Guid.NewGuid();
            m.UseCaster = true;
            m.CasterWorkspaceId = Guid.NewGuid();
            m.CasterRunId = Guid.NewGuid();
        });

        var imported = await Upload(Client(actor), file);

        Assert.Null(imported.PlayerViewId);
        Assert.Null(imported.GalleryCollectionId);
        Assert.Null(imported.GalleryExhibitId);
        Assert.Null(imported.CiteEvaluationId);
        Assert.Equal(MselItemStatus.Pending, imported.Status);
        Assert.False(imported.IsTemplate);
        // The settings themselves are what the MSEL is for, and they come across.
        Assert.True(imported.UsePlayer);
        Assert.True(imported.UseGallery);
        Assert.True(imported.UseCaster);

        var stored = await ReadBack(rb => rb.Msels.SingleAsync(x => x.Id == imported.Id, Ct));
        Assert.Null(stored.CasterWorkspaceId);
        Assert.Null(stored.CasterRunId);
    }

    /// <summary>
    /// Team membership is deliberately not imported: the users named in the file are users of the
    /// installation it came from. The teams themselves come across empty, ready to be filled here.
    /// </summary>
    [Fact]
    public async Task Upload_CarriesTheTeamsButNotTheirMembership()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var strangerId = Guid.NewGuid();
        var file = Exported(m =>
        {
            var team = new TeamEntity { Id = Guid.NewGuid(), Name = "Blue", ShortName = "B", MselId = m.Id };
            team.TeamUsers.Add(new TeamUserEntity { Id = Guid.NewGuid(), TeamId = team.Id, UserId = strangerId });
            team.UserTeamRoles.Add(new UserTeamRoleEntity
            {
                Id = Guid.NewGuid(),
                TeamId = team.Id,
                UserId = strangerId,
                Role = "Submitter"
            });
            m.Teams.Add(team);
        });

        var imported = await Upload(Client(actor), file);

        var team = await ReadBack(rb => rb.Teams
            .Include(t => t.TeamUsers)
            .Include(t => t.UserTeamRoles)
            .AsSplitQuery()
            .SingleAsync(t => t.MselId == imported.Id, Ct));

        Assert.Equal("Blue", team.Name);
        Assert.Empty(team.TeamUsers);
        Assert.Empty(team.UserTeamRoles);
        Assert.Null(await ReadBack(rb => rb.Users.SingleOrDefaultAsync(u => u.Id == strangerId, Ct)));
    }

    /// <summary>
    /// The graph is renumbered on the way in, exactly as a copy is, so an import can never collide with
    /// something already here that shares its ids.
    /// </summary>
    [Fact]
    public async Task Upload_RenumbersTheGraph()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var (file, dataFieldId) = ExportedWithOneCell(DataFieldType.String, "the headline");

        var imported = await Upload(Client(actor), file);

        var dataField = await ReadBack(rb => rb.DataFields.SingleAsync(df => df.MselId == imported.Id, Ct));
        var dataValue = await ReadBack(rb => rb.DataValues
            .SingleAsync(dv => dv.ScenarioEvent.MselId == imported.Id, Ct));

        Assert.NotEqual(dataFieldId, dataField.Id);
        Assert.Equal("the headline", dataValue.Value);
        // The renumbered data value still points at the renumbered data field.
        Assert.Equal(dataField.Id, dataValue.DataFieldId);
    }

    /// <summary>An IP Address or Network field comes across with its type and its value.</summary>
    [Theory]
    [InlineData(DataFieldType.IpAddress, "10.1.0.5")]
    [InlineData(DataFieldType.Network, "10.1.0.0/24")]
    public async Task Upload_KeepsTheTypeAndValueOfAnAddressField(DataFieldType dataType, string value)
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var (file, _) = ExportedWithOneCell(dataType, value);

        var imported = await Upload(Client(actor), file);

        var dataField = await ReadBack(rb => rb.DataFields.SingleAsync(df => df.MselId == imported.Id, Ct));
        var dataValue = await ReadBack(rb => rb.DataValues.SingleAsync(dv => dv.ScenarioEvent.MselId == imported.Id, Ct));
        Assert.Equal(dataType, dataField.DataType);
        Assert.Equal(value, dataValue.Value);
    }

    /// <summary>An import is saved with event publishing off, so nothing goes out over SignalR.</summary>
    [Fact]
    public async Task Upload_BroadcastsNothing()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();

        await Upload(Client(actor), Exported());

        Assert.Empty(Hub.Sent());
    }

    [Fact]
    public async Task Upload_WithNoFile_Is400()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();

        using var content = new MultipartFormDataContent();

        var response = await Client(actor).PostAsync("/api/msels/json", content, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Upload_WithMalformedJson_Is400()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();

        var response = await Post(Client(actor), "not json at all", UploadRoute);

        Assert.Equal("The file is not a Blueprint MSEL JSON file (line 1).", (await AssertJsonError<Blueprint.Api.ViewModels.ApiError>(HttpStatusCode.BadRequest, response)).Title);
    }

    /// <summary>
    /// The 400 says where the file went wrong, not which of Blueprint's types the serializer was building.
    /// </summary>
    [Fact]
    public async Task Upload_WithAWrongTypedValue_Is400AndSaysWhere()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();

        var response = await Post(Client(actor), "{\n  \"Name\": \"x\",\n  \"DurationSeconds\": \"an hour\"\n}", UploadRoute);

        var title = (await AssertJsonError<Blueprint.Api.ViewModels.ApiError>(HttpStatusCode.BadRequest, response)).Title;
        Assert.Equal("The file is not a Blueprint MSEL JSON file (line 3, at $.DurationSeconds).", title);
        Assert.DoesNotContain("Blueprint.Api", title);
    }

    /// <summary>
    /// Any JSON object deserializes into a MSEL, so without a check a file that is not a MSEL became an
    /// empty MSEL. A file with neither the id every export carries nor a name is refused, and nothing is made.
    /// </summary>
    [Theory]
    [InlineData("""{"not":"a msel"}""")]
    [InlineData("""{"name":"camelCase is not the export's dialect"}""")]
    [InlineData("""{"Name":"   "}""")]
    [InlineData("null")]
    public async Task Import_OfJsonThatIsNotAMsel_Is400AndCreatesNothing(string file)
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var before = await ReadBack(rb => rb.Msels.CountAsync(Ct));

        var response = await Post(Client(actor), file, ImportRoute);

        Assert.Equal(
            "The file is not a Blueprint MSEL. Upload a file downloaded from Blueprint.",
            (await AssertJsonError<Blueprint.Api.ViewModels.ApiError>(HttpStatusCode.BadRequest, response)).Title);
        Assert.Equal(before, await ReadBack(rb => rb.Msels.CountAsync(Ct)));
    }

    /// <summary>JSON that is not an object at all, such as an array, is refused.</summary>
    [Fact]
    public async Task Import_OfAJsonArray_Is400()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();

        var response = await Post(Client(actor), "[]", ImportRoute);

        Assert.Equal(
            "The file is not a Blueprint MSEL JSON file (line 1).",
            (await AssertJsonError<Blueprint.Api.ViewModels.ApiError>(HttpStatusCode.BadRequest, response)).Title);
    }

    /// <summary>
    /// Blueprint never requires a name, so it can export a MSEL without one; the export's id is enough
    /// for its import to be taken as a MSEL.
    /// </summary>
    [Fact]
    public async Task Import_OfAnExportWithABlankName_Is200()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();

        var response = await Post(Client(actor), Exported(m => m.Name = ""), ImportRoute);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>
    /// An explicit null for a collection, at the top of the file or inside a team, is read as the empty
    /// collection that leaving it out gives.
    /// </summary>
    [Theory]
    [InlineData("""{"Name":"no teams at all","Teams":null}""", 0)]
    [InlineData("""{"Name":"a team with nulls","Teams":[{"Name":"alpha","TeamUsers":null,"TeamCompetencies":null}],"MselCompetencies":null}""", 1)]
    public async Task Upload_WithAnExplicitlyNullCollection_ReadsItAsEmpty(string file, int teams)
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();

        var result = await Import(Client(actor), file);

        Assert.Equal(teams, result.Imported.Teams);
        Assert.NotNull(await ReadBack(rb => rb.Msels.SingleOrDefaultAsync(m => m.Id == result.Msel.Id, Ct)));
    }

    [Fact]
    public async Task Upload_WithCreateMselsPermission_Is200()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();

        var response = await Post(Client(actor), Exported(), UploadRoute);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>
    /// Importing creates a MSEL, so it asks for <see cref="SystemPermission.CreateMsels"/> - and
    /// <see cref="SystemPermission.EditMsels"/>, which is what exporting asks for, is not enough. The two
    /// halves of the transfer are therefore gated on different permissions, which is defensible for the
    /// import and not for the export.
    /// </summary>
    [Fact]
    public async Task Upload_WithEditMselsOnly_Is403()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Post(Client(actor), Exported(), UploadRoute);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    // ---------------------------------------------------------------------------------------------
    // The round trip
    // ---------------------------------------------------------------------------------------------

    /// <summary>A file this API exports, this API imports.</summary>
    [Fact]
    public async Task Download_ThenUpload_BringsTheMselBackIn()
    {
        var msel = TestData.Msel();
        msel.Description = "the exercise as exported";
        await Seed(msel);
        var team = TestData.Team(msel.Id);
        await Seed(team);
        var actor = await Actor()
            .WithName("Round Tripper")
            .WithSystemPermissions(SystemPermission.EditMsels, SystemPermission.CreateMsels)
            .SeedAsync();

        var exported = await Client(actor).GetAsync($"/api/msels/{msel.Id}/json", Ct);
        Assert.Equal(HttpStatusCode.OK, exported.StatusCode);
        var file = await exported.Content.ReadAsStringAsync(Ct);

        var reimported = await Upload(Client(actor), file);

        Assert.NotEqual(msel.Id, reimported.Id);
        // The source is still here, so the name is in use.
        Assert.Equal($"{msel.Name} - Round Tripper", reimported.Name);
        Assert.Equal("the exercise as exported", reimported.Description);

        var reimportedTeam = await ReadBack(rb => rb.Teams.SingleAsync(t => t.MselId == reimported.Id, Ct));
        Assert.Equal(team.Name, reimportedTeam.Name);
        Assert.NotEqual(team.Id, reimportedTeam.Id);
    }

    // ---------------------------------------------------------------------------------------------
    // Remapping the CITE ids, which is what makes an import portable
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// A scoring model id is local to one CITE, so an import looks the model up again by the name the
    /// export recorded and repoints the MSEL at the local one.
    /// </summary>
    [Fact]
    public async Task Upload_OfACiteMselWithAStaleScoringModelId_RemapsItByName()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var localId = Guid.NewGuid();
        CiteKnows(scoringModels: [new ScoringModel { Id = localId, Description = "Incident Triage" }]);
        var file = Exported(m =>
        {
            m.UseCite = true;
            m.CiteScoringModelId = Guid.NewGuid();
            m.CiteScoringModelName = "Incident Triage";
        });

        var imported = await Upload(Client(actor), file);

        Assert.Equal(localId, imported.CiteScoringModelId);
    }

    /// <summary>
    /// A file with a name but no id - which is what an export from an installation that never deployed
    /// the MSEL looks like - is resolved by name too.
    /// </summary>
    [Fact]
    public async Task Upload_OfACiteMselWithOnlyAScoringModelName_ResolvesTheId()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var localId = Guid.NewGuid();
        // The lookup is case-insensitive, which is what lets a hand-edited export still resolve.
        CiteKnows(scoringModels: [new ScoringModel { Id = localId, Description = "Incident Triage" }]);
        var file = Exported(m =>
        {
            m.UseCite = true;
            m.CiteScoringModelId = null;
            m.CiteScoringModelName = "incident triage";
        });

        var imported = await Upload(Client(actor), file);

        Assert.Equal(localId, imported.CiteScoringModelId);
    }

    /// <summary>A scoring model name this CITE does not know clears the id and keeps the name on the stored
    /// row.</summary>
    [Fact]
    public async Task Upload_OfACiteMselWithAnUnknownScoringModelName_ClearsTheIdAndKeepsTheName()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        CiteKnows(scoringModels: [new ScoringModel { Id = Guid.NewGuid(), Description = "Something Else" }]);
        var file = Exported(m =>
        {
            m.UseCite = true;
            m.CiteScoringModelId = Guid.NewGuid();
            m.CiteScoringModelName = "Incident Triage";
        });

        var imported = await Upload(Client(actor), file);

        Assert.Null(imported.CiteScoringModelId);

        var stored = await ReadBack(rb => rb.Msels.SingleAsync(m => m.Id == imported.Id, Ct));
        Assert.Equal("Incident Triage", stored.CiteScoringModelName);
    }

    /// <summary>
    /// An id CITE still knows is left alone, and the name is filled in from CITE so a MSEL exported
    /// before the name column existed gains one.
    /// </summary>
    [Fact]
    public async Task Upload_OfACiteMselWithAValidScoringModelId_KeepsItAndFillsInTheName()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var localId = Guid.NewGuid();
        CiteKnows(scoringModels: [new ScoringModel { Id = localId, Description = "Incident Triage" }]);
        var file = Exported(m =>
        {
            m.UseCite = true;
            m.CiteScoringModelId = localId;
            m.CiteScoringModelName = null;
        });

        var imported = await Upload(Client(actor), file);

        Assert.Equal(localId, imported.CiteScoringModelId);

        var stored = await ReadBack(rb => rb.Msels.SingleAsync(m => m.Id == imported.Id, Ct));
        Assert.Equal("Incident Triage", stored.CiteScoringModelName);
    }

    /// <summary>
    /// A team without a type is given the installation's <c>Standard</c> type, so an import is usable
    /// in CITE without visiting every team.
    /// </summary>
    [Fact]
    public async Task Upload_OfACiteMselWithATypelessTeam_DefaultsItToStandard()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var standardId = Guid.NewGuid();
        CiteKnows(teamTypes:
        [
            new TeamType { Id = Guid.NewGuid(), Name = "Observer" },
            new TeamType { Id = standardId, Name = "Standard" }
        ]);
        var file = Exported(m =>
        {
            m.UseCite = true;
            m.Teams.Add(new TeamEntity { Id = Guid.NewGuid(), Name = "Blue", MselId = m.Id, CiteTeamTypeId = null });
        });

        var imported = await Upload(Client(actor), file);

        var team = await ReadBack(rb => rb.Teams.SingleAsync(t => t.MselId == imported.Id, Ct));
        Assert.Equal(standardId, team.CiteTeamTypeId);
        Assert.Equal("Standard", team.CiteTeamTypeName);
    }

    /// <summary>
    /// <c>Standard</c> is only a preference. An installation that renamed its types still gets a usable
    /// import, from whichever type CITE happens to list first.
    /// </summary>
    [Fact]
    public async Task Upload_WhenCiteHasNoStandardTeamType_UsesTheFirstOneItHas()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var firstId = Guid.NewGuid();
        CiteKnows(teamTypes:
        [
            new TeamType { Id = firstId, Name = "Participant" },
            new TeamType { Id = Guid.NewGuid(), Name = "Observer" }
        ]);
        var file = Exported(m =>
        {
            m.UseCite = true;
            m.Teams.Add(new TeamEntity { Id = Guid.NewGuid(), Name = "Blue", MselId = m.Id, CiteTeamTypeId = null });
        });

        var imported = await Upload(Client(actor), file);

        var team = await ReadBack(rb => rb.Teams.SingleAsync(t => t.MselId == imported.Id, Ct));
        Assert.Equal(firstId, team.CiteTeamTypeId);
    }

    /// <summary>
    /// A stale team type id is remapped by name, the same way a scoring model is.
    /// </summary>
    [Fact]
    public async Task Upload_OfACiteMselWithAStaleTeamTypeId_RemapsItByName()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var localId = Guid.NewGuid();
        CiteKnows(teamTypes:
        [
            new TeamType { Id = localId, Name = "Observer" },
            new TeamType { Id = Guid.NewGuid(), Name = "Standard" }
        ]);
        var file = Exported(m =>
        {
            m.UseCite = true;
            m.Teams.Add(new TeamEntity
            {
                Id = Guid.NewGuid(),
                Name = "White",
                MselId = m.Id,
                CiteTeamTypeId = Guid.NewGuid(),
                CiteTeamTypeName = "Observer"
            });
        });

        var imported = await Upload(Client(actor), file);

        var team = await ReadBack(rb => rb.Teams.SingleAsync(t => t.MselId == imported.Id, Ct));
        Assert.Equal(localId, team.CiteTeamTypeId);
    }

    /// <summary>A stale team type id whose name this CITE does not know falls back to the default type.</summary>
    [Fact]
    public async Task Upload_OfACiteMselWithAnUnknownTeamTypeName_FallsBackToTheDefault()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var standardId = Guid.NewGuid();
        CiteKnows(teamTypes: [new TeamType { Id = standardId, Name = "Standard" }]);
        var file = Exported(m =>
        {
            m.UseCite = true;
            m.Teams.Add(new TeamEntity
            {
                Id = Guid.NewGuid(),
                Name = "White",
                MselId = m.Id,
                CiteTeamTypeId = Guid.NewGuid(),
                CiteTeamTypeName = "A Type This Cite Never Had"
            });
        });

        var imported = await Upload(Client(actor), file);

        var team = await ReadBack(rb => rb.Teams.SingleAsync(t => t.MselId == imported.Id, Ct));
        Assert.Equal(standardId, team.CiteTeamTypeId);
        Assert.Equal("Standard", team.CiteTeamTypeName);
    }

    /// <summary>
    /// The remapping only runs for a MSEL that uses CITE, so importing anything else costs no call at
    /// all - which is what makes an import work while CITE is down.
    /// </summary>
    [Fact]
    public async Task Upload_OfANonCiteMsel_AsksCiteNothing()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var file = Exported(m =>
        {
            m.UseCite = false;
            m.CiteScoringModelId = Guid.NewGuid();
            m.Teams.Add(new TeamEntity { Id = Guid.NewGuid(), Name = "Blue", MselId = m.Id });
        });

        var imported = await Upload(Client(actor), file);

        Assert.Empty(Factory.Cite.ReceivedCalls());
        // And the stale id it carried is cleared only because the copy clears it, not by any remapping.
        Assert.NotNull(await ReadBack(rb => rb.Msels.SingleOrDefaultAsync(m => m.Id == imported.Id, Ct)));
    }

    /// <summary>Upload when CITE cannot be reached clears the scoring model but keeps a stale team type.</summary>
    [Fact]
    public async Task Upload_WhenCiteCannotBeReached_ClearsTheScoringModelButKeepsAStaleTeamType()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        Factory.Cite
            .GetScoringModelsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool?>(), Arg.Any<CancellationToken>())
            .Throws(new HttpRequestException("Connection refused"));
        Factory.Cite.GetTeamTypesAsync(Arg.Any<CancellationToken>())
            .Throws(new HttpRequestException("Connection refused"));

        var staleTeamTypeId = Guid.NewGuid();
        var file = Exported(m =>
        {
            m.UseCite = true;
            m.CiteScoringModelId = Guid.NewGuid();
            m.CiteScoringModelName = "Incident Triage";
            m.Teams.Add(new TeamEntity
            {
                Id = Guid.NewGuid(),
                Name = "Blue",
                MselId = m.Id,
                CiteTeamTypeId = staleTeamTypeId
            });
        });

        var imported = await Upload(Client(actor), file);

        Assert.Null(imported.CiteScoringModelId);

        var team = await ReadBack(rb => rb.Teams.SingleAsync(t => t.MselId == imported.Id, Ct));
        Assert.Equal(staleTeamTypeId, team.CiteTeamTypeId);
    }

    /// <summary>When CITE names two scoring models alike, the first one wins.</summary>
    [Fact]
    public async Task Upload_WhenCiteHasTwoScoringModelsWithOneName_TakesTheFirst()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var firstId = Guid.NewGuid();
        CiteKnows(scoringModels:
        [
            new ScoringModel { Id = firstId, Description = "Incident Triage" },
            new ScoringModel { Id = Guid.NewGuid(), Description = "Incident Triage" }
        ]);
        var file = Exported(m =>
        {
            m.UseCite = true;
            m.CiteScoringModelId = null;
            m.CiteScoringModelName = "Incident Triage";
        });

        var imported = await Upload(Client(actor), file);

        Assert.Equal(firstId, imported.CiteScoringModelId);
    }

    /// <summary>A Caster directory the importer can view in Caster comes across.</summary>
    [Fact]
    public async Task Upload_OfACasterMselWithADirectoryTheImporterCanView_KeepsIt()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var directory = Guid.NewGuid();
        Factory.Caster.ShowsDirectory(directory);
        var file = Exported(m =>
        {
            m.UseCaster = true;
            m.CasterDirectoryId = directory;
        });

        var imported = await Upload(Client(actor), file);

        Assert.Equal(directory, imported.CasterDirectoryId);
        Assert.Equal(
            directory,
            (await ReadBack(rb => rb.Msels.SingleAsync(x => x.Id == imported.Id, Ct))).CasterDirectoryId);
    }

    /// <summary>A directory from another installation, or one Caster will not show the importer, is dropped
    /// and the import goes on.</summary>
    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Upload_OfACasterMselWithADirectoryCasterWillNotShow_DropsTheDirectory(HttpStatusCode casterAnswer)
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var directory = Guid.NewGuid();
        Factory.Caster.RefusesDirectory(directory, casterAnswer);
        var file = Exported(m =>
        {
            m.UseCaster = true;
            m.CasterDirectoryId = directory;
        });

        var imported = await Upload(Client(actor), file);

        var stored = await ReadBack(rb => rb.Msels.SingleAsync(x => x.Id == imported.Id, Ct));
        Assert.Null(stored.CasterDirectoryId);
        Assert.True(stored.UseCaster);
    }

    [Fact]
    public async Task Upload_WhenCasterCannotBeReached_DropsTheDirectory()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var directory = Guid.NewGuid();
        Factory.Caster.GetDirectoryAsync(directory, false, false, Arg.Any<CancellationToken>())
            .Throws(new HttpRequestException("Connection refused"));
        var file = Exported(m => m.CasterDirectoryId = directory);

        var imported = await Upload(Client(actor), file);

        Assert.Null(imported.CasterDirectoryId);
    }

    [Fact]
    public async Task Upload_OfAMselWithNoCasterDirectory_AsksCasterNothing()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();

        await Upload(Client(actor), Exported());

        Assert.Empty(Factory.Caster.ReceivedCalls());
    }

    // ---------------------------------------------------------------------------------------------
    // The import report (POST msels/json/import)
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// The report counts what was saved, not what the file held, so a planner can check the import
    /// against the spreadsheet they started from.
    /// </summary>
    [Fact]
    public async Task Import_CountsWhatWasImported()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var file = Exported(m =>
        {
            m.Moves.Add(TestData.Move(m.Id, moveNumber: 0));
            m.Moves.Add(TestData.Move(m.Id, moveNumber: 1));
            m.Cards.Add(TestData.Card(m.Id));
            m.Teams.Add(TestData.Team(m.Id));
            m.DataFields.Add(TestData.DataField(mselId: m.Id));
            m.ScenarioEvents.Add(TestData.ScenarioEvent(m.Id));
            m.Pages.Add(TestData.MselPage(m.Id, name: "Briefing"));
        });

        var result = await Import(Client(actor), file);

        Assert.Equal(2, result.Imported.Moves);
        Assert.Equal(1, result.Imported.Cards);
        Assert.Equal(1, result.Imported.Teams);
        Assert.Equal(1, result.Imported.DataFields);
        Assert.Equal(1, result.Imported.ScenarioEvents);
        Assert.Equal(1, result.Imported.Pages);
        Assert.NotNull(await ReadBack(rb => rb.Msels.SingleOrDefaultAsync(m => m.Id == result.Msel.Id, Ct)));
    }

    [Fact]
    public async Task Import_OfAPlainMsel_ReportsNoChangesOrFailures()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();

        var result = await Import(Client(actor), Exported(m => m.Name = $"plain {Guid.NewGuid()}"));

        Assert.Empty(result.Changes);
        Assert.Empty(result.Failures);
    }

    [Fact]
    public async Task Import_OfANameAlreadyInUse_ReportsTheRename()
    {
        var existing = TestData.Msel();
        existing.Name = $"Exercise {Guid.NewGuid()}";
        await Seed(existing);
        var actor = await Actor()
            .WithName("Importing User")
            .WithSystemPermissions(SystemPermission.CreateMsels)
            .SeedAsync();

        var result = await Import(Client(actor), Exported(m => m.Name = existing.Name));

        var change = Assert.Single(result.Changes, c => c.Field == "name");
        Assert.Contains($"{existing.Name} - Importing User", change.Message);
        Assert.Equal($"{existing.Name} - Importing User", result.Msel.Name);
    }

    /// <summary>
    /// A file from before every move had its own start time is still imported, moves and all, as an
    /// interactive edit could not save it; the report names each pair of moves to fix.
    /// </summary>
    [Fact]
    public async Task Import_OfMovesSharingAStartOrOutOfOrder_ImportsThemAndReportsEachPair()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var file = Exported(m =>
        {
            m.Moves.Add(TestData.Move(m.Id, moveNumber: 0, deltaSeconds: 0));
            m.Moves.Add(TestData.Move(m.Id, moveNumber: 1, deltaSeconds: 0));
            m.Moves.Add(TestData.Move(m.Id, moveNumber: 2, deltaSeconds: 1200));
            m.Moves.Add(TestData.Move(m.Id, moveNumber: 3, deltaSeconds: 600));
        });

        var result = await Import(Client(actor), file);

        Assert.Equal(4, result.Imported.Moves);
        Assert.Equal(
            [
                "Move 0 and Move 1 start at the same time. Each move must start after the move before it; fix the start times on the Moves tab before pushing.",
                "Move 3 starts before Move 2. Each move must start after the move before it; fix the start times on the Moves tab before pushing."
            ],
            result.Changes.Where(c => c.Field == "moves").Select(c => c.Message));
        Assert.Equal(4, await ReadBack(rb => rb.Moves.CountAsync(mv => mv.MselId == result.Msel.Id, Ct)));
    }

    [Fact]
    public async Task Import_OfMovesInStartTimeOrder_ReportsNothingAboutThem()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var file = Exported(m =>
        {
            m.Moves.Add(TestData.Move(m.Id, moveNumber: 0, deltaSeconds: 0));
            m.Moves.Add(TestData.Move(m.Id, moveNumber: 1, deltaSeconds: 600));
        });

        var result = await Import(Client(actor), file);

        Assert.DoesNotContain(result.Changes, c => c.Field == "moves");
    }

    /// <summary>
    /// Team members are never imported (see <see cref="Upload_CarriesTheTeamsButNotTheirMembership"/>);
    /// the report says how many were left behind so the planner knows to add them before pushing.
    /// </summary>
    [Fact]
    public async Task Import_ReportsTheTeamMembersItLeftBehind()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var file = Exported(m =>
        {
            var team = TestData.Team(m.Id);
            team.TeamUsers.Add(TestData.TeamUser(Guid.NewGuid(), team.Id));
            team.TeamUsers.Add(TestData.TeamUser(Guid.NewGuid(), team.Id));
            m.Teams.Add(team);
        });

        var result = await Import(Client(actor), file);

        var change = Assert.Single(result.Changes, c => c.Field == "teams");
        Assert.StartsWith("2 team members", change.Message);
    }

    /// <summary>
    /// The integration settings come across on, so a push would create content in each of those apps.
    /// The report lists them so that is a decision rather than a surprise.
    /// </summary>
    [Fact]
    public async Task Import_ReportsTheIntegrationsThatAreOn()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var file = Exported(m =>
        {
            m.UsePlayer = true;
            m.UseCaster = false;
            m.UseGallery = false;
            m.UseCite = false;
        });

        var result = await Import(Client(actor), file);

        Assert.Equal(["usePlayer"], result.Changes.Select(c => c.Field).Order());
    }

    [Fact]
    public async Task Import_OfAnUnknownScoringModel_ReportsThatItWasNotLinked()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        CiteKnows(scoringModels: [new ScoringModel { Id = Guid.NewGuid(), Description = "Something Else" }]);
        var file = Exported(m =>
        {
            m.UseCite = true;
            m.CiteScoringModelId = Guid.NewGuid();
            m.CiteScoringModelName = "Incident Triage";
        });

        var result = await Import(Client(actor), file);

        var change = Assert.Single(result.Changes, c => c.Field == "citeScoringModel");
        Assert.Contains("\"Incident Triage\" was not found in CITE", change.Message);
        Assert.Null(result.Msel.CiteScoringModelId);
        Assert.Empty(result.Failures);
    }

    [Fact]
    public async Task Import_OfAScoringModelFoundByName_ReportsTheLink()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var localId = Guid.NewGuid();
        CiteKnows(scoringModels: [new ScoringModel { Id = localId, Description = "Incident Triage" }]);
        var file = Exported(m =>
        {
            m.UseCite = true;
            m.CiteScoringModelId = Guid.NewGuid();
            m.CiteScoringModelName = "Incident Triage";
        });

        var result = await Import(Client(actor), file);

        var change = Assert.Single(result.Changes, c => c.Field == "citeScoringModel");
        Assert.Contains("\"Incident Triage\" by name", change.Message);
        Assert.Equal(localId, result.Msel.CiteScoringModelId);
    }

    [Fact]
    public async Task Import_OfATypelessTeam_ReportsTheDefaultTeamType()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        CiteKnows(teamTypes: [new TeamType { Id = Guid.NewGuid(), Name = "Standard" }]);
        var file = Exported(m =>
        {
            m.UseCite = true;
            var team = TestData.Team(m.Id);
            team.ShortName = "BLUE";
            m.Teams.Add(team);
        });

        var result = await Import(Client(actor), file);

        var change = Assert.Single(result.Changes, c => c.Field == "teams");
        Assert.Equal("Team BLUE had no CITE team type; set to \"Standard\".", change.Message);
    }

    /// <summary>
    /// CITE being down still imports the MSEL, but both CITE steps are reported as failed, without the
    /// raw exception text.
    /// </summary>
    [Fact]
    public async Task Import_WhenCiteCannotBeReached_ReportsBothCiteStepsAsFailed()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        Factory.Cite
            .GetScoringModelsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool?>(), Arg.Any<CancellationToken>())
            .Throws(new HttpRequestException("Connection refused"));
        Factory.Cite.GetTeamTypesAsync(Arg.Any<CancellationToken>())
            .Throws(new HttpRequestException("Connection refused"));
        var file = Exported(m =>
        {
            m.UseCite = true;
            m.CiteScoringModelId = Guid.NewGuid();
            m.CiteScoringModelName = "Incident Triage";
            m.Teams.Add(TestData.Team(m.Id));
        });

        var result = await Import(Client(actor), file);

        Assert.Equal(["citeScoringModel", "citeTeamTypes"], result.Failures.Select(f => f.Step).Order());
        Assert.DoesNotContain(result.Failures, f => f.Message.Contains("Connection refused"));
        Assert.NotNull(await ReadBack(rb => rb.Msels.SingleOrDefaultAsync(m => m.Id == result.Msel.Id, Ct)));
    }

    [Fact]
    public async Task Import_WithEditMselsOnly_Is403()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Post(Client(actor), Exported(), ImportRoute);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    /// <summary>A file naming its scoring model only by name is linked to the model CITE has under it.</summary>
    [Fact]
    public async Task Import_OfAScoringModelNamedOnly_ReportsTheLinkByName()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        CiteKnows(scoringModels: [new ScoringModel { Id = Guid.NewGuid(), Description = "Incident Triage" }]);

        var result = await Import(Client(actor), Exported(CiteScoringModel(null, "Incident Triage")));

        Assert.Equal(
            "Linked to the CITE scoring model \"Incident Triage\" by name.",
            Assert.Single(result.Changes, c => c.Field == "citeScoringModel").Message);
    }

    [Fact]
    public async Task Import_OfAScoringModelNamedOnlyThatCiteDoesNotHave_ReportsItWasNotFound()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        CiteKnows(scoringModels: [new ScoringModel { Id = Guid.NewGuid(), Description = "Something Else" }]);

        var result = await Import(Client(actor), Exported(CiteScoringModel(null, "Incident Triage")));

        Assert.Equal(
            "Scoring model \"Incident Triage\" was not found in CITE. Choose one before pushing.",
            Assert.Single(result.Changes, c => c.Field == "citeScoringModel").Message);
        Assert.Null(result.Msel.CiteScoringModelId);
    }

    /// <summary>A stale id relinked by name gets its own message, saying the file's id was not in CITE, which
    /// <see cref="Import_OfAScoringModelFoundByName_ReportsTheLink"/> only matches in part.</summary>
    [Fact]
    public async Task Import_OfAStaleScoringModelIdFoundByName_ReportsTheRelink()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        CiteKnows(scoringModels: [new ScoringModel { Id = Guid.NewGuid(), Description = "Incident Triage" }]);

        var result = await Import(Client(actor), Exported(CiteScoringModel(Guid.NewGuid(), "Incident Triage")));

        Assert.Equal(
            "The file's scoring model id is not in CITE; linked to \"Incident Triage\" by name.",
            Assert.Single(result.Changes, c => c.Field == "citeScoringModel").Message);
    }

    [Fact]
    public async Task Import_OfAStaleScoringModelIdWithNoName_ReportsItWasNotFound()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        CiteKnows(scoringModels: [new ScoringModel { Id = Guid.NewGuid(), Description = "Incident Triage" }]);

        var result = await Import(Client(actor), Exported(CiteScoringModel(Guid.NewGuid(), null)));

        Assert.Equal(
            "The file's scoring model was not found in CITE. Choose one before pushing.",
            Assert.Single(result.Changes, c => c.Field == "citeScoringModel").Message);
        Assert.Null(result.Msel.CiteScoringModelId);
    }

    [Fact]
    public async Task Import_OfAScoringModelIdCiteHas_ReportsNoScoringModelChange()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var localId = Guid.NewGuid();
        CiteKnows(scoringModels: [new ScoringModel { Id = localId, Description = "Incident Triage" }]);

        var result = await Import(Client(actor), Exported(CiteScoringModel(localId, "Incident Triage")));

        Assert.DoesNotContain(result.Changes, c => c.Field == "citeScoringModel");
        Assert.Equal(localId, result.Msel.CiteScoringModelId);
    }

    /// <summary>A team type id this CITE does not have falls back to the default, and the report names the
    /// type the file gave.</summary>
    [Fact]
    public async Task Import_OfATeamTypeCiteDoesNotHave_ReportsTheDefaultItWasGiven()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        CiteKnows(teamTypes: [new TeamType { Id = Guid.NewGuid(), Name = "Standard" }]);
        var file = Exported(m =>
        {
            m.UseCite = true;
            m.Teams.Add(CiteTeam(m.Id, "BLUE", Guid.NewGuid(), "Gold Cell"));
        });

        var result = await Import(Client(actor), file);

        Assert.Equal(
            "Team BLUE's CITE team type \"Gold Cell\" was not found; set to \"Standard\".",
            Assert.Single(result.Changes, c => c.Field == "teams").Message);
    }

    [Fact]
    public async Task Import_OfAnUnnamedTeamTypeCiteDoesNotHave_ReportsTheDefaultItWasGiven()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        CiteKnows(teamTypes: [new TeamType { Id = Guid.NewGuid(), Name = "Standard" }]);
        var file = Exported(m =>
        {
            m.UseCite = true;
            m.Teams.Add(CiteTeam(m.Id, "BLUE", Guid.NewGuid(), null));
        });

        var result = await Import(Client(actor), file);

        Assert.Equal(
            "Team BLUE's CITE team type was not found; set to \"Standard\".",
            Assert.Single(result.Changes, c => c.Field == "teams").Message);
    }

    [Fact]
    public async Task Import_OfATeamTypeWhenCiteHasNoTeamTypes_ReportsThatNoneCouldBeUsed()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        CiteKnows(teamTypes: []);
        var file = Exported(m =>
        {
            m.UseCite = true;
            m.Teams.Add(CiteTeam(m.Id, "BLUE", Guid.NewGuid(), "Gold Cell"));
        });

        var result = await Import(Client(actor), file);

        Assert.Equal(
            "Team BLUE's CITE team type was not found, and CITE has no team types to use instead.",
            Assert.Single(result.Changes, c => c.Field == "teams").Message);
    }

    /// <summary>A team with no short name is named in the report by its name.</summary>
    [Fact]
    public async Task Import_OfATypelessTeamWithNoShortName_NamesTheTeamByItsName()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        CiteKnows(teamTypes: [new TeamType { Id = Guid.NewGuid(), Name = "Standard" }]);
        var file = Exported(m =>
        {
            m.UseCite = true;
            m.Teams.Add(CiteTeam(m.Id, "", null, null, name: "Blue Team"));
        });

        var result = await Import(Client(actor), file);

        Assert.Equal(
            "Team Blue Team had no CITE team type; set to \"Standard\".",
            Assert.Single(result.Changes, c => c.Field == "teams").Message);
    }

    /// <summary>A team type found by the file's name is relinked without a line in the report.</summary>
    [Fact]
    public async Task Import_OfATeamTypeFoundByName_ReportsNothing()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var localId = Guid.NewGuid();
        CiteKnows(teamTypes: [new TeamType { Id = localId, Name = "Gold Cell" }]);
        var file = Exported(m =>
        {
            m.UseCite = true;
            m.Teams.Add(CiteTeam(m.Id, "BLUE", Guid.NewGuid(), "Gold Cell"));
        });

        var result = await Import(Client(actor), file);

        Assert.DoesNotContain(result.Changes, c => c.Field == "teams");
        Assert.Equal(localId, (await ReadBack(rb => rb.Teams.SingleAsync(t => t.MselId == result.Msel.Id, Ct))).CiteTeamTypeId);
    }

    [Fact]
    public async Task Import_WhenCiteCannotBeReached_ExplainsEachFailure()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        Factory.Cite
            .GetScoringModelsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool?>(), Arg.Any<CancellationToken>())
            .Throws(new HttpRequestException("Connection refused"));
        Factory.Cite.GetTeamTypesAsync(Arg.Any<CancellationToken>())
            .Throws(new HttpRequestException("Connection refused"));
        var file = Exported(m =>
        {
            CiteScoringModel(Guid.NewGuid(), "Incident Triage")(m);
            m.Teams.Add(TestData.Team(m.Id));
        });

        var result = await Import(Client(actor), file);

        Assert.Equal(
            "Could not check the scoring model in CITE, so it was not linked. Choose one before pushing.",
            Assert.Single(result.Failures, f => f.Step == "citeScoringModel").Message);
        Assert.Equal(
            "Could not check the teams' CITE team types, so they were imported unchecked.",
            Assert.Single(result.Failures, f => f.Step == "citeTeamTypes").Message);
    }

    [Fact]
    public async Task Import_ReportsGalleryAndCiteWhenTheyAreOn()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        CiteKnows();
        var file = Exported(m =>
        {
            m.UsePlayer = false;
            m.UseGallery = true;
            m.UseCite = true;
        });

        var result = await Import(Client(actor), file);

        Assert.Equal(
            [("useCite", "CITE integration is on."), ("useGallery", "Gallery integration is on.")],
            result.Changes.Select(c => (c.Field, c.Message)).Order());
    }

    /// <summary>A Caster MSEL is imported with Caster on, and the report lists Caster as it does the other apps.</summary>
    [Fact]
    public async Task Import_OfACasterMsel_ReportsThatCasterIsOn()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var file = Exported(m => m.UseCaster = true);

        var result = await Import(Client(actor), file);

        Assert.True(result.Msel.UseCaster);
        Assert.Equal(("useCaster", "Caster integration is on."), Assert.Single(result.Changes.Select(c => (c.Field, c.Message))));
    }

    /// <summary>A Caster directory the importer cannot view is dropped, and the report says nothing of it.</summary>
    [Fact]
    public async Task Import_OfACasterDirectoryCasterWillNotShow_DropsItWithoutReportingIt()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var directory = Guid.NewGuid();
        Factory.Caster.RefusesDirectory(directory);
        var file = Exported(m => m.CasterDirectoryId = directory);

        var result = await Import(Client(actor), file);

        Assert.Null(result.Msel.CasterDirectoryId);
        Assert.Empty(result.Changes);
        Assert.Empty(result.Failures);
    }

    /// <summary>
    /// A file the database still refuses used to come back as EF's "See the inner exception for details",
    /// behind "A server error occurred.". It is a 400 that names the table and the constraint, carries
    /// nothing of the database's own message, and saves nothing.
    /// </summary>
    [Fact]
    public async Task Import_ThatTheDatabaseRefuses_Is400AndNamesTheTableAndConstraint()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var before = await ReadBack(rb => rb.Msels.CountAsync(Ct));
        // a MSEL's data field may not also belong to an inject type
        var file = Exported(m => m.DataFields.Add(TestData.DataField(mselId: m.Id, injectTypeId: Guid.NewGuid())));

        var response = await Post(Client(actor), file, ImportRoute);

        var error = await AssertJsonError<Blueprint.Api.ViewModels.ApiError>(HttpStatusCode.BadRequest, response);
        Assert.Equal(
            "The MSEL could not be imported because a row in data_fields breaks a database rule (CK_data_fields_data_field_msel_or_inject_type). Nothing was imported.",
            error.Title);
        Assert.Null(error.Detail);
        Assert.Equal(before, await ReadBack(rb => rb.Msels.CountAsync(Ct)));
    }

    // ---------------------------------------------------------------------------------------------
    // Competencies, whose ids are local to the Blueprint that exported them
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Each competency link, the MSEL's and its teams', carries its competency's code and its framework's
    /// code, name and version beside the id, so another Blueprint can find the same competency.
    /// </summary>
    [Fact]
    public async Task Download_CarriesTheCodesOfEachLinkedCompetency()
    {
        var msel = TestData.Msel();
        var team = TestData.Team(msel.Id);
        var framework = TestData.CompetencyFramework(version: "2.0.0");
        var competency = TestData.Competency(framework.Id, idNumber: "T1118");
        await Seed(msel, team, framework, competency);
        await Seed(TestData.MselCompetency(msel.Id, competency.Id), TestData.TeamCompetency(team.Id, competency.Id));
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var exported = await ReadExport(await Client(actor).GetAsync($"/api/msels/{msel.Id}/json", Ct));

        foreach (var link in new[] { Single(exported, "MselCompetencies"), Single(Single(exported, "Teams"), "TeamCompetencies") })
        {
            Assert.Equal(competency.Id, link.GetProperty("CompetencyId").GetGuid());
            var carried = link.GetProperty("Competency");
            Assert.Equal("T1118", carried.GetProperty("IdNumber").GetString());
            Assert.Equal(competency.ShortName, carried.GetProperty("ShortName").GetString());
            var carriedFramework = carried.GetProperty("CompetencyFramework");
            Assert.Equal(framework.IdNumber, carriedFramework.GetProperty("IdNumber").GetString());
            Assert.Equal(framework.Name, carriedFramework.GetProperty("Name").GetString());
            Assert.Equal("2.0.0", carriedFramework.GetProperty("Version").GetString());
            // the codes, not the framework: its description stays behind
            Assert.Equal(JsonValueKind.Null, carriedFramework.GetProperty("Description").ValueKind);
        }
    }

    /// <summary>
    /// A link to a competency of a framework this Blueprint also has is pointed at the local competency
    /// with the same framework and competency codes, whatever its id is here.
    /// </summary>
    [Fact]
    public async Task Import_OfCompetencyLinksToAFrameworkThisBlueprintHas_LinksTheLocalCompetenciesByCode()
    {
        var framework = TestData.CompetencyFramework();
        var local = TestData.Competency(framework.Id, idNumber: "T1118");
        await Seed(framework, local);
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var file = Exported(m =>
        {
            var elsewhere = Guid.NewGuid();
            var team = TestData.Team(m.Id);
            team.TeamCompetencies.Add(CarriedLink(TestData.TeamCompetency(team.Id, elsewhere), framework.IdNumber, "T1118"));
            m.Teams.Add(team);
            m.MselCompetencies.Add(CarriedLink(TestData.MselCompetency(m.Id, elsewhere), framework.IdNumber, "T1118"));
        });

        var result = await Import(Client(actor), file);

        Assert.Equal(local.Id, Assert.Single(await ReadBack(rb => rb.MselCompetencies.Where(x => x.MselId == result.Msel.Id).ToListAsync(Ct))).CompetencyId);
        Assert.Equal(local.Id, Assert.Single(await ReadBack(rb => rb.TeamCompetencies.Where(x => x.Team.MselId == result.Msel.Id).ToListAsync(Ct))).CompetencyId);
        Assert.DoesNotContain(result.Changes, c => c.Field == "competencies");
    }

    /// <summary>
    /// A link to a framework this Blueprint does not have used to fail the whole import on its foreign key.
    /// It is dropped instead, and the report says how many links went and which frameworks are missing.
    /// </summary>
    [Fact]
    public async Task Import_OfCompetencyLinksToAFrameworkThisBlueprintLacks_DropsThemAndNamesTheFramework()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var frameworkCode = $"nice-{Guid.NewGuid()}";
        var file = Exported(m =>
        {
            var team = TestData.Team(m.Id);
            team.TeamCompetencies.Add(CarriedLink(TestData.TeamCompetency(team.Id, Guid.NewGuid()), frameworkCode, "T1118", "NICE Framework", "2.0.0"));
            m.Teams.Add(team);
            m.MselCompetencies.Add(CarriedLink(TestData.MselCompetency(m.Id, Guid.NewGuid()), frameworkCode, "T1118", "NICE Framework", "2.0.0"));
            m.MselCompetencies.Add(CarriedLink(TestData.MselCompetency(m.Id, Guid.NewGuid()), frameworkCode, "T1119", "NICE Framework", "2.0.0"));
        });

        var result = await Import(Client(actor), file);

        Assert.Equal(
            "3 competency links to the MSEL or its teams were not imported because their competencies are not in this Blueprint. Missing competency framework: NICE Framework 2.0.0.",
            Assert.Single(result.Changes, c => c.Field == "competencies").Message);
        Assert.Equal(1, result.Imported.Teams);
        Assert.Empty(await ReadBack(rb => rb.MselCompetencies.Where(x => x.MselId == result.Msel.Id).ToListAsync(Ct)));
        Assert.Empty(await ReadBack(rb => rb.TeamCompetencies.Where(x => x.Team.MselId == result.Msel.Id).ToListAsync(Ct)));
    }

    /// <summary>
    /// A framework this Blueprint has, but in a version without one of the file's competencies: that link
    /// is dropped, and no framework is reported missing.
    /// </summary>
    [Fact]
    public async Task Import_OfALinkToACompetencyTheLocalFrameworkLacks_DropsOnlyThatLink()
    {
        var framework = TestData.CompetencyFramework();
        var local = TestData.Competency(framework.Id, idNumber: "T1118");
        await Seed(framework, local);
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var file = Exported(m =>
        {
            m.MselCompetencies.Add(CarriedLink(TestData.MselCompetency(m.Id, Guid.NewGuid()), framework.IdNumber, "T1118"));
            m.MselCompetencies.Add(CarriedLink(TestData.MselCompetency(m.Id, Guid.NewGuid()), framework.IdNumber, "T9999"));
        });

        var result = await Import(Client(actor), file);

        Assert.Equal(
            "1 competency link to the MSEL or a team was not imported because its competency is not in this Blueprint.",
            Assert.Single(result.Changes, c => c.Field == "competencies").Message);
        Assert.Equal(local.Id, Assert.Single(await ReadBack(rb => rb.MselCompetencies.Where(x => x.MselId == result.Msel.Id).ToListAsync(Ct))).CompetencyId);
    }

    /// <summary>
    /// A file from before the export carried codes has only the ids: a link keeps its competency if that
    /// id is here, and is otherwise dropped and reported.
    /// </summary>
    [Fact]
    public async Task Import_OfAnOlderFileWithoutCodes_KeepsOnlyTheLinksToCompetenciesHere()
    {
        var framework = TestData.CompetencyFramework();
        var local = TestData.Competency(framework.Id);
        await Seed(framework, local);
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var file = Exported(m =>
        {
            var team = TestData.Team(m.Id);
            team.TeamCompetencies.Add(TestData.TeamCompetency(team.Id, local.Id));
            team.TeamCompetencies.Add(TestData.TeamCompetency(team.Id, Guid.NewGuid()));
            m.Teams.Add(team);
            m.MselCompetencies.Add(TestData.MselCompetency(m.Id, local.Id));
            m.MselCompetencies.Add(TestData.MselCompetency(m.Id, Guid.NewGuid()));
        });

        var result = await Import(Client(actor), file);

        Assert.Equal(local.Id, Assert.Single(await ReadBack(rb => rb.MselCompetencies.Where(x => x.MselId == result.Msel.Id).ToListAsync(Ct))).CompetencyId);
        Assert.Equal(local.Id, Assert.Single(await ReadBack(rb => rb.TeamCompetencies.Where(x => x.Team.MselId == result.Msel.Id).ToListAsync(Ct))).CompetencyId);
        Assert.Equal(
            "2 competency links to the MSEL or its teams were not imported because their competencies are not in this Blueprint.",
            Assert.Single(result.Changes, c => c.Field == "competencies").Message);
    }

    /// <summary>
    /// Two of the file's competencies that are one competency here give one link, as the unique index on
    /// the link requires, rather than a failed save.
    /// </summary>
    [Fact]
    public async Task Import_OfTwoLinksThatMatchOneCompetencyHere_KeepsOneLink()
    {
        var framework = TestData.CompetencyFramework();
        var local = TestData.Competency(framework.Id, idNumber: "T1118");
        await Seed(framework, local);
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var file = Exported(m =>
        {
            m.MselCompetencies.Add(TestData.MselCompetency(m.Id, local.Id));
            m.MselCompetencies.Add(CarriedLink(TestData.MselCompetency(m.Id, Guid.NewGuid()), framework.IdNumber, "T1118"));
        });

        var result = await Import(Client(actor), file);

        Assert.Equal(local.Id, Assert.Single(await ReadBack(rb => rb.MselCompetencies.Where(x => x.MselId == result.Msel.Id).ToListAsync(Ct))).CompetencyId);
        Assert.DoesNotContain(result.Changes, c => c.Field == "competencies");
    }

    /// <summary>A real export, codes and all, imports back into the Blueprint it came from with its links.</summary>
    [Fact]
    public async Task Download_ThenImport_KeepsTheCompetencyLinks()
    {
        var msel = TestData.Msel();
        var team = TestData.Team(msel.Id);
        var framework = TestData.CompetencyFramework();
        var competency = TestData.Competency(framework.Id);
        await Seed(msel, team, framework, competency);
        await Seed(TestData.MselCompetency(msel.Id, competency.Id), TestData.TeamCompetency(team.Id, competency.Id));
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels, SystemPermission.CreateMsels).SeedAsync();
        var exported = await Client(actor).GetAsync($"/api/msels/{msel.Id}/json", Ct);
        Assert.Equal(HttpStatusCode.OK, exported.StatusCode);

        var result = await Import(Client(actor), await exported.Content.ReadAsStringAsync(Ct));

        Assert.Equal(competency.Id, Assert.Single(await ReadBack(rb => rb.MselCompetencies.Where(x => x.MselId == result.Msel.Id).ToListAsync(Ct))).CompetencyId);
        Assert.Equal(competency.Id, Assert.Single(await ReadBack(rb => rb.TeamCompetencies.Where(x => x.Team.MselId == result.Msel.Id).ToListAsync(Ct))).CompetencyId);
        Assert.Equal(1, await ReadBack(rb => rb.CompetencyFrameworks.CountAsync(f => f.IdNumber == framework.IdNumber, Ct)));
        Assert.DoesNotContain(result.Changes, c => c.Field == "competencies");
    }

    /// <summary>
    /// A Competency data field names competencies by code, in its options and in the scenario event values,
    /// with no foreign key behind them. Codes of the competencies the import kept stay; codes of the ones
    /// it dropped are removed with them, and the report counts them.
    /// </summary>
    [Fact]
    public async Task Import_OfACompetencyDataField_KeepsTheCodesOfTheCompetenciesKeptAndRemovesTheRest()
    {
        var framework = TestData.CompetencyFramework();
        var local = TestData.Competency(framework.Id, idNumber: "T1118");
        await Seed(framework, local);
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var missingFramework = $"dcwf-{Guid.NewGuid()}";
        var file = Exported(m =>
        {
            m.MselCompetencies.Add(CarriedLink(TestData.MselCompetency(m.Id, Guid.NewGuid()), framework.IdNumber, "T1118"));
            m.MselCompetencies.Add(CarriedLink(TestData.MselCompetency(m.Id, Guid.NewGuid()), missingFramework, "S0002"));
            var dataField = TestData.DataField(mselId: m.Id, dataType: DataFieldType.Competency);
            dataField.DataOptions.Add(TestData.DataOption(dataField.Id, "T1118", "competency T1118", displayOrder: 1));
            dataField.DataOptions.Add(TestData.DataOption(dataField.Id, "S0002", "competency S0002", displayOrder: 2));
            m.DataFields.Add(dataField);
            var scenarioEvent = TestData.ScenarioEvent(m.Id);
            scenarioEvent.DataValues.Add(TestData.DataValue(dataField.Id, scenarioEvent.Id, "T1118, S0002"));
            var otherEvent = TestData.ScenarioEvent(m.Id);
            otherEvent.DataValues.Add(TestData.DataValue(dataField.Id, otherEvent.Id, "S0002"));
            m.ScenarioEvents.Add(scenarioEvent);
            m.ScenarioEvents.Add(otherEvent);
        });

        var result = await Import(Client(actor), file);

        var field = await ReadBack(rb => rb.DataFields.Include(df => df.DataOptions).SingleAsync(df => df.MselId == result.Msel.Id, Ct));
        Assert.Equal("T1118", Assert.Single(field.DataOptions).OptionName);
        var values = await ReadBack(rb => rb.DataValues.Where(dv => dv.DataFieldId == field.Id).Select(dv => dv.Value).ToListAsync(Ct));
        Assert.Equal(["", "T1118"], values.Order());
        Assert.Contains(result.Changes, c => c.Field == "competencies" && c.Message ==
            "Competencies that are not in this Blueprint were removed from Competency data fields: 1 option and 2 entries in scenario event values.");
    }

    /// <summary>
    /// A file from before MSELs had competencies has none to hold a Competency field's codes to, so a code
    /// stays if any competency here has it.
    /// </summary>
    [Fact]
    public async Task Import_OfACompetencyDataFieldWithNoMselCompetencies_KeepsTheCodesOfCompetenciesHere()
    {
        var framework = TestData.CompetencyFramework();
        var code = $"K-{Guid.NewGuid()}";
        await Seed(framework, TestData.Competency(framework.Id, idNumber: code));
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var file = Exported(m =>
        {
            var dataField = TestData.DataField(mselId: m.Id, dataType: DataFieldType.Competency);
            dataField.DataOptions.Add(TestData.DataOption(dataField.Id, code, "here", displayOrder: 1));
            dataField.DataOptions.Add(TestData.DataOption(dataField.Id, "NOT-HERE", "nowhere", displayOrder: 2));
            m.DataFields.Add(dataField);
            var scenarioEvent = TestData.ScenarioEvent(m.Id);
            scenarioEvent.DataValues.Add(TestData.DataValue(dataField.Id, scenarioEvent.Id, $"NOT-HERE, {code}"));
            m.ScenarioEvents.Add(scenarioEvent);
        });

        var result = await Import(Client(actor), file);

        var field = await ReadBack(rb => rb.DataFields.Include(df => df.DataOptions).SingleAsync(df => df.MselId == result.Msel.Id, Ct));
        Assert.Equal(code, Assert.Single(field.DataOptions).OptionName);
        Assert.Equal(code, await ReadBack(rb => rb.DataValues.Where(dv => dv.DataFieldId == field.Id).Select(dv => dv.Value).SingleAsync(Ct)));
        Assert.Equal(
            "Competencies that are not in this Blueprint were removed from Competency data fields: 1 option and 1 entry in scenario event values.",
            Assert.Single(result.Changes, c => c.Field == "competencies").Message);
    }

    /// <summary>
    /// Some frameworks' codes are Guids. A copy swaps every Guid-shaped value for the id it gave the same
    /// row and blanks the ones it has no new id for; a Competency field's value is a code, so it is kept.
    /// </summary>
    [Fact]
    public async Task Import_OfACompetencyValueWhoseCodeIsAGuid_KeepsIt()
    {
        var framework = TestData.CompetencyFramework();
        var code = Guid.NewGuid().ToString();
        var local = TestData.Competency(framework.Id, idNumber: code);
        await Seed(framework, local);
        var actor = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();
        var file = Exported(m =>
        {
            m.MselCompetencies.Add(TestData.MselCompetency(m.Id, local.Id));
            var dataField = TestData.DataField(mselId: m.Id, dataType: DataFieldType.Competency);
            dataField.DataOptions.Add(TestData.DataOption(dataField.Id, code, "a CASE competency"));
            m.DataFields.Add(dataField);
            var scenarioEvent = TestData.ScenarioEvent(m.Id);
            scenarioEvent.DataValues.Add(TestData.DataValue(dataField.Id, scenarioEvent.Id, code));
            m.ScenarioEvents.Add(scenarioEvent);
        });

        var result = await Import(Client(actor), file);

        var field = await ReadBack(rb => rb.DataFields.SingleAsync(df => df.MselId == result.Msel.Id, Ct));
        Assert.Equal(code, await ReadBack(rb => rb.DataValues.Where(dv => dv.DataFieldId == field.Id).Select(dv => dv.Value).SingleAsync(Ct)));
        Assert.Empty(result.Changes);
    }

    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Gives a file's competency link the codes an export carries: its competency's and its framework's.
    /// </summary>
    private static T CarriedLink<T>(T link, string frameworkCode, string competencyCode, string frameworkName = null, string version = null)
        where T : class
    {
        var competency = new CompetencyEntity
        {
            IdNumber = competencyCode,
            ShortName = $"competency {competencyCode}",
            CompetencyFramework = new CompetencyFrameworkEntity { IdNumber = frameworkCode, Name = frameworkName, Version = version }
        };
        switch (link)
        {
            case MselCompetencyEntity mselCompetency:
                competency.Id = mselCompetency.CompetencyId;
                mselCompetency.Competency = competency;
                break;
            case TeamCompetencyEntity teamCompetency:
                competency.Id = teamCompetency.CompetencyId;
                teamCompetency.Competency = competency;
                break;
        }

        return link;
    }

    /// <summary>
    /// Tells the substituted CITE client what this installation's CITE contains. Both lists default to
    /// empty rather than being left unstubbed, because an unstubbed substitute answers null and the
    /// import's own <c>catch</c> would then hide which call the test meant to arrange.
    /// </summary>
    private void CiteKnows(
        ICollection<ScoringModel> scoringModels = null,
        ICollection<TeamType> teamTypes = null)
    {
        Factory.Cite
            .GetScoringModelsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool?>(), Arg.Any<CancellationToken>())
            .Returns(scoringModels ?? []);
        Factory.Cite.GetTeamTypesAsync(Arg.Any<CancellationToken>())
            .Returns(teamTypes ?? []);
    }

    /// <summary>
    /// A file holding one data field of <paramref name="dataType"/> and one scenario event whose value in
    /// it is <paramref name="value"/>, and the id the field was exported under.
    /// </summary>
    private static (string File, Guid DataFieldId) ExportedWithOneCell(DataFieldType dataType, string value)
    {
        var dataFieldId = Guid.Empty;
        var file = Exported(m =>
        {
            var dataField = TestData.DataField(mselId: m.Id, dataType: dataType);
            var scenarioEvent = TestData.ScenarioEvent(m.Id);
            scenarioEvent.DataValues.Add(TestData.DataValue(dataField.Id, scenarioEvent.Id, value));
            m.DataFields.Add(dataField);
            m.ScenarioEvents.Add(scenarioEvent);
            dataFieldId = dataField.Id;
        });

        return (file, dataFieldId);
    }

    /// <summary>A CITE MSEL whose file names the scoring model <paramref name="id"/> under <paramref name="name"/>.</summary>
    private static Action<MselEntity> CiteScoringModel(Guid? id, string name) => m =>
    {
        m.UseCite = true;
        m.CiteScoringModelId = id;
        m.CiteScoringModelName = name;
    };

    /// <summary>A team of <paramref name="mselId"/> carrying the CITE team type the file gives it.</summary>
    private static TeamEntity CiteTeam(Guid mselId, string shortName, Guid? typeId, string typeName, string name = null)
    {
        var team = TestData.Team(mselId);
        team.ShortName = shortName;
        team.Name = name ?? team.Name;
        team.CiteTeamTypeId = typeId;
        team.CiteTeamTypeName = typeName;

        return team;
    }

    /// <summary>
    /// Builds the file an export would produce, in the dialect the importer actually reads.
    /// </summary>
    /// <remarks>
    /// Deliberately serialized with <c>ReferenceHandler.Preserve</c> - the handler
    /// <c>UploadJsonAsync</c> deserializes with - rather than with the exporter's <c>IgnoreCycles</c>,
    /// so that these tests are about what the import does with a MSEL and not about the dialect
    /// mismatch. That mismatch is the subject of exactly one test,
    /// <see cref="Download_ThenUpload_FailsBecauseTheTwoHalvesDisagreeAboutTheDialect"/>, which uses a
    /// real export instead.
    /// </remarks>
    private static string Exported(Action<MselEntity> arrange = null)
    {
        var msel = TestData.Msel();
        arrange?.Invoke(msel);

        return JsonSerializer.Serialize(msel, new JsonSerializerOptions
        {
            ReferenceHandler = ReferenceHandler.Preserve
        });
    }

    private async Task<Msel> Upload(HttpClient client, string file)
    {
        var response = await Post(client, file, UploadRoute);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return await Read<Msel>(response);
    }

    /// <remarks>
    /// The content must be awaited before the <c>using</c> falls out of scope - <c>TestServer</c> reads
    /// the request body inside <c>SendAsync</c>.
    /// </remarks>
    private async Task<MselImportResult> Import(HttpClient client, string file)
    {
        var response = await Post(client, file, ImportRoute);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return await Read<MselImportResult>(response);
    }

    private const string UploadRoute = "/api/msels/json";

    private const string ImportRoute = "/api/msels/json/import";

    private async Task<HttpResponseMessage> Post(HttpClient client, string file, string path)
    {
        using var content = new MultipartFormDataContent();

        var upload = new ByteArrayContent(Encoding.UTF8.GetBytes(file));
        upload.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Add(upload, "ToUpload", "msel.json");

        return await client.PostAsync(path, content, Ct);
    }

    /// <summary>
    /// Reads a download as raw JSON rather than through a view model, because the export is the entity
    /// graph - it has no view model, and half of what it carries is not on <c>Msel</c>.
    /// </summary>
    private async Task<JsonElement> ReadExport(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(Ct)).RootElement;
    }

    private static JsonElement Single(JsonElement parent, string collection)
    {
        var items = parent.GetProperty(collection).EnumerateArray().ToList();

        return Assert.Single(items);
    }

    private async Task<T> Read<T>(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<T>(JsonOptions, Ct);
}
