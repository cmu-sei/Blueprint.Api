// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Hubs;
using Blueprint.Api.Services;
using Blueprint.Api.Tests.Support;
using Blueprint.Api.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;
using Xunit.Sdk;
using NSubstitute.ExceptionExtensions;
using CreateProjectCommand = Caster.Api.Client.CreateProjectCommand;
using CreateDirectoryCommand = Caster.Api.Client.CreateDirectoryCommand;
using CreateFileCommand = Caster.Api.Client.CreateFileCommand;
using FileParameter = Caster.Api.Client.FileParameter;
using ImportDirectoryResult = Caster.Api.Client.ImportDirectoryResult;
using Directory = Caster.Api.Client.Directory;
using Project = Caster.Api.Client.Project;

namespace Blueprint.Api.Tests.Services;

/// <summary>
/// The four endpoints that start and stop a MSEL's deployment: push, pull, cancel and archive.
/// </summary>
/// <remarks>
/// <para>
/// None of these endpoints does the integration work. Each one writes a status, hands the MSEL to the
/// singleton <see cref="IIntegrationQueue"/> and answers immediately; <c>IntegrationService</c> - a hosted
/// service the harness removes, because it would dial the identity provider and then Player, Gallery, CITE
/// and Steamfitter - drains the queue on a background thread. So what these tests assert is the request
/// path: the authorization, the status transition, and the one item that went on the queue. The queue is
/// left real for exactly this reason, and with no worker running nothing takes items off it but the tests.
/// </para>
/// <para>
/// The queue is a host-wide singleton, so it is shared by every test in this class. It is drained before
/// each test, which keeps a failure local: a test that leaves an item behind would otherwise fail the next
/// one to look.
/// </para>
/// <para>
/// Cancel is the exception to all of the above, and its tests are deliberately thin.
/// <c>IntegrationService.CancelPush</c> finds no in-flight push to cancel - nothing started one, because
/// nothing is draining the queue - so it falls through to <c>PerformCancelCleanupAsync</c>, which is
/// <em>fire and forget</em>: an un-awaited task that outlives the request, broadcasts
/// <c>IntegrationStatusUpdated</c>, calls the identity provider for a token, and swallows every failure.
/// Nothing here asserts on what it did or did not do, and in particular nothing asserts the
/// <em>absence</em> of an <c>IntegrationStatusUpdated</c> broadcast, because one can arrive during a later
/// test in this class. Assertions on <see cref="HubRecorder"/> are all scoped to a method name that
/// cleanup never sends.
/// </para>
/// </remarks>
public class MselServiceIntegrationTests(DatabaseFixture fixture, BlueprintAppFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<BlueprintAppFactory>
{
    /// <summary>
    /// The roles that are not ownership. Every endpoint in this class falls back to
    /// <c>MselOwnerRequirement</c>, so all five are refused.
    /// </summary>
    public static TheoryData<MselRole> RolesThatAreNotOwnership =>
    [
        MselRole.Editor,
        MselRole.Approver,
        MselRole.MoveEditor,
        MselRole.Viewer,
        MselRole.Evaluator
    ];

    private IIntegrationQueue Queue => Factory.Services.GetRequiredService<IIntegrationQueue>();

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();

        // The queue lives on the host and the host serves the whole class.
        while (TryTake(TimeSpan.FromMilliseconds(25), out _))
        {
        }
    }

    // ---------------------------------------------------------------------------------------------
    // POST msels/{id}/integrations - push
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Push_AsAnOwner_MarksThePushAndEnqueuesIt()
    {
        var msel = TestData.Msel(status: MselItemStatus.Approved);
        await Seed(msel);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var before = DateTime.UtcNow;
        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var returned = await Read<Msel>(response);
        Assert.Equal(MselItemStatus.Pushing, returned.Status);
        Assert.Equal("Pushing Integrations", returned.IntegrationStatus);

        var stored = await ReadBack(rb => rb.Msels.SingleAsync(x => x.Id == msel.Id, Ct));
        Assert.Equal(MselItemStatus.Pushing, stored.Status);
        Assert.Equal("Pushing Integrations", stored.IntegrationStatus);
        Assert.NotNull(stored.DateModified);
        Assert.InRange(stored.DateModified.Value, before, DateTime.UtcNow);

        var queued = Enqueued(msel.Id);
        Assert.True(queued.IsPush);
        Assert.Equal(MselItemStatus.Deployed, queued.FinalStatus);
        Assert.Null(queued.PlayerViewId);
    }

    [Fact]
    public async Task Push_WithManageMselsPermission_Is200()
    {
        var msel = TestData.Msel();
        await Seed(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(msel.Id, Enqueued(msel.Id).MselId);
    }

    /// <summary>
    /// The creator needs no role at all: <c>MselOwnerRequirement</c> short-circuits on
    /// <c>msel.CreatedBy</c>.
    /// </summary>
    [Fact]
    public async Task Push_AsTheCreator_Is200()
    {
        var creator = Guid.NewGuid();
        var msel = TestData.Msel(createdBy: creator);
        await Seed(msel);
        await Actor().WithId(creator).SeedAsync();

        var response = await ClientFor(creator, null).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(msel.Id, Enqueued(msel.Id).MselId);
    }

    /// <summary>
    /// Deploying a MSEL is an owner's job, not an editor's.
    /// </summary>
    /// <remarks>
    /// Worth reading against the endpoint's own documentation, which says "Accessible only to a
    /// ContentDeveloper or MSEL owner" - true, and narrower than a reader of the role list would guess.
    /// <see cref="MselRole.Approver"/> and <see cref="MselRole.MoveEditor"/> are refused too, so nobody
    /// short of an owner can deploy the MSEL they have spent the exercise building.
    /// </remarks>
    [Theory]
    [MemberData(nameof(RolesThatAreNotOwnership))]
    public async Task Push_AsAnythingButAnOwner_Is403(MselRole role)
    {
        var msel = TestData.Msel(status: MselItemStatus.Approved);
        await Seed(msel);
        var actor = await Actor().OnMsel(msel, role).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(
            MselItemStatus.Approved,
            (await ReadBack(rb => rb.Msels.SingleAsync(x => x.Id == msel.Id, Ct))).Status);
        AssertNothingEnqueued();
    }

    [Fact]
    public async Task Push_ForAnUnknownMsel_WithManageMselsPermission_Is404()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();
        var unknown = Guid.NewGuid();

        var response = await Client(actor).PostAsync($"/api/msels/{unknown}/integrations", null, Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(
            $"MSEL {unknown} was not found when attempting to push integrations.",
            (await Error(response)).Title);
    }

    /// <summary>
    /// An unknown MSEL grants no ownership, so a caller without the system permission is refused - and
    /// does not learn whether the MSEL exists.
    /// </summary>
    [Fact]
    public async Task Push_ForAnUnknownMsel_WithNoPermission_Is403()
    {
        var actor = await Actor().SeedAsync();

        var response = await Client(actor)
            .PostAsync($"/api/msels/{Guid.NewGuid()}/integrations", null, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    /// <summary>
    /// Push for an already deployed MSEL is a 409 carrying the reason. As a 500 it reached a production
    /// planner as "A server error occurred.", with the reason only in the detail.
    /// </summary>
    [Fact]
    public async Task Push_ForAnAlreadyDeployedMsel_Is409()
    {
        var msel = TestData.Msel(status: MselItemStatus.Deployed);
        msel.PlayerViewId = Guid.NewGuid();
        await Seed(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(
            $"MSEL {msel.Id} is already deployed.",
            (await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response)).Title);
        Assert.Equal(
            MselItemStatus.Deployed,
            (await ReadBack(rb => rb.Msels.SingleAsync(x => x.Id == msel.Id, Ct))).Status);
        AssertNothingEnqueued();
    }

    /// <summary>Moves and events can be saved out of order, but a push is a 409 naming each problem and
    /// nothing is marked or queued.</summary>
    [Theory]
    [InlineData(0, 0, 0, "Move 0 and Move 1 start at the same time.")]
    [InlineData(600, 0, 700, "Move 1 starts before Move 0.")]
    [InlineData(0, 600, -5, "1 scenario event starts before Move 0, so it is in no move.")]
    public async Task Push_WhenTheMovesOrEventsAreOutOfOrder_Is409AndNamesTheProblem(
        int firstStart, int secondStart, int eventStart, string expected)
    {
        var msel = TestData.Msel(status: MselItemStatus.Approved);
        await Seed(msel);
        await Seed(TestData.Move(msel.Id, moveNumber: 0, deltaSeconds: firstStart));
        await Seed(TestData.Move(msel.Id, moveNumber: 1, deltaSeconds: secondStart));
        await Seed(TestData.ScenarioEvent(msel.Id, deltaSeconds: eventStart));
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        var title = (await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response)).Title;
        Assert.StartsWith("Fix the moves before pushing.", title);
        Assert.Contains(expected, title);
        Assert.Equal(
            MselItemStatus.Approved,
            (await ReadBack(rb => rb.Msels.SingleAsync(x => x.Id == msel.Id, Ct))).Status);
        AssertNothingEnqueued();
    }

    /// <summary>Moves in order, with every event in a move, push.</summary>
    [Fact]
    public async Task Push_WhenTheMovesAreInOrderAndEveryEventIsInAMove_Is200()
    {
        var msel = TestData.Msel(status: MselItemStatus.Approved);
        await Seed(msel);
        await Seed(TestData.Move(msel.Id, moveNumber: 0, deltaSeconds: 0));
        await Seed(TestData.Move(msel.Id, moveNumber: 1, deltaSeconds: 600));
        await Seed(TestData.ScenarioEvent(msel.Id, deltaSeconds: 700));
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>A CITE push with no scoring model, linked or authored, is a 409 and nothing is marked or
    /// queued; without the check the push failed in the background with "Nullable object must have a value."</summary>
    [Fact]
    public async Task Push_OfACiteMselWithNoScoringModel_Is409AndEnqueuesNothing()
    {
        var msel = TestData.Msel(status: MselItemStatus.Approved);
        msel.UseCite = true;
        await Seed(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        var title = (await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response)).Title;
        Assert.Equal(
            "Fix the CITE setup before pushing. The MSEL has no CITE scoring model. Choose one from CITE or author one in Blueprint.",
            title);
        Assert.Equal(
            MselItemStatus.Approved,
            (await ReadBack(rb => rb.Msels.SingleAsync(x => x.Id == msel.Id, Ct))).Status);
        AssertNothingEnqueued();
    }

    /// <summary>A Player push with an application whose url Player would refuse - one a copied or imported
    /// MSEL can bring, since only saving an application checks it - is a 409 naming the application, and
    /// nothing is marked or queued.</summary>
    [Fact]
    public async Task Push_OfAPlayerMselWithAnApplicationUrlPlayerRefuses_Is409NamingIt()
    {
        var msel = TestData.Msel(status: MselItemStatus.Approved);
        msel.UsePlayer = true;
        await Seed(msel);
        await Seed(
            TestData.PlayerApplication(msel.Id, "Fine", url: "https://fine.example/"),
            TestData.PlayerApplication(msel.Id, "Bad", url: "javascript:alert(1)"));
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(
            "Fix the Player applications before pushing. \"Bad\": A Player application's Url must be an absolute http or https URL, or a relative one.",
            (await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response)).Title);
        Assert.Equal(
            MselItemStatus.Approved,
            (await ReadBack(rb => rb.Msels.SingleAsync(x => x.Id == msel.Id, Ct))).Status);
        AssertNothingEnqueued();
    }

    /// <summary>An id the push assigns, such as the Player view's, is not set when the push is checked, so it
    /// stands in as one would be: a template using it in a host name is pushed, not refused.</summary>
    [Fact]
    public async Task Push_OfAPlayerMselWithAnIdPlaceholderInAHostName_Is200()
    {
        var msel = TestData.Msel(status: MselItemStatus.Approved);
        msel.UsePlayer = true;
        await Seed(msel);
        await Seed(TestData.PlayerApplication(msel.Id, "Lab", url: "https://{playerViewId}.labs.example/app"));
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>An integration the MSEL does not use is never given an id, so its placeholder in a host name
    /// would leave the host empty and the application with no url: the push is refused, naming it.</summary>
    [Fact]
    public async Task Push_OfAPlayerMselWithAnUnusedIntegrationsIdInAHostName_Is409NamingIt()
    {
        var msel = TestData.Msel(status: MselItemStatus.Approved);
        msel.UsePlayer = true;
        await Seed(msel);
        await Seed(TestData.PlayerApplication(msel.Id, "Cite lab", url: "https://{citeEvaluationId}.labs.example/app"));
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        var title = (await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response)).Title;
        Assert.StartsWith("Fix the Player applications before pushing. \"Cite lab\": ", title);
        AssertNothingEnqueued();
    }

    /// <summary>The push also checks each url as it fills it in from this installation's UI addresses, so a
    /// misconfigured address is a 409 naming the application, not an application pushed with no url.</summary>
    [Fact]
    public async Task Push_OfAPlayerMselWhoseUrlAConfiguredUiAddressSpoils_Is409NamingIt()
    {
        var msel = TestData.Msel(status: MselItemStatus.Approved);
        msel.UsePlayer = true;
        await Seed(msel);
        await Seed(TestData.PlayerApplication(msel.Id, "Console", url: "{vmUrl}/views/{playerViewId}"));
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();
        var options = Factory.Services.GetRequiredService<IOptionsMonitor<Blueprint.Api.Infrastructure.Options.ClientOptions>>().CurrentValue;
        var configured = options.VmUiUrl;
        options.VmUiUrl = "javascript:alert(1)//";
        try
        {
            var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

            var title = (await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response)).Title;
            Assert.StartsWith("Fix the Player applications before pushing. \"Console\": ", title);
            AssertNothingEnqueued();
        }
        finally
        {
            options.VmUiUrl = configured;
        }
    }

    /// <summary>A Gallery push with an article whose url Gallery would refuse is a 409 naming the article,
    /// and nothing is marked or queued; without the check Gallery refused it in the background push.</summary>
    [Fact]
    public async Task Push_OfAGalleryMselWithAnArticleUrlGalleryRefuses_Is409NamingIt()
    {
        var msel = await SeedGalleryMsel(("Fine", "https://fine.example/"), ("Bad", "javascript:alert(1)"), ("Relative", "/news/1"));
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        var title = (await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response)).Title;
        Assert.StartsWith("Fix the Gallery articles before pushing. The articles ", title);
        Assert.Contains("\"Bad\"", title);
        Assert.Contains("\"Relative\"", title);
        Assert.DoesNotContain("\"Fine\"", title);
        Assert.EndsWith(": A Gallery article's URL must be empty, or an absolute http or https URL.", title);
        Assert.Equal(
            MselItemStatus.Approved,
            (await ReadBack(rb => rb.Msels.SingleAsync(x => x.Id == msel.Id, Ct))).Status);
        AssertNothingEnqueued();
    }

    /// <summary>Empty and absolute http(s) urls are what Gallery accepts, so they do not stop the push.</summary>
    [Fact]
    public async Task Push_OfAGalleryMselWithArticleUrlsGalleryAccepts_Is200()
    {
        var msel = await SeedGalleryMsel(("Empty", ""), ("Http", "http://news.example/a"), ("Https", "https://news.example/b"));
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>Two fields mapped to one article parameter would fail the article push, so the push is a 409
    /// naming the parameter and the fields, not a 500.</summary>
    [Fact]
    public async Task Push_OfAGalleryMselWithTwoFieldsMappedToOneParameter_Is409NamingThem()
    {
        var msel = await SeedGalleryMsel(("Fine", "https://fine.example/"));
        var second = TestData.DataField(msel.Id, name: "Second link", displayOrder: 3);
        second.GalleryArticleParameter = GalleryArticleParameter.Url.ToString();
        await Seed(second);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        var title = (await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response)).Title;
        Assert.Contains("Url (\"Link\", \"Second link\")", title);
        AssertNothingEnqueued();
    }

    /// <summary>An approved MSEL using Gallery, with a Name and a Url article field and one Gallery
    /// scenario event per article.</summary>
    private async Task<MselEntity> SeedGalleryMsel(params (string Name, string Url)[] articles)
    {
        var msel = TestData.Msel(status: MselItemStatus.Approved);
        msel.UseGallery = true;
        await Seed(msel);
        var nameField = TestData.DataField(msel.Id, name: "Title");
        nameField.GalleryArticleParameter = GalleryArticleParameter.Name.ToString();
        var urlField = TestData.DataField(msel.Id, name: "Link", displayOrder: 2);
        urlField.GalleryArticleParameter = GalleryArticleParameter.Url.ToString();
        await Seed(nameField, urlField);
        foreach (var (name, url) in articles)
        {
            var scenarioEvent = TestData.ScenarioEvent(msel.Id);
            scenarioEvent.IntegrationTarget = "Gallery";
            await Seed(scenarioEvent);
            await Seed(
                TestData.DataValue(nameField.Id, scenarioEvent.Id, name),
                TestData.DataValue(urlField.Id, scenarioEvent.Id, url));
        }
        return msel;
    }

    /// <summary>A CITE push with moves that have no situation time is a 409 naming the moves.</summary>
    [Fact]
    public async Task Push_OfACiteMselWithMovesWithoutASituationTime_Is409NamingThem()
    {
        var msel = TestData.Msel(status: MselItemStatus.Approved);
        msel.UseCite = true;
        msel.CiteScoringModelId = Guid.NewGuid();
        await Seed(msel);
        var moves = new[]
        {
            TestData.Move(msel.Id, moveNumber: 0, deltaSeconds: 0),
            TestData.Move(msel.Id, moveNumber: 1, deltaSeconds: 600),
            TestData.Move(msel.Id, moveNumber: 2, deltaSeconds: 1200)
        };
        moves[0].SituationTime = null;
        moves[2].SituationTime = null;
        await Seed(moves);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        var title = (await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response)).Title;
        Assert.Equal("Fix the CITE setup before pushing. Moves 0, 2 have no situation time.", title);
        AssertNothingEnqueued();
    }

    /// <summary>A MSEL that does not use CITE is not held to its scoring model or situation times.</summary>
    [Fact]
    public async Task Push_OfAMselWithoutCite_WithNoScoringModelOrSituationTimes_Is200()
    {
        var msel = TestData.Msel(status: MselItemStatus.Approved);
        await Seed(msel);
        var move = TestData.Move(msel.Id, moveNumber: 0);
        move.SituationTime = null;
        await Seed(move);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(msel.Id, Enqueued(msel.Id).MselId);
    }

    /// <summary>An authored scoring model is enough for CITE, with no linked one.</summary>
    [Fact]
    public async Task Push_OfACiteMselWithAnAuthoredScoringModel_Is200()
    {
        var msel = TestData.Msel(status: MselItemStatus.Approved);
        msel.UseCite = true;
        await Seed(msel);
        await Seed(TestData.MselScoringModel(msel.Id));
        await Seed(TestData.Move(msel.Id, moveNumber: 0));
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(msel.Id, Enqueued(msel.Id).MselId);
    }

    /// <summary>Push when a user is on two CITE teams is a 409 that names them, for the planner to fix.</summary>
    [Fact]
    public async Task Push_WhenAUserIsOnTwoCiteTeams_Is409AndNamesThem()
    {
        var msel = TestData.Msel(status: MselItemStatus.Approved);
        await Seed(msel);

        var first = CiteTeam(msel.Id, "alpha");
        var second = CiteTeam(msel.Id, "bravo");
        await Seed(first, second);

        var doubleBooked = await Actor()
            .WithName("Twice Booked")
            .OnTeam(first)
            .OnTeam(second)
            .SeedAsync();

        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        var title = (await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response)).Title;
        Assert.StartsWith("Users can only be on one team.", title);
        Assert.Contains(doubleBooked.Name, title);
        Assert.Contains("alpha", title);
        Assert.Contains("bravo", title);

        Assert.Equal(
            MselItemStatus.Approved,
            (await ReadBack(rb => rb.Msels.SingleAsync(x => x.Id == msel.Id, Ct))).Status);
        AssertNothingEnqueued();
    }

    /// <summary>The duplicate-team check looks only at teams mapped to a CITE team type.</summary>
    [Fact]
    public async Task Push_WhenAUserIsOnTwoTeamsThatAreNotCiteTeams_Is200()
    {
        var msel = TestData.Msel(status: MselItemStatus.Approved);
        await Seed(msel);

        var first = TestData.Team(msel.Id);
        var second = TestData.Team(msel.Id);
        await Seed(first, second);
        await Actor().OnTeam(first).OnTeam(second).SeedAsync();

        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(msel.Id, Enqueued(msel.Id).MselId);
    }

    /// <summary>
    /// The status change reaches the MSEL's own group and the admin group, naming the two properties that
    /// changed - which is what lets a client update a deployment banner without re-reading the MSEL.
    /// </summary>
    [Fact]
    public async Task Push_BroadcastsMselUpdatedNamingTheChangedProperties()
    {
        var msel = TestData.Msel(status: MselItemStatus.Approved);
        await Seed(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(msel.Id, Enqueued(msel.Id).MselId);

        Assert.Equal(
            [msel.Id.ToString(), MainHub.ADMIN_DATA_GROUP],
            Hub.Recipients(MainHubMethods.MselUpdated, msel.Id));

        var send = Hub.Of(MainHubMethods.MselUpdated, msel.Id)[0];
        Assert.Equal(MselItemStatus.Pushing, Assert.IsType<Msel>(send.Payload).Status);

        var changed = Assert.IsType<string[]>(send.Arguments[1]);
        Assert.Contains("status", changed);
        Assert.Contains("integrationStatus", changed);
    }

    /// <summary>Push does not record who pushed.</summary>
    [Fact]
    public async Task Push_DoesNotRecordWhoPushed()
    {
        var msel = TestData.Msel(status: MselItemStatus.Approved);
        await Seed(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(msel.Id, Enqueued(msel.Id).MselId);

        var stored = await ReadBack(rb => rb.Msels.SingleAsync(x => x.Id == msel.Id, Ct));
        Assert.NotNull(stored.DateModified);
        Assert.Null(stored.ModifiedBy);
    }

    /// <summary>
    /// The request records the run, Deploying and in the caller's name, in the same save that marks the
    /// MSEL Pushing, so a push cancelled or failed before the queue takes it still has its row.
    /// </summary>
    [Fact]
    public async Task Push_RecordsADeployingRunInTheCallersNameBeforeItIsQueued()
    {
        var msel = TestData.Msel(status: MselItemStatus.Approved);
        await Seed(msel);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(msel.Id, Enqueued(msel.Id).MselId);
        var run = Assert.Single(await ReadBack(rb => rb.MselRuns.AsNoTracking().Where(x => x.MselId == msel.Id).ToListAsync(Ct)));
        Assert.Equal(MselRunStatus.Deploying, run.Status);
        Assert.Equal(actor.Id, run.CreatedBy);
        Assert.Null(run.ActualStartTime);
        Assert.Null(run.ActualEndTime);
        Assert.Null(run.PlayerViewId);
    }

    /// <summary>
    /// Two push requests at once leave one open run and one queued push: the second either reads the
    /// first's run or, when both read before either saved, is refused by the open-run index, a 409 either way.
    /// </summary>
    [Fact]
    public async Task Push_TwiceAtOnce_LeavesOneOpenRunAndNoServerError()
    {
        var msel = TestData.Msel(status: MselItemStatus.Approved);
        await Seed(msel);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        for (var attempt = 0; attempt < 5; attempt++)
        {
            var responses = await Task.WhenAll(
                Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct),
                Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct));

            Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
            Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);
            var open = await ReadBack(rb => rb.MselRuns.AsNoTracking()
                .Where(x => x.MselId == msel.Id && x.Status != MselRunStatus.Removed && x.Status != MselRunStatus.Cancelled)
                .ToListAsync(Ct));
            Assert.Single(open);

            // close it so the next attempt races to start a new one
            await using var db = NewContext();
            await db.MselRuns.Where(x => x.MselId == msel.Id)
                .ExecuteUpdateAsync(x => x.SetProperty(r => r.Status, MselRunStatus.Removed), Ct);
            while (TryTake(TimeSpan.FromMilliseconds(25), out _))
            {
            }
        }
    }

    /// <summary>A second request while the first push is under way, or once it is live, is refused: it would
    /// queue a second worker on the same run.</summary>
    [Theory]
    [InlineData(MselRunStatus.Deploying, "is already being pushed.")]
    [InlineData(MselRunStatus.Active, "is already deployed.")]
    [InlineData(MselRunStatus.Ended, "is already deployed.")]
    public async Task Push_OfAMselWhoseRunIsUnderWayOrLive_Is409AndEnqueuesNothing(MselRunStatus status, string reason)
    {
        var msel = TestData.Msel(status: MselItemStatus.Approved);
        var run = TestData.MselRun(msel.Id, status);
        await Seed(msel, run);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.EndsWith(reason, (await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response)).Title);
        AssertNothingEnqueued();
        Assert.Equal(status,
            (await ReadBack(rb => rb.MselRuns.AsNoTracking().SingleAsync(x => x.Id == run.Id, Ct))).Status);
    }

    /// <summary>A failed push is pushed again on its own run, which goes back to Deploying.</summary>
    [Fact]
    public async Task Push_OfAMselWhosePushFailed_ReusesItsRunAndEnqueuesIt()
    {
        var msel = TestData.Msel(status: MselItemStatus.Pushing);
        var failed = TestData.MselRun(msel.Id, MselRunStatus.Failed);
        await Seed(msel, failed);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(msel.Id, Enqueued(msel.Id).MselId);
        var run = Assert.Single(await ReadBack(rb => rb.MselRuns.AsNoTracking().Where(x => x.MselId == msel.Id).ToListAsync(Ct)));
        Assert.Equal(failed.Id, run.Id);
        Assert.Equal(MselRunStatus.Deploying, run.Status);
        Assert.NotNull(run.DateModified);
    }

    /// <summary>Two requests to push a failed push again at once: one claims the run and is queued, the
    /// other is a 409 and queues nothing.</summary>
    [Fact]
    public async Task Push_OfAFailedPushTwiceAtOnce_QueuesOnePush()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var msel = TestData.Msel(status: MselItemStatus.Pushing);
            var failed = TestData.MselRun(msel.Id, MselRunStatus.Failed);
            await Seed(msel, failed);
            var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

            var responses = await Task.WhenAll(
                Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct),
                Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct));

            Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
            Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);
            Assert.Equal(msel.Id, Enqueued(msel.Id).MselId);
            AssertNothingEnqueued();
        }
    }

    /// <summary>A push refused before it is queued records no run.</summary>
    [Fact]
    public async Task Push_ForAnAlreadyDeployedMsel_RecordsNoRun()
    {
        var msel = TestData.Msel(status: MselItemStatus.Deployed);
        msel.PlayerViewId = Guid.NewGuid();
        await Seed(msel);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Empty(await ReadBack(rb => rb.MselRuns.AsNoTracking().Where(x => x.MselId == msel.Id).ToListAsync(Ct)));
    }

    /// <summary>The queue item names the caller, whom a Caster push passes to terraform as the user.</summary>
    [Fact]
    public async Task Push_QueuesThePushInTheCallersName()
    {
        var msel = TestData.Msel(status: MselItemStatus.Approved);
        await Seed(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(actor.Id, Enqueued(msel.Id).UserId);
    }

    [Fact]
    public async Task Push_OfACasterMselTheCallerCanViewInCaster_EnqueuesIt()
    {
        var msel = await SeedCasterMsel();
        Factory.Caster.ShowsDirectory((Guid)msel.CasterDirectoryId);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(msel.Id, Enqueued(msel.Id).MselId);
        await Factory.Caster.Received(1).GetDirectoryAsync(
            (Guid)msel.CasterDirectoryId, false, false, Arg.Any<CancellationToken>());
    }

    /// <summary>The directory is checked at the push too, since a copy brings one across unchecked.</summary>
    [Fact]
    public async Task Push_OfACasterMselWithADirectoryCasterWillNotShowTheCaller_Is403AndEnqueuesNothing()
    {
        var msel = await SeedCasterMsel();
        Factory.Caster.RefusesDirectory((Guid)msel.CasterDirectoryId);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(
            $"Caster directory {msel.CasterDirectoryId} does not exist or you cannot view it in Caster.",
            (await AssertJsonError<ApiError>(HttpStatusCode.Forbidden, response)).Title);
        Assert.Equal(
            MselItemStatus.Approved,
            (await ReadBack(rb => rb.Msels.SingleAsync(x => x.Id == msel.Id, Ct))).Status);
        AssertNothingEnqueued();
    }

    [Fact]
    public async Task Push_OfACasterMselWithoutPlayer_Is409AndEnqueuesNothing()
    {
        var msel = await SeedCasterMsel(m => m.UsePlayer = false);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(
            $"MSEL {msel.Id} uses Caster, which requires Player.",
            (await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response)).Title);
        Assert.Empty(Factory.Caster.ReceivedCalls());
        AssertNothingEnqueued();
    }

    [Fact]
    public async Task Push_OfACasterMselWithNoDirectory_Is409AndEnqueuesNothing()
    {
        var msel = await SeedCasterMsel(m => m.CasterDirectoryId = null);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(
            $"MSEL {msel.Id} uses Caster but has no Caster directory selected.",
            (await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response)).Title);
        AssertNothingEnqueued();
    }

    /// <summary>
    /// A MSEL with no directory but a copy of one has the copy imported as the pusher, with the pusher's own Caster
    /// token, before the push is queued: a new project, the directory above, its shared file, and the archive into
    /// the directory, which the MSEL then links and the push deploys.
    /// </summary>
    [Fact]
    public async Task Push_OfACasterMselWithOnlyACopy_ImportsItAsThePusherAndLinksTheDirectory()
    {
        var msel = await SeedCasterMsel(m => m.CasterDirectoryId = null);
        await Seed(TestData.MselCasterExport(msel.Id));
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();
        var (projectId, rootId, directoryId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        Factory.Caster.CreateProjectAsync(Arg.Is<CreateProjectCommand>(c => c.Name == "Topology"), Arg.Any<CancellationToken>())
            .Returns(new Project { Id = projectId, Name = "Topology" });
        Factory.Caster.CreateDirectoryAsync(Arg.Is<CreateDirectoryCommand>(c => c.ParentId == null), Arg.Any<CancellationToken>())
            .Returns(new Directory { Id = rootId, Name = "Root", ProjectId = projectId });
        Factory.Caster.CreateDirectoryAsync(Arg.Is<CreateDirectoryCommand>(c => c.ParentId == rootId), Arg.Any<CancellationToken>())
            .Returns(new Directory { Id = directoryId, Name = "Range", ProjectId = projectId, ParentId = rootId });
        Factory.Caster.ImportDirectoryAsync(directoryId, false, Arg.Any<FileParameter>(), Arg.Any<CancellationToken>())
            .Returns(new ImportDirectoryResult { LockedFiles = [] });
        Factory.Caster.ShowsDirectory(directoryId);

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(directoryId, (await Read<Msel>(response)).CasterDirectoryId);
        Assert.Equal(directoryId, (await ReadBack(rb => rb.Msels.SingleAsync(x => x.Id == msel.Id, Ct))).CasterDirectoryId);
        await Factory.Caster.Received(1).CreateFileAsync(
            Arg.Is<CreateFileCommand>(c => c.DirectoryId == rootId && c.Name == "providers.tf"), Arg.Any<CancellationToken>());
        Assert.True(Enqueued(msel.Id).IsPush);
    }

    /// <summary>The import runs as the pusher, so a pusher Caster will not let create a project gets a 403, and nothing is pushed.</summary>
    [Fact]
    public async Task Push_OfACasterMselWithOnlyACopy_ByAPusherCasterRefuses_Is403AndEnqueuesNothing()
    {
        var msel = await SeedCasterMsel(m => m.CasterDirectoryId = null);
        await Seed(TestData.MselCasterExport(msel.Id));
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();
        Factory.Caster.CreateProjectAsync(Arg.Any<CreateProjectCommand>(), Arg.Any<CancellationToken>())
            .Throws(CasterArrangements.Answering(HttpStatusCode.Forbidden));

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var stored = await ReadBack(rb => rb.Msels.SingleAsync(x => x.Id == msel.Id, Ct));
        Assert.Null(stored.CasterDirectoryId);
        Assert.NotEqual(MselItemStatus.Pushing, stored.Status);
        AssertNothingEnqueued();
    }

    [Fact]
    public async Task Push_OfACasterMselWhoseTeamsShareAVariable_Is409NamingThem()
    {
        var msel = await SeedCasterMsel();
        var blue = TestData.Team(msel.Id);
        blue.Name = "Blue Team";
        var alsoBlue = TestData.Team(msel.Id);
        alsoBlue.Name = "blue team";
        await Seed(blue, alsoBlue);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        var title = (await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response)).Title;
        Assert.StartsWith("Caster needs a distinct variable name for each team, but ", title);
        Assert.Contains("\"Blue Team\"", title);
        Assert.Contains("\"blue team\"", title);
        Assert.Contains(" all become \"blue_team\"", title);
        AssertNothingEnqueued();
    }

    /// <summary>Player gives the view an Admin team of its own unless a MSEL team named Admin takes its
    /// place, so a MSEL team whose variable is also "admin" clashes with it.</summary>
    [Fact]
    public async Task Push_OfACasterMselWithATeamThatClashesWithPlayersAdminTeam_Is409()
    {
        var msel = await SeedCasterMsel();
        var team = TestData.Team(msel.Id);
        team.Name = "Admin!";
        await Seed(team);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(
            "Caster needs a distinct variable name for each team, but \"Admin!\" and \"Admin\" all become " +
            "\"admin\". Rename one of each or map it to a different topology team.",
            (await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response)).Title);
        AssertNothingEnqueued();
    }

    [Fact]
    public async Task Push_OfACasterMselWithItsOwnAdminTeam_EnqueuesIt()
    {
        var msel = await SeedCasterMsel();
        var team = TestData.Team(msel.Id);
        team.Name = "Admin";
        await Seed(team);
        Factory.Caster.ShowsDirectory((Guid)msel.CasterDirectoryId);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(msel.Id, Enqueued(msel.Id).MselId);
    }

    [Fact]
    public async Task Push_OfAMselNotUsingCaster_AsksCasterNothing()
    {
        var msel = await SeedCasterMsel(m => m.UseCaster = false);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations", null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(msel.Id, Enqueued(msel.Id).MselId);
        Assert.Empty(Factory.Caster.ReceivedCalls());
    }

    // ---------------------------------------------------------------------------------------------
    // DELETE msels/{id}/integrations - pull
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Pull_AsAnOwner_MarksThePullAndEnqueuesItToApproved()
    {
        var msel = TestData.Msel(status: MselItemStatus.Deployed);
        msel.PlayerViewId = Guid.NewGuid();
        await Seed(msel);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).DeleteAsync($"/api/msels/{msel.Id}/integrations", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var returned = await Read<Msel>(response);
        Assert.Equal(MselItemStatus.Pulling, returned.Status);
        Assert.Equal("Pulling Integrations", returned.IntegrationStatus);

        var queued = Enqueued(msel.Id);
        Assert.False(queued.IsPush);
        Assert.Equal(MselItemStatus.Approved, queued.FinalStatus);
    }

    /// <summary>
    /// The endpoint does not touch the integration ids. Removing the Player view is the worker's job, and
    /// until it runs the MSEL still points at everything it was deployed to - which is what makes the
    /// pull recoverable if the worker never gets there.
    /// </summary>
    [Fact]
    public async Task Pull_LeavesTheIntegrationIdsAlone()
    {
        var playerViewId = Guid.NewGuid();
        var msel = TestData.Msel(status: MselItemStatus.Deployed);
        msel.PlayerViewId = playerViewId;
        msel.GalleryCollectionId = Guid.NewGuid();
        msel.CiteEvaluationId = Guid.NewGuid();
        msel.SteamfitterScenarioId = Guid.NewGuid();
        await Seed(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();

        var response = await Client(actor).DeleteAsync($"/api/msels/{msel.Id}/integrations", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(msel.Id, Enqueued(msel.Id).MselId);

        var stored = await ReadBack(rb => rb.Msels.SingleAsync(x => x.Id == msel.Id, Ct));
        Assert.Equal(playerViewId, stored.PlayerViewId);
        Assert.NotNull(stored.GalleryCollectionId);
        Assert.NotNull(stored.CiteEvaluationId);
        Assert.NotNull(stored.SteamfitterScenarioId);
    }

    /// <summary>
    /// A MSEL that was never deployed can still be pulled: the endpoint checks nothing about the current
    /// status, so it enqueues a pull for a MSEL there is nothing to pull from, and leaves it saying
    /// "Pulling Integrations" until the worker gets to it.
    /// </summary>
    [Fact]
    public async Task Pull_ForAMselThatWasNeverDeployed_Is200()
    {
        var msel = TestData.Msel();
        await Seed(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();

        var response = await Client(actor).DeleteAsync($"/api/msels/{msel.Id}/integrations", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(MselItemStatus.Pulling, (await Read<Msel>(response)).Status);
        Assert.Equal(msel.Id, Enqueued(msel.Id).MselId);
    }

    [Fact]
    public async Task Pull_AsAnEditor_Is403()
    {
        var msel = TestData.Msel(status: MselItemStatus.Deployed);
        await Seed(msel);
        var actor = await Actor().OnMsel(msel, MselRole.Editor).SeedAsync();

        var response = await Client(actor).DeleteAsync($"/api/msels/{msel.Id}/integrations", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(
            MselItemStatus.Deployed,
            (await ReadBack(rb => rb.Msels.SingleAsync(x => x.Id == msel.Id, Ct))).Status);
    }

    [Fact]
    public async Task Pull_ForAnUnknownMsel_WithManageMselsPermission_Is404()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();
        var unknown = Guid.NewGuid();

        var response = await Client(actor).DeleteAsync($"/api/msels/{unknown}/integrations", Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal($"MSEL {unknown} was not found.", (await Error(response)).Title);
    }

    /// <summary>Pull answers 200 not the 204 it advertises.</summary>
    [Fact]
    public async Task Pull_Answers200_NotThe204ItAdvertises()
    {
        var msel = TestData.Msel(status: MselItemStatus.Deployed);
        await Seed(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();

        var response = await Client(actor).DeleteAsync($"/api/msels/{msel.Id}/integrations", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(msel.Id, (await Read<Msel>(response)).Id);
        Assert.Equal(msel.Id, Enqueued(msel.Id).MselId);
    }

    // ---------------------------------------------------------------------------------------------
    // POST msels/{id}/integrations/caster/retry
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task RetryCaster_OfAPushThatFailedAtCaster_MarksItRetryingAndEnqueuesACasterOnlyPush()
    {
        var msel = await SeedFailedCasterPush();
        Factory.Caster.ShowsDirectory((Guid)msel.CasterDirectoryId);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations/caster/retry", null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Retrying Caster", (await Read<Msel>(response)).IntegrationStatus);

        var stored = await ReadBack(rb => rb.Msels.SingleAsync(x => x.Id == msel.Id, Ct));
        Assert.Equal(MselItemStatus.Pushing, stored.Status);
        Assert.Equal("Retrying Caster", stored.IntegrationStatus);

        var queued = Enqueued(msel.Id);
        Assert.True(queued.IsPush);
        Assert.True(queued.CasterOnly);
        Assert.Equal(MselItemStatus.Deployed, queued.FinalStatus);
        Assert.Equal(actor.Id, queued.UserId);
    }

    /// <summary>The retry takes the failed push's run back to Deploying; it is the same deployment.</summary>
    [Fact]
    public async Task RetryCaster_OfAPushThatFailedAtCaster_MarksItsFailedRunDeploying()
    {
        var msel = await SeedFailedCasterPush();
        var failed = TestData.MselRun(msel.Id, MselRunStatus.Failed);
        await Seed(failed);
        Factory.Caster.ShowsDirectory((Guid)msel.CasterDirectoryId);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations/caster/retry", null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var run = Assert.Single(await ReadBack(rb => rb.MselRuns.AsNoTracking().Where(x => x.MselId == msel.Id).ToListAsync(Ct)));
        Assert.Equal(failed.Id, run.Id);
        Assert.Equal(MselRunStatus.Deploying, run.Status);
    }

    [Fact]
    public async Task RetryCaster_WithManageMselsPermission_Is200()
    {
        var msel = await SeedFailedCasterPush();
        Factory.Caster.ShowsDirectory((Guid)msel.CasterDirectoryId);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations/caster/retry", null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(Enqueued(msel.Id).CasterOnly);
    }

    /// <summary>
    /// A pull's Caster errors share the prefix, but leave the MSEL Deployed or Pulling, and a failure at
    /// another app's step leaves nothing for Caster to retry.
    /// </summary>
    [Theory]
    [InlineData(MselItemStatus.Deployed, "ERROR: Caster - pull workspace failed - boom")]
    [InlineData(MselItemStatus.Pulling, "ERROR: Caster - pull workspace failed - boom")]
    [InlineData(MselItemStatus.Pushing, "ERROR: Gallery - create collection failed - boom")]
    [InlineData(MselItemStatus.Pushing, "Caster - planning")]
    public async Task RetryCaster_OfAnythingButAFailedCasterPush_Is409AndEnqueuesNothing(MselItemStatus status, string integrationStatus)
    {
        var msel = await SeedFailedCasterPush(m => { m.Status = status; m.IntegrationStatus = integrationStatus; });
        Factory.Caster.ShowsDirectory((Guid)msel.CasterDirectoryId);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations/caster/retry", null, Ct);

        Assert.Equal(
            "Only a push that failed at its Caster step can retry Caster.",
            (await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response)).Title);
        Assert.Equal(
            integrationStatus,
            (await ReadBack(rb => rb.Msels.SingleAsync(x => x.Id == msel.Id, Ct))).IntegrationStatus);
        AssertNothingEnqueued();
    }

    [Fact]
    public async Task RetryCaster_OfAMselThatDoesNotUseCaster_Is409()
    {
        var msel = await SeedFailedCasterPush(m => m.UseCaster = false);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations/caster/retry", null, Ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        AssertNothingEnqueued();
    }

    [Fact]
    public async Task RetryCaster_OfAMselWithNeitherADirectoryNorACopy_Is409()
    {
        var msel = await SeedFailedCasterPush(m => m.CasterDirectoryId = null);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations/caster/retry", null, Ct);

        Assert.Equal(
            "Only a push that failed at its Caster step can retry Caster.",
            (await AssertJsonError<ApiError>(HttpStatusCode.Conflict, response)).Title);
        AssertNothingEnqueued();
    }

    [Fact]
    public async Task RetryCaster_AsAnEditor_Is403()
    {
        var msel = await SeedFailedCasterPush();
        Factory.Caster.ShowsDirectory((Guid)msel.CasterDirectoryId);
        var actor = await Actor().OnMsel(msel, MselRole.Editor).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations/caster/retry", null, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        AssertNothingEnqueued();
    }

    /// <summary>The directory is checked again, since the retry runs in Caster as the caller.</summary>
    [Fact]
    public async Task RetryCaster_WithADirectoryCasterWillNotShowTheCaller_Is403AndLeavesTheError()
    {
        var msel = await SeedFailedCasterPush();
        Factory.Caster.RefusesDirectory((Guid)msel.CasterDirectoryId);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).PostAsync($"/api/msels/{msel.Id}/integrations/caster/retry", null, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(
            msel.IntegrationStatus,
            (await ReadBack(rb => rb.Msels.SingleAsync(x => x.Id == msel.Id, Ct))).IntegrationStatus);
        AssertNothingEnqueued();
    }

    [Fact]
    public async Task RetryCaster_ForAnUnknownMsel_WithManageMselsPermission_Is404()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();
        var unknown = Guid.NewGuid();

        var response = await Client(actor).PostAsync($"/api/msels/{unknown}/integrations/caster/retry", null, Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal($"MSEL {unknown} was not found.", (await Error(response)).Title);
        AssertNothingEnqueued();
    }

    // ---------------------------------------------------------------------------------------------
    // POST msels/{id}/integrations/cancel
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Cancel answers 200 and enqueues nothing. What it starts instead is the un-awaited cleanup
    /// described on this class, which is why nothing further is asserted here.
    /// </summary>
    [Fact]
    public async Task Cancel_AsAnOwner_Is200AndEnqueuesNothing()
    {
        var msel = TestData.Msel(status: MselItemStatus.Pushing);
        await Seed(msel);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor)
            .PostAsync($"/api/msels/{msel.Id}/integrations/cancel", null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertNothingEnqueued();
    }

    [Fact]
    public async Task Cancel_WithManageMselsPermission_Is200()
    {
        var msel = TestData.Msel(status: MselItemStatus.Pushing);
        await Seed(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();

        var response = await Client(actor)
            .PostAsync($"/api/msels/{msel.Id}/integrations/cancel", null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Cancel_AsAnEditor_Is403()
    {
        var msel = TestData.Msel(status: MselItemStatus.Pushing);
        await Seed(msel);
        var actor = await Actor().OnMsel(msel, MselRole.Editor).SeedAsync();

        var response = await Client(actor)
            .PostAsync($"/api/msels/{msel.Id}/integrations/cancel", null, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    /// <summary>Cancel for an unknown MSEL with manage MSELs permission is answered with a 200.</summary>
    [Fact]
    public async Task Cancel_ForAnUnknownMsel_WithManageMselsPermission_Is200()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();

        var response = await Client(actor)
            .PostAsync($"/api/msels/{Guid.NewGuid()}/integrations/cancel", null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertNothingEnqueued();
    }

    // ---------------------------------------------------------------------------------------------
    // DELETE msels/{id}/archive
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Archive is a pull with a different final status, and then a second write.
    /// </summary>
    /// <remarks>
    /// Note the order, which is worth knowing before trusting the status: <c>ArchiveAsync</c> delegates to
    /// <c>PullIntegrationsAsync</c>, which sets <c>Pulling</c> and enqueues the work, and then overwrites
    /// the status with <c>Archived</c> and saves again. So the MSEL reads as archived from the moment the
    /// request returns, while its integrations still exist and <c>IntegrationStatus</c> still says
    /// "Pulling Integrations" - both asserted here.
    /// </remarks>
    [Fact]
    public async Task Archive_AsAnOwner_MarksItArchivedAndEnqueuesAPullToArchived()
    {
        var msel = TestData.Msel(status: MselItemStatus.Deployed);
        msel.PlayerViewId = Guid.NewGuid();
        await Seed(msel);
        var actor = await Actor().OnMsel(msel, MselRole.Owner).SeedAsync();

        var response = await Client(actor).DeleteAsync($"/api/msels/{msel.Id}/archive", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(MselItemStatus.Archived, (await Read<Msel>(response)).Status);

        var stored = await ReadBack(rb => rb.Msels.SingleAsync(x => x.Id == msel.Id, Ct));
        Assert.Equal(MselItemStatus.Archived, stored.Status);
        Assert.Equal("Pulling Integrations", stored.IntegrationStatus);
        Assert.NotNull(stored.PlayerViewId);

        var queued = Enqueued(msel.Id);
        Assert.False(queued.IsPush);
        Assert.Equal(MselItemStatus.Archived, queued.FinalStatus);
    }

    /// <summary>
    /// Two saves in one request, so two notifications per group, and a client that watches them sees the
    /// MSEL pass through <c>Pulling</c> on its way to <c>Archived</c>.
    /// </summary>
    [Fact]
    public async Task Archive_BroadcastsBothWrites()
    {
        var msel = TestData.Msel(status: MselItemStatus.Deployed);
        await Seed(msel);
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();

        var response = await Client(actor).DeleteAsync($"/api/msels/{msel.Id}/archive", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(msel.Id, Enqueued(msel.Id).MselId);

        var statuses = Hub.ToGroup(msel.Id)
            .Where(x => x.Method == MainHubMethods.MselUpdated)
            .Select(x => Assert.IsType<Msel>(x.Payload).Status);

        Assert.Equal([MselItemStatus.Pulling, MselItemStatus.Archived], statuses);
    }

    /// <summary>
    /// The permission check is inherited: <c>ArchiveAsync</c> has none of its own and relies on the one
    /// inside <c>PullIntegrationsAsync</c>, as its comment says.
    /// </summary>
    [Fact]
    public async Task Archive_AsAnEditor_Is403()
    {
        var msel = TestData.Msel(status: MselItemStatus.Deployed);
        await Seed(msel);
        var actor = await Actor().OnMsel(msel, MselRole.Editor).SeedAsync();

        var response = await Client(actor).DeleteAsync($"/api/msels/{msel.Id}/archive", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(
            MselItemStatus.Deployed,
            (await ReadBack(rb => rb.Msels.SingleAsync(x => x.Id == msel.Id, Ct))).Status);
    }

    /// <summary>
    /// The 404 also comes from the inherited call, and it is the only thing standing between an unknown
    /// id and a null reference: <c>ArchiveAsync</c>'s own <c>FindAsync</c> is not null-checked before its
    /// status is set.
    /// </summary>
    [Fact]
    public async Task Archive_ForAnUnknownMsel_WithManageMselsPermission_Is404()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageMsels).SeedAsync();
        var unknown = Guid.NewGuid();

        var response = await Client(actor).DeleteAsync($"/api/msels/{unknown}/archive", Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal($"MSEL {unknown} was not found.", (await Error(response)).Title);
    }

    // ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("POST", "msels/00000000-0000-0000-0000-000000000001/integrations")]
    [InlineData("DELETE", "msels/00000000-0000-0000-0000-000000000001/integrations")]
    [InlineData("POST", "msels/00000000-0000-0000-0000-000000000001/integrations/cancel")]
    [InlineData("POST", "msels/00000000-0000-0000-0000-000000000001/integrations/caster/retry")]
    [InlineData("GET", "msels/00000000-0000-0000-0000-000000000001/integrations/names")]
    public async Task EveryRoute_Unauthenticated_Is401(string method, string route)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), $"/api/{route}");

        var response = await Client().SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // ---------------------------------------------------------------------------------------------

    /// <summary>An approved MSEL using Player and Caster, with a Caster directory.</summary>
    private async Task<MselEntity> SeedCasterMsel(Action<MselEntity> arrange = null)
    {
        var msel = TestData.Msel(status: MselItemStatus.Approved);
        msel.UsePlayer = true;
        msel.UseCaster = true;
        msel.CasterDirectoryId = Guid.NewGuid();
        arrange?.Invoke(msel);
        await Seed(msel);

        return msel;
    }

    /// <summary>A Caster MSEL whose push got as far as the workspace and failed at the plan.</summary>
    private Task<MselEntity> SeedFailedCasterPush(Action<MselEntity> arrange = null) =>
        SeedCasterMsel(m =>
        {
            m.Status = MselItemStatus.Pushing;
            m.IntegrationStatus = "ERROR: Caster - planning failed - the plan did not finish";
            m.PlayerViewId = Guid.NewGuid();
            m.CasterWorkspaceId = Guid.NewGuid();
            arrange?.Invoke(m);
        });

    /// <summary>
    /// A team the duplicate-user check looks at. Only a team mapped to a CITE team type counts.
    /// </summary>
    private static TeamEntity CiteTeam(Guid mselId, string shortName)
    {
        var team = TestData.Team(mselId);
        team.ShortName = shortName;
        team.CiteTeamTypeId = Guid.NewGuid();

        return team;
    }

    /// <summary>
    /// The queue item for <paramref name="mselId"/>, failing the test if the queue empties first.
    /// </summary>
    /// <remarks>
    /// Items for other MSELs are discarded rather than put back: the queue is drained before each test,
    /// so one being there at all means an earlier test in this class left it, and taking it keeps the
    /// mess from spreading further.
    /// </remarks>
    private IntegrationInformation Enqueued(Guid mselId)
    {
        while (TryTake(TimeSpan.FromSeconds(5), out var taken))
        {
            if (taken.MselId == mselId)
            {
                return taken;
            }
        }

        throw new XunitException(
            $"Nothing was enqueued for MSEL {mselId}. The endpoint answered without handing the MSEL " +
            "to IIntegrationQueue, so no integration work would ever happen.");
    }

    private void AssertNothingEnqueued() => Assert.False(
        TryTake(TimeSpan.FromMilliseconds(150), out var taken),
        $"MSEL {taken?.MselId} was enqueued for integration work, and nothing should have been.");

    /// <summary>
    /// Takes one item, or gives up after <paramref name="patience"/>.
    /// </summary>
    /// <remarks>
    /// <c>IIntegrationQueue.Take</c> wraps a <c>BlockingCollection</c>, so it blocks until something
    /// arrives and the only way out of an empty queue is a cancelled token. The patience is therefore
    /// paid in full whenever the answer is "nothing" - which is why the negative assertion above uses a
    /// short one, and why the wait for an item a request has already made can afford a long one.
    /// </remarks>
    private bool TryTake(TimeSpan patience, out IntegrationInformation taken)
    {
        using var timeout = new CancellationTokenSource(patience);

        try
        {
            taken = Queue.Take(timeout.Token);

            return true;
        }
        catch (OperationCanceledException)
        {
            taken = null;

            return false;
        }
    }

    private async Task<ApiError> Error(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<ApiError>(JsonOptions, Ct);

    private async Task<T> Read<T>(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<T>(JsonOptions, Ct);
}
