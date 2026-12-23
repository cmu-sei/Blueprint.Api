// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
/// What building each MSEL with AI used: every model call is recorded against its MSEL, or its draft until the draft
/// becomes a MSEL, and each call is costed from the Ai:Prices setting when it is recorded.
/// </summary>
public class AiUsageEndpointTests(DatabaseFixture fixture, AiEnabledFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<AiEnabledFactory>
{
    private readonly IAiModelClient _model = factory.Model;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _model.ClearSubstitute();
    }

    /// <summary>The usage a Messages API answer reports is read whole, a refusal included; an image call counts one image.</summary>
    [Fact]
    public void Read_TakesTheTokensAndStopReasonFromTheAnswer()
    {
        var answer = JsonDocument.Parse("""{"stop_reason":"refusal","usage":{"input_tokens":45565,"output_tokens":39573,"cache_read_input_tokens":12,"cache_creation_input_tokens":34}}""").RootElement;

        var usage = AiUsageRecorder.Read("test-model", answer, 0);
        var photo = AiUsageRecorder.Read("test-image", default, 1);

        Assert.Equal((45565, 39573, 12, 34, "refusal"), (usage.InputTokens, usage.OutputTokens, usage.CacheReadTokens, usage.CacheWriteTokens, usage.StopReason));
        Assert.Equal((0, 1), (photo.InputTokens, photo.Images));
    }

    /// <summary>A call is recorded with what the request said it was for, a photo as a photo whatever the request.</summary>
    [Fact]
    public async Task Record_SavesTheCallAgainstTheRequestsMselOrDraft()
    {
        var draftId = Guid.NewGuid();
        // the recorder runs inside a request, whose test database the session header names
        var accessor = Factory.Services.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>();
        var request = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        request.Request.Headers[TestSessions.HeaderName] = SessionId;
        accessor.HttpContext = request;
        using (var scope = Factory.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<IAiUsageContext>().Use("article", draftId: draftId);
            var recorder = scope.ServiceProvider.GetRequiredService<IAiUsageRecorder>();
            await recorder.RecordAsync("test-model", JsonDocument.Parse("""{"stop_reason":"tool_use","usage":{"input_tokens":100,"output_tokens":50}}""").RootElement, 0, Ct);
            await recorder.RecordAsync("test-image", default, 1, Ct);
            // the MSEL's own picture is not a news photo
            scope.ServiceProvider.GetRequiredService<IAiUsageContext>().Use("image", draftId: draftId);
            await recorder.RecordAsync("test-image", default, 1, Ct);
        }
        accessor.HttpContext = null;

        await using var db = NewContext();
        var rows = await db.AiUsages.Where(u => u.DraftId == draftId).OrderBy(u => u.Operation).ToListAsync(Ct);
        Assert.Equal([("article", 100, 0), ("image", 0, 1), ("photo", 0, 1)], rows.Select(r => (r.Operation, r.InputTokens, r.Images)));
        Assert.All(rows, r => Assert.Null(r.MselId));
        // 100 × $2 + 50 × $10 per million, and each image at $0.04
        Assert.Equal([700L, 40_000L, 40_000L], rows.Select(r => r.EstimatedCostMicros.Value));
    }

    /// <summary>The call already happened, so a price too large to cost it with leaves it recorded without a cost instead of failing it.</summary>
    [Fact]
    public async Task Record_WithAPriceTooLargeToTotal_SavesTheCallWithNoCost()
    {
        var msel = TestData.Msel();
        await Seed(msel);
        var accessor = Factory.Services.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>();
        var request = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        request.Request.Headers[TestSessions.HeaderName] = SessionId;
        accessor.HttpContext = request;
        using (var scope = Factory.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<IAiUsageContext>().Use("draft", msel.Id);
            await scope.ServiceProvider.GetRequiredService<IAiUsageRecorder>()
                .RecordAsync("overflow-model", JsonDocument.Parse("""{"usage":{"input_tokens":1000}}""").RootElement, 0, Ct);
        }
        accessor.HttpContext = null;

        await using var db = NewContext();
        var row = await db.AiUsages.SingleAsync(u => u.MselId == msel.Id, Ct);
        Assert.Equal(1000, row.InputTokens);
        Assert.Null(row.EstimatedCostMicros);
    }

    /// <summary>A speech request is an audio row, whatever the request is for, counting the characters it voiced.</summary>
    [Fact]
    public async Task RecordSpeech_SavesAnAudioRowOfCharacters()
    {
        var msel = TestData.Msel();
        await Seed(msel);
        var accessor = Factory.Services.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>();
        var request = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        request.Request.Headers[TestSessions.HeaderName] = SessionId;
        accessor.HttpContext = request;
        using (var scope = Factory.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<IAiUsageContext>().Use("script", msel.Id);
            await scope.ServiceProvider.GetRequiredService<IAiUsageRecorder>().RecordSpeechAsync("polly-neural", 1250, Ct);
        }
        accessor.HttpContext = null;

        await using var db = NewContext();
        var row = await db.AiUsages.SingleAsync(u => u.MselId == msel.Id, Ct);
        Assert.Equal((AiUsageRecorder.Audio, "polly-neural", 1250, 0, 0), (row.Operation, row.Model, row.InputTokens, row.OutputTokens, row.Images));
        // $16 per million characters
        Assert.Equal(20_000, row.EstimatedCostMicros);
    }

    /// <summary>What a call cost stays what it was recorded with, though Ai:Prices would now price it differently.</summary>
    [Fact]
    public async Task GetByMsel_KeepsTheCostACallWasRecordedWithWhenThePriceHasChanged()
    {
        var msel = TestData.Msel();
        // recorded when input was $3 a million; the factory now has test-model at $2
        await Seed(msel, Usage(msel.Id, "draft", "test-model", 10_000_000, cost: 30_000_000));
        var owner = await Actor().WithSystemPermissions(SystemPermission.ViewAICosts).OnMsel(msel, MselRole.Owner).SeedAsync();

        var summary = await Read<AiUsageSummary>(await Client(owner).GetAsync($"/api/msels/{msel.Id}/ai-usage", Ct));

        Assert.Equal(30_000_000, summary.EstimatedCostMicros);
    }

    /// <summary>The characters voiced are priced per million under the speech model's price, and kept out of the token totals.</summary>
    [Fact]
    public async Task GetByMsel_PricesAudioByTheCharacter()
    {
        var msel = TestData.Msel();
        await Seed(msel, Usage(msel.Id, "script", "test-model", 1000, 500, cost: 7_000),
            Usage(msel.Id, AiUsageRecorder.Audio, "polly-neural", 1250, stopReason: null, cost: 20_000),
            Usage(msel.Id, AiUsageRecorder.Audio, "polly-neural", 1250, stopReason: null, cost: 20_000));
        var owner = await Actor().WithSystemPermissions(SystemPermission.ViewAICosts).OnMsel(msel, MselRole.Owner).SeedAsync();

        var summary = await Read<AiUsageSummary>(await Client(owner).GetAsync($"/api/msels/{msel.Id}/ai-usage", Ct));

        Assert.Equal((1000L, 2500L), (summary.InputTokens, summary.Characters));
        var audio = summary.ByOperation.Single(o => o.Name == AiUsageRecorder.Audio);
        // 2,500 characters at $16 per million, kept out of the token totals
        Assert.Equal((2, 0L, 2500L, 40_000L), (audio.Calls, audio.InputTokens, audio.Characters, audio.EstimatedCostMicros));
        // and 1,000 × $2 + 500 × $10 per million for the script
        Assert.Equal(40_000 + 7_000, summary.EstimatedCostMicros);
        Assert.Empty(summary.Unpriced);
    }

    /// <summary>The MSEL's totals and each operation's, priced where every model has a price, for its owner.</summary>
    [Fact]
    public async Task GetByMsel_TotalsAndPricesTheMselsCalls()
    {
        var msel = TestData.Msel();
        await Seed(msel,
            Usage(msel.Id, "draft", "test-model", 45565, 39573, cost: 486_860),
            Usage(msel.Id, "article", "test-model", 2000, 3000, cost: 34_000),
            Usage(msel.Id, "article", "test-model", 1000, 1000, stopReason: "refusal", cost: 12_000),
            Usage(msel.Id, "photo", "test-image", images: 1, cost: 40_000));
        var owner = await Actor().WithSystemPermissions(SystemPermission.ViewAICosts).OnMsel(msel, MselRole.Owner).SeedAsync();

        var summary = await Read<AiUsageSummary>(await Client(owner).GetAsync($"/api/msels/{msel.Id}/ai-usage", Ct));

        Assert.Equal((4, 1, 48565L, 43573L, 1), (summary.Calls, summary.Refused, summary.InputTokens, summary.OutputTokens, summary.Images));
        // 48,565 × $2 + 43,573 × $10 per million, and one image at $0.04
        Assert.Equal(572_860, summary.EstimatedCostMicros);
        Assert.Empty(summary.Unpriced);
        Assert.Equal(["article", "draft", "photo"], summary.ByOperation.Select(o => o.Name));
        // 3,000 × $2 + 4,000 × $10 per million, the refused call billed too
        Assert.Equal(46_000, summary.ByOperation[0].EstimatedCostMicros);
    }

    /// <summary>A model without a price is left out of the estimate, which totals the rest, and is named, even when other calls to it were priced.</summary>
    [Fact]
    public async Task GetByMsel_WithAnUnpricedModel_EstimatesThePricedCalls()
    {
        var msel = TestData.Msel();
        await Seed(msel, Usage(msel.Id, "draft", "test-model", 1000, 1000, cost: 12_000), Usage(msel.Id, "draft", "test-model", 1000, 1000),
            Usage(msel.Id, "assist", "other-model", 1000, 1000));
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewMsels, SystemPermission.ViewAICosts).SeedAsync();

        var summary = await Read<AiUsageSummary>(await Client(actor).GetAsync($"/api/msels/{msel.Id}/ai-usage", Ct));

        Assert.Equal(12_000, summary.EstimatedCostMicros);
        Assert.Equal(["other-model", "test-model"], summary.Unpriced);
        Assert.Null(summary.ByOperation.Single(o => o.Name == "assist").EstimatedCostMicros);
        Assert.NotNull(summary.ByOperation.Single(o => o.Name == "draft").EstimatedCostMicros);
    }

    /// <summary>
    /// The calls are totalled in the database, one bucket for each operation and model, and the buckets add up to what the
    /// calls do one by one: an operation that used two models adds up the costs of both, the first and last calls are the
    /// earliest and latest of any bucket, and token totals past what an int holds still add up.
    /// </summary>
    [Fact]
    public async Task GetByMsel_TotalsTheCallsOfEachOperationAcrossItsModels()
    {
        var msel = TestData.Msel();
        var first = Usage(msel.Id, "draft", "test-model", 1000, 1000, cost: 12_000);
        var middle = Usage(msel.Id, "draft", "test-model", 2000, 3000, stopReason: "refusal", cost: 34_000);
        var early = Usage(msel.Id, "assist", "test-model", 1000, 1000, cost: 12_000);
        var last = Usage(msel.Id, "assist", "test-model", 1000, 1000, cost: 12_000);
        var large = Usage(msel.Id, "draft", "other-model", 1_500_000_000, 0);
        var larger = Usage(msel.Id, "draft", "other-model", 1_500_000_000, 0);
        await Seed(msel, first, middle, early, last, large, larger);
        // saving stamps DateCreated, so the times are set afterwards; the earliest and latest calls are in different
        // buckets, each with a call between them
        var start = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        await Dated(first.Id, start);
        await Dated(early.Id, start.AddDays(1));
        await Dated(middle.Id, start.AddDays(2));
        await Dated(last.Id, start.AddDays(3));
        await Dated(large.Id, start.AddHours(36));
        await Dated(larger.Id, start.AddHours(36));
        var owner = await Actor().WithSystemPermissions(SystemPermission.ViewAICosts).OnMsel(msel, MselRole.Owner).SeedAsync();

        var summary = await Read<AiUsageSummary>(await Client(owner).GetAsync($"/api/msels/{msel.Id}/ai-usage", Ct));

        var draft = summary.ByOperation.Single(o => o.Name == "draft");
        Assert.Equal((4, 1, 3_000_003_000L, 4000L), (draft.Calls, draft.Refused, draft.InputTokens, draft.OutputTokens));
        // only the test-model calls were recorded with a cost
        Assert.Equal(46_000, draft.EstimatedCostMicros);
        Assert.Equal(["other-model"], summary.Unpriced);
        Assert.Equal((6, 3_000_005_000L), (summary.Calls, summary.InputTokens));
        Assert.Equal(start, summary.FirstCall);
        Assert.Equal(start.AddDays(3), summary.LastCall);
    }

    /// <summary>
    /// The all-MSELs list adds up each MSEL's buckets, several operations and models included, and leaves out the calls
    /// made before <c>since</c>.
    /// </summary>
    [Fact]
    public async Task GetAll_TotalsEachMselsBucketsSinceTheDateGiven()
    {
        var msel = TestData.Msel();
        var old = Usage(msel.Id, "draft", "test-model", 500_000, 500_000, cost: 6_000_000);
        var atCutoff = Usage(msel.Id, "draft", "test-model", 1000, 1000, cost: 12_000);
        var cached = Usage(msel.Id, "article", "test-model", 2000, 3000, cost: 43_000);
        cached.CacheReadTokens = 5000;
        cached.CacheWriteTokens = 1000;
        await Seed(msel, old, atCutoff, cached,
            Usage(msel.Id, "article", "other-model", 4000, 0),
            Usage(msel.Id, "photo", "test-image", images: 1, cost: 40_000));
        // since is inclusive: a call made at the cutoff counts, one a second before it does not
        var since = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
        await Dated(atCutoff.Id, since);
        await Dated(old.Id, since.AddSeconds(-1));
        var admin = await Actor().WithSystemPermissions(SystemPermission.ViewMsels, SystemPermission.ViewAICosts).SeedAsync();

        var all = await Read<List<AiUsageSummary>>(await Client(admin).GetAsync($"/api/ai-usage?since={since:O}", Ct));

        var summary = all.Single(s => s.MselId == msel.Id);
        Assert.Equal(msel.Name, summary.MselName);
        Assert.Equal((4, 7000L, 4000L, 1), (summary.Calls, summary.InputTokens, summary.OutputTokens, summary.Images));
        Assert.Equal((5000L, 1000L), (summary.CacheReadTokens, summary.CacheWriteTokens));
        Assert.Equal(["article", "draft", "photo"], summary.ByOperation.Select(o => o.Name));
        // 12,000 + 43,000 + 40,000; other-model had no price
        Assert.Equal(95_000, summary.EstimatedCostMicros);
        Assert.Equal(["other-model"], summary.Unpriced);
    }

    /// <summary>A date with no time zone is read as UTC, where PostgreSQL would refuse it.</summary>
    [Fact]
    public async Task GetAll_ReadsASinceWithNoTimeZoneAsUtc()
    {
        var msel = TestData.Msel();
        var before = Usage(msel.Id, "draft", "test-model", 1000);
        var after = Usage(msel.Id, "draft", "test-model", 2000);
        await Seed(msel, before, after);
        var midnight = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
        await Dated(before.Id, midnight.AddSeconds(-1));
        await Dated(after.Id, midnight);
        var admin = await Actor().WithSystemPermissions(SystemPermission.ViewMsels).SeedAsync();

        var all = await Read<List<AiUsageSummary>>(await Client(admin).GetAsync("/api/ai-usage?since=2026-12-10", Ct));

        Assert.Equal(2000, all.Single(s => s.MselId == msel.Id).InputTokens);
    }

    private Task Dated(Guid usageId, DateTime when) =>
        Db.AiUsages.Where(u => u.Id == usageId).ExecuteUpdateAsync(u => u.SetProperty(x => x.DateCreated, when), Ct);

    /// <summary>What an exercise cost is not for its participants or editors, only its owner and ViewMsels holders.</summary>
    [Theory]
    [InlineData(MselRole.Editor)]
    [InlineData(MselRole.Viewer)]
    public async Task GetByMsel_WithoutOwnership_Is403(MselRole role)
    {
        var msel = TestData.Msel();
        await Seed(msel);
        var actor = await Actor().OnMsel(msel, role).SeedAsync();

        var response = await Client(actor).GetAsync($"/api/msels/{msel.Id}/ai-usage", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    /// <summary>Every MSEL's totals, most expensive first, for a ViewMsels holder who may see costs.</summary>
    [Fact]
    public async Task GetAll_ListsEachMselMostExpensiveFirst()
    {
        var cheap = TestData.Msel();
        var dear = TestData.Msel();
        // the dearer MSEL used fewer tokens, so a token ranking would put it last
        await Seed(cheap, dear, Usage(cheap.Id, "draft", "test-model", 5000, 500, cost: 15_000), Usage(dear.Id, "photo", "test-image", images: 20, cost: 800_000));
        var admin = await Actor().WithSystemPermissions(SystemPermission.ViewMsels, SystemPermission.ViewAICosts).SeedAsync();
        var creator = await Actor().WithSystemPermissions(SystemPermission.CreateMsels).SeedAsync();

        var all = await Read<List<AiUsageSummary>>(await Client(admin).GetAsync("/api/ai-usage", Ct));

        var mine = all.Where(s => s.MselId == cheap.Id || s.MselId == dear.Id).ToList();
        Assert.Equal([dear.Id, cheap.Id], mine.Select(s => s.MselId));
        Assert.Equal(dear.Name, mine[0].MselName);
        Assert.Equal(HttpStatusCode.Forbidden, (await Client(creator).GetAsync("/api/ai-usage", Ct)).StatusCode);
    }

    /// <summary>
    /// A drafted MSEL takes over the calls its draft made, so what writing it cost counts toward it; another user's
    /// calls under the same draft ID are not taken.
    /// </summary>
    [Fact]
    public async Task Import_TakesOverTheDraftsCalls()
    {
        var template = TestData.Msel(isTemplate: true);
        await Seed(template, TestData.DataField(template.Id, name: "Title", displayOrder: 1));
        // importing a draft is an AI route, so it needs UseAI
        var planner = await Actor().WithSystemPermissions(SystemPermission.CreateMsels, SystemPermission.UseAI).SeedAsync();
        var draftId = Guid.NewGuid();
        var mine = Usage(null, "draft", "test-model", 1000, 1000, draftId: draftId, createdBy: planner.Id);
        var theirs = Usage(null, "article", "test-model", 1000, 1000, draftId: draftId, createdBy: Guid.NewGuid());
        await Seed(mine, theirs);
        var draft = new MselDraft
        {
            DraftId = draftId,
            Name = "Deep Bite",
            DurationMinutes = 60,
            Moves = [new MselDraftMove { MoveNumber = 0, Description = "Start" }],
            Injects = [new MselDraftInject { Minutes = 5, Values = new Dictionary<string, string> { ["Title"] = "Outage" } }]
        };

        var response = await Client(planner).PostAsJsonAsync("/api/msels/ai-draft/import", new MselDraftImport { TemplateMselId = template.Id, Draft = draft }, JsonOptions, Ct);

        var mselId = (await Read<MselImportResult>(response)).Msel.Id;
        await using var db = NewContext();
        Assert.Equal(mselId, (await db.AiUsages.SingleAsync(u => u.Id == mine.Id, Ct)).MselId);
        Assert.Null((await db.AiUsages.SingleAsync(u => u.Id == theirs.Id, Ct)).MselId);
    }

    /// <summary>A draft comes back with its own ID, which its later calls and its import carry.</summary>
    [Fact]
    public async Task Draft_HasADraftId()
    {
        var template = TestData.Msel(isTemplate: true);
        await Seed(template, TestData.DataField(template.Id, name: "Title", displayOrder: 1));
        var planner = await Actor().WithSystemPermissions(SystemPermission.CreateMsels, SystemPermission.UseAI).SeedAsync();
        _model.InvokeToolAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<System.Text.Json.Nodes.JsonObject>(), Arg.Any<System.Threading.CancellationToken>()).Returns(_ =>
            JsonDocument.Parse("""{"name":"Deep Bite","durationMinutes":60,"moves":[],"teams":[],"organizations":[],"injects":[]}""").RootElement.Clone());

        var result = await Read<MselDraftResult>(await Client(planner).PostAsJsonAsync("/api/msels/ai-draft", new MselDraftRequest { TemplateMselId = template.Id, Prompt = "Cables" }, JsonOptions, Ct));

        Assert.NotEqual(Guid.Empty, result.Draft.DraftId);
    }

    private static AiUsageEntity Usage(Guid? mselId, string operation, string model, int input = 0, int output = 0, int images = 0,
        string stopReason = "tool_use", Guid? draftId = null, Guid? createdBy = null, long? cost = null) => new()
        {
            Id = Guid.NewGuid(),
            MselId = mselId,
            DraftId = draftId,
            Operation = operation,
            Model = model,
            InputTokens = input,
            OutputTokens = output,
            Images = images,
            StopReason = stopReason,
            EstimatedCostMicros = cost,
            DateCreated = DateTime.UtcNow,
            CreatedBy = createdBy ?? Guid.NewGuid()
        };

    private async Task<T> Read<T>(System.Net.Http.HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, Ct);
    }
}
