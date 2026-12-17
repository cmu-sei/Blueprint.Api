// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;
using Blueprint.Api.Data;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Hubs;
using Blueprint.Api.Tests.Support;
using Crucible.Common.EntityEvents.Events;
using MediatR;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Blueprint.Api.Tests.Infrastructure.EventHandlers;

/// <summary>The 27 handler families under <c>Infrastructure/EventHandlers</c>: which groups each one
/// addresses, what it puts on the wire, and what it does when the row it broadcasts about is not
/// there.</summary>
public class EventHandlerTests(DatabaseFixture fixture) : DatabaseTestBase(fixture)
{
    private readonly HubRecorder<MainHub> _hub = new();

    // -------------------------------------------------------------------------------------------------
    // Who is told
    // -------------------------------------------------------------------------------------------------

    /// <remarks>
    /// The six families whose entity carries the MSEL id and that re-read nothing. This is the shape the
    /// whole set is a variation on: the MSEL's own group, plus the admin group, which gets everything.
    /// </remarks>
    [Fact]
    public async Task TheMselScopedFamilies_TellTheMselsGroupAndTheAdminGroup()
    {
        var mselId = Guid.NewGuid();

        await Created(TestData.Organization(mselId));
        await Created(TestData.Card(mselId));
        await Created(TestData.Move(mselId));
        await Created(TestData.ScenarioEvent(mselId));
        var playerApplication = TestData.PlayerApplication(mselId);
        await Created(playerApplication);
        await Created(TestData.UserMselRole(Guid.NewGuid(), mselId));

        AssertTold(MainHubMethods.OrganizationCreated, mselId.ToString(), MainHub.ADMIN_DATA_GROUP);
        AssertTold(MainHubMethods.CardCreated, mselId.ToString(), MainHub.ADMIN_DATA_GROUP);
        AssertTold(MainHubMethods.MoveCreated, mselId.ToString(), MainHub.ADMIN_DATA_GROUP);
        AssertTold(MainHubMethods.ScenarioEventCreated, mselId.ToString(), MainHub.ADMIN_DATA_GROUP);
        AssertTold(MainHubMethods.PlayerApplicationCreated, mselId.ToString(), MainHub.ADMIN_DATA_GROUP);
        AssertTold(MainHubMethods.UserMselRoleCreated, mselId.ToString(), MainHub.ADMIN_DATA_GROUP);
        Assert.Equal(playerApplication.Id, Assert.IsType<Blueprint.Api.ViewModels.PlayerApplication>(
            _hub.Of(MainHubMethods.PlayerApplicationCreated, mselId)[0].Payload).Id);
    }

    /// <remarks>
    /// The four families that re-read the row before broadcasting it, to pick up navigations the saving
    /// request did not load. They address the same two groups, chosen from the entity they were handed
    /// rather than from what the re-read found.
    /// </remarks>
    [Fact]
    public async Task TheFamiliesThatReReadTheRow_TellTheMselsGroupAndTheAdminGroup()
    {
        var msel = TestData.Msel();
        var citeAction = TestData.CiteAction(msel.Id);
        var citeDuty = TestData.CiteDuty(msel.Id);
        var dataField = TestData.DataField(msel.Id);
        await Seed(msel, citeAction, citeDuty, dataField);

        await Created(msel);
        await Created(citeAction);
        await Created(citeDuty);
        await Created(dataField);

        AssertTold(MainHubMethods.MselCreated, msel.Id.ToString(), MainHub.ADMIN_DATA_GROUP);
        AssertTold(MainHubMethods.CiteActionCreated, msel.Id.ToString(), MainHub.ADMIN_DATA_GROUP);
        AssertTold(MainHubMethods.CiteDutyCreated, msel.Id.ToString(), MainHub.ADMIN_DATA_GROUP);
        AssertTold(MainHubMethods.DataFieldCreated, msel.Id.ToString(), MainHub.ADMIN_DATA_GROUP);
        Assert.Equal(citeAction.Id, Assert.IsType<Blueprint.Api.ViewModels.CiteAction>(
            _hub.Of(MainHubMethods.CiteActionCreated, msel.Id)[0].Payload).Id);
        Assert.Equal(citeDuty.Id, Assert.IsType<Blueprint.Api.ViewModels.CiteDuty>(
            _hub.Of(MainHubMethods.CiteDutyCreated, msel.Id)[0].Payload).Id);
    }

