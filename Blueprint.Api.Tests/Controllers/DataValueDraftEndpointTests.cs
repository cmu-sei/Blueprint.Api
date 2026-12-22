// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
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

/// <summary><c>POST msels/{mselId}/ai-draft/value</c> - one field of an inject, written from the rest of the MSEL.</summary>
public class DataValueDraftEndpointTests(DatabaseFixture fixture, AiEnabledFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<AiEnabledFactory>
{
    private readonly IAiModelClient _model = factory.Model;
    private readonly IAiImageClient _images = factory.Images;
    private string _system;
    private string _prompt;
    private string _schema;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _model.ClearSubstitute();
        _images.ClearSubstitute();
        Answer("""{"value":"<p>Port of Avalon closed.</p>","notes":["Assumed the port is in Avalon."]}""");
    }

    [Fact]
    public async Task Draft_ByAnEditor_ReturnsTheModelsValueAndSavesNothing()
    {
        var (msel, title, body, _) = await SeedMsel();
        var actor = await Actor().WithSystemPermissions(SystemPermission.UseAI).OnMsel(msel, MselRole.Editor).SeedAsync();

        var response = await Post(actor, msel.Id, Request(body, title, "Port closure"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await Read<DataValueDraftResult>(response);
        Assert.Equal("<p>Port of Avalon closed.</p>", result.Value);
        Assert.Equal(["Assumed the port is in Avalon."], result.Notes);
        Assert.False(await ReadBack(rb => rb.DataValues.AnyAsync(v => v.Value == result.Value, Ct)));
    }

    /// <summary>The prompt carries the scenario, the earlier injects and the dialog's unsaved values, and keeps later injects to their titles.</summary>
    [Fact]
    public async Task Draft_WritesFromTheScenarioAndTheOtherInjects()
    {
        var (msel, title, body, _) = await SeedMsel();
        var actor = await Actor().WithSystemPermissions(SystemPermission.UseAI).OnMsel(msel, MselRole.Editor).SeedAsync();

        await Post(actor, msel.Id, Request(body, title, "Port closure", deltaSeconds: 1800));

        Assert.Contains("Hurricane Zeta reaches the coast", _prompt);
        Assert.Contains("Storm warning issued", _prompt);
        Assert.Contains("NWS expects landfall at noon", _prompt);
        Assert.Contains("Power restored", _prompt);
        Assert.DoesNotContain("Crews restore the grid", _prompt);
        Assert.Contains("Port closure", _prompt);
    }

    [Fact]
    public async Task Rewrite_AsAGallerySourceType_AsksForThatKindOfText()
    {
        var (msel, title, body, _) = await SeedMsel();
        var actor = await Actor().WithSystemPermissions(SystemPermission.UseAI).OnMsel(msel, MselRole.Editor).SeedAsync();
        var request = Request(body, title, "Port closure");
        request.Values[body.Id] = "<p>The port is closed.</p>";
        request.Action = DataValueDraftAction.Rewrite;
        request.Style = "Email";

        await Post(actor, msel.Id, request);

        Assert.Contains("Rewrite it as an email", _prompt);
        Assert.Contains("<p>The port is closed.</p>", _prompt);
    }

    /// <summary>
    /// A long article is rewritten from all of it, not its first few thousand characters; one longer than an edit can read
    /// is refused before the model is asked, rather than coming back without its end.
    /// </summary>
    [Fact]
    public async Task Rewrite_ReadsTheWholeValue_AndRefusesOneTooLongToRead()
    {
        var (msel, title, body, _) = await SeedMsel();
        var actor = await Actor().WithSystemPermissions(SystemPermission.UseAI).OnMsel(msel, MselRole.Editor).SeedAsync();
        var request = Request(body, title, "Port closure");
        request.Action = DataValueDraftAction.Rewrite;
        // exactly the most it reads, well past the old 12,000
        const string last = " The last line.";
        request.Values[body.Id] = "<p>" + new string('a', DataValueDraftService.MaxEditedLength - "<p></p>".Length - last.Length) + last + "</p>";
        Assert.Equal(DataValueDraftService.MaxEditedLength, request.Values[body.Id].Length);

        var accepted = await Post(actor, msel.Id, request);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Contains("The last line.", _prompt);

        // one character more is refused
        _prompt = null;
        request.Values[body.Id] = "<p>" + new string('a', DataValueDraftService.MaxEditedLength - "<p></p>".Length + 1) + "</p>";
        var response = await Post(actor, msel.Id, request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("too long to edit", await response.Content.ReadAsStringAsync(Ct));
        Assert.Null(_prompt);
    }

    /// <summary>
    /// An article's embedded pictures, each alone far over the edit limit, reach the model as markers and come back as they
    /// were: where the model kept a marker, and at the end where it dropped one.
    /// </summary>
    [Fact]
    public async Task Rewrite_OfAnArticleWithPictures_SendsMarkersAndPutsThePicturesBack()
    {
        var (msel, title, body, _) = await SeedMsel(useGallery: true);
        var actor = await Actor().WithSystemPermissions(SystemPermission.UseAI).OnMsel(msel, MselRole.Editor).SeedAsync();
        var photo = "data:image/jpeg;base64," + new string('A', DataValueDraftService.MaxEditedLength * 4);
        var diagram = "data:image/png;base64," + new string('B', DataValueDraftService.MaxEditedLength * 2);
        var request = Request(body, title, "Port closure");
        request.Action = DataValueDraftAction.Rewrite;
        request.Values[body.Id] = $"<p>The port is closed.</p><p><img src=\"{photo}\" alt=\"The harbor\"></p><p>Ships wait offshore.</p><p><img src=\"{diagram}\" alt=\"Berths\"></p>";
        Answer("""{"value":"<p>[[IMAGE 1]]</p><p>Avalon's port is shut.</p>","notes":[]}""");

        var response = await Post(actor, msel.Id, request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("[[IMAGE 1]]", _prompt);
        Assert.Contains("[[IMAGE 2]]", _prompt);
        Assert.DoesNotContain("base64", _prompt);
        var result = await Read<DataValueDraftResult>(response);
        var photoAt = result.Value.IndexOf(photo, StringComparison.Ordinal);
        Assert.True(photoAt >= 0 && photoAt < result.Value.IndexOf("Avalon's port is shut.", StringComparison.Ordinal));
        Assert.True(result.Value.IndexOf(diagram, StringComparison.Ordinal) > result.Value.IndexOf("Avalon's port is shut.", StringComparison.Ordinal));
        Assert.DoesNotContain("[[IMAGE", result.Value);
        Assert.Contains("The model left out a picture, so it was put back at the end.", result.Notes);
    }

    /// <summary>A marker the model made up or repeated is dropped, and a fresh draft does not add back a picture it left out.</summary>
    [Fact]
    public void RestoreImages_DropsMadeUpAndRepeatedMarkers_AndAFreshDraftAddsNone()
    {
        var (marked, images) = DataValueDraftService.MarkImages("<p>a</p><img src=\"data:image/png;base64,AA\" alt=\"x\">");
        Assert.Equal("<p>a</p>[[IMAGE 1]]", marked);

        var notes = new List<string>();
        Assert.Equal("<p><img src=\"data:image/png;base64,AA\" alt=\"x\"></p><p></p><p></p>",
            DataValueDraftService.RestoreImages("<p>[[IMAGE 1]]</p><p>[[IMAGE 1]]</p><p>[[IMAGE 7]]</p>", images, notes, true));
        Assert.Empty(notes);
        Assert.Equal("<p>b</p>", DataValueDraftService.RestoreImages("<p>b</p>", images, notes, false));
        Assert.Empty(notes);
    }

    /// <summary>A marker number too big for an int is dropped like any made-up marker, not an error.</summary>
    [Fact]
    public void RestoreImages_DropsAMarkerNumberTooBigForAnInt()
    {
        var (_, images) = DataValueDraftService.MarkImages("<img src=\"data:image/png;base64,AA\" alt=\"x\">");
        var notes = new List<string>();

        var html = DataValueDraftService.RestoreImages("<p>[[IMAGE 1]]</p><p>[[IMAGE 2147483648]]</p>", images, notes, true);

        Assert.Equal("<p><img src=\"data:image/png;base64,AA\" alt=\"x\"></p><p></p>", html);
        Assert.Empty(notes);
    }

    /// <summary>
    /// A marker in a comment, an attribute or a script places nothing, as sanitizing would strip the picture with it or
    /// it would break the tag: an edit puts that picture back at the end with a note.
    /// </summary>
    [Theory]
    [InlineData("<p>Text</p><!-- [[IMAGE 1]] -->")]
    [InlineData("<p title=\"[[IMAGE 1]]\">Text</p>")]
    [InlineData("<p>Text</p><script>[[IMAGE 1]]</script>")]
    [InlineData("<p>Text</p><object>[[IMAGE 1]]</object>")]
    [InlineData("<p>Text</p><button>[[IMAGE 1]]</button>")]
    public void RestoreImages_IgnoresAMarkerOutsideShownText_AndAnEditPutsThePictureAtTheEnd(string answer)
    {
        const string image = "<img src=\"data:image/png;base64,AA\" alt=\"x\">";
        var (_, images) = DataValueDraftService.MarkImages(image);
        var notes = new List<string>();

        var html = DataValueDraftService.RestoreImages(answer, images, notes, true);

        Assert.EndsWith($"<p>{image}</p>", html);
        Assert.Equal(1, html.Split("<img", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("[[IMAGE", html);
        Assert.Contains("The model left out a picture, so it was put back at the end.", notes);
    }

    /// <summary>
    /// An ordinary Html field's sanitizer allows no pictures, so its own pictures go back after it runs, as only their
    /// source and description; a picture the model adds is still stripped.
    /// </summary>
    [Fact]
    public async Task Rewrite_OfAnHtmlFieldWithAPicture_KeepsThePictureAsOnlyItsSourceAndDescription()
    {
        var (msel, title, body, _) = await SeedMsel();
        var actor = await Actor().WithSystemPermissions(SystemPermission.UseAI).OnMsel(msel, MselRole.Editor).SeedAsync();
        const string src = "data:image/png;base64,QUJD";
        var request = Request(body, title, "Port closure");
        request.Action = DataValueDraftAction.Rewrite;
        request.Values[body.Id] = $"<p>The port is closed.</p><p><img src=\"{src}\" alt=\"Map\" onerror=\"alert(1)\" width=\"9\"></p>";
        Answer("""{"value":"<p>[[IMAGE 1]]</p><p>Avalon's port is shut.</p><p><img src=\"https://example.com/x.png\"></p>","notes":[]}""");

        var response = await Post(actor, msel.Id, request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("base64", _prompt);
        var result = await Read<DataValueDraftResult>(response);
        Assert.Equal($"<p><img src=\"{src}\" alt=\"Map\" width=\"9\"></p><p>Avalon's port is shut.</p><p></p>", result.Value);
        Assert.Empty(result.Notes);
    }

    /// <summary>
    /// A picture that skips the sanitizer must be an embedded image or an https link; any other goes, its marker leaves
    /// nothing, the other pictures keep their numbers, and its size is kept only as a plain number.
    /// </summary>
    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("http://example.com/x.png")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("/x.png")]
    [InlineData("vbscript:msgbox")]
    public void SafeImages_DropsAPictureThatIsNotEmbeddedOrHttps_AndKeepsTheOthersNumbers(string unsafeSrc)
    {
        var (_, images) = DataValueDraftService.MarkImages(
            $"<img src=\"{System.Net.WebUtility.HtmlEncode(unsafeSrc)}\" alt=\"bad\"><img src=\"  HTTPS://example.com/ok.png\" alt=\"ok\" width=\"300\" height=\"100%\">");
        var safe = DataValueDraftService.SafeImages(images);

        Assert.Null(safe[0]);
        Assert.Equal("<img src=\"HTTPS://example.com/ok.png\" alt=\"ok\" width=\"300\">", safe[1]);
        var notes = new List<string>();
        Assert.Equal("<p></p><p><img src=\"HTTPS://example.com/ok.png\" alt=\"ok\" width=\"300\"></p>",
            DataValueDraftService.RestoreImages("<p>[[IMAGE 1]]</p><p>[[IMAGE 2]]</p>", safe, notes, true));
        Assert.Empty(notes);
        Assert.Equal("<p>Text</p>", DataValueDraftService.RestoreImages("<p>Text</p>", [safe[0]], notes, true));
        Assert.Empty(notes);
    }

    /// <summary>The note on pictures removed for their source counts them.</summary>
    [Fact]
    public async Task Rewrite_OfAnHtmlField_CountsThePicturesRemovedForTheirSource()
    {
        var (msel, title, body, _) = await SeedMsel();
        var actor = await Actor().WithSystemPermissions(SystemPermission.UseAI).OnMsel(msel, MselRole.Editor).SeedAsync();
        var request = Request(body, title, "Port closure");
        request.Action = DataValueDraftAction.Rewrite;
        request.Values[body.Id] = "<p>Text</p><img src=\"http://a/1.png\"><img src=\"http://a/2.png\">";
        Answer("""{"value":"<p>New text.</p>[[IMAGE 1]][[IMAGE 2]]","notes":[]}""");

        var result = await Read<DataValueDraftResult>(await Post(actor, msel.Id, request));

        Assert.DoesNotContain("<img", result.Value);
        Assert.Contains("Removed 2 pictures that are not embedded or https links.", result.Notes);
        Assert.DoesNotContain(result.Notes, n => n.Contains("left out"));
    }

    /// <summary>An ordinary Html field's picture the model left out goes back at the end, after the sanitizer, with a note.</summary>
    [Fact]
    public async Task Rewrite_OfAnHtmlField_PutsAPictureTheModelLeftOutAtTheEnd()
    {
        var (msel, title, body, _) = await SeedMsel();
        var actor = await Actor().WithSystemPermissions(SystemPermission.UseAI).OnMsel(msel, MselRole.Editor).SeedAsync();
        const string src = "data:image/png;base64,QUJD";
        var request = Request(body, title, "Port closure");
        request.Action = DataValueDraftAction.Shorten;
        request.Values[body.Id] = $"<p>The port is closed.</p><p><img src=\"{src}\" alt=\"Map\"></p>";
        Answer("""{"value":"<p>Port shut.</p>","notes":[]}""");

        var result = await Read<DataValueDraftResult>(await Post(actor, msel.Id, request));

        Assert.Equal($"<p>Port shut.</p><p><img src=\"{src}\" alt=\"Map\"></p>", result.Value);
        Assert.Contains("The model left out a picture, so it was put back at the end.", result.Notes);
    }

    /// <summary>
    /// A picture the model left out of an article on paper goes back inside the paper, so the article isn't wrapped in a
    /// second sheet.
    /// </summary>
    [Fact]
    public async Task Rewrite_OfAnArticleOnPaper_PutsAPictureTheModelLeftOutInsideThePaper()
    {
        var (msel, title, body, _) = await SeedMsel(useGallery: true);
        var actor = await Actor().WithSystemPermissions(SystemPermission.UseAI).OnMsel(msel, MselRole.Editor).SeedAsync();
        const string src = "data:image/png;base64,QUJD";
        var request = Request(body, title, "Port closure");
        request.Action = DataValueDraftAction.Shorten;
        request.Values[body.Id] = GalleryArticleHtml.OnPaper($"<p>The port is closed.</p><p><img src=\"{src}\" alt=\"Map\"></p>", GalleryArticleHtml.ArticleWidth);
        var answer = GalleryArticleHtml.OnPaper("<p>Port shut.</p>", GalleryArticleHtml.ArticleWidth);
        Answer(new JsonObject { ["value"] = answer, ["notes"] = new JsonArray() }.ToJsonString());

        var result = await Read<DataValueDraftResult>(await Post(actor, msel.Id, request));

        Assert.Equal(1, result.Value.Split("<table", StringSplitOptions.None).Length - 1);
        var imageAt = result.Value.IndexOf(src, StringComparison.Ordinal);
        Assert.True(imageAt > result.Value.IndexOf("Port shut.", StringComparison.Ordinal) && imageAt < result.Value.IndexOf("</table>", StringComparison.Ordinal));
        Assert.Contains("The model left out a picture, so it was put back at the end.", result.Notes);
    }

    /// <summary>A plain-text field that mentions a tag is sent and returned as typed, not parsed as HTML.</summary>
    [Fact]
    public async Task Rewrite_OfAPlainTextField_SendsAndReturnsItAsTyped()
    {
        var (msel, title, body, _) = await SeedMsel();
        var actor = await Actor().WithSystemPermissions(SystemPermission.UseAI).OnMsel(msel, MselRole.Editor).SeedAsync();
        var request = Request(title, body, "<p>Body</p>");
        request.Action = DataValueDraftAction.Rewrite;
        request.Values[title.Id] = "Use the <img> tag; fish & chips";
        Answer("""{"value":"Fish & chips: the <img> tag","notes":[]}""");

        var result = await Read<DataValueDraftResult>(await Post(actor, msel.Id, request));

        Assert.Contains("Use the <img> tag; fish & chips", _prompt);
        Assert.Equal("Fish & chips: the <img> tag", result.Value);
    }

    /// <summary>A plain-text value with no pictures loses a made-up marker and is not rewritten as HTML.</summary>
    [Fact]
    public void RestoreImages_OfPlainTextWithNoPictures_OnlyDropsMarkers()
    {
        var notes = new List<string>();

        Assert.Equal("Fish & chips < 5", DataValueDraftService.RestoreImages("Fish & chips[[IMAGE 1]] < 5", new List<string>(), notes, true));
        Assert.Empty(notes);
    }

    [Fact]
    public async Task Rewrite_OfAnEmptyField_Is500WithoutAskingTheModel()
    {
        var (msel, title, body, _) = await SeedMsel();
        var actor = await Actor().WithSystemPermissions(SystemPermission.UseAI).OnMsel(msel, MselRole.Editor).SeedAsync();
        var request = Request(body, title, "Port closure");
        request.Action = DataValueDraftAction.Shorten;

        var response = await Post(actor, msel.Id, request);

        Assert.False(response.IsSuccessStatusCode);
        Assert.Null(_prompt);
    }

    /// <summary>Only the formatting the editor offers comes back: scripts, attributes and unknown tags go.</summary>
    /// <summary>
    /// With an image model, an article body written with AI gets its news photo where the model marked it, as a drafted
    /// article does; other text fields are not offered one.
    /// </summary>
    [Fact]
    public async Task Draft_OfAGalleryArticleBody_WithAnImageModel_PutsInThePhoto()
    {
        _images.IsConfigured.Returns(true);
        _images.PhotoAsync(Arg.Any<string>(), Arg.Any<System.Threading.CancellationToken>()).Returns("data:image/jpeg;base64,PHOTO");
        Answer("""{"value":"<p>[[PHOTO]]</p><p>Port of Avalon closed.</p>","photo":{"scene":"an empty container port under storm clouds","caption":"The port on Monday."}}""");
        var (msel, title, body, _) = await SeedMsel(useGallery: true);
        var actor = await Actor().WithSystemPermissions(SystemPermission.UseAI).OnMsel(msel, MselRole.Editor).SeedAsync();

        var result = await Read<DataValueDraftResult>(await Post(actor, msel.Id, Request(body, title, "Port closure")));

        Assert.Contains("the photo model cannot spell", _system);
        Assert.Contains("\"photo\"", _schema);
        await _images.Received(1).PhotoAsync("an empty container port under storm clouds", Arg.Any<System.Threading.CancellationToken>());
        Assert.Contains("<img src=\"data:image/jpeg;base64,PHOTO\" width=\"720\" height=\"405\" alt=\"The port on Monday.\">", result.Value);
        Assert.DoesNotContain("[[PHOTO]]", result.Value);

        await Read<DataValueDraftResult>(await Post(actor, msel.Id, Request(title, title, "Port closure")));
        Assert.DoesNotContain("\"photo\"", _schema);
    }

    /// <summary>With Gallery, the article body is written as a document of its source type, and its layout is kept.</summary>
    [Fact]
    public async Task Draft_OfAGalleryArticleBody_WritesTheDocumentAndKeepsItsLayout()
    {
        Answer("""{"value":"<table width=\"720\" style=\"x\"><tr><td bgcolor=\"#FDB516\"><font size=\"2\"><b>EXERCISE</b></font></td></tr></table><svg viewBox=\"0 0 40 40\" aria-label=\"Logo\"></svg>"}""");
        var (msel, title, body, _) = await SeedMsel(useGallery: true);
        await Marked(msel, ArticleMarkings.Exercise);
        var actor = await Actor().WithSystemPermissions(SystemPermission.UseAI).OnMsel(msel, MselRole.Editor).SeedAsync();

        var result = await Read<DataValueDraftResult>(await Post(actor, msel.Id, Request(body, title, "Port closure")));

        Assert.Contains("This field is the body of a Gallery article.", _system);
        // the marking is Blueprint's to add, not the model's
        Assert.Contains("Blueprint adds the exercise's marking to every article itself", _system);
        Assert.StartsWith("<table title=\"Marking\"", result.Value);
        Assert.Contains("</table><table width=\"720\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" bgcolor=\"#FFFFFF\"><tbody><tr><td><font color=\"#1A1A1A\"><table width=\"720\"><tbody><tr><td bgcolor=\"#FDB516\"><font size=\"2\"><b>EXERCISE</b></font></td></tr></tbody></table><img src=\"data:image/svg+xml;base64,", result.Value);
        Assert.Contains("Removed 1 style attribute, which Gallery does not show.", result.Notes);
    }

    [Fact]
    public async Task Draft_StripsWhatTheEditorWouldNotWrite()
    {
        Answer("""{"value":"<p onclick=\"x()\">Closed <a href=\"https://evil.example\">here</a><script>alert(1)</script></p>"}""");
        var (msel, title, body, _) = await SeedMsel();
        var actor = await Actor().WithSystemPermissions(SystemPermission.UseAI).OnMsel(msel, MselRole.Editor).SeedAsync();

        var result = await Read<DataValueDraftResult>(await Post(actor, msel.Id, Request(body, title, "Port closure")));

        Assert.Equal("<p>Closed here</p>", result.Value);
    }

    [Fact]
    public async Task Draft_ByAViewerOfTheMsel_Is403()
    {
        var (msel, title, body, _) = await SeedMsel();
        var actor = await Actor().WithSystemPermissions(SystemPermission.UseAI).OnMsel(msel, MselRole.Viewer).SeedAsync();

        var response = await Post(actor, msel.Id, Request(body, title, "Port closure"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Null(_prompt);
    }

    [Fact]
    public async Task Draft_WithEditMsels_IsAllowedWithoutARole()
    {
        var (msel, title, body, _) = await SeedMsel();
        var actor = await Actor().WithSystemPermissions(SystemPermission.UseAI, SystemPermission.EditMsels).SeedAsync();

        var response = await Post(actor, msel.Id, Request(body, title, "Port closure"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>A field of another MSEL cannot be used to read that MSEL's injects into the prompt.</summary>
    [Fact]
    public async Task Draft_OfAnotherMselsField_Is404()
    {
        var (msel, title, _, _) = await SeedMsel();
        var (_, _, otherBody, _) = await SeedMsel();
        var actor = await Actor().WithSystemPermissions(SystemPermission.UseAI).OnMsel(msel, MselRole.Editor).SeedAsync();

        var response = await Post(actor, msel.Id, Request(otherBody, title, "Port closure"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Null(_prompt);
    }

    [Fact]
    public async Task Draft_OfAListField_IsRefused()
    {
        var (msel, title, _, sourceType) = await SeedMsel();
        var actor = await Actor().WithSystemPermissions(SystemPermission.UseAI).OnMsel(msel, MselRole.Editor).SeedAsync();

        var response = await Post(actor, msel.Id, Request(sourceType, title, "Port closure"));

        Assert.False(response.IsSuccessStatusCode);
        Assert.Null(_prompt);
    }

    // ---------------------------------------------------------------------------------------------

    private void Answer(string json) =>
        _model.InvokeToolAsync(default, default, default, default, default, default)
            .ReturnsForAnyArgs(callInfo =>
            {
                _system = callInfo.ArgAt<string>(0);
                _prompt = callInfo.ArgAt<string>(1);
                _schema = callInfo.ArgAt<System.Text.Json.Nodes.JsonObject>(4)?.ToJsonString();
                return JsonDocument.Parse(json).RootElement.Clone();
            });

    private async Task<T> Read<T>(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<T>(JsonOptions, Ct);

    private Task<HttpResponseMessage> Post(TestActor actor, Guid mselId, DataValueDraftRequest request) =>
        Client(actor).PostAsJsonAsync($"/api/msels/{mselId}/ai-draft/value", request, JsonOptions, Ct);

    private static DataValueDraftRequest Request(DataFieldEntity field, DataFieldEntity title, string titleValue, int deltaSeconds = 0) =>
        new()
        {
            DataFieldId = field.Id,
            DeltaSeconds = deltaSeconds,
            Values = new Dictionary<Guid, string> { [title.Id] = titleValue },
            Action = DataValueDraftAction.Draft
        };

    /// <summary>A MSEL with a scenario, a title, an Html body and a list field, and one inject either side of 30 minutes.</summary>
    // the marking an AI-drafted MSEL saves, the exercise banner unless the planner chose another
    private async Task Marked(MselEntity msel, string marking)
    {
        await using var db = NewContext();
        var stored = await db.Msels.SingleAsync(m => m.Id == msel.Id, Ct);
        stored.ArticleMarking = marking;
        await db.SaveChangesAsync(Ct);
        msel.ArticleMarking = marking;
    }

    private async Task<(MselEntity, DataFieldEntity Title, DataFieldEntity Body, DataFieldEntity SourceType)> SeedMsel(bool useGallery = false)
    {
        var msel = TestData.Msel();
        msel.UseGallery = useGallery;
        msel.Description = "Hurricane Zeta reaches the coast of Avalon.";
        var title = TestData.DataField(msel.Id, name: "Title", displayOrder: 1);
        title.GalleryArticleParameter = "Name";
        var body = TestData.DataField(msel.Id, dataType: DataFieldType.Html, name: "Description", displayOrder: 2);
        body.GalleryArticleParameter = "Description";
        var sourceType = TestData.DataField(msel.Id, dataType: DataFieldType.SourceType, name: "Source Type", displayOrder: 3);
        sourceType.IsChosenFromList = true;
        var before = TestData.ScenarioEvent(msel.Id, deltaSeconds: 600);
        var after = TestData.ScenarioEvent(msel.Id, deltaSeconds: 3600);
        await Seed(msel, title, body, sourceType, before, after,
            TestData.DataValue(title.Id, before.Id, "Storm warning issued"),
            TestData.DataValue(body.Id, before.Id, "<p>NWS expects landfall at noon.</p>"),
            TestData.DataValue(title.Id, after.Id, "Power restored"),
            TestData.DataValue(body.Id, after.Id, "<p>Crews restore the grid.</p>"));
        return (msel, title, body, sourceType);
    }
}
