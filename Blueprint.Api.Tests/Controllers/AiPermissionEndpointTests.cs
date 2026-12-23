// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Services;
using Blueprint.Api.Tests.Support;
using Blueprint.Api.ViewModels;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Blueprint.Api.Tests.Controllers;

/// <summary>
/// UseAI is required for every call that reaches an AI model, on top of the permissions the request already needs, and
/// ViewAICosts decides whether the AI usage table carries dollar estimates. Neither is implied by the MSEL permissions.
/// </summary>
public class AiPermissionEndpointTests(DatabaseFixture fixture, AiEnabledFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<AiEnabledFactory>
{
    private static readonly SystemPermission[] AuthoringWithoutAi =
        [SystemPermission.CreateMsels, SystemPermission.ViewMsels, SystemPermission.EditMsels, SystemPermission.ManageMsels];

    public static TheoryData<string, string> AiRoutes => new()
    {
        { "POST", "api/msels/ai-draft/design" },
        { "POST", "api/msels/ai-draft/create" },
        { "POST", "api/msels/ai-draft" },
        { "POST", "api/msels/ai-draft/article" },
        { "POST", "api/msels/ai-draft/profile" },
        { "POST", "api/msels/ai-draft/import" },
        { "PUT", "api/msels/{msel}/ai-draft/articles/{msel}" },
        { "PUT", "api/msels/{msel}/ai-draft/profiles/{msel}" },
        { "POST", "api/msels/{msel}/ai-draft/claim" },
        { "DELETE", "api/msels/{msel}/ai-draft/claim" },
        { "POST", "api/msels/{msel}/ai-draft/injects" },
        { "POST", "api/msels/{msel}/ai-draft/rows/{msel}" },
        { "POST", "api/msels/{msel}/ai-draft/articles/{msel}" },
        { "POST", "api/msels/{msel}/ai-draft/profiles/{msel}" },
        { "POST", "api/msels/{msel}/ai-draft/finish" },
        { "POST", "api/msels/{msel}/ai-draft/value" },
        { "POST", "api/msels/{msel}/ai-draft/page" },
        { "POST", "api/msels/{msel}/ai-draft/move" },
        { "GET", "api/msels/{msel}/ai-draft/audio/available" },
        { "POST", "api/msels/{msel}/ai-draft/audio" },
        { "POST", "api/msels/{msel}/ai-assist" },
        { "POST", "api/msels/{msel}/ai-assist/apply" },
        { "POST", "api/msels/{msel}/image/generate" },
        { "POST", "api/msels/{msel}/image/preview" },
    };

    /// <summary>Whoever may create and edit MSELs, and own this one, is still refused every AI route without UseAI.</summary>
    [Theory]
    [MemberData(nameof(AiRoutes))]
    public async Task AiRoute_WithoutUseAI_Is403(string method, string route)
    {
        var msel = TestData.Msel();
        await Seed(msel);
        var actor = await Actor().WithSystemPermissions(AuthoringWithoutAi).OnMsel(msel, MselRole.Owner).SeedAsync();
        var request = new HttpRequestMessage(new HttpMethod(method), route.Replace("{msel}", msel.Id.ToString()));
        if (method is "POST" or "PUT")
            request.Content = JsonContent.Create(new { });

        var response = await Client(actor).SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    /// <summary>With UseAI the same caller gets past the permission check; what the route answers then is its own business.</summary>
    [Fact]
    public async Task AiRoute_WithUseAI_IsNotRefusedForThePermission()
    {
        var msel = TestData.Msel();
        await Seed(msel);
        var actor = await Actor().WithSystemPermissions([.. AuthoringWithoutAi, SystemPermission.UseAI]).OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).GetAsync($"api/msels/{msel.Id}/ai-draft/audio/available", Ct);

        Assert.NotEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    /// <summary>The seeded Content Developer role holds neither: an administrator grants UseAI on purpose, as with ViewAICosts.</summary>
    [Fact]
    public async Task ContentDeveloperRole_HoldsNeitherUseAINorViewAICosts()
    {
        var role = await Db.SystemRoles.AsNoTracking().SingleAsync(r => r.Id == SystemRoleDefaults.ContentDeveloperRoleId, Ct);

        Assert.DoesNotContain(SystemPermission.UseAI, role.Permissions);
        Assert.DoesNotContain(SystemPermission.ViewAICosts, role.Permissions);
    }

    /// <summary>Using AI is no reason to see what it costs: the MSEL's owner gets calls and tokens and no dollar figures.</summary>
    [Fact]
    public async Task GetByMsel_WithoutViewAICosts_LeavesTheCostsOut()
    {
        var msel = TestData.Msel();
        await Seed(msel, Usage(msel.Id, "draft", "test-model", 1000, 1000, cost: 12_000), Usage(msel.Id, "assist", "other-model", 1000, 1000));
        var owner = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var summary = await Read<AiUsageSummary>(await Client(owner).GetAsync($"api/msels/{msel.Id}/ai-usage", Ct));

        Assert.Equal((2, 2000L, 2000L), (summary.Calls, summary.InputTokens, summary.OutputTokens));
        Assert.Null(summary.EstimatedCostMicros);
        Assert.All(summary.ByOperation, o => Assert.Null(o.EstimatedCostMicros));
        // the models with no price are the server's price list showing through
        Assert.Empty(summary.Unpriced);
    }

    /// <summary>With ViewAICosts the estimates are there, for someone who never used AI themselves.</summary>
    [Fact]
    public async Task GetByMsel_WithViewAICosts_ShowsTheCosts()
    {
        var msel = TestData.Msel();
        await Seed(msel, Usage(msel.Id, "draft", "test-model", 1000, 1000, cost: 12_000));
        var auditor = await Actor().WithSystemPermissions(SystemPermission.ViewMsels, SystemPermission.ViewAICosts).SeedAsync();

        var summary = await Read<AiUsageSummary>(await Client(auditor).GetAsync($"api/msels/{msel.Id}/ai-usage", Ct));

        Assert.Equal(12_000, summary.EstimatedCostMicros);
    }

    /// <summary>The all-MSELs list leaves the costs out without ViewAICosts, and its order does not give them away.</summary>
    [Fact]
    public async Task GetAll_WithoutViewAICosts_LeavesTheCostsOutAndRanksByTokens()
    {
        var cheap = TestData.Msel();
        var dear = TestData.Msel();
        // the pricier MSEL used fewer tokens, so a cost ranking would put it first
        await Seed(cheap, dear,
            Usage(cheap.Id, "draft", "test-model", 5000, 500, cost: 15_000),
            Usage(dear.Id, "photo", "test-image", images: 20, cost: 800_000));
        var viewer = await Actor().WithSystemPermissions(SystemPermission.ViewMsels).SeedAsync();

        var all = await Read<List<AiUsageSummary>>(await Client(viewer).GetAsync("api/ai-usage", Ct));

        var mine = all.Where(s => s.MselId == cheap.Id || s.MselId == dear.Id).ToList();
        Assert.All(mine, s => Assert.Null(s.EstimatedCostMicros));
        Assert.Equal([cheap.Id, dear.Id], mine.Select(s => s.MselId));
    }

    /// <summary>The names the UI reads the AI permissions by, exactly as they are sent.</summary>
    [Fact]
    public async Task MySystemPermissions_NamesTheAiPermissionsAsTheUiReadsThem()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.UseAI, SystemPermission.ViewAICosts).SeedAsync();

        var body = await Client(actor).GetStringAsync("api/me/systemPermissions", Ct);

        Assert.Contains("\"UseAI\"", body);
        Assert.Contains("\"ViewAICosts\"", body);
    }

    /// <summary>MSELs that used as many tokens as each other are not left in cost order for a caller who may not see costs.</summary>
    [Fact]
    public async Task GetAll_WithoutViewAICosts_DoesNotRankEqualTokensByCost()
    {
        var msels = Enumerable.Range(0, 6).Select(_ => TestData.Msel()).OrderBy(m => m.Id).ToArray();
        await Seed(msels);
        // the later the ID, the higher the cost, so a cost ranking is the reverse of the ID order
        await Seed(msels.Select((m, i) => Usage(m.Id, "draft", "test-model", 1000, 1000, cost: 1000 * (i + 1))).ToArray());
        var viewer = await Actor().WithSystemPermissions(SystemPermission.ViewMsels).SeedAsync();

        var all = await Read<List<AiUsageSummary>>(await Client(viewer).GetAsync("api/ai-usage", Ct));

        var ids = msels.Select(m => m.Id).ToList();
        Assert.Equal(ids, all.Where(s => ids.Contains(s.MselId)).Select(s => s.MselId));
    }

    private static AiUsageEntity Usage(Guid mselId, string operation, string model, int input = 0, int output = 0, int images = 0, long? cost = null) => new()
    {
        Id = Guid.NewGuid(),
        MselId = mselId,
        Operation = operation,
        Model = model,
        InputTokens = input,
        OutputTokens = output,
        Images = images,
        EstimatedCostMicros = cost,
        DateCreated = DateTime.UtcNow,
        CreatedBy = Guid.NewGuid()
    };

    private async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, Ct);
    }
}