    /// <summary>The three families whose entity has no MSEL id look the MSEL up and tell its group and the
    /// admin group.</summary>
    [Fact]
    public async Task TheFamiliesThatLookTheMselUp_TellTheGroupTheyFound()
    {
        var msel = TestData.Msel();
        var card = TestData.Card(msel.Id);
        var playerApplication = TestData.PlayerApplication(msel.Id);
        var scenarioEvent = TestData.ScenarioEvent(msel.Id);
        await Seed(msel, card, playerApplication, scenarioEvent);

        await Created(TestData.CardTeam(card.Id, Guid.NewGuid()));
        var playerApplicationTeam = TestData.PlayerApplicationTeam(playerApplication.Id, Guid.NewGuid());
        await Created(playerApplicationTeam);
        await Created(TestData.DataValue(Guid.NewGuid(), scenarioEvent.Id));

        AssertTold(MainHubMethods.CardTeamCreated, msel.Id.ToString(), MainHub.ADMIN_DATA_GROUP);
        AssertTold(
            MainHubMethods.PlayerApplicationTeamCreated, msel.Id.ToString(), MainHub.ADMIN_DATA_GROUP);
        AssertTold(MainHubMethods.DataValueCreated, msel.Id.ToString(), MainHub.ADMIN_DATA_GROUP);
        Assert.Equal(playerApplicationTeam.Id, Assert.IsType<Blueprint.Api.ViewModels.PlayerApplicationTeam>(
            _hub.Of(MainHubMethods.PlayerApplicationTeamCreated, msel.Id)[0].Payload).Id);
    }

    /// <remarks>
    /// A team is addressed by its own id as well, because <c>MainHub</c> puts nobody in a team group - so
    /// that name reaches no connection and the MSEL group is what carries the message.
    /// </remarks>
    [Fact]
    public async Task TheTeamFamilies_TellTheTeamTheMselAndTheAdminGroup()
    {
        var msel = TestData.Msel();
        var team = TestData.Team(msel.Id);
        var user = TestData.User();
        var teamUser = TestData.TeamUser(user.Id, team.Id);
        await Seed(msel, team, user, teamUser);

        await Created(team);
        await Created(teamUser);

        AssertTold(
            MainHubMethods.TeamCreated,
            team.Id.ToString(),
            msel.Id.ToString(),
            MainHub.ADMIN_DATA_GROUP);
        AssertTold(
            MainHubMethods.TeamUserCreated,
            team.Id.ToString(),
            user.Id.ToString(),
            MainHub.ADMIN_DATA_GROUP);
    }

    /// <summary>A unit is told to its own group, the admin group and every MSEL the unit is assigned
    /// to.</summary>
    [Fact]
    public async Task TheUnitFamilies_TellTheUnitTheAdminGroupAndEveryMselTheUnitIsOn()
    {
        var msel = TestData.Msel();
        var unit = TestData.Unit();
        var user = TestData.User();
        var unitUser = TestData.UnitUser(user.Id, unit.Id);
        await Seed(msel, unit, user, unitUser, TestData.MselUnit(unit.Id, msel.Id));

        await Created(unit);
        await Created(unitUser);

        AssertTold(
            MainHubMethods.UnitCreated,
            unit.Id.ToString(),
            MainHub.ADMIN_DATA_GROUP,
            msel.Id.ToString());
        AssertTold(
            MainHubMethods.UnitUserCreated,
            unit.Id.ToString(),
            user.Id.ToString(),
            MainHub.ADMIN_DATA_GROUP,
            msel.Id.ToString());
    }

    /// <summary>A catalog is told to the units it is shared with and the admin group.</summary>
    [Fact]
    public async Task TheCatalogFamily_TellsTheUnitsItIsSharedWithAndNeverTheCatalog()
    {
        var injectType = TestData.InjectType();
        var unit = TestData.Unit();
        var catalog = TestData.Catalog(injectType.Id);
        await Seed(injectType, unit, catalog, TestData.CatalogUnit(unit.Id, catalog.Id));

        await Created(catalog);

        AssertTold(MainHubMethods.CatalogCreated, unit.Id.ToString(), MainHub.ADMIN_DATA_GROUP);
        Assert.Equal(catalog.Id, Assert.IsType<Blueprint.Api.ViewModels.Catalog>(
            _hub.Of(MainHubMethods.CatalogCreated, unit.Id)[0].Payload).Id);
    }

