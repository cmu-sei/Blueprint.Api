// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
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

        // an export of their own MSEL is a file they can bring back as a new one
        var xlsx = await client.GetAsync($"api/msels/{msel.Id}/xlsx", Ct);
        Assert.Equal(HttpStatusCode.OK, xlsx.StatusCode);
        using var upload = new MultipartFormDataContent { { new ByteArrayContent(await xlsx.Content.ReadAsByteArrayAsync(Ct)), "ToUpload", "msel.xlsx" } };
        var uploaded = await client.PostAsync("api/msels/xlsx", upload, Ct);
        Assert.Equal(HttpStatusCode.OK, uploaded.StatusCode);
        var second = await uploaded.Content.ReadFromJsonAsync<Msel>(JsonOptions, Ct);

        foreach (var id in new[] { msel.Id, second.Id })
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"api/msels/{id}", Ct)).StatusCode);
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
}
