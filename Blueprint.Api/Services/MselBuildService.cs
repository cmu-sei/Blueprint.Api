// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Blueprint.Api.Data;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Hubs;
using Blueprint.Api.Infrastructure.Authorization;
using Blueprint.Api.Infrastructure.Exceptions;
using Blueprint.Api.Infrastructure.Extensions;
using Blueprint.Api.Infrastructure.Options;
using Blueprint.Api.ViewModels;
using Cite.Api.Client;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Blueprint.Api.Services
{
    /// <summary>The stages a MSEL built from its AI draft goes through; none once it is built</summary>
    public static class MselBuildStage
    {
        public const string Injects = "Injects";
        public const string Articles = "Articles";
        public const string Finish = "Finish";
    }

    /// <summary>
    /// What the stages of building a MSEL from its AI draft keep between requests: the draft so far, what it was written
    /// from, and what has been written. Kept as JSON on the MSEL, so a build can stop and resume.
    /// </summary>
    public class MselBuildState
    {
        public Guid TemplateMselId { get; set; }
        public string Prompt { get; set; }
        public List<Guid> CompetencyFrameworkIds { get; set; } = new List<Guid>();
        public List<MselDesignAnswer> Answers { get; set; } = new List<MselDesignAnswer>();
        public MselDraft Draft { get; set; }
        public Guid? ReadInPageId { get; set; }
        /// <summary>Each Gallery article's scenario event, and its inject's position in the draft</summary>
        public Dictionary<Guid, int> Articles { get; set; } = new Dictionary<Guid, int>();
        /// <summary>The other rows whose long text is written one at a time, and each one's position in the draft</summary>
        public Dictionary<Guid, int> Rows { get; set; } = new Dictionary<Guid, int>();
        /// <summary>The drafted teams and organizations, whose profiles are written</summary>
        public List<Guid> Profiles { get; set; } = new List<Guid>();

        private static readonly JsonSerializerOptions _options = new() { PropertyNameCaseInsensitive = true };

        public static string Serialize(MselBuildState state) => JsonSerializer.Serialize(state, _options);

        public static MselBuildState Deserialize(string json) =>
            string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<MselBuildState>(json, _options);
    }

    public interface IMselBuildService
    {
        Task<MselBuildStatus> GetStatusAsync(Guid mselId, bool hasSystemPermission, bool hasCreateMselsPermission, CancellationToken ct);
        Task<MselBuildStatus> WriteInjectsAsync(Guid mselId, string connectionId, bool hasSystemPermission, CancellationToken ct);
        Task<MselBuildContent> WriteRowAsync(Guid mselId, Guid scenarioEventId, string connectionId, bool hasSystemPermission, CancellationToken ct);
        Task<ArticleDraftResult> WriteArticleAsync(Guid mselId, Guid scenarioEventId, string connectionId, bool hasSystemPermission, CancellationToken ct);
        Task SaveArticleAsync(Guid mselId, Guid scenarioEventId, string html, string connectionId, bool hasSystemPermission, CancellationToken ct);
        Task<ProfileDraftResult> WriteProfileAsync(Guid mselId, Guid ownerId, string connectionId, bool hasSystemPermission, CancellationToken ct);
        Task SaveProfileAsync(Guid mselId, Guid ownerId, string html, string connectionId, bool hasSystemPermission, CancellationToken ct);
        Task<MselBuildStatus> FinishAsync(Guid mselId, string connectionId, bool hasSystemPermission, CancellationToken ct);
        /// <summary>Claims the build for a tab, taking it from another tab with takeOver; says who has it</summary>
        Task<MselBuildBuilder> ClaimAsync(Guid mselId, string connectionId, bool takeOver, bool hasSystemPermission, CancellationToken ct);
        /// <summary>Frees the build when this tab has it</summary>
        Task ReleaseAsync(Guid mselId, string connectionId, bool hasSystemPermission, CancellationToken ct);
    }

    /// <summary>
    /// Builds a MSEL from its approved AI design, stage by stage: the injects, then each article and profile, then what
    /// needs the whole MSEL. Every stage saves what it wrote, so nothing is lost if the planner leaves; the MSEL says
    /// which stage is left until it is built.
    /// </summary>
    public class MselBuildService : IMselBuildService
    {
        private readonly BlueprintContext _context;
        private readonly IMselDraftService _mselDraftService;
        private readonly IArticleDraftService _articleDraftService;
        private readonly IProfileDraftService _profileDraftService;
        private readonly IAiUsageService _aiUsageService;
        private readonly ICiteApiClient _citeApiClient;
        private readonly AiOptions _aiOptions;
        private readonly IAiImageClient _imageClient;
        private readonly IAiUsageContext _usageContext;
        private readonly ICasterRangeClient _casterTopology;
        private readonly ILogger<MselBuildService> _logger;
        private readonly ClaimsPrincipal _user;
        private readonly MselBuildClaims _claims;
        private readonly IHubContext<MainHub> _hub;
        // what the stage loaded; anything else it tracks at save was written by the stage
        private readonly HashSet<object> _loaded = new HashSet<object>(ReferenceEqualityComparer.Instance);

        public MselBuildService(BlueprintContext context, IMselDraftService mselDraftService, IArticleDraftService articleDraftService,
            IProfileDraftService profileDraftService, IAiUsageService aiUsageService, ICiteApiClient citeApiClient, IPrincipal user,
            AiOptions aiOptions, IAiImageClient imageClient, IAiUsageContext usageContext, ICasterRangeClient casterTopology, ILogger<MselBuildService> logger,
            MselBuildClaims claims, IHubContext<MainHub> hub)
        {
            _claims = claims;
            _hub = hub;
            _casterTopology = casterTopology;
            _context = context;
            _mselDraftService = mselDraftService;
            _articleDraftService = articleDraftService;
            _profileDraftService = profileDraftService;
            _aiUsageService = aiUsageService;
            _citeApiClient = citeApiClient;
            _aiOptions = aiOptions;
            _imageClient = imageClient;
            _usageContext = usageContext;
            _logger = logger;
            _user = user as ClaimsPrincipal;
        }

        public async Task<MselBuildStatus> GetStatusAsync(Guid mselId, bool hasSystemPermission, bool hasCreateMselsPermission, CancellationToken ct)
        {
            var msel = await _context.Msels.AsNoTracking().SingleOrDefaultAsync(m => m.Id == mselId, ct)
                ?? throw new EntityNotFoundException<MselEntity>("MSEL not found with ID=" + mselId);
            // anyone who may read the MSEL may see that it is being built; only its builders may take the steps
            if (!hasSystemPermission && !await MselViewRequirement.IsMet(_user.GetId(), mselId, hasCreateMselsPermission, _context))
                throw new ForbiddenException();
            return await StatusAsync(msel, MselBuildState.Deserialize(msel.AiDraft), ct);
        }

        public async Task<MselBuildBuilder> ClaimAsync(Guid mselId, string connectionId, bool takeOver, bool hasSystemPermission, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(connectionId))
                throw new BadRequestException("Say which tab is building: its hub connection id.");
            var stage = await _context.Msels.Where(m => m.Id == mselId).Select(m => new { m.AiDraftStage }).SingleOrDefaultAsync(ct)
                ?? throw new EntityNotFoundException<MselEntity>("MSEL not found with ID=" + mselId);
            await AuthorizeAsync(mselId, hasSystemPermission, ct);
            if (stage.AiDraftStage == null)
                throw new ConflictException("The MSEL is already built.");
            await ClaimForAsync(mselId, connectionId, takeOver);
            return Builder(_claims.Holder(mselId));
        }

        public async Task ReleaseAsync(Guid mselId, string connectionId, bool hasSystemPermission, CancellationToken ct)
        {
            await AuthorizeAsync(mselId, hasSystemPermission, ct);
            if (_claims.Release(mselId, connectionId))
                await BuilderChangedAsync(mselId, null);
        }

        public async Task<MselBuildStatus> WriteInjectsAsync(Guid mselId, string connectionId, bool hasSystemPermission, CancellationToken ct)
        {
            // a caller who may not build this MSEL is refused before taking the step, so they cannot hold it from its builder
            await AuthorizeAsync(mselId, hasSystemPermission, ct);
            // one outline at a time: a second, from a tab that was taken over, would add every inject again
            using var step = _claims.Run(mselId, MselBuildStage.Injects, "The MSEL's injects are");
            var (msel, state) = await LoadAsync(mselId, connectionId, hasSystemPermission, MselBuildStage.Injects, ct);
            var warnings = new List<string>();
            var competencies = await MselDraftService.LoadCompetencyChoicesAsync(_context, state.TemplateMselId, state.CompetencyFrameworkIds, ct);
            // the MSEL now holds the design's teams, organizations, cards and columns, so the injects are checked against it
            var range = await ReadRangeAsync(msel, state, warnings, ct);
            var draft = await _mselDraftService.WriteInjectsAsync(msel, state.Draft, state.Prompt, state.Answers, competencies, warnings, ct, range);

            // the ATT&CK techniques the injects name go into the MSEL's pool and its technique column
            await MselDraftTechniques.ApplyAsync(_context, msel, draft,
                await _context.MselTechniques.Where(m => m.MselId == msel.Id).Select(m => m.TechniqueId).ToListAsync(ct),
                techniqueId => _context.MselTechniques.Add(new MselTechniqueEntity(msel.Id, techniqueId) { Id = Guid.NewGuid() }),
                warnings.Add, ct);
            var created = new Dictionary<MselDraftInject, ScenarioEventEntity>();
            var readIn = MselDraftBuilder.AddInjects(msel, draft, competencies, created, warnings);
            state.Draft = draft;
            state.ReadInPageId = readIn?.Id;
            state.Articles = draft.Injects
                .Select((inject, index) => (inject, index))
                .Where(x => created.ContainsKey(x.inject) && ArticleFields.IsArticle(msel, x.inject.Values))
                .ToDictionary(x => created[x.inject].Id, x => x.index);
            // a row that is not an article still has its long columns to write, one row at a time
            // an article's own long columns besides its body, such as controller notes, are written as a row's are
            var longFields = MselDraftService.LongFields(msel.DataFields);
            var articleBody = ArticleFields.Body(msel);
            state.Rows = draft.Injects
                .Select((inject, index) => (inject, index))
                .Where(x => created.ContainsKey(x.inject)
                    && RowFields(longFields, articleBody, state.Articles.ContainsKey(created[x.inject].Id)).Any())
                .ToDictionary(x => created[x.inject].Id, x => x.index);
            var drafted = new HashSet<string>(draft.Teams.Select(t => t.ShortName).Concat(draft.Organizations.Select(o => o.ShortName)), StringComparer.OrdinalIgnoreCase);
            state.Profiles = msel.Teams.Where(t => drafted.Contains(t.ShortName)).Select(t => t.Id)
                .Concat(msel.Organizations.Where(o => drafted.Contains(o.ShortName)).Select(o => o.Id))
                .ToList();
            msel.AiDraftStage = MselBuildStage.Articles;
            await SaveAsync(msel, state, ct);

            var status = await StatusAsync(msel, state, ct);
            status.Warnings.AddRange(warnings);
            return status;
        }

        public async Task<MselBuildContent> WriteRowAsync(Guid mselId, Guid scenarioEventId, string connectionId, bool hasSystemPermission, CancellationToken ct)
        {
            // a caller who may not build this MSEL is refused before taking the step, so they cannot hold it from its builder
            await AuthorizeAsync(mselId, hasSystemPermission, ct);
            // its own key: an article's row columns and its body are written at the same time, by different steps
            using var step = _claims.Run(mselId, "row:" + scenarioEventId, "That inject is");
            var (msel, state) = await LoadAsync(mselId, connectionId, hasSystemPermission, MselBuildStage.Articles, ct);
            if (!state.Rows.TryGetValue(scenarioEventId, out var index))
                throw new BadRequestException("That row is not one of the drafted injects.");
            string first = null;
            var replaced = new List<IndicatorCheck.Replacement>();
            // an article's body is the article step's to write
            foreach (var field in RowFields(MselDraftService.LongFields(msel.DataFields), ArticleFields.Body(msel), state.Articles.ContainsKey(scenarioEventId)))
            {
                var html = await _mselDraftService.WriteInjectTextAsync(msel, state.Draft, index, field, ct);
                // every address, domain, hash and sender the scenario's indicator set does not have becomes one it has
                if (state.Draft.Indicators != null)
                    html = IndicatorCheck.Enforce(html, state.Draft.Indicators, ArticleDraftService.KnownEmails(msel), replaced);
                SetArticle(msel, scenarioEventId, field.Name, html);
                first ??= html;
            }
            await SaveItemAsync(msel, state, ct);
            var content = new MselBuildContent { Html = first };
            if (IndicatorCheck.Warning(RowName(msel, state.Draft, index), replaced) is string warning)
                content.Warnings.Add(warning);
            return content;
        }

        public async Task<ArticleDraftResult> WriteArticleAsync(Guid mselId, Guid scenarioEventId, string connectionId, bool hasSystemPermission, CancellationToken ct)
        {
            // a caller who may not build this MSEL is refused before taking the step, so they cannot hold it from its builder
            await AuthorizeAsync(mselId, hasSystemPermission, ct);
            using var step = _claims.Run(mselId, scenarioEventId.ToString(), "That article is");
            var (msel, state) = await LoadAsync(mselId, connectionId, hasSystemPermission, MselBuildStage.Articles, ct);
            if (!state.Articles.TryGetValue(scenarioEventId, out var index))
                throw new BadRequestException("That row is not one of the drafted Gallery articles.");
            var result = await _articleDraftService.DraftAsync(new ArticleDraftRequest { TemplateMselId = state.TemplateMselId, Draft = state.Draft, InjectIndex = index }, ct);
            SetArticle(msel, scenarioEventId, result.FieldName, result.Html);
            await SaveItemAsync(msel, state, ct);
            return result;
        }

        public async Task SaveArticleAsync(Guid mselId, Guid scenarioEventId, string html, string connectionId, bool hasSystemPermission, CancellationToken ct)
        {
            var (msel, state) = await LoadAsync(mselId, connectionId, hasSystemPermission, null, ct);
            if (!state.Articles.ContainsKey(scenarioEventId))
                throw new BadRequestException("That row is not one of the drafted Gallery articles.");
            var body = ArticleFields.Body(msel) ?? throw new BadRequestException("The MSEL has no column for a Gallery article's body.");
            SetArticle(msel, scenarioEventId, body.Name, GalleryArticleHtml.Prepare(html, null, GalleryArticleHtml.ArticleWidth));
            await SaveItemAsync(msel, state, ct);
        }

        public async Task<ProfileDraftResult> WriteProfileAsync(Guid mselId, Guid ownerId, string connectionId, bool hasSystemPermission, CancellationToken ct)
        {
            // a caller who may not build this MSEL is refused before taking the step, so they cannot hold it from its builder
            await AuthorizeAsync(mselId, hasSystemPermission, ct);
            using var step = _claims.Run(mselId, ownerId.ToString(), "That profile is");
            var (msel, state) = await LoadAsync(mselId, connectionId, hasSystemPermission, MselBuildStage.Articles, ct);
            if (!state.Profiles.Contains(ownerId))
                throw new BadRequestException("That is not one of the drafted teams or organizations.");
            var team = msel.Teams.FirstOrDefault(t => t.Id == ownerId);
            var organization = msel.Organizations.FirstOrDefault(o => o.Id == ownerId);
            var result = await _profileDraftService.DraftAsync(new ProfileDraftRequest
            {
                MselId = mselId,
                Kind = team != null ? "team" : "organization",
                ShortName = team?.ShortName ?? organization?.ShortName,
                Name = team?.Name ?? organization?.Name,
                Summary = organization?.Summary,
                Description = team?.Description ?? organization?.Description
            }, new ProfileDraftPermissions(EditMsels: hasSystemPermission, CreateMsels: false), ct);
            SetProfile(team, organization, result.Html);
            await SaveItemAsync(msel, state, ct);
            return result;
        }

        public async Task SaveProfileAsync(Guid mselId, Guid ownerId, string html, string connectionId, bool hasSystemPermission, CancellationToken ct)
        {
            var (msel, state) = await LoadAsync(mselId, connectionId, hasSystemPermission, null, ct);
            if (!state.Profiles.Contains(ownerId))
                throw new BadRequestException("That is not one of the drafted teams or organizations.");
            SetProfile(msel.Teams.FirstOrDefault(t => t.Id == ownerId), msel.Organizations.FirstOrDefault(o => o.Id == ownerId),
                GalleryArticleHtml.Prepare(html, null, GalleryArticleHtml.ProfileWidth));
            await SaveItemAsync(msel, state, ct);
        }

        public async Task<MselBuildStatus> FinishAsync(Guid mselId, string connectionId, bool hasSystemPermission, CancellationToken ct)
        {
            // a caller who may not build this MSEL is refused before taking the step, so they cannot hold it from its builder
            await AuthorizeAsync(mselId, hasSystemPermission, ct);
            // one finish at a time: a second would add the pages and Player applications again
            using var step = _claims.Run(mselId, MselBuildStage.Finish, "The MSEL's pages, Player applications and CITE are");
            var (msel, state) = await LoadAsync(mselId, connectionId, hasSystemPermission, null, ct);
            if (msel.AiDraftStage == MselBuildStage.Injects)
                throw new ConflictException("The MSEL's injects are not written yet.");
            var changes = new List<string>();
            var readIn = state.ReadInPageId is Guid pageId ? msel.Pages.FirstOrDefault(p => p.Id == pageId) : null;
            // the catalog metadata, from the MSEL as written; a MSEL whose metadata could not be written is still finished
            try
            {
                state.Draft.Metadata = await _mselDraftService.WriteMetadataAsync(msel, state.Draft, ct);
                MselDraftBuilder.SetMetadata(msel, state.Draft.Metadata);
            }
            catch (System.Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not write the catalog metadata of MSEL {MselId}", msel.Id);
                changes.Add("The catalog metadata on the Info tab could not be written: " + ex.Message);
            }
            MselDraftBuilder.Finish(msel, state.Draft, readIn);
            // CITE team types and the scoring model the planner chose, made in CITE now so the push finds them
            await MselDraftCite.ApplyAsync(msel, state.Draft, _citeApiClient, (_, message) => changes.Add(message), ct);
            await AddImageAsync(msel, state.Draft, changes, ct);
            msel.AiDraftStage = null;
            await SaveAsync(msel, state, ct);
            // built: no tab is building it now
            if (_claims.Release(mselId, connectionId))
                await BuilderChangedAsync(mselId, null);

            var status = await StatusAsync(msel, state, ct);
            status.Warnings.AddRange(changes);
            return status;
        }

        // the MSEL's own picture, from its scenario, where the server has an image model and the MSEL has no picture yet;
        // a picture that cannot be made leaves the MSEL as it is
        private async Task AddImageAsync(MselEntity msel, MselDraft draft, List<string> changes, CancellationToken ct)
        {
            if (!_imageClient.IsConfigured || msel.ImageDateModified != null || await _context.MselImages.AnyAsync(i => i.MselId == msel.Id, ct))
                return;
            var scene = string.Join(" ", new[] { draft.Scenario?.Problem, draft.Scenario?.Environment }.Where(t => !string.IsNullOrWhiteSpace(t)));
            if (string.IsNullOrWhiteSpace(scene))
                scene = draft.Description ?? draft.Name;
            try
            {
                _usageContext.Use("image", msel.Id, draft.DraftId == Guid.Empty ? null : draft.DraftId);
                var dataUri = await _imageClient.PhotoAsync("An establishing shot for a cyber exercise: " + scene, ct);
                var comma = dataUri?.IndexOf(',') ?? -1;
                if (comma < 0 || !dataUri.StartsWith("data:", StringComparison.Ordinal))
                    return;
                var contentType = GalleryArticleHtml.DataUriType(dataUri);
                _context.MselImages.Add(new MselImageEntity { MselId = msel.Id, Data = Convert.FromBase64String(dataUri[(comma + 1)..]), ContentType = contentType });
                msel.ImageDateModified = DateTime.UtcNow;
                changes.Add("Made the MSEL's picture from its scenario.");
            }
            catch (System.Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not make the picture of MSEL {MselId}", msel.Id);
            }
        }

        private static string RowName(MselEntity msel, MselDraft draft, int index)
        {
            var title = MselDraftRules.TitleField(msel) is DataFieldEntity field && draft.Injects[index].Values != null
                && draft.Injects[index].Values.TryGetValue(field.Name, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
            return title == null ? $"row {index + 1}" : $"\"{(title.Length > 60 ? title[..60] + "..." : title)}\"";
        }

        /// <summary>
        /// The machines and networks of the MSEL's Caster workspace, or else of its template's, which become the scenario's
        /// hosts; a MSEL without Caster, or a workspace Caster cannot show, has its hosts made up, and the build goes on
        /// </summary>
        private async Task<CasterRange> ReadRangeAsync(MselEntity msel, MselBuildState state, List<string> warnings, CancellationToken ct)
        {
            if (!msel.UseCaster)
                return null;
            var workspaceId = msel.CasterWorkspaceId
                ?? await _context.Msels.AsNoTracking().Where(m => m.Id == state.TemplateMselId).Select(m => m.CasterWorkspaceId).SingleOrDefaultAsync(ct);
            if (workspaceId is not Guid id)
                return null;
            try
            {
                var range = await _casterTopology.GetRangeAsync(id, ct);
                if (range == null || range.Hosts.Count == 0)
                {
                    warnings.Add("The Caster workspace has no machines in its plan yet, so the scenario's hosts are made up.");
                    return range;
                }
                if (range.Hosts.All(h => h.IpAddresses.Count == 0))
                    warnings.Add($"Caster gave no addresses for the workspace's {range.Hosts.Count} machines, so their addresses are made up; their names are the range's.");
                return range;
            }
            catch (System.Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not read the topology of Caster workspace {WorkspaceId} for MSEL {MselId}", id, msel.Id);
                warnings.Add($"Could not read the Caster workspace's machines ({ex.Message}), so the scenario's hosts are made up.");
                return null;
            }
        }

        private static void SetArticle(MselEntity msel, Guid scenarioEventId, string fieldName, string html)
        {
            var field = msel.DataFields.FirstOrDefault(f => f.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase))
                ?? throw new BadRequestException($"The MSEL has no column named {fieldName}.");
            var scenarioEvent = msel.ScenarioEvents.FirstOrDefault(e => e.Id == scenarioEventId)
                ?? throw new EntityNotFoundException<ScenarioEventEntity>("Scenario event not found with ID=" + scenarioEventId);
            var value = scenarioEvent.DataValues.FirstOrDefault(v => v.DataFieldId == field.Id);
            if (value == null)
                scenarioEvent.DataValues.Add(new DataValueEntity { Id = Guid.NewGuid(), DataFieldId = field.Id, Value = html });
            else
                value.Value = html;
        }

        private static void SetProfile(TeamEntity team, OrganizationEntity organization, string html)
        {
            if (team != null)
                team.Description = html;
            else if (organization != null)
            {
                // a written profile is a page; the one line the draft wrote stays the summary
                if (string.IsNullOrWhiteSpace(organization.Summary))
                    organization.Summary = DataValueDraftService.StripHtml(organization.Description);
                organization.Description = html;
            }
        }

        private async Task<(MselEntity, MselBuildState)> LoadAsync(Guid mselId, string connectionId, bool hasSystemPermission, string stage, CancellationToken ct)
        {
            var msel = await _context.Msels
                .Include(m => m.DataFields).ThenInclude(f => f.DataOptions)
                .Include(m => m.ScenarioEvents).ThenInclude(e => e.DataValues)
                .Include(m => m.Moves)
                .Include(m => m.Teams).ThenInclude(t => t.TeamCompetencies)
                .Include(m => m.Organizations)
                .Include(m => m.Networks).ThenInclude(n => n.Links)
                .Include(m => m.Hosts).ThenInclude(h => h.Interfaces)
                .Include(m => m.Hosts).ThenInclude(h => h.Links)
                .Include(m => m.Cards).ThenInclude(c => c.CardTeams)
                .Include(m => m.CiteActions)
                .Include(m => m.Pages)
                .Include(m => m.PlayerApplications).ThenInclude(a => a.PlayerApplicationTeams)
                .Include(m => m.MselCompetencies)
                .Include(m => m.ScoringModel).ThenInclude(sm => sm.Categories).ThenInclude(c => c.Options)
                .AsSplitQuery()
                .SingleOrDefaultAsync(m => m.Id == mselId, ct)
                ?? throw new EntityNotFoundException<MselEntity>("MSEL not found with ID=" + mselId);
            await AuthorizeAsync(mselId, hasSystemPermission, ct);
            // only the tab building the MSEL writes it; a tab that says which it is claims the build when no tab has it
            if (string.IsNullOrWhiteSpace(connectionId))
                _claims.RequireUnclaimed(mselId, _user.GetId());
            else
                await ClaimForAsync(mselId, connectionId, takeOver: false);
            foreach (var entry in _context.ChangeTracker.Entries())
                _loaded.Add(entry.Entity);
            var state = MselBuildState.Deserialize(msel.AiDraft)
                ?? throw new ConflictException("The MSEL was not drafted with AI.");
            if (msel.AiDraftStage == null)
                throw new ConflictException("The MSEL is already built.");
            if (stage != null && msel.AiDraftStage != stage)
                throw new ConflictException($"The MSEL is at the {msel.AiDraftStage} stage of its build, not {stage}.");
            return (msel, state);
        }

        private async Task ClaimForAsync(Guid mselId, string connectionId, bool takeOver)
        {
            var claim = new MselBuildClaim(connectionId, _user.GetId(), _user.Claims.FirstOrDefault(c => c.Type == "name")?.Value);
            var before = _claims.Holder(mselId);
            var replaced = _claims.Claim(mselId, claim, takeOver);
            // the tab taken over stops; every tab on the MSEL learns who builds it now
            if (replaced != null)
                await SendAsync(_hub.Clients.Client(replaced.ConnectionId), MainHubMethods.AiBuildTakenOver,
                    new MselBuildTakenOver { MselId = mselId, UserName = claim.UserName });
            var now = _claims.Holder(mselId);
            if (before?.ConnectionId != now?.ConnectionId)
                await BuilderChangedAsync(mselId, now);
        }

        private Task BuilderChangedAsync(Guid mselId, MselBuildClaim claim) =>
            SendAsync(_hub.Clients.Group(mselId.ToString()), MainHubMethods.AiBuilderChanged, new MselBuildBuilderChange { MselId = mselId, Builder = Builder(claim) });

        // news for the tabs on the MSEL; a send that fails never fails the build
        private async Task SendAsync(IClientProxy clients, string method, object message)
        {
            try
            {
                await clients.SendAsync(method, message);
            }
            catch (System.Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not send {Method} to the tabs on a MSEL", method);
            }
        }

        private static MselBuildBuilder Builder(MselBuildClaim claim) =>
            claim == null ? null : new MselBuildBuilder { UserId = claim.UserId, UserName = claim.UserName };

        // the drafting user, or anyone who may edit every MSEL, builds it
        private async Task AuthorizeAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct)
        {
            if (!hasSystemPermission && !await MselOwnerRequirement.IsMet(_user.GetId(), mselId, _context))
                throw new ForbiddenException();
        }

        // one row, article or profile, written beside others at once: its own rows are saved, and the build's shared state is left
        // alone, since each request holds its own copy of it; what is written is read from the rows themselves
        private Task SaveItemAsync(MselEntity msel, MselBuildState state, CancellationToken ct) => SaveAsync(msel, state, ct, withState: false);

        private async Task SaveAsync(MselEntity msel, MselBuildState state, CancellationToken ct, bool withState = true)
        {
            if (withState)
                msel.AiDraft = MselBuildState.Serialize(state);
            // rows the stage wrote come with their ids, which EF takes for rows already saved
            _context.ChangeTracker.DetectChanges();
            foreach (var entry in _context.ChangeTracker.Entries().Where(e => e.State == EntityState.Modified && !_loaded.Contains(e.Entity)).ToList())
                entry.State = EntityState.Added;
            var userId = _user.GetId();
            foreach (var entry in _context.ChangeTracker.Entries<BaseEntity>().Where(e => e.State == EntityState.Added && e.Entity.CreatedBy == Guid.Empty))
                entry.Entity.CreatedBy = userId;
            await _context.SaveChangesAsync(ct);
            // what each stage cost counts toward the MSEL, as the design's calls did
            if (state.Draft?.DraftId is Guid draftId && draftId != Guid.Empty)
                await _aiUsageService.LinkDraftAsync(draftId, msel.Id, ct);
        }

        // the long columns a row's step writes: not those the server fills, such as the expected action, and for a Gallery
        // article not its body, which the article step writes
        private static IEnumerable<DataFieldEntity> RowFields(IEnumerable<DataFieldEntity> longFields, DataFieldEntity articleBody, bool isArticle) =>
            longFields.Where(f => !MselDraftRules.IsServerFilled(f) && !(isArticle && articleBody != null && f.Id == articleBody.Id));

        private async Task<MselBuildStatus> StatusAsync(MselEntity msel, MselBuildState state, CancellationToken ct)
        {
            var status = new MselBuildStatus { MselId = msel.Id, Stage = msel.AiDraftStage, Parallel = Math.Max(1, _aiOptions.Parallel), Builder = Builder(_claims.Holder(msel.Id)) };
            if (state == null || msel.AiDraftStage == null)
                return status;
            // the design's plan, so the outline's progress has a total
            if (msel.AiDraftStage == MselBuildStage.Injects && state.Draft?.Moves?.Sum(m => m.PlannedInjects ?? 0) is int planned && planned > 0)
                status.PlannedInjects = planned;
            // written means its long text is saved: an article's body, a row's long columns, a profile in HTML
            var fields = await _context.DataFields.AsNoTracking().Where(f => f.MselId == msel.Id).ToListAsync(ct);
            var body = msel.UseGallery || fields.Any(f => f.GalleryArticleParameter == nameof(Data.Enumerations.GalleryArticleParameter.Description))
                ? fields.FirstOrDefault(f => f.GalleryArticleParameter == nameof(Data.Enumerations.GalleryArticleParameter.Description)) : null;
            var longFields = MselDraftService.LongFields(fields);
            var ids = state.Articles.Keys.Concat(state.Rows.Keys).ToList();
            var events = await _context.ScenarioEvents.AsNoTracking()
                .Where(e => ids.Contains(e.Id))
                .Select(e => new { e.Id, Values = e.DataValues.Select(v => new { v.DataFieldId, v.DataField.Name, v.DataField.GalleryArticleParameter, v.Value }) })
                .ToListAsync(ct);
            bool Has(Guid eventId, Guid fieldId) => events.FirstOrDefault(e => e.Id == eventId)?.Values
                .Any(v => v.DataFieldId == fieldId && !string.IsNullOrWhiteSpace(DataValueDraftService.StripHtml(v.Value))) == true;
            bool IsHtml(Guid eventId, Guid fieldId) => events.FirstOrDefault(e => e.Id == eventId)?.Values
                .Any(v => v.DataFieldId == fieldId && v.Value != null && v.Value.Contains('<')) == true;
            string Title(Guid eventId) => events.FirstOrDefault(e => e.Id == eventId)?.Values
                .FirstOrDefault(v => v.GalleryArticleParameter == "Name" || new[] { "title", "message", "name" }.Contains(v.Name.ToLower()))?.Value;

            status.Articles = state.Articles.OrderBy(a => a.Value).Select(a => a.Key)
                // a body column of plain text holds the outline's draft until the article, which is HTML, is written
                .Where(id => body == null || !IsHtml(id, body.Id))
                .Select(id => new MselBuildItem { Id = id, Kind = "article", Name = Title(id) })
                .ToList();
            status.Injects = state.Rows.OrderBy(r => r.Value).Select(r => r.Key)
                .Where(id => RowFields(longFields, body, state.Articles.ContainsKey(id)).Any(f => !Has(id, f.Id)))
                .Select(id => new MselBuildItem { Id = id, Kind = "inject", Name = Title(id) })
                .ToList();
            var owners = await _context.Teams.AsNoTracking().Where(t => state.Profiles.Contains(t.Id)).Select(t => new { t.Id, t.ShortName, t.Description, Kind = "team" })
                .Concat(_context.Organizations.AsNoTracking().Where(o => state.Profiles.Contains(o.Id)).Select(o => new { o.Id, o.ShortName, o.Description, Kind = "organization" }))
                .ToListAsync(ct);
            // the design's line is plain text; a written profile is an HTML page
            status.Profiles = owners.Where(o => o.Description == null || !o.Description.Contains('<'))
                .Select(o => new MselBuildItem { Id = o.Id, Kind = o.Kind, Name = o.ShortName })
                .ToList();
            return status;
        }
    }
}