    /// <summary>The inject families tell nobody but the admin group.</summary>
    [Fact]
    public async Task TheInjectFamilies_TellNobodyButTheAdminGroup()
    {
        var injectType = TestData.InjectType();

        await Created(injectType);
        await Created(TestData.Inject(injectType.Id));

        AssertTold(MainHubMethods.InjectTypeCreated, MainHub.ADMIN_DATA_GROUP);
        AssertTold(MainHubMethods.InjectCreated, MainHub.ADMIN_DATA_GROUP);
    }

    /// <summary>The user family tells the creators own group and not the user admin group.</summary>
    [Fact]
    public async Task TheUserFamily_TellsTheCreatorsOwnGroupAndNotTheUserAdminGroup()
    {
        var createdBy = Guid.NewGuid();

        await Created(TestData.User(createdBy));

        AssertTold(MainHubMethods.UserCreated, createdBy.ToString(), MainHub.ADMIN_DATA_GROUP);
        Assert.DoesNotContain(MainHub.USER_GROUP, _hub.Recipients(MainHubMethods.UserCreated));
    }

    /// <remarks>
    /// The three families that govern the whole installation rather than one exercise, and the only three
    /// with no base class: each addresses one of <c>MainHub</c>'s constants and not the admin data group.
    /// </remarks>
    [Fact]
    public async Task TheInstallationWideFamilies_TellTheirOwnAdminGroup()
    {
        var group = TestData.Group();
        var user = TestData.User();
        await Seed(group, user);

        await Created(TestData.SystemRole());
        await Created(group);
        await Created(TestData.GroupMembership(group.Id, user.Id));

        AssertTold(MainHubMethods.SystemRoleCreated, MainHub.ROLE_GROUP);
        AssertTold(MainHubMethods.GroupCreated, MainHub.GROUP_GROUP);
        AssertTold(MainHubMethods.GroupMembershipCreated, MainHub.GROUP_GROUP);
    }

    // -------------------------------------------------------------------------------------------------
    // What goes on the wire
    // -------------------------------------------------------------------------------------------------

    /// <remarks>
    /// Three arguments: the view model, the property names that changed, and nothing else. A create passes
    /// <c>null</c> for the second, which is how blueprint.ui tells a create from an update arriving on a
    /// group it has just joined.
    /// </remarks>
    [Fact]
    public async Task ACreate_NamesNoModifiedProperties_AndAnUpdateCamelCasesThem()
    {
        var organization = TestData.Organization(Guid.NewGuid());

        await Created(organization);
        await Updated(organization, "Name", "MselId");

        Assert.Null(_hub.Of(MainHubMethods.OrganizationCreated)[0].Arguments[1]);
        Assert.Equal(
            new[] { "name", "mselId" },
            (string[])_hub.Of(MainHubMethods.OrganizationUpdated)[0].Arguments[1]);
    }

    /// <remarks>
    /// A delete carries the id alone, there being nothing left to send - except in the two families below.
    /// </remarks>
    [Fact]
    public async Task ADelete_SendsTheIdAlone()
    {
        var organization = TestData.Organization(Guid.NewGuid());

        await Deleted(organization);

        var send = _hub.Of(MainHubMethods.OrganizationDeleted)[0];
        Assert.Equal(organization.Id, send.Payload);
        Assert.Single(send.Arguments);
    }

    /// <summary>
    /// The membership families send view models, as every other family does: a team user its ids, a unit user its ids and
    /// its user, never the entities, whose navigations reach whatever the saving request has loaded.
    /// </summary>
    [Fact]
    public async Task TheMembershipFamilies_SendViewModels()
    {
        var msel = TestData.Msel();
        var team = TestData.Team(msel.Id);
        var unit = TestData.Unit();
        var user = TestData.User();
        var teamUser = TestData.TeamUser(user.Id, team.Id);
        var unitUser = TestData.UnitUser(user.Id, unit.Id);
        await Seed(msel, team, unit, user, teamUser, unitUser);

        await Created(teamUser);
        await Created(unitUser);
        await Deleted(teamUser);
        await Deleted(unitUser);

        var created = Assert.IsType<Blueprint.Api.ViewModels.TeamUser>(_hub.Of(MainHubMethods.TeamUserCreated)[0].Payload);
        Assert.Equal((teamUser.Id, team.Id, user.Id), (created.Id, created.TeamId, created.UserId));
        var unitCreated = Assert.IsType<Blueprint.Api.ViewModels.UnitUser>(_hub.Of(MainHubMethods.UnitUserCreated)[0].Payload);
        Assert.Equal((unitUser.Id, unit.Id, user.Id, user.Name), (unitCreated.Id, unitCreated.UnitId, unitCreated.UserId, unitCreated.User.Name));
        Assert.IsType<Blueprint.Api.ViewModels.TeamUser>(_hub.Of(MainHubMethods.TeamUserDeleted)[0].Payload);
        var unitDeleted = Assert.IsType<Blueprint.Api.ViewModels.UnitUser>(_hub.Of(MainHubMethods.UnitUserDeleted)[0].Payload);
        Assert.Equal((unitUser.Id, unit.Id, user.Id), (unitDeleted.Id, unitDeleted.UnitId, unitDeleted.UserId));
    }

