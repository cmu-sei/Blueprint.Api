// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Services;
using Blueprint.Api.Tests.Support;
using Xunit;

namespace Blueprint.Api.Tests.Controllers;

/// <summary>
/// The 401 and 403 half of the endpoint programme, for every route the per-service files leave to it.
/// One row per route: the method, the route template, and the system permission that lifts the refusal.
/// </summary>
/// <remarks>
/// Three theories over one table, which is what makes the table worth having: a route is asserted to
/// refuse an anonymous caller, to refuse a caller holding every system permission but the one named in
/// its row, and to stop refusing the caller holding that permission. The third is what keeps the second
/// honest - a guard that refuses everybody passes the first two and fails the third.
/// <para />
/// Each case seeds the same small graph, all of it created by somebody else, and substitutes its ids into
/// the route and the body: <c>{msel}</c>, <c>{team}</c>, <c>{invitation}</c>, <c>{group}</c>,
/// <c>{membership}</c>, <c>{user}</c>, <c>{injectType}</c>, <c>{catalog}</c>, <c>{inject}</c>,
/// <c>{spareInject}</c>, <c>{cataloginject}</c>, <c>{unit}</c>, <c>{spareUnit}</c>, <c>{catalogunit}</c>,
/// <c>{citeaction}</c>, <c>{citeduty}</c>, <c>{playerapplication}</c>,
/// <c>{sparePlayerApplication}</c>, <c>{playerapplicationteam}</c>, <c>{mselpage}</c>,
/// <c>{competency}</c>, <c>{spareCompetency}</c>, <c>{mselcompetency}</c>, <c>{teamcompetency}</c>,
/// <c>{proficiencyscale}</c>, <c>{proficiencylevel}</c>, <c>{techniquerelease}</c>, <c>{technique}</c>,
/// <c>{spareTechnique}</c>, <c>{mseltechnique}</c>, <c>{run}</c>, <c>{scenarioevent}</c>,
/// <c>{automationtask}</c>, <c>{automationrun}</c>, and <c>{unique}</c> for a name that has to clear
/// a unique index.
/// So a row exercises the real object rather than an id nothing matches, and the 403 it asserts is the
/// permission check answering rather than a 404 arriving first. The spares exist so a row that creates a
/// join row does not collide with the one already seeded.
/// <para />
/// Rows are strings so xUnit can serialize them and name the cases readably. A body of <c>"@file"</c> is
/// the sentinel for a multipart upload: the route takes a <c>[FromForm] FileForm</c> whose
/// <c>ToUpload</c> is <c>[Required]</c>, and <c>ValidateModelStateFilter</c> answers 400 before the
/// action's authorization check, so a JSON body would assert nothing. Add a row per route as each
/// remaining service is covered; do not add per-service 401/403 tests.
/// <para />
/// Three routes are deliberately absent because each resolves no permission at all and so cannot
/// satisfy <see cref="EveryRoute_is_forbidden_for_a_caller_holding_every_permission_but_the_named_one"/>: <c>GET lmt/resource/{mselId}</c>
/// (any signed-in caller, for an approved template - see <see cref="LmtEndpointTests"/>),
/// <c>GET my-catalogs</c> and <c>GET proficiencyScales/{id}</c>. Each is covered by the happy-path test
/// in its own file, which is where the absence of a check is recorded, and the LMT route and
/// <c>GET proficiencyScales/{id}</c> also hold a row in <see cref="RoutesWithoutAPermission"/> so their
/// refusal of an anonymous caller is still asserted.
/// <para />
/// Routes that more than one permission opens cannot hold a row either, since a row lifts its refusal with
/// exactly one: <c>GET users</c> and <c>GET units</c> are tested in their own files, and the six template
/// libraries (<c>cards</c>, <c>citeActions</c>, <c>citeDuties</c>, <c>playerApplications</c>,
/// <c>organizations</c> and <c>dataFields</c>) in <see cref="TemplateLibraryAuthorizationTests"/>.
/// <para />
/// A seventh is absent for a different reason: <c>POST playerApplications/push</c> does resolve
/// <c>EditMsels</c>, but it is covered end to end by <see cref="PlayerServiceTests"/>, including its
/// refusals, and a row here would both duplicate that and push an application as a side effect of an
/// authorization assertion.
/// </remarks>
public class RouteAuthorizationTests(DatabaseFixture fixture, BlueprintAppFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<BlueprintAppFactory>
{
    /// <summary>
    /// method, route, the permission that lifts the refusal, and the request body (null for none).
    /// </summary>
    public static TheoryData<string, string, string, string> Routes => new()
    {
        // GroupService / GroupController - reads want ViewGroups, writes ManageGroups.
        { "GET", "api/groups", "ViewGroups", null },
        { "GET", "api/groups/{group}", "ViewGroups", null },
        { "GET", "api/groups/{group}/memberships", "ViewGroups", null },
        { "GET", "api/groups/memberships/{membership}", "ViewGroups", null },
        { "POST", "api/groups", "ManageGroups", """{"name":"{unique}"}""" },
        { "PUT", "api/groups/{group}", "ManageGroups", """{"id":"{group}","name":"{unique}"}""" },
        { "DELETE", "api/groups/{group}", "ManageGroups", null },
        { "POST", "api/groups/{group}/memberships", "ManageGroups", """{"userId":"{user}"}""" },
        { "DELETE", "api/groups/memberships/{membership}", "ManageGroups", null },

        // InvitationService / InvitationController - reads want ViewMsels, writes EditMsels, and each
        // falls back to a role on the MSEL, which the caller in these cases does not have.
        { "GET", "api/msels/{msel}/invitations", "ViewMsels", null },
        { "GET", "api/invitations/{invitation}", "ViewMsels", null },
        { "POST", "api/invitations", "EditMsels", """{"mselId":"{msel}","teamId":"{team}","maxUsersAllowed":10}""" },
        {
            "PUT", "api/invitations/{invitation}", "EditMsels",
            """{"id":"{invitation}","mselId":"{msel}","teamId":"{team}","maxUsersAllowed":10}"""
        },
        { "DELETE", "api/invitations/{invitation}", "EditMsels", null },

        // CatalogService / CatalogController - reads want ViewCatalogs, writes ManageCatalogs, and the
        // one route scoped to another user wants ManageUsers. GET my-catalogs is absent, see above.
        { "GET", "api/catalogs", "ViewCatalogs", null },
        { "GET", "api/catalogs/{catalog}", "ViewCatalogs", null },
        { "GET", "api/users/{user}/catalogs", "ManageUsers", null },
        { "POST", "api/catalogs", "ManageCatalogs", """{"name":"{unique}","injectTypeId":"{injectType}"}""" },
        { "POST", "api/catalogs/{catalog}/copy", "ManageCatalogs", null },
        {
            "PUT", "api/catalogs/{catalog}", "ManageCatalogs",
            """{"id":"{catalog}","name":"{unique}","injectTypeId":"{injectType}"}"""
        },
        { "DELETE", "api/catalogs/{catalog}", "ManageCatalogs", null },
        { "GET", "api/catalogs/{catalog}/json", "ManageCatalogs", null },
        { "POST", "api/catalogs/json", "ManageCatalogs", "@file" },

        // CatalogInjectService / CatalogInjectController - reads want ViewCatalogs or a unit the catalog
        // is assigned to, writes ManageCatalogs.
        { "GET", "api/catalogs/{catalog}/cataloginjects", "ViewCatalogs", null },
        { "GET", "api/cataloginjects/{cataloginject}", "ViewCatalogs", null },
        {
            "POST", "api/cataloginjects", "ManageCatalogs",
            """{"catalogId":"{catalog}","injectId":"{spareInject}"}"""
        },
        {
            "POST", "api/cataloginjects/multiple", "ManageCatalogs",
            """[{"catalogId":"{catalog}","injectId":"{spareInject}"}]"""
        },
        { "DELETE", "api/cataloginjects/{cataloginject}", "ManageCatalogs", null },
        { "DELETE", "api/catalogs/{catalog}/injects/{inject}", "ManageCatalogs", null },

        // CatalogUnitService / CatalogUnitController - every route wants ManageCatalogs, except the single
        // read, which the service also grants to a member of the unit.
        { "GET", "api/catalogs/{catalog}/catalogunits", "ManageCatalogs", null },
        { "GET", "api/catalogunits/{catalogunit}", "ManageCatalogs", null },
        {
            "POST", "api/catalogunits", "ManageCatalogs",
            """{"catalogId":"{catalog}","unitId":"{spareUnit}"}"""
        },
        {
            "PUT", "api/catalogunits/{catalogunit}", "ManageCatalogs",
            """{"id":"{catalogunit}","catalogId":"{catalog}","unitId":"{spareUnit}"}"""
        },
        { "DELETE", "api/catalogunits/{catalogunit}", "ManageCatalogs", null },
        { "DELETE", "api/catalogs/{catalog}/units/{unit}", "ManageCatalogs", null },

        // CiteActionService / CiteActionController - reads want ViewMsels, writes EditMsels because every
        // body here names a MSEL, and the two file routes ManageCiteActions. templates is absent, above.
        { "GET", "api/msels/{msel}/citeActions", "ViewMsels", null },
        { "GET", "api/citeActions/{citeaction}", "ViewMsels", null },
        { "POST", "api/citeActions", "EditMsels", """{"mselId":"{msel}","teamId":"{team}"}""" },
        {
            "PUT", "api/citeActions/{citeaction}", "EditMsels",
            """{"id":"{citeaction}","mselId":"{msel}","teamId":"{team}"}"""
        },
        { "DELETE", "api/citeActions/{citeaction}", "EditMsels", null },
        { "POST", "api/citeActions/json", "ManageCiteActions", "@file" },
        { "POST", "api/citeActions/json/download", "ManageCiteActions", "[]" },

        // CiteDutyService / CiteDutyController - the twin of the above, permission for permission.
        { "GET", "api/msels/{msel}/citeDuties", "ViewMsels", null },
        { "GET", "api/citeDuties/{citeduty}", "ViewMsels", null },
        { "POST", "api/citeDuties", "EditMsels", """{"mselId":"{msel}","teamId":"{team}"}""" },
        {
            "PUT", "api/citeDuties/{citeduty}", "EditMsels",
            """{"id":"{citeduty}","mselId":"{msel}","teamId":"{team}"}"""
        },
        { "DELETE", "api/citeDuties/{citeduty}", "EditMsels", null },
        { "POST", "api/citeDuties/json", "ManageCiteDuties", "@file" },
        { "POST", "api/citeDuties/json/download", "ManageCiteDuties", "[]" },

        // PlayerApplicationService / PlayerApplicationController - reads want ViewMsels, writes EditMsels
        // because every body here names a MSEL, and the two file routes ManagePlayerApplications.
        // POST playerApplications/push and GET playerApplications/templates are absent, see above.
        { "GET", "api/msels/{msel}/playerApplications", "ViewMsels", null },
        { "GET", "api/playerApplications/{playerapplication}", "ViewMsels", null },
        {
            "POST", "api/playerApplications", "EditMsels",
            """{"mselId":"{msel}","name":"{unique}","url":"http://application.example/"}"""
        },
        {
            "PUT", "api/playerApplications/{playerapplication}", "EditMsels",
            """{"id":"{playerapplication}","mselId":"{msel}","name":"{unique}","url":"http://application.example/"}"""
        },
        { "DELETE", "api/playerApplications/{playerapplication}", "EditMsels", null },
        { "POST", "api/playerApplications/json", "ManagePlayerApplications", "@file" },
        { "POST", "api/playerApplications/json/download", "ManagePlayerApplications", "[]" },

        // PlayerApplicationTeamService / PlayerApplicationTeamController - reads want ViewMsels, writes
        // EditMsels, every one of them a hard guard in the controller: the service checks nothing.
        { "GET", "api/teamplayerApplications", "ViewMsels", null },
        { "GET", "api/msels/{msel}/teamplayerApplications", "ViewMsels", null },
        {
            "GET", "api/playerApplications/{playerapplication}/teamplayerApplications", "ViewMsels", null
        },
        { "GET", "api/teamplayerApplications/{playerapplicationteam}", "ViewMsels", null },
        {
            "POST", "api/teamplayerApplications", "EditMsels",
            """{"playerApplicationId":"{sparePlayerApplication}","teamId":"{team}","displayOrder":1}"""
        },
        {
            "PUT", "api/teamplayerApplications/{playerapplicationteam}", "EditMsels",
            """{"id":"{playerapplicationteam}","playerApplicationId":"{playerapplication}","teamId":"{team}","displayOrder":1}"""
        },
        // the update's former route, still served for clients generated before it moved
        {
            "PUT", "api/playerApplicationteams/{playerapplicationteam}", "EditMsels",
            """{"id":"{playerapplicationteam}","playerApplicationId":"{playerapplication}","teamId":"{team}","displayOrder":1}"""
        },
        { "DELETE", "api/teamplayerApplications/{playerapplicationteam}", "EditMsels", null },
        {
            "DELETE", "api/teams/{team}/playerApplications/{playerapplication}", "EditMsels", null
        },

        // MselPageService / MselPageController - reads resolve ViewMsels and CreateMsels, writes EditMsels.
        // No body here sets allCanView: that branch ignores every system permission, so a row that set it
        // would be a 403 after the write (see MselPageEndpointTests).
        { "GET", "api/msels/{msel}/mselpages", "ViewMsels", null },
        { "GET", "api/mselpages/{mselpage}", "ViewMsels", null },
        {
            "POST", "api/mselpages", "EditMsels",
            """{"mselId":"{msel}","name":"{unique}","content":"<p>seeded</p>"}"""
        },
        {
            "PUT", "api/mselpages/{mselpage}", "EditMsels",
            """{"id":"{mselpage}","mselId":"{msel}","name":"{unique}","content":"<p>seeded</p>"}"""
        },
        { "DELETE", "api/mselpages/{mselpage}", "EditMsels", null },

        // MselRunService / MselRunController - reads want ViewMsels, or an Assessor View role on the MSEL.
        { "GET", "api/msels/{msel}/runs", "ViewMsels", null },
        { "GET", "api/runs/{run}", "ViewMsels", null },

        // MselCompetencyService / MselCompetencyController - reads want ViewMsels, writes ManageMsels.
        { "GET", "api/msels/{msel}/mselcompetencies", "ViewMsels", null },
        { "GET", "api/mselcompetencies/{mselcompetency}", "ViewMsels", null },
        {
            "POST", "api/mselcompetencies", "ManageMsels",
            """{"mselId":"{msel}","competencyId":"{spareCompetency}"}"""
        },
        { "DELETE", "api/mselcompetencies/{mselcompetency}", "ManageMsels", null },
        { "DELETE", "api/msels/{msel}/competencies/{competency}", "ManageMsels", null },

        // MselTechniqueService / MselTechniqueController - the technique twin of the above.
        { "GET", "api/msels/{msel}/mseltechniques", "ViewMsels", null },
        { "GET", "api/mseltechniques/{mseltechnique}", "ViewMsels", null },
        { "GET", "api/msels/{msel}/techniques/countermeasures", "ViewMsels", null },
        {
            "POST", "api/mseltechniques", "ManageMsels",
            """{"mselId":"{msel}","techniqueId":"{spareTechnique}"}"""
        },
        { "DELETE", "api/mseltechniques/{mseltechnique}", "ManageMsels", null },
        { "DELETE", "api/msels/{msel}/techniques/{technique}", "ManageMsels", null },
        { "POST", "api/msels/{msel}/techniques/upgrade/{techniquerelease}", "ManageMsels", null },

        // TechniqueReleaseService / TechniqueReleaseController - writes want ManageCompetencyFrameworks; the reads
        // are open to any signed-in user and so have no row (see TechniqueEndpointTests).
        { "POST", "api/techniquereleases/import", "ManageCompetencyFrameworks", "@file" },
        {
            "PUT", "api/techniquereleases/{techniquerelease}", "ManageCompetencyFrameworks",
            """{"techniqueFrameworkId":"{techniqueframework}","source":"{unique}","sourceUrl":null,"notice":null,"termsUrl":null}"""
        },
        { "POST", "api/techniquereleases/{techniquerelease}/countermeasures", "ManageCompetencyFrameworks", "@file" },
        { "DELETE", "api/techniquereleases/{techniquerelease}", "ManageCompetencyFrameworks", null },

        // TechniqueFrameworkService / TechniqueFrameworkController - the definitions releases are read with; the
        // same split as the releases.
        {
            "POST", "api/techniqueframeworks", "ManageCompetencyFrameworks",
            """{"name":"{unique}","domain":"{unique}","format":"StixBundle","settings":{"match":{"stixDomain":"{unique}"}}}"""
        },
        {
            "PUT", "api/techniqueframeworks/{techniqueframework}", "ManageCompetencyFrameworks",
            """{"name":"{unique}","domain":"{techniqueframeworkdomain}","format":"StixBundle","settings":{"match":{"stixDomain":"{unique}"}}}"""
        },
        { "DELETE", "api/techniqueframeworks/{techniqueframework}", "ManageCompetencyFrameworks", null },

        // TeamCompetencyService / TeamCompetencyController - the twin of the above, one level down.
        { "GET", "api/teams/{team}/teamcompetencies", "ViewMsels", null },
        { "GET", "api/msels/{msel}/teamcompetencies", "ViewMsels", null },
        { "GET", "api/teamcompetencies/{teamcompetency}", "ViewMsels", null },
        {
            "POST", "api/teamcompetencies", "ManageMsels",
            """{"teamId":"{team}","competencyId":"{spareCompetency}"}"""
        },
        { "DELETE", "api/teamcompetencies/{teamcompetency}", "ManageMsels", null },
        { "DELETE", "api/teams/{team}/competencies/{competency}", "ManageMsels", null },

        // CiteSubmissionService / CiteController - a team's CITE answers, read like the xAPI evidence
        // beside them: ViewMsels, or a MSEL role the caller in these cases does not have. The seeded MSEL is
        // not pushed to CITE, so the lifted case answers without reaching CITE.
        { "GET", "api/msels/{msel}/citeSubmissions?teamId={team}&moveNumber=0", "ViewMsels", null },

        // ProficiencyLevelService / ProficiencyLevelController - reads want ViewCompetencyFrameworks,
        // writes ManageCompetencyFrameworks, and the controller's five throws are the whole guard.
        {
            "GET", "api/proficiencyScales/{proficiencyscale}/proficiencyLevels",
            "ViewCompetencyFrameworks", null
        },
        { "GET", "api/proficiencyLevels/{proficiencylevel}", "ViewCompetencyFrameworks", null },
        {
            "POST", "api/proficiencyLevels", "ManageCompetencyFrameworks",
            """{"proficiencyScaleId":"{proficiencyscale}","name":"{unique}","value":1,"displayOrder":1}"""
        },
        {
            "PUT", "api/proficiencyLevels/{proficiencylevel}", "ManageCompetencyFrameworks",
            """{"id":"{proficiencylevel}","proficiencyScaleId":"{proficiencyscale}","name":"{unique}","value":1,"displayOrder":1}"""
        },
        { "DELETE", "api/proficiencyLevels/{proficiencylevel}", "ManageCompetencyFrameworks", null },

        // ProficiencyScaleService / ProficiencyScaleController - the list wants ViewCompetencyFrameworks and
        // every write ManageCompetencyFrameworks, as does the download though it writes nothing. A single
        // scale is readable by anyone signed in, like a single framework, so its read is not here but in
        // RoutesWithoutAPermission (see ProficiencyScaleEndpointTests).
        { "GET", "api/proficiencyScales", "ViewCompetencyFrameworks", null },
        { "POST", "api/proficiencyScales", "ManageCompetencyFrameworks", """{"name":"{unique}"}""" },
        {
            "PUT", "api/proficiencyScales/{proficiencyscale}", "ManageCompetencyFrameworks",
            """{"id":"{proficiencyscale}","name":"{unique}"}"""
        },
        { "DELETE", "api/proficiencyScales/{proficiencyscale}", "ManageCompetencyFrameworks", null },
        { "POST", "api/proficiencyScales/json", "ManageCompetencyFrameworks", "@file" },
        { "POST", "api/proficiencyScales/json/download", "ManageCompetencyFrameworks", "[]" },

        // MselController - the JSON import report wants CreateMsels, like the upload it reports on; the
        // controller's other routes are covered in MselEndpointTests and MselServiceJsonTests.
        { "POST", "api/msels/json/import", "CreateMsels", "@file" },

        // MselImageService / MselImageController - the read wants ViewMsels, the writes EditMsels; each
        // falls back to a role on the MSEL. The seeded MSEL has no image, so the read lifts to a 404 and
        // the upload, which is not an image, to a 400.
        { "GET", "api/msels/{msel}/image", "ViewMsels", null },
        { "PUT", "api/msels/{msel}/image", "EditMsels", "@file" },
        { "DELETE", "api/msels/{msel}/image", "EditMsels", null },

        // MselScoringModelService / MselScoringModelController - the read wants ViewMsels, the writes EditMsels;
        // each falls back to a role on the MSEL. The seeded MSEL has no moves, no scoring model of its own and no
        // model CITE answers and links none, so the reads lift to a 204, the delete to a 404 and the others, the link
        // cleared, to a 200. Copying a CITE model is absent: CITE answering no model is itself a 403, so its gate is in
        // MselScoringModelEndpointTests, with linking one.
        { "GET", "api/msels/{msel}/scoringmodel", "ViewMsels", null },
        { "GET", "api/msels/{msel}/scoringmodel/linked", "ViewMsels", null },
        { "PUT", "api/msels/{msel}/scoringmodel", "EditMsels", """{"description":"{unique}"}""" },
        { "POST", "api/msels/{msel}/scoringmodel/presets/Nciss", "EditMsels", null },
        { "PUT", "api/msels/{msel}/scoringmodel/link", "EditMsels", "{}" },
        { "DELETE", "api/msels/{msel}/scoringmodel", "EditMsels", null },

        // AutomationService / AutomationController - reads want ViewMsels, the rest EditMsels; each falls back to a
        // role on the MSEL. The seeded MSEL is not deployed, so running a task, rerunning a run and starting a move
        // lift to a 409. POST msels/{msel}/automationTasks/vmPreview is absent: it also needs a Player view the caller
        // can see, a data-row gate no system permission lifts; AutomationEndpointTests covers it.
        { "GET", "api/msels/{msel}/automationTasks", "ViewMsels", null },
        { "GET", "api/scenarioEvents/{scenarioevent}/automationTasks", "ViewMsels", null },
        {
            "POST", "api/automationTasks/test", "EditMsels",
            """{"scenarioEventId":"{scenarioevent}","task":{"name":"{unique}","action":"http_get","actionParameters":{"Url":"http://localhost:4720/"}}}"""
        },
        { "POST", "api/automationTasks/{automationtask}/run", "EditMsels", "{}" },
        { "GET", "api/msels/{msel}/automationRuns", "ViewMsels", null },
        { "GET", "api/automationRuns/{automationrun}", "ViewMsels", null },
        { "POST", "api/automationRuns/{automationrun}/cancel", "EditMsels", null },
        { "POST", "api/automationRuns/{automationrun}/rerun", "EditMsels", "{}" },

        // MselExecutionService / MselExecutionController - the read wants ViewMsels, the rest EditMsels.
        // the Tasks page: read with ViewMsels, run with EditMsels (the graph's MSEL is not deployed, so a run is a 409)
        { "GET", "api/msels/{msel}/participantTasks", "ViewMsels", null },
        { "POST", "api/msels/{msel}/participantTasks/{automationtask}/run", "EditMsels", null },
        { "GET", "api/msels/{msel}/execution", "ViewMsels", null },
        { "POST", "api/msels/{msel}/execution/moves/0/start", "EditMsels", "{}" },
        { "POST", "api/msels/{msel}/execution/moves/0/groups/0/start", "EditMsels", "{}" },
        { "PUT", "api/msels/{msel}/execution/paused", "EditMsels", """{"paused":true}""" },

        // CasterExportService / MselCasterExportController - the reads want ViewMsels, the writes EditMsels; each
        // falls back to a role on the MSEL. The seeded MSEL links no Caster directory and carries no copy of one, so
        // the copy's read and the linked directory's lift to a 204, the team variables to an empty 200, the copy from
        // Caster to a 409 and the import and the delete to a 404.
        { "GET", "api/msels/{msel}/caster/export", "ViewMsels", null },
        { "GET", "api/msels/{msel}/caster/directory", "ViewMsels", null },
        { "GET", "api/msels/{msel}/caster/team-variables", "ViewMsels", null },
        { "POST", "api/msels/{msel}/caster/export", "EditMsels", null },
        { "POST", "api/msels/{msel}/caster/export/import", "EditMsels", null },
        { "DELETE", "api/msels/{msel}/caster/export", "EditMsels", null },

        // PlayerViewTemplateService / MselPlayerViewController - the read wants ViewMsels, the store EditMsels; each
        // falls back to a role on the MSEL. The seeded MSEL links no view template and stores no view, so the read lifts
        // to a 204, the store to a 409 and the delete of the stored view to a 200 that deletes nothing.
        { "GET", "api/msels/{msel}/player/template", "ViewMsels", null },
        { "POST", "api/msels/{msel}/player/store", "EditMsels", null },
        { "DELETE", "api/msels/{msel}/player/store", "EditMsels", null },

        // PlayerFileService / PlayerFileController - the read wants ViewMsels, the upload EditMsels; each falls back
        // to a role on the MSEL. The upload names no team, so it lifts to a 400. The routes of one file are in
        // PlayerFileEndpointTests, since the graph seeds no file.
        { "GET", "api/msels/{msel}/playerfiles", "ViewMsels", null },
        { "POST", "api/msels/{msel}/playerfiles", "EditMsels", "@file" }
    };

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task EveryRoute_Anonymously_Is401(string method, string route, string permission, string body)
    {
        _ = permission;
        var graph = await SeedGraph();

        var response = await Client().SendAsync(Request(method, route, body, graph), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    /// <summary>
    /// The routes that ask Blueprint's authorization service nothing, so no system permission lifts or
    /// imposes a refusal and they cannot hold a row in <see cref="Routes"/>. Behind the MVC-wide
    /// authorization filter all the same, which is what this table asserts.
    /// </summary>
    /// <remarks>
    /// <c>CasterController</c>'s two routes call Caster with the caller's own token, so Caster decides what
    /// the caller may see; their answers are in <see cref="CasterEndpointTests"/>. The Player view template and team
    /// role lists likewise call Player with the caller's token; their answers are in <see cref="PlayerViewTemplateEndpointTests"/>. A single proficiency scale
    /// is readable by anyone signed in, because the Assessor View offers its levels to an Evaluator who holds
    /// no system permission; its answers are in <see cref="ProficiencyScaleEndpointTests"/>.
    /// </remarks>
    public static TheoryData<string, string> RoutesWithoutAPermission => new()
    {
        { "GET", "api/caster/directories" },
        { "GET", "api/caster/directories/00000000-0000-0000-0000-000000000001/team-variables" },
        { "GET", "api/proficiencyScales/{proficiencyscale}" },
        { "GET", "api/automationActions" },
        { "GET", "api/player/views" },
        { "GET", "api/player/viewtemplates" },
        { "GET", "api/player/teamroles" },
        { "GET", "api/lmt/resource/{msel}" }
    };

    [Theory]
    [MemberData(nameof(RoutesWithoutAPermission))]
    public async Task EveryRouteWithoutAPermission_Anonymously_Is401(string method, string route)
    {
        var graph = await SeedGraph();

        var response = await Client().SendAsync(Request(method, route, null, graph), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    /// <summary>A caller holding every system permission except the route's own is refused.</summary>
    [Theory]
    [MemberData(nameof(Routes))]
    public async Task EveryRoute_is_forbidden_for_a_caller_holding_every_permission_but_the_named_one(
        string method, string route, string permission, string body)
    {
        var graph = await SeedGraph();
        var named = Enum.Parse<SystemPermission>(permission);
        var actor = await Actor()
            .WithSystemPermissions([.. Enum.GetValues<SystemPermission>().Where(x => x != named)])
            .SeedAsync();

        var response = await Client(actor).SendAsync(Request(method, route, body, graph), Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    /// <remarks>
    /// Asserts only that the refusal is lifted, not what replaces it - the per-service files say what a
    /// success looks like. A row whose write collides with the seeded graph would answer 500 and still
    /// pass here, which is deliberate: this theory's subject is the guard.
    /// </remarks>
    [Theory]
    [MemberData(nameof(Routes))]
    public async Task EveryRoute_WithTheNamedPermission_IsNotRefused(
        string method, string route, string permission, string body)
    {
        var graph = await SeedGraph();
        var actor = await Actor()
            .WithSystemPermissions(Enum.Parse<SystemPermission>(permission))
            .SeedAsync();

        var response = await Client(actor).SendAsync(Request(method, route, body, graph), Ct);

        Assert.NotEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.NotEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    /// <remarks>
    /// The content is owned by the returned request, so it outlives this method and is still readable when
    /// the caller awaits <c>SendAsync</c> - which is the constraint that makes the multipart branch work
    /// (see <c>OrganizationEndpointTests.UploadJson</c>).
    /// </remarks>
    private static HttpRequestMessage Request(
        string method, string route, string body, Dictionary<string, string> graph)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), Substitute(route, graph));

        if (body == "@file")
            request.Content = FilePart();
        else if (body is not null)
            request.Content = new StringContent(Substitute(body, graph), Encoding.UTF8, "application/json");

        return request;
    }

    /// <summary>
    /// A multipart body carrying the <c>ToUpload</c> part the <c>[FromForm] FileForm</c> routes require.
    /// The file need not be valid JSON: the authorization check these theories are about runs before the
    /// service reads it.
    /// </summary>
    private static MultipartFormDataContent FilePart()
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes("[]"));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Add(file, "ToUpload", "upload.json");

        return content;
    }

    private static string Substitute(string text, Dictionary<string, string> graph)
    {
        foreach (var (token, value) in graph)
            text = text.Replace($"{{{token}}}", value);

        return text;
    }

    private async Task<Dictionary<string, string>> SeedGraph()
    {
        var msel = TestData.Msel();
        var group = TestData.Group();
        var member = TestData.User();
        var spare = TestData.User();
        var framework = TestData.CompetencyFramework();
        var proficiencyScale = TestData.ProficiencyScale();
        await Seed(msel, group, member, spare, framework, proficiencyScale);

        var team = TestData.Team(msel.Id);
        var membership = TestData.GroupMembership(group.Id, member.Id);
        var competency = TestData.Competency(framework.Id);
        var spareCompetency = TestData.Competency(framework.Id);
        var proficiencyLevel = TestData.ProficiencyLevel(proficiencyScale.Id);
        var mselPage = TestData.MselPage(msel.Id);
        var run = TestData.MselRun(msel.Id);
        var playerApplication = TestData.PlayerApplication(msel.Id);
        var sparePlayerApplication = TestData.PlayerApplication(msel.Id);
        await Seed(
            team, membership, competency, spareCompetency, proficiencyLevel, mselPage, run,
            playerApplication, sparePlayerApplication);

        var invitation = TestData.Invitation(msel.Id, team.Id);
        var injectType = TestData.InjectType();
        var unit = TestData.Unit();
        var spareUnit = TestData.Unit();
        await Seed(invitation, injectType, unit, spareUnit);

        var catalog = TestData.Catalog(injectType.Id);
        var inject = TestData.Inject(injectType.Id);
        var spareInject = TestData.Inject(injectType.Id);
        var citeAction = TestData.CiteAction(msel.Id, team.Id);
        var citeDuty = TestData.CiteDuty(msel.Id, team.Id);
        await Seed(catalog, inject, spareInject, citeAction, citeDuty);

        var catalogInject = TestData.CatalogInject(catalog.Id, inject.Id);
        var catalogUnit = TestData.CatalogUnit(unit.Id, catalog.Id);
        var mselCompetency = TestData.MselCompetency(msel.Id, competency.Id);
        var teamCompetency = TestData.TeamCompetency(team.Id, competency.Id);
        var playerApplicationTeam =
            TestData.PlayerApplicationTeam(playerApplication.Id, team.Id);
        await Seed(
            catalogInject, catalogUnit, mselCompetency, teamCompetency, playerApplicationTeam);

        // A framework and release of their own, so their ids and domain clear the unique indexes of any other.
        var techniqueFramework = TechniqueFrameworks.Enterprise();
        techniqueFramework.Id = Guid.NewGuid();
        techniqueFramework.Domain = $"test-{Guid.NewGuid()}";
        await Seed(techniqueFramework);
        using var bundle = System.Text.Json.JsonDocument.Parse(TechniqueBundles.Enterprise());
        var techniqueRelease = StixBundleReader.Read(bundle.RootElement, $"test-{Guid.NewGuid()}", techniqueFramework);
        await Seed(techniqueRelease);
        var technique = techniqueRelease.Techniques.Single(t => t.ExternalId == "T1059");
        var spareTechnique = techniqueRelease.Techniques.Single(t => t.ExternalId == "T1053");
        var mselTechnique = new Blueprint.Api.Data.Models.MselTechniqueEntity(msel.Id, technique.Id) { Id = Guid.NewGuid() };
        await Seed(mselTechnique);

        var scenarioEvent = TestData.ScenarioEvent(msel.Id);
        await Seed(scenarioEvent);
        var automationTask = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        await Seed(automationTask);
        var automationRun = Blueprint.Api.Automation.AutomationRuns.New(automationTask, msel.Id, AutomationRunKind.Exercise,
            AutomationRunSource.Manual, DateTime.UtcNow, null, null, null);
        await Seed(automationRun);

        return new Dictionary<string, string>
        {
            ["msel"] = msel.Id.ToString(),
            ["team"] = team.Id.ToString(),
            ["invitation"] = invitation.Id.ToString(),
            ["group"] = group.Id.ToString(),
            ["membership"] = membership.Id.ToString(),
            ["user"] = spare.Id.ToString(),
            ["injectType"] = injectType.Id.ToString(),
            ["catalog"] = catalog.Id.ToString(),
            ["inject"] = inject.Id.ToString(),
            ["spareInject"] = spareInject.Id.ToString(),
            ["cataloginject"] = catalogInject.Id.ToString(),
            ["unit"] = unit.Id.ToString(),
            ["spareUnit"] = spareUnit.Id.ToString(),
            ["catalogunit"] = catalogUnit.Id.ToString(),
            ["citeaction"] = citeAction.Id.ToString(),
            ["citeduty"] = citeDuty.Id.ToString(),
            ["playerapplication"] = playerApplication.Id.ToString(),
            ["sparePlayerApplication"] = sparePlayerApplication.Id.ToString(),
            ["playerapplicationteam"] = playerApplicationTeam.Id.ToString(),
            ["mselpage"] = mselPage.Id.ToString(),
            ["competency"] = competency.Id.ToString(),
            ["spareCompetency"] = spareCompetency.Id.ToString(),
            ["mselcompetency"] = mselCompetency.Id.ToString(),
            ["teamcompetency"] = teamCompetency.Id.ToString(),
            ["techniquerelease"] = techniqueRelease.Id.ToString(),
            ["techniqueframework"] = techniqueFramework.Id.ToString(),
            ["techniqueframeworkdomain"] = techniqueFramework.Domain,
            ["technique"] = technique.Id.ToString(),
            ["spareTechnique"] = spareTechnique.Id.ToString(),
            ["mseltechnique"] = mselTechnique.Id.ToString(),
            ["proficiencyscale"] = proficiencyScale.Id.ToString(),
            ["proficiencylevel"] = proficiencyLevel.Id.ToString(),
            ["run"] = run.Id.ToString(),
            ["scenarioevent"] = scenarioEvent.Id.ToString(),
            ["automationtask"] = automationTask.Id.ToString(),
            ["automationrun"] = automationRun.Id.ToString(),
            ["unique"] = $"row-{Guid.NewGuid()}"
        };
    }
}
