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
using System.Threading.Tasks;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Services;
using Blueprint.Api.Tests.Support;
using Blueprint.Api.ViewModels;
using Microsoft.EntityFrameworkCore;
using Xunit;

using SystemPermission = Blueprint.Api.Data.Enumerations.SystemPermission;

namespace Blueprint.Api.Tests.Controllers;

/// <summary>
/// <c>PlayerFileService</c> / <c>PlayerFileController</c> - the files a MSEL gives its Player view's teams, which a
/// push of a MSEL with no view template uploads. Reads want <c>ViewMsels</c> or a role on the MSEL, or a template
/// MSEL; writes want <c>EditMsels</c> or the MSEL's <c>Owner</c> role, as its Player applications do, and are refused
/// while the MSEL is pushed. Also covers the files a MSEL copy and the MSEL JSON carry.
/// </summary>
/// <remarks>
/// 401 and 403 for the MSEL-keyed routes live in <see cref="RouteAuthorizationTests"/>.
/// </remarks>
public class PlayerFileEndpointTests(DatabaseFixture fixture, BlueprintAppFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<BlueprintAppFactory>
{
    // ---------------------------------------------------------------------------------------------
    // GET msels/{mselId}/playerfiles
    // ---------------------------------------------------------------------------------------------

    /// <summary>The list carries each file's name, type, size and teams, by name, and never its contents.</summary>
    [Fact]
    public async Task GetByMsel_AnswersTheFilesAndTheirTeams_WithoutTheirContents()
    {
        var (msel, red, blue) = await SeedMselWithTeams();
        var other = await SeedMsel();
        await Seed(File(msel.Id, "zulu.txt", red.Id, blue.Id), File(msel.Id, "alpha.pdf", red.Id), File(other.Id, "theirs.txt"));

        var response = await RootClient.GetAsync(ListRoute(msel), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain("\"data\"", body, StringComparison.OrdinalIgnoreCase);
        var files = JsonSerializer.Deserialize<List<PlayerFile>>(body, JsonOptions);
        Assert.Equal([("alpha.pdf", "application/pdf", 4L), ("zulu.txt", "text/plain", 4L)],
            files.Select(f => (f.Name, f.ContentType, f.Size)));
        Assert.Equal([red.Id], files[0].TeamIds);
        Assert.Equal(new[] { red.Id, blue.Id }.Order(), files[1].TeamIds.Order());
    }

    [Fact]
    public async Task GetByMsel_ForAViewerOfTheMsel_AnswersTheFiles()
    {
        var msel = await SeedMsel();
        var actor = await Actor().OnMsel(msel, MselRole.Viewer).SeedAsync();

        var response = await Client(actor).GetAsync(ListRoute(msel), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task GetByMsel_WithViewMsels_AnswersTheFiles()
    {
        var msel = await SeedMsel();
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewMsels).SeedAsync();

        var response = await Client(actor).GetAsync(ListRoute(msel), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>A template MSEL's files are read by anyone signed in, as its Player applications are.</summary>
    [Fact]
    public async Task GetByMsel_OfATemplateMsel_AnswersAnyoneSignedIn()
    {
        var msel = await SeedMsel(isTemplate: true);
        var actor = await Actor().SeedAsync();

        var response = await Client(actor).GetAsync(ListRoute(msel), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task GetByMsel_ForAViewerOfAnotherMsel_Is403()
    {
        var msel = await SeedMsel();
        var actor = await Actor().OnNewMsel(MselRole.Viewer).SeedAsync();

        var response = await Client(actor).GetAsync(ListRoute(msel), Ct);

        await AssertJsonError<ApiError>(HttpStatusCode.Forbidden, response);
    }

    // ---------------------------------------------------------------------------------------------
    // GET playerfiles/{id}/download
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// The file's bytes always come as an octet-stream attachment, whatever the file is, so a browser never renders
    /// or runs it, and are not cached for others.
    /// </summary>
    [Fact]
    public async Task Download_AnswersTheBytesAsAnAttachmentNoOneElseCaches()
    {
        var msel = await SeedMsel();
        var file = File(msel.Id, "picture.svg");
        file.Data = "<svg/>"u8.ToArray();
        await Seed(file);

        var response = await RootClient.GetAsync(DownloadRoute(file.Id), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("<svg/>"u8.ToArray(), await response.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal("application/octet-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("picture.svg", response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName);
        Assert.True(response.Headers.CacheControl?.Private);
        Assert.True(response.Headers.CacheControl?.NoCache);
    }

    [Fact]
    public async Task Download_ForAViewerOfTheMsel_AnswersTheBytes()
    {
        var msel = await SeedMsel();
        var file = File(msel.Id, "notes.txt");
        await Seed(file);
        var actor = await Actor().OnMsel(msel, MselRole.Viewer).SeedAsync();

        var response = await Client(actor).GetAsync(DownloadRoute(file.Id), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Download_ForAViewerOfAnotherMsel_Is403()
    {
        var msel = await SeedMsel();
        var file = File(msel.Id, "notes.txt");
        await Seed(file);
        var actor = await Actor().OnNewMsel(MselRole.Viewer).SeedAsync();

        var response = await Client(actor).GetAsync(DownloadRoute(file.Id), Ct);

        await AssertJsonError<ApiError>(HttpStatusCode.Forbidden, response);
    }

    [Fact]
    public async Task Download_OfAFileThatIsNotThere_Is404()
    {
        var response = await RootClient.GetAsync(DownloadRoute(Guid.NewGuid()), Ct);

        await AssertJsonError<ApiError>(HttpStatusCode.NotFound, response);
    }

    // ---------------------------------------------------------------------------------------------
    // POST msels/{mselId}/playerfiles
    // ---------------------------------------------------------------------------------------------

    /// <summary>Each uploaded file is stored with its bytes and the type Player would serve it as, for every team named.</summary>
    [Fact]
    public async Task Upload_StoresEachFileForTheTeamsNamed()
    {
        var (msel, red, blue) = await SeedMselWithTeams();

        var response = await RootClient.PostAsync(ListRoute(msel),
            Form([red.Id, blue.Id], ("Brief.PDF", "%PDF-"u8.ToArray()), ("readme.txt", "hello"u8.ToArray())), Ct);

        var answered = await ReadAsync<List<PlayerFile>>(response, JsonOptions);
        Assert.Equal(["Brief.PDF", "readme.txt"], answered.Select(f => f.Name));
        var stored = await ReadBack(db => db.PlayerFiles.Include(f => f.PlayerFileTeams)
            .Where(f => f.MselId == msel.Id).OrderBy(f => f.Name).ToListAsync(Ct));
        Assert.Equal([("Brief.PDF", "application/pdf", 5L, Root.Id), ("readme.txt", "text/plain", 5L, Root.Id)],
            stored.Select(f => (f.Name, f.ContentType, f.Size, f.CreatedBy)));
        Assert.Equal("hello"u8.ToArray(), stored[1].Data);
        Assert.All(stored, f => Assert.Equal(new[] { red.Id, blue.Id }.Order(), f.PlayerFileTeams.Select(t => t.TeamId).Order()));
    }

    [Fact]
    public async Task Upload_ForTheOwnerOfTheMsel_Stores()
    {
        var (msel, red, _) = await SeedMselWithTeams();
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).PostAsync(ListRoute(msel), Form([red.Id], ("a.txt", "a"u8.ToArray())), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Upload_WithEditMsels_Stores()
    {
        var (msel, red, _) = await SeedMselWithTeams();
        var actor = await Actor().WithSystemPermissions(SystemPermission.EditMsels).SeedAsync();

        var response = await Client(actor).PostAsync(ListRoute(msel), Form([red.Id], ("a.txt", "a"u8.ToArray())), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>An editor of the MSEL may not change its Player files, as they may not change its Player applications.</summary>
    [Theory]
    [InlineData(MselRole.Editor)]
    [InlineData(MselRole.Viewer)]
    public async Task Upload_ForAContributorWhoIsNotTheOwner_Is403AndStoresNothing(MselRole role)
    {
        var (msel, red, _) = await SeedMselWithTeams();
        var actor = await Actor().OnMsel(msel, role).SeedAsync();

        var response = await Client(actor).PostAsync(ListRoute(msel), Form([red.Id], ("a.txt", "a"u8.ToArray())), Ct);

        await AssertJsonError<ApiError>(HttpStatusCode.Forbidden, response);
        Assert.False(await ReadBack(db => db.PlayerFiles.AnyAsync(f => f.MselId == msel.Id, Ct)));
    }

    [Fact]
    public async Task Upload_WithViewMselsOnly_Is403()
    {
        var (msel, red, _) = await SeedMselWithTeams();
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewMsels).SeedAsync();

        var response = await Client(actor).PostAsync(ListRoute(msel), Form([red.Id], ("a.txt", "a"u8.ToArray())), Ct);

        await AssertJsonError<ApiError>(HttpStatusCode.Forbidden, response);
    }

    /// <summary>Player requires every file to have a team, so an upload to none is refused.</summary>
    [Fact]
    public async Task Upload_ToNoTeam_Is400()
    {
        var msel = await SeedMsel();

        var response = await RootClient.PostAsync(ListRoute(msel), Form([], ("a.txt", "a"u8.ToArray())), Ct);

        Assert.Equal("Give the file to at least one team.", (await AssertJsonError<ApiError>(HttpStatusCode.BadRequest, response)).Title);
    }

    [Fact]
    public async Task Upload_ToAnotherMselsTeam_Is400()
    {
        var (msel, red, _) = await SeedMselWithTeams();
        var (_, theirs, _) = await SeedMselWithTeams();

        var response = await RootClient.PostAsync(ListRoute(msel), Form([red.Id, theirs.Id], ("a.txt", "a"u8.ToArray())), Ct);

        Assert.Equal("A file can be given only to the MSEL's own teams.", (await AssertJsonError<ApiError>(HttpStatusCode.BadRequest, response)).Title);
    }

    /// <summary>A type Player refuses by default would fail the push, so it is refused here, and nothing of the upload is stored.</summary>
    [Theory]
    [InlineData("tool.exe", "Player accepts only .pdf, .png, .jpg, .jpeg, .doc, .docx, .gif, .txt, .svg files, not .exe.")]
    [InlineData("Makefile", "Player accepts only .pdf, .png, .jpg, .jpeg, .doc, .docx, .gif, .txt, .svg files, not a file with no extension.")]
    [InlineData(".txt", "A file needs a name.")]
    public async Task Upload_OfAFileNamePlayerRefuses_Is400AndStoresNothing(string name, string title)
    {
        var (msel, red, _) = await SeedMselWithTeams();

        var response = await RootClient.PostAsync(ListRoute(msel), Form([red.Id], ("fine.txt", "a"u8.ToArray()), (name, "a"u8.ToArray())), Ct);

        Assert.Equal(title, (await AssertJsonError<ApiError>(HttpStatusCode.BadRequest, response)).Title);
        Assert.False(await ReadBack(db => db.PlayerFiles.AnyAsync(f => f.MselId == msel.Id, Ct)));
    }

    /// <summary>A path in the uploaded name is dropped, so only the file's own name is stored.</summary>
    [Fact]
    public async Task Upload_KeepsOnlyTheFilesOwnName()
    {
        var (msel, red, _) = await SeedMselWithTeams();

        var response = await RootClient.PostAsync(ListRoute(msel), Form([red.Id], ("../../etc/notes.txt", "a"u8.ToArray())), Ct);

        Assert.Equal("notes.txt", Assert.Single(await ReadAsync<List<PlayerFile>>(response, JsonOptions)).Name);
    }

    [Fact]
    public async Task Upload_OfAnEmptyFile_Is400()
    {
        var (msel, red, _) = await SeedMselWithTeams();

        var response = await RootClient.PostAsync(ListRoute(msel), Form([red.Id], ("empty.txt", [])), Ct);

        Assert.Equal("empty.txt is empty.", (await AssertJsonError<ApiError>(HttpStatusCode.BadRequest, response)).Title);
    }

    [Fact]
    public async Task Upload_OfAFileOverTheLimit_Is400()
    {
        var (msel, red, _) = await SeedMselWithTeams();

        var response = await RootClient.PostAsync(ListRoute(msel),
            Form([red.Id], ("big.pdf", new byte[PlayerFileService.MaxFileBytes + 1])), Ct);

        Assert.Equal("big.pdf is larger than 25 MB.", (await AssertJsonError<ApiError>(HttpStatusCode.BadRequest, response)).Title);
    }

    /// <summary>The MSEL's files together are held to the limit a MSEL file can carry.</summary>
    [Fact]
    public async Task Upload_PastTheMselsTotal_Is400()
    {
        var (msel, red, _) = await SeedMselWithTeams();
        var stored = File(msel.Id, "stored.txt", red.Id);
        stored.Size = PlayerFileService.MaxTotalBytes - 1;
        await Seed(stored);

        var response = await RootClient.PostAsync(ListRoute(msel), Form([red.Id], ("two.txt", "ab"u8.ToArray())), Ct);

        Assert.Equal("A MSEL's Player files can total at most 50 MB.", (await AssertJsonError<ApiError>(HttpStatusCode.BadRequest, response)).Title);
    }

    /// <summary>A file added to a pushed MSEL would never reach its view, so the upload is refused until Remove Integrations.</summary>
    [Fact]
    public async Task Upload_WhileTheMselIsPushed_Is409()
    {
        var (msel, red, _) = await SeedMselWithTeams(m => m.PlayerViewId = Guid.NewGuid());

        var response = await RootClient.PostAsync(ListRoute(msel), Form([red.Id], ("a.txt", "a"u8.ToArray())), Ct);

        Assert.Contains("Remove Integrations first", (await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response)).Title);
    }

    // ---------------------------------------------------------------------------------------------
    // PUT playerfiles/{id}
    // ---------------------------------------------------------------------------------------------

    /// <summary>A rename that keeps the extension is stored, and the teams become exactly those named.</summary>
    [Fact]
    public async Task Update_RenamesTheFileAndSetsItsTeams()
    {
        var (msel, red, blue) = await SeedMselWithTeams();
        var file = File(msel.Id, "draft.txt", red.Id);
        await Seed(file);

        var response = await RootClient.PutAsJsonAsync(ItemRoute(file.Id),
            new PlayerFileEdit { Name = " final.TXT ", TeamIds = [blue.Id] }, JsonOptions, Ct);

        var answered = await ReadAsync<PlayerFile>(response, JsonOptions);
        Assert.Equal(("final.TXT", blue.Id), (answered.Name, Assert.Single(answered.TeamIds)));
        var stored = await ReadBack(db => db.PlayerFiles.Include(f => f.PlayerFileTeams).SingleAsync(f => f.Id == file.Id, Ct));
        Assert.Equal(("final.TXT", Root.Id), (stored.Name, stored.ModifiedBy));
        Assert.Equal(blue.Id, Assert.Single(stored.PlayerFileTeams).TeamId);
    }

    /// <summary>Player's own rename keeps the extension, so a rename to another is refused.</summary>
    [Fact]
    public async Task Update_ToAnotherExtension_Is400()
    {
        var (msel, red, _) = await SeedMselWithTeams();
        var file = File(msel.Id, "draft.txt", red.Id);
        await Seed(file);

        var response = await RootClient.PutAsJsonAsync(ItemRoute(file.Id),
            new PlayerFileEdit { Name = "draft.pdf", TeamIds = [red.Id] }, JsonOptions, Ct);

        Assert.Equal("A renamed file keeps its extension, .txt.", (await AssertJsonError<ApiError>(HttpStatusCode.BadRequest, response)).Title);
    }

    [Fact]
    public async Task Update_ToNoTeam_Is400()
    {
        var (msel, red, _) = await SeedMselWithTeams();
        var file = File(msel.Id, "draft.txt", red.Id);
        await Seed(file);

        var response = await RootClient.PutAsJsonAsync(ItemRoute(file.Id),
            new PlayerFileEdit { Name = "draft.txt", TeamIds = [] }, JsonOptions, Ct);

        await AssertJsonError<ApiError>(HttpStatusCode.BadRequest, response);
    }

    [Fact]
    public async Task Update_ForTheOwnerOfTheMsel_Stores()
    {
        var (msel, red, _) = await SeedMselWithTeams();
        var file = File(msel.Id, "draft.txt", red.Id);
        await Seed(file);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).PutAsJsonAsync(ItemRoute(file.Id),
            new PlayerFileEdit { Name = "final.txt", TeamIds = [red.Id] }, JsonOptions, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Update_ForAnEditorOfTheMsel_Is403()
    {
        var (msel, red, _) = await SeedMselWithTeams();
        var file = File(msel.Id, "draft.txt", red.Id);
        await Seed(file);
        var actor = await Actor().OnMsel(msel, MselRole.Editor).SeedAsync();

        var response = await Client(actor).PutAsJsonAsync(ItemRoute(file.Id),
            new PlayerFileEdit { Name = "final.txt", TeamIds = [red.Id] }, JsonOptions, Ct);

        await AssertJsonError<ApiError>(HttpStatusCode.Forbidden, response);
        Assert.Equal("draft.txt", (await ReadBack(db => db.PlayerFiles.SingleAsync(f => f.Id == file.Id, Ct))).Name);
    }

    [Fact]
    public async Task Update_WhileTheMselIsPushed_Is409()
    {
        var (msel, red, _) = await SeedMselWithTeams(m => m.PlayerViewId = Guid.NewGuid());
        var file = File(msel.Id, "draft.txt", red.Id);
        await Seed(file);

        var response = await RootClient.PutAsJsonAsync(ItemRoute(file.Id),
            new PlayerFileEdit { Name = "final.txt", TeamIds = [red.Id] }, JsonOptions, Ct);

        await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response);
    }

    // ---------------------------------------------------------------------------------------------
    // DELETE playerfiles/{id}
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Delete_RemovesTheFileAndItsTeams()
    {
        var (msel, red, _) = await SeedMselWithTeams();
        var file = File(msel.Id, "old.txt", red.Id);
        await Seed(file);

        var response = await RootClient.DeleteAsync(ItemRoute(file.Id), Ct);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.False(await ReadBack(db => db.PlayerFiles.AnyAsync(f => f.Id == file.Id, Ct)));
        Assert.False(await ReadBack(db => db.PlayerFileTeams.AnyAsync(t => t.PlayerFileId == file.Id, Ct)));
    }

    [Fact]
    public async Task Delete_ForTheOwnerOfTheMsel_Removes()
    {
        var msel = await SeedMsel();
        var file = File(msel.Id, "old.txt");
        await Seed(file);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).DeleteAsync(ItemRoute(file.Id), Ct);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task Delete_ForAnEditorOfTheMsel_Is403AndKeepsTheFile()
    {
        var msel = await SeedMsel();
        var file = File(msel.Id, "old.txt");
        await Seed(file);
        var actor = await Actor().OnMsel(msel, MselRole.Editor).SeedAsync();

        var response = await Client(actor).DeleteAsync(ItemRoute(file.Id), Ct);

        await AssertJsonError<ApiError>(HttpStatusCode.Forbidden, response);
        Assert.True(await ReadBack(db => db.PlayerFiles.AnyAsync(f => f.Id == file.Id, Ct)));
    }

    [Fact]
    public async Task Delete_WhileTheMselIsPushed_Is409AndKeepsTheFile()
    {
        var msel = await SeedMsel(adjust: m => m.PlayerViewId = Guid.NewGuid());
        var file = File(msel.Id, "old.txt");
        await Seed(file);

        var response = await RootClient.DeleteAsync(ItemRoute(file.Id), Ct);

        await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response);
        Assert.True(await ReadBack(db => db.PlayerFiles.AnyAsync(f => f.Id == file.Id, Ct)));
    }

    [Fact]
    public async Task Delete_OfAFileThatIsNotThere_Is404()
    {
        var response = await RootClient.DeleteAsync(ItemRoute(Guid.NewGuid()), Ct);

        await AssertJsonError<ApiError>(HttpStatusCode.NotFound, response);
    }

    // ---------------------------------------------------------------------------------------------
    // MSEL copy and JSON
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// A copy of the MSEL carries its files under new ids, given to the copy's teams, and a Player application whose
    /// url names a file names the copy's file instead.
    /// </summary>
    [Fact]
    public async Task Copy_CarriesTheFilesToTheCopysTeams_AndRewritesTheUrlsNamingThem()
    {
        var (msel, red, _) = await SeedMselWithTeams();
        var file = File(msel.Id, "briefing.pdf", red.Id);
        await Seed(file, TestData.PlayerApplication(msel.Id, "Briefing", $"https://player.example/file?id={file.Id}&name=briefing.pdf"));

        var copy = await ReadAsync<Msel>(await RootClient.PostAsync($"api/msels/{msel.Id}/copy", null, Ct), JsonOptions);

        var copied = await ReadBack(db => db.PlayerFiles.Include(f => f.PlayerFileTeams).ThenInclude(t => t.Team)
            .SingleAsync(f => f.MselId == copy.Id, Ct));
        Assert.NotEqual(file.Id, copied.Id);
        Assert.Equal("briefing.pdf", copied.Name);
        Assert.Equal(file.Data, copied.Data);
        var copiedTeam = Assert.Single(copied.PlayerFileTeams).Team;
        Assert.Equal((copy.Id, red.Name), (copiedTeam.MselId, copiedTeam.Name));
        var application = await ReadBack(db => db.PlayerApplications.SingleAsync(a => a.MselId == copy.Id, Ct));
        Assert.Equal($"https://player.example/file?id={copied.Id}&name=briefing.pdf", application.Url);
        Assert.True(await ReadBack(db => db.PlayerFiles.AnyAsync(f => f.Id == file.Id && f.MselId == msel.Id, Ct)));
    }

    /// <summary>The MSEL JSON carries the files' bytes and teams, and an import restores them under new ids.</summary>
    [Fact]
    public async Task Json_RoundTripsTheFiles()
    {
        var (msel, red, blue) = await SeedMselWithTeams();
        var file = File(msel.Id, "briefing.pdf", red.Id, blue.Id);
        await Seed(file);

        var download = await RootClient.GetAsync($"api/msels/{msel.Id}/json", Ct);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(await download.Content.ReadAsByteArrayAsync(Ct)), "ToUpload", "msel.json");
        var imported = await ReadAsync<MselImportResult>(await RootClient.PostAsync("api/msels/json/import", form, Ct), JsonOptions);

        var restored = await ReadBack(db => db.PlayerFiles.Include(f => f.PlayerFileTeams).ThenInclude(t => t.Team)
            .SingleAsync(f => f.MselId == imported.Msel.Id, Ct));
        Assert.NotEqual(file.Id, restored.Id);
        Assert.Equal(("briefing.pdf", "application/pdf"), (restored.Name, restored.ContentType));
        Assert.Equal(file.Data, restored.Data);
        Assert.Equal(new[] { blue.Name, red.Name }.Order(), restored.PlayerFileTeams.Select(t => t.Team.Name).Order());
        Assert.All(restored.PlayerFileTeams, t => Assert.Equal(imported.Msel.Id, t.Team.MselId));
    }

    // ---------------------------------------------------------------------------------------------

    private async Task<MselEntity> SeedMsel(bool isTemplate = false, Action<MselEntity> adjust = null)
    {
        var msel = TestData.Msel(isTemplate: isTemplate);
        msel.UsePlayer = true;
        adjust?.Invoke(msel);
        await Seed(msel);
        return msel;
    }

    private async Task<(MselEntity Msel, TeamEntity Red, TeamEntity Blue)> SeedMselWithTeams(Action<MselEntity> adjust = null)
    {
        var msel = await SeedMsel(adjust: adjust);
        var red = TestData.Team(msel.Id);
        red.Name = "Red Team " + red.Id;
        var blue = TestData.Team(msel.Id);
        blue.Name = "Blue Team " + blue.Id;
        await Seed(red, blue);
        return (msel, red, blue);
    }

    private static PlayerFileEntity File(Guid mselId, string name, params Guid[] teamIds)
    {
        var file = PlayerFileService.NewFile(mselId, name, "text"u8.ToArray(), Guid.NewGuid());
        file.Id = Guid.NewGuid();
        foreach (var teamId in teamIds)
            file.PlayerFileTeams.Add(new PlayerFileTeamEntity { Id = Guid.NewGuid(), TeamId = teamId });
        return file;
    }

    private static MultipartFormDataContent Form(Guid[] teamIds, params (string Name, byte[] Data)[] files)
    {
        var form = new MultipartFormDataContent();
        foreach (var (name, data) in files)
        {
            var part = new ByteArrayContent(data);
            part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(part, "ToUpload", name);
        }
        foreach (var teamId in teamIds)
            form.Add(new StringContent(teamId.ToString(), Encoding.UTF8), "TeamIds");
        return form;
    }

    private static string ListRoute(MselEntity msel) => $"api/msels/{msel.Id}/playerfiles";

    private static string DownloadRoute(Guid id) => $"api/playerfiles/{id}/download";

    private static string ItemRoute(Guid id) => $"api/playerfiles/{id}";
}