    /// <summary>The installation wide families name no modified properties even on an update.</summary>
    [Fact]
    public async Task TheInstallationWideFamilies_NameNoModifiedPropertiesEvenOnAnUpdate()
    {
        var systemRole = TestData.SystemRole();

        await Updated(systemRole, "Name");

        Assert.Single(_hub.Of(MainHubMethods.SystemRoleUpdated)[0].Arguments);
    }

    // -------------------------------------------------------------------------------------------------
    // When the row is not there
    // -------------------------------------------------------------------------------------------------

    /// <summary>A row with no MSEL is broadcast to a group named by the empty string.</summary>
    [Fact]
    public async Task ARowWithNoMsel_IsBroadcastToAGroupNamedByTheEmptyString()
    {
        var dataField = TestData.DataField();
        await Seed(dataField);

        await Created(TestData.Organization());
        await Created(TestData.Card(null));
        await Created(dataField);
        await Created(TestData.CardTeam(Guid.NewGuid(), Guid.NewGuid()));

        Assert.Contains(string.Empty, _hub.Recipients(MainHubMethods.OrganizationCreated, string.Empty));
        Assert.Contains(string.Empty, _hub.Recipients(MainHubMethods.CardCreated, string.Empty));
        Assert.Contains(string.Empty, _hub.Recipients(MainHubMethods.DataFieldCreated, string.Empty));
        Assert.Contains(string.Empty, _hub.Recipients(MainHubMethods.CardTeamCreated, string.Empty));
    }

    /// <summary>A Player application template has no MSEL, so it is told to the admin data group alone,
    /// and not to the empty-string group the other MSEL-less rows above reach.</summary>
    [Fact]
    public async Task APlayerApplicationTemplate_IsBroadcastToTheAdminDataGroupOnly()
    {
        await Created(TestData.PlayerApplicationTemplate());

        Assert.Equal(
            [MainHub.ADMIN_DATA_GROUP],
            _hub.Recipients(MainHubMethods.PlayerApplicationCreated, string.Empty, MainHub.ADMIN_DATA_GROUP));
    }

    /// <summary>A row whose parent is gone is broadcast to the all zero guids group.</summary>
    [Fact]
    public async Task ARowWhoseParentIsGone_IsBroadcastToTheAllZeroGuidsGroup()
    {
        await Created(TestData.DataValue(Guid.NewGuid(), Guid.NewGuid()));
        await Created(TestData.PlayerApplicationTeam(Guid.NewGuid(), Guid.NewGuid()));

        AssertTold(
            MainHubMethods.DataValueCreated, Guid.Empty.ToString(), MainHub.ADMIN_DATA_GROUP);
        AssertTold(
            MainHubMethods.PlayerApplicationTeamCreated,
            Guid.Empty.ToString(),
            MainHub.ADMIN_DATA_GROUP);
    }

    /// <summary>The families that re read the row throw when it is gone.</summary>
    [Fact]
    public async Task TheFamiliesThatReReadTheRow_ThrowWhenItIsGone()
    {
        var mselId = Guid.NewGuid();

        await Assert.ThrowsAsync<NullReferenceException>(
            () => Created(TestData.CiteAction(mselId)));
        await Assert.ThrowsAsync<NullReferenceException>(
            () => Created(TestData.CiteDuty(mselId)));
    }

    /// <summary>A unit user removed before its event is handled is broadcast to nobody, rather than failing the request.</summary>
    [Fact]
    public async Task AUnitUserThatIsGone_IsBroadcastToNobody()
    {
        var gone = TestData.UnitUser(Guid.NewGuid(), Guid.NewGuid());

        await Created(gone);

        Assert.Empty(_hub.Of(MainHubMethods.UnitUserCreated, gone.UnitId, gone.UserId));
    }

    /// <summary>
    /// A team user is broadcast whatever the saving request has loaded: its message is its own ids, never what its
    /// navigations reach, so a drafted MSEL's team, with its competency tree loaded, adds nothing to it.
    /// </summary>
    [Fact]
    public async Task ATeamUser_IsBroadcastWhateverTheRequestHasLoaded()
    {
        var msel = TestData.Msel();
        var team = TestData.Team(msel.Id);
        var user = TestData.User();
        var tracked = TestData.TeamUser(user.Id, team.Id);
        await Seed(msel, team, user, tracked);

        // A second member of the same team, written by somebody else's request.
        var stranger = TestData.User();
        var untracked = TestData.TeamUser(stranger.Id, team.Id);
        await SeedCold(stranger, untracked);

        await Created(tracked);
        await using (var cold = NewContext())
        {
            await Created(untracked, cold);
        }

        // both members are broadcast, the one whose team the request never loaded too, each as its view model
        var sends = _hub.Of(MainHubMethods.TeamUserCreated, team.Id, user.Id).Concat(_hub.Of(MainHubMethods.TeamUserCreated, team.Id, stranger.Id)).ToList();
        Assert.All(sends, send => Assert.IsType<Blueprint.Api.ViewModels.TeamUser>(send.Payload));
        Assert.Contains(sends, send => ((Blueprint.Api.ViewModels.TeamUser)send.Payload).UserId == user.Id);
        Assert.Contains(sends, send => ((Blueprint.Api.ViewModels.TeamUser)send.Payload).UserId == stranger.Id);
    }

    /// <summary>A MSEL gone by the time its event is handled is broadcast to nobody.</summary>
    [Fact]
    public async Task AMselThatIsGone_IsBroadcastToNobody()
    {
        var msel = TestData.Msel();

        await Created(msel);

        Assert.Empty(_hub.Sent(msel.Id));
    }

    /// <summary>A data field that is gone is broadcast as a null payload.</summary>
    [Fact]
    public async Task ADataFieldThatIsGone_IsBroadcastAsANullPayload()
    {
        var dataField = TestData.DataField(Guid.NewGuid());

        await Created(dataField);

        Assert.Equal(2, _hub.Of(MainHubMethods.DataFieldCreated, dataField.MselId).Count);
        Assert.Null(_hub.Of(MainHubMethods.DataFieldCreated, dataField.MselId)[0].Payload);
    }

    /// <summary>A MSEL is broadcast with the acting users roles alone.</summary>
    [Fact]
    public async Task AMselIsBroadcastWithTheActingUsersRolesAlone()
    {
        var actor = TestData.User();
        var participant = TestData.User();
        var msel = TestData.Msel(actor.Id);
        await SeedCold(
            actor,
            participant,
            msel,
            TestData.UserMselRole(actor.Id, msel.Id),
            TestData.UserMselRole(participant.Id, msel.Id));

        await using var cold = NewContext();
        await Created(msel, cold);

        var broadcast = Assert.IsType<ViewModels.Msel>(_hub.Of(MainHubMethods.MselCreated)[0].Payload);
        Assert.Equal(actor.Id, Assert.Single(broadcast.UserMselRoles).UserId);
    }

    // -------------------------------------------------------------------------------------------------
    // The set of handlers itself
    // -------------------------------------------------------------------------------------------------

    /// <remarks>
    /// Every family implements all three events. A handler added for one and not the others would be the
    /// easiest kind of gap to ship, and the hardest to see from a client: the entity would simply stop
    /// appearing or stop disappearing.
    /// </remarks>
    [Fact]
    public void EveryHandledEntity_HasAHandlerForAllThreeEvents()
    {
        var created = HandledEntities(typeof(EntityCreated<>));

        Assert.Equal(27, created.Count);
        Assert.Equal(created, HandledEntities(typeof(EntityUpdated<>)));
        Assert.Equal(created, HandledEntities(typeof(EntityDeleted<>)));
    }

    /// <summary>
    /// Forty of the sixty seven entities raise events no handler receives. The range's five (networks, hosts,
    /// their interfaces and links) are among them: the Networks tab reads them when it opens. So are the two of a
    /// MSEL's Player files, which the Player tab's Files section reads when it opens and after each change it makes.
    /// </summary>
    [Fact]
    public void FortyOfTheSixtySevenEntities_RaiseEventsNoHandlerReceives()
    {
        var tracked = typeof(BlueprintContext).GetProperties()
            .Where(x => x.PropertyType.IsGenericType
                && x.PropertyType.GetGenericTypeDefinition() == typeof(DbSet<>))
            .Select(x => x.PropertyType.GetGenericArguments()[0].Name)
            .ToList();

        var unhandled = tracked.Except(HandledEntities(typeof(EntityCreated<>)))
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(67, tracked.Count);
        Assert.Equal(
            new[]
            {
                "AiUsageEntity",
                "CatalogInjectEntity",
                "CatalogUnitEntity",
                "CompetencyEntity",
                "CompetencyFrameworkEntity",
                "CompetencyRelationshipEntity",
                "DataOptionEntity",
                "HostEntity",
                "HostInterfaceEntity",
                "HostLinkEntity",
                "InvitationEntity",
                "MselCasterExportDirectoryEntity",
                "MselCasterExportEntity",
                "MselCasterExportFileEntity",
                "MselCompetencyEntity",
                "MselImageEntity",
                "MselPageEntity",
                "MselRunEntity",
                "MselScoringCategoryEntity",
                "MselScoringModelEntity",
                "MselScoringOptionEntity",
                "MselTeamEntity",
                "MselTechniqueEntity",
                "MselUnitEntity",
                "NetworkEntity",
                "NetworkLinkEntity",
                "PermissionEntity",
                "PlayerFileEntity",
                "PlayerFileTeamEntity",
                "ProficiencyLevelEntity",
                "ProficiencyScaleEntity",
                "TeamCompetencyEntity",
                "TechniqueCountermeasureEntity",
                "TechniqueEntity",
                "TechniqueFrameworkEntity",
                "TechniqueReleaseEntity",
                "TechniqueTacticEntity",
                "UserPermissionEntity",
                "UserTeamRoleEntity",
                "XApiQueuedStatementEntity"
            },
            unhandled);
    }

    // -------------------------------------------------------------------------------------------------
    // Automation
    // -------------------------------------------------------------------------------------------------

    /// <summary>A task goes to the MSEL's group, as its scenario event does, and never carries its secrets.</summary>
    [Fact]
    public async Task AnAutomationTask_TellsTheMselsGroup_WithItsSecretsNamedButNotSent()
    {
        var mselId = Guid.NewGuid();
        var task = TestData.AutomationTask(mselId, Guid.NewGuid());
        task.SecretParameters = "{\"Password\":\"enc:v1:k:abc\"}";

        await Created(task);

        AssertTold(MainHubMethods.AutomationTaskCreated, mselId.ToString(), MainHub.ADMIN_DATA_GROUP);
        var sent = Assert.IsType<Blueprint.Api.ViewModels.AutomationTask>(_hub.Of(MainHubMethods.AutomationTaskCreated, mselId)[0].Payload);
        Assert.Equal(["Password"], sent.SecretParameterKeys);
        Assert.DoesNotContain(typeof(Blueprint.Api.ViewModels.AutomationTask).GetProperties(), p => p.Name == "SecretParameters");
    }

    /// <summary>
    /// A run and its results go to the MSEL's facilitation group, not its own group: a result can hold what a guest printed,
    /// and an Evaluator, a Viewer or a Move Editor of the MSEL does not see automation.
    /// </summary>
    [Fact]
    public async Task AnAutomationRunAndItsResults_TellTheFacilitationGroupOnly()
    {
        var msel = TestData.Msel();
        await Seed(msel);
        var run = new AutomationRunEntity { Id = Guid.NewGuid(), MselId = msel.Id, TaskName = "t", Status = AutomationStatus.Running, DueAt = DateTime.UtcNow };
        await Seed(run);
        var result = new AutomationResultEntity { Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, ActualOutput = new string('x', 5000) };

        await Created(run);
        await Updated(result, "Status", "ActualOutput");
        await Deleted(run);

        var facilitation = MainHub.FacilitationGroup(msel.Id);
        AssertTold(MainHubMethods.AutomationRunCreated, facilitation, MainHub.ADMIN_DATA_GROUP);
        AssertTold(MainHubMethods.AutomationResultUpdated, facilitation, MainHub.ADMIN_DATA_GROUP);
        AssertTold(MainHubMethods.AutomationRunDeleted, facilitation, MainHub.ADMIN_DATA_GROUP);
        Assert.Empty(_hub.ToGroup(msel.Id.ToString()));
        var sent = Assert.IsType<Blueprint.Api.ViewModels.AutomationResult>(_hub.Of(MainHubMethods.AutomationResultUpdated, facilitation)[0].Payload);
        Assert.Equal(4096, sent.ActualOutput.Length);
        Assert.True(sent.OutputTruncated);
    }

    /// <summary>
    /// The Tasks page's group is told, with the MSEL's id alone, when an exercise run of a task starts or changes status, a
    /// task changes, or the MSEL is paused or pulled; not for a test, a group start's record, a run's other changes, or
    /// a MSEL's other changes.
    /// </summary>
    [Fact]
    public async Task TheTasksPage_IsToldOnlyThatItsTasksChanged()
    {
        var msel = TestData.Msel();
        var scenarioEvent = TestData.ScenarioEvent(msel.Id);
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        await Seed(msel, scenarioEvent, task);
        AutomationRunEntity Run(AutomationRunKind kind, Guid? taskId) => new()
        {
            Id = Guid.NewGuid(), MselId = msel.Id, AutomationTaskId = taskId, Kind = kind, TaskName = "t",
            Status = AutomationStatus.Running, DueAt = DateTime.UtcNow,
        };
        var participants = MainHub.ParticipantGroup(msel.Id);
        int Told() => _hub.Of(MainHubMethods.ParticipantTasksChanged, participants).Count;

        await Created(Run(AutomationRunKind.Test, task.Id));
        await Created(Run(AutomationRunKind.Exercise, null));
        await Updated(Run(AutomationRunKind.Exercise, task.Id), "LeaseUntil");
        await Updated(msel, "Name");
        Assert.Equal(0, Told());

        await Created(Run(AutomationRunKind.Exercise, task.Id));
        await Updated(Run(AutomationRunKind.Exercise, task.Id), "Status");
        await Updated(task, "Name");
        await Updated(msel, "AutomationPaused");
        Assert.Equal(4, Told());
        Assert.All(_hub.Of(MainHubMethods.ParticipantTasksChanged, participants), x => Assert.Equal(msel.Id, x.Payload));
    }

    /// <summary>
    /// The Exercise View page's group is told, with the MSEL's id alone, when an event, a value, a column, a move, a card
    /// or the MSEL changes; a value finds its MSEL through its event, and a value whose event is gone tells nobody.
    /// </summary>
    [Fact]
    public async Task TheExerciseViewPage_IsToldOnlyThatWhatItShowsChanged()
    {
        var msel = TestData.Msel();
        var scenarioEvent = TestData.ScenarioEvent(msel.Id);
        var dataField = TestData.DataField(msel.Id);
        await Seed(msel, scenarioEvent, dataField);
        var view = MainHub.ExerciseViewGroup(msel.Id);
        int Told() => _hub.Of(MainHubMethods.ExerciseViewChanged, view).Count;

        await Updated(scenarioEvent, "Description");
        await Created(TestData.DataValue(dataField.Id, scenarioEvent.Id));
        await Updated(dataField, "Name");
        await Deleted(TestData.Move(msel.Id));
        await Created(TestData.Card(msel.Id));
        await Updated(msel, "CurrentMoveNumber");
        Assert.Equal(6, Told());
        Assert.All(_hub.Of(MainHubMethods.ExerciseViewChanged, view), x => Assert.Equal(msel.Id, x.Payload));

        await Deleted(TestData.DataValue(dataField.Id, Guid.NewGuid()));
        Assert.Equal(6, Told());
    }

    /// <summary>A result whose run is not there is told to nobody.</summary>
    [Fact]
    public async Task AnAutomationResultOfARunThatIsNotThere_TellsNobody()
    {
        await Created(new AutomationResultEntity { Id = Guid.NewGuid(), RunId = Guid.NewGuid(), Iteration = 1 });

        Assert.Empty(_hub.Of(MainHubMethods.AutomationResultCreated, MainHub.ADMIN_DATA_GROUP));
    }

    /// <summary>Three broadcast method names are declared for an entity no handler serves.</summary>
    [Fact]
    public void ThreeBroadcastMethodNames_AreDeclaredForAnEntityNoHandlerServes()
    {
        var handled = HandledEntities(typeof(EntityCreated<>));

        Assert.DoesNotContain("MselTeamEntity", handled);
        Assert.Equal("MselTeamCreated", MainHubMethods.MselTeamCreated);
        Assert.Equal("MselTeamUpdated", MainHubMethods.MselTeamUpdated);
        Assert.Equal("MselTeamDeleted", MainHubMethods.MselTeamDeleted);
    }

    // -------------------------------------------------------------------------------------------------
    // Driving a handler
    // -------------------------------------------------------------------------------------------------

    private Task Created(object entity, BlueprintContext db = null) =>
        Publish(typeof(EntityCreated<>), entity, null, db);

    private Task Updated(object entity, params string[] modifiedProperties) =>
        Publish(typeof(EntityUpdated<>), entity, modifiedProperties, null);

    private Task Deleted(object entity) => Publish(typeof(EntityDeleted<>), entity, null, null);

    /// <summary>
    /// Constructs the one handler registered for this entity and event and invokes it.
    /// </summary>
    /// <remarks>
    /// Reflection rather than a generic method, because a handler's entity type is what varies from case to
    /// case and a type parameter would have to be spelt at every call site. The notification types are
    /// concrete classes with primary constructors, so <see cref="Activator"/> can build them.
    /// </remarks>
    private async Task Publish(
        Type openNotificationType, object entity, string[] modifiedProperties, BlueprintContext db)
    {
        var notificationType = openNotificationType.MakeGenericType(entity.GetType());
        var notification = openNotificationType == typeof(EntityUpdated<>)
            ? Activator.CreateInstance(notificationType, entity, modifiedProperties)
            : Activator.CreateInstance(notificationType, entity);
        var handlerInterface = typeof(INotificationHandler<>).MakeGenericType(notificationType);

        // every handler of the notification, as MediatR publishes it
        foreach (var handlerType in HandlersFor(handlerInterface))
        {
            var handler = Construct(handlerType, db ?? Db);
            Task handling;
            try
            {
                handling = (Task)handlerInterface.GetMethod("Handle")
                    .Invoke(handler, [notification, Ct]);
            }
            catch (TargetInvocationException ex)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();

                throw;
            }

            await handling;
        }
    }

    /// <remarks>
    /// Every handler of the notification, as MediatR publishes it, but the claims cache handlers
    /// (<c>AuthCacheHandler.cs</c>), which answer some of the same notifications and are tested in
    /// <c>ClaimsCacheInvalidationTests</c>.
    /// </remarks>
    private static List<Type> HandlersFor(Type handlerInterface) =>
        typeof(Startup).Assembly.GetTypes()
            .Where(x => !x.IsAbstract && handlerInterface.IsAssignableFrom(x) && !x.Name.EndsWith("AuthCacheHandler"))
            .OrderBy(x => x.FullName, StringComparer.Ordinal)
            .ToList();

    /// <remarks>
    /// The service argument is <c>null</c> deliberately: every handler in the set injects one and not one
    /// of them reads it, so a handler that starts to fails here with a
    /// <see cref="NullReferenceException"/> naming the member it reached for.
    /// </remarks>
    private object Construct(Type handlerType, BlueprintContext db)
    {
        var constructor = handlerType.GetConstructors().Single();
        var arguments = constructor.GetParameters()
            .Select(x =>
                x.ParameterType == typeof(BlueprintContext) ? db :
                x.ParameterType == typeof(IHubContext<MainHub>) ? _hub :
                (object)null)
            .ToArray();

        return constructor.Invoke(arguments);
    }

    /// <summary>The entity type names handled for one of the three events, sorted.</summary>
    private static List<string> HandledEntities(Type openNotificationType) =>
        typeof(Startup).Assembly.GetTypes()
            .SelectMany(x => x.GetInterfaces())
            .Where(x => x.IsGenericType
                && x.GetGenericTypeDefinition() == typeof(INotificationHandler<>))
            .Select(x => x.GetGenericArguments()[0])
            .Where(x => x.IsGenericType && x.GetGenericTypeDefinition() == openNotificationType)
            .Select(x => x.GetGenericArguments()[0].Name)
            .Distinct()
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

    /// <summary>Seeds through a context of its own, so <see cref="Db"/> is not tracking the rows.</summary>
    /// <remarks>
    /// Which matters to the two handlers that depend on what the saving request happened to load: the MSEL
    /// re-read's role filter, and <c>TeamUserHandler</c>'s dereferences off a team it never included.
    /// </remarks>
    private async Task SeedCold(params object[] entities)
    {
        await using var context = NewContext();
        context.AddRange(entities);
        await context.SaveChangesAsync(Ct);
    }

    /// <summary>Asserts the exact set of groups addressed under one method name.</summary>
    private void AssertTold(string method, params string[] groups)
    {
        var expected = groups.OrderBy(x => x, StringComparer.Ordinal).ToList();
        var actual = _hub.Recipients(method, groups).OrderBy(x => x, StringComparer.Ordinal).ToList();

        Assert.Equal(expected, actual);
    }
}
