// Copyright 2022 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Linq;
using System.Security.Claims;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Blueprint.Api.Automation;
using Blueprint.Api.Data;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Infrastructure.Authorization;
using Blueprint.Api.Infrastructure.Exceptions;
using Blueprint.Api.Infrastructure.Extensions;
using Blueprint.Api.Infrastructure.Options;
using Blueprint.Api.Infrastructure.QueryParameters;
using Blueprint.Api.ViewModels;
using Cite.Api.Client;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml.Packaging;
using Blueprint.Api.Infrastructure.Mappings;

namespace Blueprint.Api.Services
{
    public interface IMselService
    {
        Task<IEnumerable<ViewModels.Msel>> GetAsync(MselGet queryParameters, CancellationToken ct);
        Task<IEnumerable<ViewModels.Msel>> GetMineAsync(bool hasViewMselsPermission, bool hasCreateMselsPermission, CancellationToken ct);
        Task<IEnumerable<ViewModels.Msel>> GetUserMselsAsync(Guid userId, bool hasManageUsersPermission, bool hasViewMselsPermission, bool hasCreateMselsPermission, CancellationToken ct);
        Task<ViewModels.Msel> GetAsync(Guid id, bool hasSystemPermission, CancellationToken ct);
        Task<ViewModels.Msel> CreateAsync(ViewModels.MselCreate msel, CancellationToken ct);
        Task<ViewModels.Msel> CopyAsync(Guid mselId, bool hasViewMselsPermission, bool hasEditMselsPermission, CancellationToken ct);
        Task<ViewModels.Msel> UpdateAsync(Guid id, ViewModels.MselEdit msel, bool hasSystemPermission, CancellationToken ct);
        Task<ViewModels.Msel> AddUserMselRoleAsync(Guid mselId, Guid userId, MselRole mselRole, bool hasSystemPermission, CancellationToken ct);
        Task<ViewModels.Msel> RemoveUserMselRoleAsync(Guid mselId, Guid userId, MselRole mselRole, bool hasSystemPermission, CancellationToken ct);
        Task<bool> DeleteAsync(Guid id, bool hasSystemPermission, CancellationToken ct);
        Task<Msel> UploadXlsxAsync(FileForm form, CancellationToken ct);
        Task<Msel> ReplaceAsync(MselFileForm form, Guid mselId, bool hasSystemPermission, CancellationToken ct);
        Task<Tuple<MemoryStream, string>> DownloadXlsxAsync(Guid mselId, bool hasSystemPermission, bool hasCreateMselsPermission, CancellationToken ct);
        Task<Msel> UploadJsonAsync(FileForm form, CancellationToken ct);
        Task<MselImportResult> ImportJsonAsync(FileForm form, CancellationToken ct);
        Task<MselImportResult> ImportDraftAsync(MselDraftImport draftImport, bool hasEditMselsPermission, CancellationToken ct);
        /// <summary>Creates a MSEL from a reviewed AI design, ready for its injects, articles and profiles to be written into it</summary>
        Task<MselImportResult> CreateFromDesignAsync(MselDesignBuild build, bool hasEditMselsPermission, CancellationToken ct);
        Task<Tuple<MemoryStream, string>> DownloadJsonAsync(Guid mselId, CancellationToken ct);
        Task<ViewModels.Msel> PushIntegrationsAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct);
        Task<ViewModels.Msel> PullIntegrationsAsync(Guid mselId, MselItemStatus finalStatus, bool hasSystemPermission, CancellationToken ct);
        Task<ViewModels.Msel> RetryCasterAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct);
        Task CancelIntegrationsAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct);
        Task<ViewModels.Msel> ArchiveAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct);
        Task<IEnumerable<ViewModels.Msel>> GetMyJoinInvitationMselsAsync(CancellationToken ct);
        Task<IEnumerable<ViewModels.Msel>> GetMyLaunchInvitationMselsAsync(CancellationToken ct);
        Task<Guid> JoinMselByInvitationAsync(Guid mselId, Guid? teamId, CancellationToken ct);  // returns the Player View ID
        Task<Msel> LaunchMselByInvitationAsync(Guid mselId, Guid? teamId, CancellationToken ct);  // returns the newly created MSEL
    }

    public class MselService : IMselService
    {
        private readonly BlueprintContext _context;
        private readonly ClaimsPrincipal _user;
        private readonly ILogger<MselService> _logger;
        private readonly ClientOptions _clientOptions;
        private readonly IScenarioEventService _scenarioEventService;
        private readonly IIntegrationQueue _integrationQueue;
        private readonly IIntegrationService _integrationService;
        private readonly IPlayerService _playerService;
        private readonly IJoinQueue _joinQueue;
        private readonly IXApiService _xApiService;
        private readonly ICiteApiClient _citeApiClient;
        private readonly IAiUsageService _aiUsageService;
        private readonly ICasterService _casterService;
        private readonly IAutomationActionCatalog _catalog;
        private readonly AiOptions _aiOptions;
        private readonly ICasterExportService _casterExportService;
        private readonly IPlayerViewTemplateService _playerViewTemplateService;

        public MselService(
            BlueprintContext context,
            ClientOptions clientOptions,
            IScenarioEventService scenarioEventService,
            IIntegrationQueue integrationQueue,
            IIntegrationService integrationService,
            IPlayerService playerService,
            IJoinQueue joinQueue,
            IPrincipal user,
            ILogger<MselService> logger,
            IXApiService xApiService,
            ICiteApiClient citeApiClient,
            IAiUsageService aiUsageService,
            ICasterService casterService,
            IAutomationActionCatalog catalog,
            AiOptions aiOptions,
            ICasterExportService casterExportService,
            IPlayerViewTemplateService playerViewTemplateService)
        {
            _context = context;
            _clientOptions = clientOptions;
            _scenarioEventService = scenarioEventService;
            _user = user as ClaimsPrincipal;
            _logger = logger;
            _integrationQueue = integrationQueue;
            _integrationService = integrationService;
            _playerService = playerService;
            _joinQueue = joinQueue;
            _xApiService = xApiService;
            _citeApiClient = citeApiClient;
            _aiUsageService = aiUsageService;
            _casterService = casterService;
            _catalog = catalog;
            _aiOptions = aiOptions;
            _casterExportService = casterExportService;
            _playerViewTemplateService = playerViewTemplateService;
        }

        public async Task<IEnumerable<ViewModels.Msel>> GetAsync(MselGet queryParameters, CancellationToken ct)
        {
            IQueryable<MselEntity> msels = null;

            // filter based on user
            if (!String.IsNullOrEmpty(queryParameters.UserId))
            {
                Guid userId;
                Guid.TryParse(queryParameters.UserId, out userId);
                msels = _context.Msels
                    .Where(m => m.CreatedBy == userId);
            }
            // filter based on team
            if (!String.IsNullOrEmpty(queryParameters.TeamId))
            {
                Guid teamId;
                Guid.TryParse(queryParameters.TeamId, out teamId);
                var mselId = (await _context.Teams
                    .SingleOrDefaultAsync(t => t.Id == teamId)).MselId;
                if (msels == null)
                {
                    msels = _context.Msels
                        .Where(m => mselId == m.Id);
                }
                else
                {
                    msels = msels.Where(m => mselId == m.Id);
                }
            }
            // filter based on description
            if (!String.IsNullOrEmpty(queryParameters.Description))
            {
                if (msels == null)
                {
                    msels = _context.Msels.Where(sm => sm.Description.Contains(queryParameters.Description));
                }
                else
                {
                    msels = msels.Where(sm => sm.Description.Contains(queryParameters.Description));
                }
            }
            if (msels == null)
            {
                msels = _context.Msels;
            }

            return (await msels.ToListAsync()).Select(x => x.ToMsel()).ToList();
        }

        public async Task<IEnumerable<ViewModels.Msel>> GetMineAsync(bool hasViewMselsPermission, bool hasCreateMselsPermission, CancellationToken ct)
        {
            var userId = _user.GetId();
            return await GetUserMselsAsync(userId, false, hasViewMselsPermission, hasCreateMselsPermission, ct);
        }

        public async Task<IEnumerable<ViewModels.Msel>> GetUserMselsAsync(Guid userId, bool hasManageUsersPermission, bool hasViewMselsPermission, bool hasCreateMselsPermission, CancellationToken ct)
        {
            var currentUserId = _user.GetId();
            if (currentUserId != userId && !hasManageUsersPermission)
                throw new ForbiddenException();
            // get the user's units
            var unitIdList = await _context.UnitUsers
                .Where(tu => tu.UserId == userId)
                .Select(tu => tu.UnitId)
                .ToListAsync(ct);
            // get the units' msels
            var unitMselList = await _context.MselUnits
                .Where(mu => unitIdList.Contains(mu.UnitId) && mu.Msel.Status != MselItemStatus.Archived)
                .Include(mu => mu.Msel.UserMselRoles.Where(r => r.UserId == userId))
                .Select(mu => mu.Msel)
                .ToListAsync(ct);
            // always include msels created by user
            var myMselList = await _context.Msels
                .Where(m => m.CreatedBy == userId && m.Status != MselItemStatus.Archived)
                .Include(m => m.UserMselRoles.Where(r => r.UserId == userId))
                .ToListAsync(ct);
            // also include all templates, if user can view all msels or can create msels (so they can copy from templates)
            if (hasViewMselsPermission || hasCreateMselsPermission)
            {
                var templateList = await _context.Msels
                    .Where(m => m.IsTemplate && m.CreatedBy != userId && m.Status != MselItemStatus.Archived)
                    .Include(m => m.UserMselRoles.Where(r => r.UserId == userId))
                    .ToListAsync(ct);
                myMselList.AddRange(templateList);
            }
            // combine lists
            var mselList = unitMselList.Union(myMselList).OrderBy(m => m.Name).ToList();
            // clear the list, if the list only has templates and the user has neither view nor create msel permission
            if (!myMselList.Any(m => !m.IsTemplate) && !hasViewMselsPermission && !hasCreateMselsPermission)
            {
                mselList = mselList.Where(m => !m.IsTemplate).ToList();
            }
            var result = mselList.Select(x => x.ToMsel()).ToList();
            foreach (var m in result) EnsureCreatorOwnerRole(m);
            return result;
        }

        public async Task<ViewModels.Msel> GetAsync(Guid id, bool hasSystemPermission, CancellationToken ct)
        {
            if (
                    !hasSystemPermission &&
                    !(await MselViewRequirement.IsMet(_user.GetId(), id, _context))
               )
            {
                var mselCheck = await _context.Msels.FindAsync(id);
                if (mselCheck == null)
                    throw new EntityNotFoundException<MselEntity>("MSEL not found " + id);
                if (!mselCheck.IsTemplate)
                    throw new ForbiddenException();
            }

            var mselEntity = await _context.Msels
                .Include(m => m.MselUnits)
                .ThenInclude(t => t.Unit)
                .Include(m => m.Teams)
                .ThenInclude(t => t.TeamUsers)
                .ThenInclude(tu => tu.User)
                .Include(m => m.UserMselRoles.Where(r => r.UserId == _user.GetId()))
                .AsSplitQuery()
                .SingleOrDefaultAsync(sm => sm.Id == id, ct);
            if (mselEntity == null)
                throw new EntityNotFoundException<MselEntity>("MSEL not found " + id);
            var msel = mselEntity.ToMsel();
            EnsureCreatorOwnerRole(msel);
            // add the needed parameters for Gallery integration
            if (msel.UseGallery)
            {
                msel.GalleryArticleParameters = Enum.GetNames(typeof(GalleryArticleParameter)).ToList();
                msel.GallerySourceTypes = Enum.GetNames(typeof(GallerySourceType)).ToList();
                msel.GalleryItemStatuses = Enum.GetNames(typeof(GalleryItemStatus)).ToList();
            }

            return msel;
        }

        public async Task<ViewModels.Msel> CreateAsync(ViewModels.MselCreate msel, CancellationToken ct)
        {
            if (IsPipelineStatus(msel.Status))
                throw new ConflictException($"A MSEL cannot be created with status {msel.Status}, which only the integration pipeline sets.");

            // the push deploys this directory as the service account, so only accept one the user can view in Caster
            if (msel.CasterDirectoryId != null)
                await _casterService.GetDirectoryAsync((Guid)msel.CasterDirectoryId, ct);

            // the push clones this view template as the service account, so only accept a template the user can view in Player
            var templateName = msel.PlayerViewTemplateId == null ? null
                : (await _playerViewTemplateService.GetTemplateAsync((Guid)msel.PlayerViewTemplateId, ct)).Name;

            // the integration IDs and status are not part of the request, so a new MSEL starts with none
            var mselEntity = msel.ToEntity();
            mselEntity.PlayerViewTemplateName = templateName;
            mselEntity.Id = msel.Id != Guid.Empty ? msel.Id : Guid.NewGuid();
            (mselEntity.ArticleMarking, mselEntity.ArticleMarkingText) = ArticleMarkings.CleanRequested(msel.ArticleMarking, msel.ArticleMarkingText);
            mselEntity.CreatedBy = _user.GetId();

            _context.Msels.Add(mselEntity);
            await _context.SaveChangesAsync(ct);

            return await GetAsync(mselEntity.Id, true, ct);
        }

        public async Task<ViewModels.Msel> CopyAsync(Guid mselId, bool hasViewMselsPermission, bool hasEditMselsPermission, CancellationToken ct)
        {
            if (!await _context.Msels.AnyAsync(m => m.Id == mselId, ct))
                throw new EntityNotFoundException<MselEntity>("MSEL not found with ID=" + mselId.ToString());

            // a copy hands over the whole MSEL, hidden events and all, so the caller must contribute to it: a
            // participant is shown only the Exercise View. The caller already holds CreateMsels, which is what
            // lets them copy a template.
            if (!hasViewMselsPermission && !(await MselContributorRequirement.IsMet(_user.GetId(), mselId, true, _context)))
                throw new ForbiddenException();

            // The copy carries the MSEL's own scoring model, which a contributor may read. It carries the copy of the
            // MSEL's Caster directory only for a caller who may read its files (CasterExportService.GetAsync), and its
            // automation tasks' secrets only for one who may edit its tasks, since the caller owns the copy and could
            // read or use them there.
            var userId = _user.GetId();
            var mayEditSource = hasEditMselsPermission ||
                await MselOwnerRequirement.IsMet(userId, mselId, _context) ||
                await MselEditorRequirement.IsMet(userId, mselId, _context);
            var newMselEntity = await privateMselCopyAsync(mselId, null, ct, keepCasterCopy: mayEditSource, keepTaskSecrets: mayEditSource);
            var msel = newMselEntity.ToMsel();
            // add the needed parameters for Gallery integration
            if (msel.UseGallery)
            {
                msel.GalleryArticleParameters = Enum.GetNames(typeof(GalleryArticleParameter)).ToList();
                msel.GallerySourceTypes = Enum.GetNames(typeof(GallerySourceType)).ToList();
                msel.GalleryItemStatuses = Enum.GetNames(typeof(GalleryItemStatus)).ToList();
            }
            return msel;
        }

        private async Task<MselEntity> privateMselCopyAsync(Guid mselId, Guid? currentUserTeamId, CancellationToken ct, bool keepCasterCopy,
            bool keepTaskSecrets)
        {
            var mselEntity = await LoadMselGraphAsync(mselId, ct);
            if (!keepCasterCopy)
                mselEntity.CasterExport = null;
            // The copy's owner could edit a task and test it with the source's passwords, keys and headers, so they
            // keep them only if they could already edit the source; otherwise each one is entered again in the copy.
            if (!keepTaskSecrets)
                foreach (var task in mselEntity.ScenarioEvents.SelectMany(se => se.AutomationTasks))
                    task.SecretParameters = null;
            ClearAiBuild(mselEntity);
            return await privateMselCopyAsync(mselEntity, currentUserTeamId, ct);
        }

        // An unfinished AI build names the source's scenario events, teams and pages, which a copy or an imported file gives
        // new ids, so it cannot be continued there; and a file must not set the build's state. The copy is a MSEL as it is now.
        private static void ClearAiBuild(MselEntity mselEntity)
        {
            mselEntity.AiDraft = null;
            mselEntity.AiDraftStage = null;
        }

        // the whole MSEL, untracked, ready to be given new IDs and saved as a copy
        private async Task<MselEntity> LoadMselGraphAsync(Guid mselId, CancellationToken ct)
        {
            var mselEntity = await _context.Msels
                .AsNoTracking()
                .Include(m => m.DataFields)
                .ThenInclude(df => df.DataOptions)
                .Include(m => m.ScenarioEvents)
                .ThenInclude(se => se.DataValues)
                .Include(m => m.ScenarioEvents)
                .ThenInclude(se => se.AutomationTasks)
                .Include(m => m.Teams)
                .ThenInclude(t => t.TeamUsers)
                .Include(m => m.Teams)
                .ThenInclude(t => t.UserTeamRoles)
                .Include(m => m.Teams)
                .ThenInclude(t => t.TeamCompetencies)
                .Include(m => m.Moves)
                .Include(m => m.Organizations)
                .Include(m => m.Networks)
                .ThenInclude(n => n.Links)
                .Include(m => m.Hosts)
                .ThenInclude(h => h.Interfaces)
                .Include(m => m.Hosts)
                .ThenInclude(h => h.Links)
                .Include(m => m.Cards)
                .ThenInclude(c => c.CardTeams)
                .Include(m => m.CiteActions)
                .Include(m => m.CiteDuties)
                .Include(m => m.PlayerApplications)
                .ThenInclude(pa => pa.PlayerApplicationTeams)
                .Include(m => m.PlayerFiles)
                .ThenInclude(f => f.PlayerFileTeams)
                .Include(m => m.MselCompetencies)
                .Include(m => m.MselTechniques)
                .Include(m => m.Pages)
                .Include(m => m.ScoringModel)
                .ThenInclude(sm => sm.Categories)
                .ThenInclude(c => c.Options)
                .Include(m => m.CasterExport)
                .ThenInclude(e => e.Directories)
                .ThenInclude(d => d.Files)
                .AsSplitQuery()
                .SingleOrDefaultAsync(m => m.Id == mselId);
            if (mselEntity == null)
                throw new EntityNotFoundException<MselEntity>("MSEL not found with ID=" + mselId.ToString());

            return mselEntity;
        }

        /// <summary>
        /// The copy's networks and hosts, under new ids, linked to the copy's teams and organizations and on the
        /// copy's networks. They are first held to what a save is (RangeRules.ValidateImported), so a file that a save
        /// would refuse is refused with a message. A link to a team or organization the file does not have is
        /// dropped, as the file's other links to a copy are.
        /// </summary>
        private static void CopyRange(MselEntity mselEntity, Dictionary<Guid, Guid> newGuidValues)
        {
            mselEntity.Networks ??= [];
            mselEntity.Hosts ??= [];
            RangeRules.ValidateImported(mselEntity.Networks, mselEntity.Hosts);
            var networkIds = new Dictionary<Guid, Guid>();
            foreach (var network in mselEntity.Networks)
            {
                networkIds[network.Id] = Guid.NewGuid();
                network.Id = networkIds[network.Id];
                network.MselId = mselEntity.Id;
                network.Msel = null;
                network.CreatedBy = mselEntity.CreatedBy;
                network.Interfaces = new HashSet<HostInterfaceEntity>();
                network.Links = network.Links
                    .Where(l => (l.TeamId.HasValue && newGuidValues.ContainsKey(l.TeamId.Value)) || (l.OrganizationId.HasValue && newGuidValues.ContainsKey(l.OrganizationId.Value)))
                    .Select(l => new NetworkLinkEntity
                    {
                        Id = Guid.NewGuid(),
                        NetworkId = network.Id,
                        TeamId = l.TeamId.HasValue ? newGuidValues[l.TeamId.Value] : null,
                        OrganizationId = l.OrganizationId.HasValue ? newGuidValues[l.OrganizationId.Value] : null
                    })
                    .ToList();
            }
            foreach (var host in mselEntity.Hosts)
            {
                host.Id = Guid.NewGuid();
                host.MselId = mselEntity.Id;
                host.Msel = null;
                host.CreatedBy = mselEntity.CreatedBy;
                host.Interfaces = host.Interfaces
                    .Where(i => networkIds.ContainsKey(i.NetworkId))
                    .Select(i => new HostInterfaceEntity { Id = Guid.NewGuid(), HostId = host.Id, NetworkId = networkIds[i.NetworkId], Address = i.Address })
                    .ToList();
                host.Links = host.Links
                    .Where(l => (l.TeamId.HasValue && newGuidValues.ContainsKey(l.TeamId.Value)) || (l.OrganizationId.HasValue && newGuidValues.ContainsKey(l.OrganizationId.Value)))
                    .Select(l => new HostLinkEntity
                    {
                        Id = Guid.NewGuid(),
                        HostId = host.Id,
                        TeamId = l.TeamId.HasValue ? newGuidValues[l.TeamId.Value] : null,
                        OrganizationId = l.OrganizationId.HasValue ? newGuidValues[l.OrganizationId.Value] : null
                    })
                    .ToList();
            }
        }

        /// <summary>
        /// The copy's Player files, under new ids, given to the copy's teams. They are first held to what an upload is
        /// (PlayerFileService), so an imported file cannot store more than an upload could. A link to a team the file
        /// does not have is dropped, as the file's other links to a copy are. Returns the old id of each file with its new one.
        /// </summary>
        private static Dictionary<Guid, Guid> CopyPlayerFiles(MselEntity mselEntity, Dictionary<Guid, Guid> newGuidValues)
        {
            mselEntity.PlayerFiles ??= [];
            var fileIds = new Dictionary<Guid, Guid>();
            long total = 0;
            foreach (var file in mselEntity.PlayerFiles)
            {
                file.Data ??= [];
                if (file.Data.Length > PlayerFileService.MaxFileBytes)
                    throw new BadRequestException($"The Player file {file.Name} is larger than {PlayerFileService.MaxFileBytes / (1024 * 1024)} MB.");
                total += file.Data.LongLength;
                if (total > PlayerFileService.MaxTotalBytes)
                    throw new BadRequestException($"A MSEL's Player files can total at most {PlayerFileService.MaxTotalBytes / (1024 * 1024)} MB.");
                file.Name = PlayerFileService.CheckName(file.Name, false);
                file.Size = file.Data.LongLength;
                file.ContentType = PlayerFileService.ContentTypeFor(file.Name);
                fileIds[file.Id] = Guid.NewGuid();
                file.Id = fileIds[file.Id];
                file.MselId = mselEntity.Id;
                file.Msel = null;
                file.CreatedBy = mselEntity.CreatedBy;
                file.PlayerFileTeams = (file.PlayerFileTeams ?? [])
                    .Where(t => newGuidValues.ContainsKey(t.TeamId))
                    .Select(t => newGuidValues[t.TeamId])
                    .Distinct()
                    .Select(teamId => new PlayerFileTeamEntity { Id = Guid.NewGuid(), PlayerFileId = file.Id, TeamId = teamId })
                    .ToList();
            }
            return fileIds;
        }

        private async Task<MselEntity> privateMselCopyAsync(MselEntity mselEntity, Guid? currentUserTeamId, CancellationToken ct, bool keepName = false, Guid? newId = null)
        {
            var newGuidValues = new Dictionary<Guid, Guid>();
            var currentUserId = _user.GetId();
            var username = (await _context.Users.SingleOrDefaultAsync(u => u.Id == currentUserId)).Name;
            // the image is stored apart from the MSEL, so copy it here; a source with no image, or whose
            // date points at none, gives a copy with none (ImportJsonAsync clears the file's date first)
            var sourceImage = mselEntity.ImageDateModified == null ? null :
                await _context.MselImages.AsNoTracking().SingleOrDefaultAsync(i => i.MselId == mselEntity.Id, ct);
            mselEntity.ImageDateModified = sourceImage == null ? null : mselEntity.ImageDateModified;
            mselEntity.Id = newId ?? Guid.NewGuid();
            mselEntity.CreatedBy = currentUserId;
            if (!keepName)
                mselEntity.Name = mselEntity.Name + " - " + username;
            mselEntity.IsTemplate = false;
            mselEntity.GalleryCollectionId = null;
            mselEntity.GalleryExhibitId = null;
            mselEntity.CiteEvaluationId = null;
            mselEntity.PlayerViewId = null;
            mselEntity.CasterWorkspaceId = null;
            mselEntity.CasterRunId = null;
            mselEntity.Status = MselItemStatus.Pending;
            // a copy has not been deployed, so it is at no move
            mselEntity.CurrentMoveNumber = null;
            mselEntity.CurrentGroupNumber = null;
            mselEntity.CurrentGroupStartedAt = null;
            mselEntity.AutomationPaused = false;
            // copy DataFields
            foreach (var dataField in mselEntity.DataFields)
            {
                // save the old data field ID cross reference
                newGuidValues[dataField.Id] = Guid.NewGuid();
                // set new data field values
                var newDataFieldId = newGuidValues[dataField.Id];
                newGuidValues[dataField.Id] = newDataFieldId;
                dataField.Id = newDataFieldId;
                dataField.MselId = mselEntity.Id;
                dataField.Msel = null;
                dataField.CreatedBy = mselEntity.CreatedBy;
                // copy DataOptions
                foreach (var dataOption in dataField.DataOptions)
                {
                    // save the old data option ID cross reference
                    newGuidValues[dataOption.Id] = Guid.NewGuid();
                    // set new data option values
                    dataOption.Id = newGuidValues[dataOption.Id];
                    dataOption.DataFieldId = dataField.Id;
                    dataOption.DataField = null;
                    dataOption.CreatedBy = mselEntity.CreatedBy;
                }
            }
            // copy Moves
            foreach (var move in mselEntity.Moves)
            {
                // save the old move ID cross reference
                newGuidValues[move.Id] = Guid.NewGuid();
                // set new move values
                move.Id = newGuidValues[move.Id];
                move.MselId = mselEntity.Id;
                move.Msel = null;
                move.CreatedBy = mselEntity.CreatedBy;
            }
            // copy Msel Pages; a Player application can link to one by its ID
            var pageIds = new Dictionary<Guid, Guid>();
            foreach (var page in mselEntity.Pages)
            {
                // save the old page ID cross reference
                newGuidValues[page.Id] = Guid.NewGuid();
                // set new page values
                pageIds[page.Id] = newGuidValues[page.Id];
                page.Id = newGuidValues[page.Id];
                page.MselId = mselEntity.Id;
                page.Msel = null;
            }
            // copy Teams
            foreach (var team in mselEntity.Teams)
            {
                // save the old Team ID cross reference
                var oldTeamId = team.Id;
                newGuidValues[oldTeamId] = Guid.NewGuid();
                var addUser = oldTeamId == currentUserTeamId;
                // update the team information
                team.Id = newGuidValues[team.Id];
                team.MselId = mselEntity.Id;
                team.Msel = null;
                team.CreatedBy = mselEntity.CreatedBy;
                // copy TeamUsers
                foreach (var teamUser in team.TeamUsers)
                {
                    addUser = addUser && teamUser.UserId != currentUserId;
                    teamUser.Id = Guid.NewGuid();
                    teamUser.TeamId = team.Id;
                    teamUser.Team = null;
                    teamUser.User = null;
                }
                // copy TeamUserRoles
                foreach (var userTeamRole in team.UserTeamRoles)
                {
                    userTeamRole.Id = Guid.NewGuid();
                    userTeamRole.TeamId = team.Id;
                    userTeamRole.Team = null;
                    userTeamRole.User = null;
                }
                foreach (var teamCompetency in team.TeamCompetencies)
                {
                    teamCompetency.Id = Guid.NewGuid();
                    teamCompetency.TeamId = team.Id;
                    teamCompetency.Team = null;
                    teamCompetency.Competency = null;
                }
                // add current user to the indicated team
                // and give inviter role
                if (addUser)
                {
                    team.TeamUsers.Add(new TeamUserEntity { TeamId = team.Id, UserId = currentUserId });
                    team.UserTeamRoles.Add(new UserTeamRoleEntity { TeamId = team.Id, UserId = currentUserId, Role = "Submitter" });
                }
            }
            // copy Organizations
            foreach (var organization in mselEntity.Organizations)
            {
                // save the old organization ID cross reference
                newGuidValues[organization.Id] = Guid.NewGuid();
                // set new organization values
                organization.Id = newGuidValues[organization.Id];
                organization.MselId = mselEntity.Id;
                organization.Msel = null;
                organization.CreatedBy = mselEntity.CreatedBy;
            }
            CopyRange(mselEntity, newGuidValues);
            // copy MSEL competency assignments
            foreach (var mselCompetency in mselEntity.MselCompetencies)
            {
                mselCompetency.Id = Guid.NewGuid();
                mselCompetency.MselId = mselEntity.Id;
                mselCompetency.Msel = null;
                mselCompetency.Competency = null;
            }
            // copy the MSEL's technique pool
            foreach (var mselTechnique in mselEntity.MselTechniques)
            {
                mselTechnique.Id = Guid.NewGuid();
                mselTechnique.MselId = mselEntity.Id;
                mselTechnique.Msel = null;
                mselTechnique.Technique = null;
            }
            // copy Gallery Cards
            foreach (var card in mselEntity.Cards)
            {
                // save the old card ID cross reference
                newGuidValues[card.Id] = Guid.NewGuid();
                // set new card values
                card.Id = newGuidValues[card.Id];
                card.MselId = mselEntity.Id;
                card.Msel = null;
                card.CreatedBy = mselEntity.CreatedBy;
                card.GalleryId = null;
                foreach (var cardTeam in card.CardTeams)
                {
                    cardTeam.Id = Guid.NewGuid();
                    cardTeam.CardId = card.Id;
                    cardTeam.Card = null;
                    cardTeam.TeamId = newGuidValues[cardTeam.TeamId];
                    cardTeam.Team = null;
                }
            }
            // copy CITE Duties
            foreach (var citeDuty in mselEntity.CiteDuties)
            {
                citeDuty.Id = Guid.NewGuid();
                citeDuty.MselId = mselEntity.Id;
                citeDuty.Msel = null;
                citeDuty.TeamId = newGuidValues[(Guid)citeDuty.TeamId];
                citeDuty.Team = null;
                citeDuty.CreatedBy = mselEntity.CreatedBy;
            }
            // copy CITE Actions
            foreach (var citeAction in mselEntity.CiteActions)
            {
                citeAction.Id = Guid.NewGuid();
                citeAction.MselId = mselEntity.Id;
                citeAction.Msel = null;
                citeAction.TeamId = newGuidValues[(Guid)citeAction.TeamId];
                citeAction.Team = null;
                citeAction.CreatedBy = mselEntity.CreatedBy;
            }
            // copy Player Files; a Player application can link to one by its ID, as to a page
            var fileIds = CopyPlayerFiles(mselEntity, newGuidValues);
            // copy Player Applications
            foreach (var playerApplication in mselEntity.PlayerApplications)
            {
                playerApplication.Id = Guid.NewGuid();
                playerApplication.MselId = mselEntity.Id;
                foreach (var (oldPageId, newPageId) in pageIds.Concat(fileIds))
                    playerApplication.Url = playerApplication.Url?.Replace(oldPageId.ToString(), newPageId.ToString(), StringComparison.OrdinalIgnoreCase);
                playerApplication.Msel = null;
                // a MSEL's application is never a template, whatever an imported file says
                playerApplication.IsTemplate = false;
                playerApplication.CreatedBy = mselEntity.CreatedBy;
                foreach (var playerApplicationTeam in playerApplication.PlayerApplicationTeams)
                {
                    playerApplicationTeam.Id = Guid.NewGuid();
                    playerApplicationTeam.PlayerApplicationId = playerApplication.Id;
                    playerApplicationTeam.PlayerApplication = null;
                    playerApplicationTeam.TeamId = newGuidValues[playerApplicationTeam.TeamId];
                    playerApplicationTeam.Team = null;
                }
            }
            // copy ScenarioEvents
            var competencyFieldIds = mselEntity.DataFields
                .Where(df => df.DataType == DataFieldType.Competency)
                .Select(df => df.Id)
                .ToHashSet();
            // the events' automation tasks are copied apart from the graph, since one can trigger a task of another event
            var copiedTasks = new List<(AutomationTaskEntity, Guid)>();
            foreach (var scenarioEventEntity in mselEntity.ScenarioEvents)
            {
                var tasks = scenarioEventEntity.AutomationTasks.ToList();
                scenarioEventEntity.AutomationTasks = new HashSet<AutomationTaskEntity>();
                ScenarioEventReplaceIds(scenarioEventEntity, mselEntity.Id, mselEntity.DateCreated, mselEntity.CreatedBy, newGuidValues, competencyFieldIds);
                copiedTasks.AddRange(tasks.Select(t => (t, scenarioEventEntity.Id)));
            }
            // copy the MSEL's own scoring model
            if (mselEntity.ScoringModel != null)
                MselScoringModelService.AssignIds(mselEntity.ScoringModel, mselEntity.Id, mselEntity.CreatedBy);
            // copy the MSEL's copy of its Caster directory
            if (mselEntity.CasterExport != null)
                CasterExportService.AssignIds(mselEntity.CasterExport, mselEntity.Id, mselEntity.CreatedBy);

            _context.Msels.Add(mselEntity);
            _context.AutomationTasks.AddRange(AutomationTaskCopier.Copy(copiedTasks, mselEntity.Id, mselEntity.CreatedBy));
            if (sourceImage != null)
            {
                _context.MselImages.Add(new MselImageEntity { MselId = mselEntity.Id, Data = sourceImage.Data, ContentType = sourceImage.ContentType });
            }
            _context.SkipEventPublishing = true;
            await _context.SaveChangesAsync(ct);
            _context.SkipEventPublishing = false;

            // get the new MSEL to return
            mselEntity = await _context.Msels
                .Include(m => m.Teams)
                .ThenInclude(t => t.TeamUsers)
                .ThenInclude(tu => tu.User)
                .AsSplitQuery()
                .SingleOrDefaultAsync(sm => sm.Id == mselEntity.Id, ct);

            return mselEntity;
        }

        /// <summary>
        /// Ensures the MSEL creator always has an Owner role in the view model,
        /// without persisting a record that could be accidentally deleted.
        /// </summary>
        private void EnsureCreatorOwnerRole(ViewModels.Msel msel)
        {
            if (msel == null || msel.CreatedBy == Guid.Empty) return;
            var creatorId = msel.CreatedBy;
            if (!msel.UserMselRoles.Any(r => r.UserId == creatorId && r.Role == MselRole.Owner))
            {
                msel.UserMselRoles.Add(new ViewModels.UserMselRole
                {
                    Id = Guid.Empty,
                    MselId = msel.Id,
                    UserId = creatorId,
                    Role = MselRole.Owner
                });
            }
        }

        private void ScenarioEventReplaceIds(
            ScenarioEventEntity scenarioEventEntity,
            Guid mselId,
            DateTime dateCreated,
            Guid createdBy,
            Dictionary<Guid, Guid> newGuidValues,
            ISet<Guid> competencyFieldIds)
        {
            scenarioEventEntity.Id = Guid.NewGuid();
            scenarioEventEntity.MselId = mselId;
            scenarioEventEntity.Msel = null;
            scenarioEventEntity.Inject = null;
            scenarioEventEntity.InjectId = null;
            scenarioEventEntity.CreatedBy = createdBy;
            // copy DataValues
            foreach (var dataValue in scenarioEventEntity.DataValues)
            {
                dataValue.Id = Guid.NewGuid();
                dataValue.ScenarioEventId = scenarioEventEntity.Id;
                dataValue.ScenarioEvent = null;
                dataValue.DataFieldId = newGuidValues[dataValue.DataFieldId];
                dataValue.DataField = null;
                dataValue.CreatedBy = createdBy;
                // substitute new Guid value for any old Guid value. A Competency field's value is a competency
                // code, not an id of this MSEL, even when the framework's codes look like Guids.
                Guid oldGuidValue;
                if (!competencyFieldIds.Contains(dataValue.DataFieldId) && Guid.TryParse(dataValue.Value, out oldGuidValue))
                {
                    try
                    {
                        dataValue.Value = newGuidValues[oldGuidValue].ToString();
                    }
                    catch (System.Exception)
                    {
                        dataValue.Value = null;
                    }
                }
            }
        }

        public async Task<ViewModels.Msel> UpdateAsync(Guid id, ViewModels.MselEdit msel, bool hasSystemPermission, CancellationToken ct)
        {
            var mselToUpdate = await _context.Msels.SingleOrDefaultAsync(v => v.Id == id, ct);
            if (mselToUpdate == null)
                throw new EntityNotFoundException<Msel>();

            // user must be a Content Developer or a MSEL owner
            if (!hasSystemPermission && !(await MselOwnerRequirement.IsMet(_user.GetId(), id, _context)))
                throw new ForbiddenException();

            // the integration pipeline owns its statuses, both moving into them and moving out of them
            if (msel.Status != mselToUpdate.Status && (IsPipelineStatus(msel.Status) || IsPipelineStatus(mselToUpdate.Status)))
                throw new ConflictException($"The MSEL status cannot be changed from {mselToUpdate.Status} to {msel.Status}. Only the integration pipeline sets Pushing, Pulling and Deployed, and moves a MSEL out of them.");

            // the integrations were built from these settings, and nothing rebuilds them but a pull and a new push
            if (HasIntegrations(mselToUpdate) && IntegrationSettingsChanged(msel, mselToUpdate))
                throw new ConflictException("The integration settings cannot be changed while the MSEL is pushed, or is being pushed or pulled. Remove Integrations first.");

            // a MSEL that authors its own scoring model pushes that one, so it cannot link a CITE model as well
            if (msel.CiteScoringModelId != null && msel.CiteScoringModelId != mselToUpdate.CiteScoringModelId &&
                await _context.MselScoringModels.AnyAsync(sm => sm.MselId == id, ct))
                throw new ConflictException("The MSEL has its own scoring model. Remove it before linking a CITE scoring model.");

            // the push builds the evaluation from this scoring model as the service account, so only accept one the
            // user can read in full in CITE
            var linkChanged = msel.CiteScoringModelId != mselToUpdate.CiteScoringModelId;
            var linkedName = linkChanged && msel.CiteScoringModelId != null
                ? (await CiteScoringModelAccess.GetViewableAsync(_citeApiClient, (Guid)msel.CiteScoringModelId, ct)).Description
                : mselToUpdate.CiteScoringModelName;

            // the push deploys this directory as the service account, so only accept one the user can view in Caster
            if (msel.CasterDirectoryId != null && msel.CasterDirectoryId != mselToUpdate.CasterDirectoryId)
                await _casterService.GetDirectoryAsync((Guid)msel.CasterDirectoryId, ct);

            // the push clones this view template as the service account, so only accept a template the user can view in Player
            var templateName = mselToUpdate.PlayerViewTemplateName;
            if (msel.PlayerViewTemplateId != null && msel.PlayerViewTemplateId != mselToUpdate.PlayerViewTemplateId)
                templateName = (await _playerViewTemplateService.GetTemplateAsync((Guid)msel.PlayerViewTemplateId, ct)).Name;

            // a copy of the directory the MSEL linked before is not the topology of the one it links now
            if (msel.CasterDirectoryId != null && msel.CasterDirectoryId != mselToUpdate.CasterDirectoryId)
            {
                var staleCopy = await _context.MselCasterExports.SingleOrDefaultAsync(e => e.MselId == id, ct);
                if (staleCopy != null)
                    _context.MselCasterExports.Remove(staleCopy);
            }

            // okay to update this msel
            msel.ApplyTo(mselToUpdate);
            mselToUpdate.CiteScoringModelName = msel.CiteScoringModelId == null ? null : linkedName;
            mselToUpdate.PlayerViewTemplateName = msel.PlayerViewTemplateId == null ? null : templateName;
            (mselToUpdate.ArticleMarking, mselToUpdate.ArticleMarkingText) = ArticleMarkings.CleanRequested(msel.ArticleMarking, msel.ArticleMarkingText);
            mselToUpdate.ModifiedBy = _user.GetId();

            _context.Msels.Update(mselToUpdate);
            await _context.SaveChangesAsync(ct);

            return await GetAsync(mselToUpdate.Id, true, ct);
        }

        private static bool IsPipelineStatus(MselItemStatus status) =>
            status == MselItemStatus.Pushing || status == MselItemStatus.Pulling || status == MselItemStatus.Deployed;

        // a failed push leaves its partial integrations, and a failed pull leaves what it could not remove
        internal static bool HasIntegrations(MselEntity msel) =>
            IsPipelineStatus(msel.Status) ||
            msel.PlayerViewId != null ||
            msel.GalleryCollectionId != null ||
            msel.GalleryExhibitId != null ||
            msel.CiteEvaluationId != null ||
            msel.CasterWorkspaceId != null;

        private static bool IntegrationSettingsChanged(ViewModels.MselEdit msel, MselEntity stored) =>
            msel.UsePlayer != stored.UsePlayer ||
            msel.UseGallery != stored.UseGallery ||
            msel.UseCite != stored.UseCite ||
            msel.CiteScoringModelId != stored.CiteScoringModelId ||
            msel.PlayerViewTemplateId != stored.PlayerViewTemplateId ||
            msel.UseCaster != stored.UseCaster ||
            msel.CasterDirectoryId != stored.CasterDirectoryId;

        public async Task<ViewModels.Msel> AddUserMselRoleAsync(Guid mselId, Guid userId, MselRole mselRole, bool hasSystemPermission, CancellationToken ct)
        {
            var msel = await _context.Msels.SingleOrDefaultAsync(v => v.Id == mselId, ct);
            if (msel == null)
                throw new EntityNotFoundException<MselEntity>();

            // user must be a Content Developer or a MSEL owner
            if (!hasSystemPermission && !(await MselOwnerRequirement.IsMet(_user.GetId(), msel.Id, _context)))
                throw new ForbiddenException();

            if (await _context.UserMselRoles.AnyAsync(umr => umr.UserId == userId && umr.MselId == mselId && umr.Role == mselRole))
                throw new ArgumentException("User/MSEL/Role already exists.");

            var userMeslRole = new UserMselRoleEntity(userId, mselId, mselRole);
            userMeslRole.Id = Guid.NewGuid();
            userMeslRole.CreatedBy = _user.GetId();
            _context.UserMselRoles.Add(userMeslRole);
            // change the MSEL modified info
            msel.ModifiedBy = _user.GetId();
            await _context.SaveChangesAsync(ct);

            return await GetAsync(mselId, true, ct);
        }

        public async Task<ViewModels.Msel> RemoveUserMselRoleAsync(Guid mselId, Guid userId, MselRole mselRole, bool hasSystemPermission, CancellationToken ct)
        {
            var msel = await _context.Msels.SingleOrDefaultAsync(v => v.Id == mselId, ct);
            if (msel == null)
                throw new EntityNotFoundException<MselEntity>();

            // user must be a Content Developer or a MSEL owner
            if (!hasSystemPermission && !(await MselOwnerRequirement.IsMet(_user.GetId(), msel.Id, _context)))
                throw new ForbiddenException();

            var item = await _context.UserMselRoles.FirstOrDefaultAsync(umr => umr.UserId == userId && umr.MselId == mselId && umr.Role == mselRole);
            if (item == null)
                throw new EntityNotFoundException<UserMselRoleEntity>();

            _context.UserMselRoles.Remove(item);
            // change the MSEL modified info
            msel.ModifiedBy = _user.GetId();
            await _context.SaveChangesAsync(ct);

            return await GetAsync(mselId, true, ct);
        }

        public async Task<bool> DeleteAsync(Guid id, bool hasSystemPermission, CancellationToken ct)
        {
            // user must be a Content Developer or a MSEL owner
            if (!hasSystemPermission && !(await MselOwnerRequirement.IsMet(_user.GetId(), id, _context)))
                throw new ForbiddenException();

            // delete the MSEL
            var mselToDelete = await _context.Msels.SingleOrDefaultAsync(v => v.Id == id, ct);
            if (mselToDelete == null)
                throw new EntityNotFoundException<Msel>();

            // The pull below is queued and this row is gone before it runs, so it would find nothing to
            // pull. Losing a Player view that way is untidy; losing a Caster workspace leaves VMs running.
            if (mselToDelete.CasterWorkspaceId != null)
                throw new ConflictException($"MSEL {id} has a deployed Caster workspace. Remove its integrations before deleting it.");

            // pull integrations if there are any
            if (mselToDelete.Status == MselItemStatus.Deployed)
            {
                await PullIntegrationsAsync(id, MselItemStatus.Approved, true, ct);
            }

            _context.Msels.Remove(mselToDelete);
            await _context.SaveChangesAsync(ct);

            return true;
        }

        public async Task<Msel> UploadXlsxAsync(FileForm form, CancellationToken ct)
        {
            var mselEntity = await createMselFromXlsxFile(form.ToUpload, null, ct);

            return mselEntity.ToMsel();
        }

        public async Task<Msel> ReplaceAsync(MselFileForm form, Guid mselId, bool hasSystemPermission, CancellationToken ct)
        {
            // user must be a Content Developer or a MSEL owner
            if (!hasSystemPermission && !(await MselOwnerRequirement.IsMet(_user.GetId(), mselId, _context)))
                throw new ForbiddenException();

            if (form.MselId != null && form.MselId != mselId)
                throw new ArgumentException("The mselId from the URL (" + mselId.ToString() + ") does not match the mselId supplied with the form (" + form.MselId.ToString() + ").");

            var mselEntity = await _context.Msels
                .Include(m => m.DataFields)
                .SingleOrDefaultAsync(m => m.Id == mselId);
            if (mselEntity == null)
                throw new EntityNotFoundException<MselEntity>("The MSEL does not exist to be replaced.  " + mselId.ToString());

            // start a transaction, because we will make changes as we go that may need rolled back
            await _context.Database.BeginTransactionAsync();
            // update the existing MSEL
            mselEntity = await createMselFromXlsxFile(form.ToUpload, mselEntity, ct);
            await _context.Database.CommitTransactionAsync(ct);

            return mselEntity.ToMsel();
        }

        public async Task<Tuple<MemoryStream, string>> DownloadXlsxAsync(Guid mselId, bool hasSystemPermission, bool hasCreateMselsPermission, CancellationToken ct)
        {
            var msel = await _context.Msels
                .Where(f => f.Id == mselId)
                .SingleOrDefaultAsync(ct);
            if (msel == null)
                throw new EntityNotFoundException<MselEntity>();
            // the export holds every event and data value, hidden or not, so it is for the MSEL's contributors,
            // not its participants, who are shown only the Exercise View
            if (!hasSystemPermission && !(await MselContributorRequirement.IsMet(_user.GetId(), mselId, hasCreateMselsPermission, _context)))
                throw new ForbiddenException();
            var filename = msel.Name.ToLower().EndsWith(".xlsx") ? msel.Name : msel.Name + ".xlsx";

            // get the MSEL data into a DataTable
            var scenarioEventList = await _context.ScenarioEvents
                .Where(n => n.MselId == mselId)
                .OrderBy(se => se.DeltaSeconds)
                .ToListAsync(ct);
            var dataTable = await GetMselDataAsync(mselId, scenarioEventList, ct);

            // Track system columns (these don't have DataField/DataValue entities). Derived from the
            // same helper GetMselDataAsync used, so the two views of the sheet cannot disagree.
            var dataFieldNames = await _context.DataFields
                .Where(df => df.MselId == mselId)
                .Select(df => df.Name)
                .ToListAsync(ct);
            var systemColumns = GetSystemColumns(msel, dataFieldNames).Select(c => c.Name).ToHashSet();

            // create the xlsx file in memory
            MemoryStream memoryStream = new MemoryStream();
            using (SpreadsheetDocument document = SpreadsheetDocument.Create(memoryStream, SpreadsheetDocumentType.Workbook))
            {
                // create the workbook
                WorkbookPart workbookPart = document.AddWorkbookPart();
                workbookPart.Workbook = new Workbook();

                // create the style sheet
                Dictionary<string, int> uniqueStyles = await GetUniqueStylesAsync(mselId, ct);
                WorkbookStylesPart workbookStylesPart = workbookPart.AddNewPart<WorkbookStylesPart>();
                workbookStylesPart.Stylesheet = CreateStylesheet(uniqueStyles.OrderBy(uc => uc.Value).Select(uc => uc.Key).ToList());
                workbookStylesPart.Stylesheet.Save();

                // create the worksheet with sheet data
                WorksheetPart worksheetPart = workbookPart.AddNewPart<WorksheetPart>();
                var sheetData = new SheetData();
                worksheetPart.Worksheet = new Worksheet(sheetData);
                Sheets sheets = workbookPart.Workbook.AppendChild(new Sheets());
                Sheet sheet = new Sheet() { Id = workbookPart.GetIdOfPart(worksheetPart), SheetId = 1, Name = "Sheet1" };
                sheets.Append(sheet);

                // add the header row
                Row headerRow = new Row();
                if (msel.HeaderRowMetadata != null && msel.HeaderRowMetadata.Length > 0)
                {
                    Double height;
                    double.TryParse(msel.HeaderRowMetadata, out height);
                    headerRow.Height = height;
                    headerRow.CustomHeight = true;
                }
                headerRow.RowIndex = 1;
                // add the cells to the header row
                Columns columns = new Columns();
                foreach (System.Data.DataColumn column in dataTable.Columns)
                {
                    Double width = 10;
                    string cellMetadata = null;

                    if (!systemColumns.Contains(column.ColumnName))
                    {
                        var dataField = await _context.DataFields
                            .Where(df => df.MselId == mselId && df.Name == column.ColumnName)
                            .FirstOrDefaultAsync();
                        if (dataField != null)
                        {
                            double.TryParse(dataField.ColumnMetadata, out width);
                            cellMetadata = dataField.CellMetadata;
                        }
                    }

                    columns.Append(new Column()
                    {
                        Min = (UInt32)(column.Ordinal + 1),
                        Max = (UInt32)(column.Ordinal + 1),
                        Width = width == 0 ? 10 : width,
                        CustomWidth = true
                    });

                    Cell cell = new Cell();
                    cell.DataType = CellValues.String;
                    cell.CellValue = new CellValue(column.ColumnName);
                    cell.CellReference = GetCellReference(column.Ordinal + 1, (int)headerRow.RowIndex.Value);
                    cell.StyleIndex = cellMetadata != null && cellMetadata.Length > 0 ? (UInt32)uniqueStyles[cellMetadata] : 0;
                    headerRow.AppendChild(cell);
                }
                worksheetPart.Worksheet.InsertAt(columns, 0);
                sheetData.AppendChild(headerRow);

                // add a row for each ScenarioEvent contained in a dataTable row
                for (var i = 0; i < dataTable.Rows.Count; i++)
                {
                    // create the row
                    DataRow dsrow = dataTable.Rows[i];
                    Row newRow = new Row();
                    if (!String.IsNullOrEmpty(scenarioEventList[i].RowMetadata))
                    {
                        Double height;
                        if (double.TryParse(scenarioEventList[i].RowMetadata.Split(",")[0], out height) && height > 15)
                        {
                            newRow.Height = height;
                            newRow.CustomHeight = true;
                        }
                    }
                    newRow.RowIndex = (uint)(i + 2);  // the header row is RowIndex 1
                    // add the cells for this row
                    foreach (System.Data.DataColumn column in dataTable.Columns)
                    {
                        Cell cell = new Cell();
                        var stringValue = dsrow[column.ColumnName].ToString();

                        if (systemColumns.Contains(column.ColumnName))
                        {
                            // System column - no DataField/DataValue entities
                            cell.StyleIndex = 0;
                            if (!string.IsNullOrWhiteSpace(stringValue))
                            {
                                cell.DataType = CellValues.String;
                                cell.CellValue = new CellValue(stringValue);
                            }
                            cell.CellReference = GetCellReference(column.Ordinal + 1, (int)newRow.RowIndex.Value);
                            newRow.AppendChild(cell);
                            continue;
                        }

                        var dataField = await _context.DataFields
                            .Where(df => df.MselId == mselId && df.Name == column.ColumnName)
                            .FirstOrDefaultAsync();
                        var dataValue = await _context.DataValues
                            .Where(dv => dv.ScenarioEventId == scenarioEventList[i].Id && dv.DataFieldId == dataField.Id)
                            .FirstOrDefaultAsync();
                        var cellMetadata = dataValue != null ? dataValue.CellMetadata : null;
                        cell.StyleIndex = String.IsNullOrEmpty(cellMetadata) ? 0 : (UInt32)uniqueStyles[cellMetadata];
                        // handle differences between data types
                        if (!string.IsNullOrWhiteSpace(stringValue))
                        {
                            var metadataParts = cellMetadata == null ? new string[0] : cellMetadata.Split(",");
                            var dataFieldType = metadataParts.Count() >= 3 ? (DataFieldType)int.Parse(metadataParts[3]) : DataFieldType.String;
                            // a value that doesn't fit its type, such as a team in a DateTime field, is written as
                            // text, since a typed cell holding text is a workbook Excel has to repair
                            if (!ServiceUtilities.FitsCellType(dataFieldType, stringValue))
                            {
                                dataFieldType = DataFieldType.String;
                            }
                            switch (dataFieldType)
                            {
                                case DataFieldType.DateTime:
                                    cell.DataType = CellValues.Date;
                                    cell.CellValue = new CellValue(ServiceUtilities.ToCellDateTime(stringValue));
                                    break;
                                case DataFieldType.Boolean:
                                    cell.DataType = CellValues.Boolean;
                                    cell.CellValue = new CellValue(stringValue);
                                    break;
                                case DataFieldType.Double:
                                case DataFieldType.Integer:
                                    cell.CellValue = new CellValue(stringValue);
                                    break;
                                default:
                                    if (ContainsHtml(stringValue))
                                    {
                                        cell.DataType = CellValues.InlineString;
                                        cell.Append(HtmlToInlineString(stringValue));
                                    }
                                    else
                                    {
                                        cell.DataType = CellValues.String;
                                        cell.CellValue = new CellValue(stringValue);
                                    }
                                    break;
                            }
                        }
                        cell.CellReference = GetCellReference(column.Ordinal + 1, (int)newRow.RowIndex.Value);
                        newRow.AppendChild(cell);
                    }
                    sheetData.AppendChild(newRow);
                }
                workbookPart.Workbook.Save();
            }
            //reset the stream position to the start of the stream
            memoryStream.Seek(0, SeekOrigin.Begin);

            return System.Tuple.Create(memoryStream, filename);
        }

        private async Task<MselEntity> createMselFromXlsxFile(IFormFile uploadItem, MselEntity msel, CancellationToken ct)
        {
            using (SpreadsheetDocument doc = SpreadsheetDocument.Open(uploadItem.OpenReadStream(), false))
            {
                //create the object for workbook part
                WorkbookPart workbookPart = doc.WorkbookPart;
                Sheets sheetCollection = workbookPart.Workbook.GetFirstChild<Sheets>();

                //statement to get the worksheet object by using the sheet id
                Worksheet worksheet = ((WorksheetPart)workbookPart.GetPartById(sheetCollection.GetFirstChild<Sheet>().Id)).Worksheet;
                SheetData sheetData = (SheetData)worksheet.GetFirstChild<SheetData>();
                var headerRow = sheetData.GetFirstChild<Row>();
                var columns = worksheet.GetFirstChild<Columns>();
                if (msel == null)
                {
                    var userId = _user.GetId();
                    // create the MSEL entity
                    msel = new MselEntity()
                    {
                        Id = Guid.NewGuid(),
                        Name = uploadItem.FileName.Replace(".xlsx", ""),
                        Description = "Uploaded from " + uploadItem.FileName,
                        Status = MselItemStatus.Pending,
                        IsTemplate = false,
                        HeaderRowMetadata = headerRow.Height != null ? headerRow.Height.Value.ToString() : "",
                        CreatedBy = userId,
                        DataFields = new List<DataFieldEntity>()
                    };
                    await _context.Msels.AddAsync(msel, ct);
                }
                else
                {
                    var mselScenarioEvents = _context.ScenarioEvents
                         .Where(se => se.MselId == msel.Id);
                    _context.ScenarioEvents.RemoveRange(mselScenarioEvents);
                    await _context.SaveChangesAsync(ct);
                }
                // create the data fields
                var sheetLayout = CreateDataFields(msel, headerRow, workbookPart, columns);
                await _context.SaveChangesAsync(ct);
                // remove the header row from the sheet data before creating the scenario events
                sheetData.RemoveChild<Row>(headerRow);
                // create the sceanrio events and data values
                await CreateScenarioEventsAsync(msel.Id, sheetData, workbookPart, msel.DataFields, sheetLayout);
                KeepTextOutOfImportedDateTimeFields(msel.DataFields);
            }
            await _context.SaveChangesAsync(ct);
            return msel;
        }

        /// <summary>
        /// Keeps text out of a DateTime field. A column formatted as dates in Excel can still hold a team
        /// or a name in some rows, and a DateTime field shows its values as dates, so a field left holding
        /// text becomes a String field. The type it had before the values were read is no help, since an
        /// Integer, Double or Boolean field can't hold text either. The cells holding text are recorded as
        /// String too, so the export writes them as text rather than as dates.
        /// </summary>
        private void KeepTextOutOfImportedDateTimeFields(IEnumerable<DataFieldEntity> dataFields)
        {
            var dateTimeFieldIds = dataFields
                .Where(df => df.DataType == DataFieldType.DateTime)
                .Select(df => df.Id)
                .ToHashSet();
            var textValuesByField = _context.DataValues.Local
                .Where(dv => dateTimeFieldIds.Contains(dv.DataFieldId) &&
                    !string.IsNullOrWhiteSpace(dv.Value) && !ServiceUtilities.IsDateTimeValue(dv.Value))
                .ToLookup(dv => dv.DataFieldId);
            foreach (var dataField in dataFields.Where(df => textValuesByField.Contains(df.Id)))
            {
                dataField.DataType = DataFieldType.String;
                foreach (var dataValue in textValuesByField[dataField.Id])
                {
                    // cell metadata is "color,tint,weight,type", and the type is always the last part
                    var metadata = dataValue.CellMetadata ?? "";
                    var lastComma = metadata.LastIndexOf(',');
                    if (lastComma >= 0)
                    {
                        dataValue.CellMetadata = metadata[..(lastComma + 1)] + (int)DataFieldType.String;
                    }
                }
            }
        }

        /// <summary>
        /// Reads the header row, reconciling it with the MSEL's Data Fields, and returns where each
        /// column ended up. The layout is needed because a sheet's columns are no longer guaranteed
        /// to line up with Data Field display orders: the export also writes system columns, which
        /// are part of the sheet but are not Data Fields.
        /// </summary>
        private SheetLayout CreateDataFields(MselEntity msel, Row headerRow, WorkbookPart workbookPart, Columns columns)
        {
            var layout = new SheetLayout();
            var existingDataFields = msel.DataFields.ToList();
            var displayOrder = 1;
            var headerColumnIndex = 0;
            var verifyDataFields = msel.DataFields.Count > 0;
            foreach (Cell thecurrentcell in headerRow)
            {
                headerColumnIndex++;
                var columnIndex = thecurrentcell.CellReference != null
                    ? GetColumnIndex(thecurrentcell.CellReference.Value)
                    : headerColumnIndex;
                string currentcellvalue = string.Empty;
                // All DataFields are initialized as String data types
                // this DataType can changed based on the data values found in this column
                DataFieldType cellDataType = DataFieldType.String;

                // get the cell value
                if (thecurrentcell.DataType != null)
                {
                    var id = 0;
                    if (thecurrentcell.DataType == CellValues.SharedString && Int32.TryParse(thecurrentcell.InnerText, out id))
                    {
                        SharedStringItem item = workbookPart.SharedStringTablePart.SharedStringTable.Elements<SharedStringItem>().ElementAt(id);
                        if (item.Text != null)
                        {
                            currentcellvalue = item.Text.Text;
                        }
                        else if (item.InnerText != null)
                        {
                            currentcellvalue = item.InnerText;
                        }
                        else if (item.InnerXml != null)
                        {
                            currentcellvalue = item.InnerXml;
                        }
                    }
                    else
                    {
                        currentcellvalue = thecurrentcell.InnerText;
                    }
                }
                else
                {
                    currentcellvalue = thecurrentcell.InnerText;
                }

                // System columns are written by the export but are not Data Fields, so they must not
                // be turned into one (nor rejected as an unknown heading). They are recognized by
                // name unless the MSEL already has a Data Field of that name, in which case the
                // user's own column wins — the export applies the same precedence.
                var headingName = currentcellvalue.Trim();
                if (IsSystemColumnName(headingName) && !existingDataFields.Any(df => df.Name.Trim() == headingName))
                {
                    if (headingName == SystemColumnTime)
                    {
                        layout.TimeColumnIndex = columnIndex;
                    }
                    // deliberately does not advance displayOrder — this column is not a Data Field
                    continue;
                }

                // get the cell style and save it to the cell metadata and column metadata
                if (!string.IsNullOrEmpty(currentcellvalue))
                {
                    int cellStyleIndex;
                    if (thecurrentcell.StyleIndex == null)
                    {
                        cellStyleIndex = 0;
                    }
                    else
                    {
                        cellStyleIndex = (int)thecurrentcell.StyleIndex.Value;
                    }
                    WorkbookStylesPart styles = (WorkbookStylesPart)workbookPart.WorkbookStylesPart;
                    CellFormat cellFormat = (CellFormat)styles.Stylesheet.CellFormats.ChildElements[cellStyleIndex];
                    Fill fill = (Fill)styles.Stylesheet.Fills.ChildElements[(int)cellFormat.FillId.Value];
                    PatternFill patternFill = fill.PatternFill;
                    var cellColor = "";
                    double cellTint = 0.0;
                    var pfType = patternFill.PatternType;
                    var colorType = (ColorType)patternFill.ForegroundColor;
                    if (colorType != null)
                    {
                        if (colorType.Rgb != null)
                        {
                            cellColor = colorType.Rgb.Value;
                        }
                        else if (colorType.Theme != null)
                        {
                            cellColor = ((DocumentFormat.OpenXml.Drawing.Color2Type)workbookPart.ThemePart.Theme.ThemeElements.ColorScheme.ChildElements[(int)colorType.Theme.Value]).RgbColorModelHex.Val;
                        }
                        cellTint = colorType.Tint == null ? 0.0 : colorType.Tint.Value;
                    }
                    var columnMetadata = "0.0";
                    if (columns != null)
                    {
                        var column = (Column)columns.ChildElements.FirstOrDefault(ce => columnIndex >= ((Column)ce).Min.Value && columnIndex <= ((Column)ce).Max.Value);
                        columnMetadata = column == null || column.Width == null ? "0.0" : column.Width.Value.ToString();
                    }
                    if (verifyDataFields)
                    {
                        var dataField = msel.DataFields.SingleOrDefault(df => df.Name.Trim() == currentcellvalue.Trim());
                        if (dataField == null)
                        {
                            throw new DataException($"The xlsx file column heading '{currentcellvalue}' does not exist in the current Data Fields.");
                        }
                        else if (dataField.DisplayOrder != displayOrder)
                        {
                            throw new DataException($"The xlsx file column heading '{currentcellvalue}' is not in the same order as in the current Data Fields.");
                        }
                        layout.DataFieldColumns[dataField.Id] = columnIndex;
                    }
                    else
                    {
                        // create and store the DataField
                        var dataField = new DataFieldEntity()
                        {
                            Id = Guid.NewGuid(),
                            MselId = msel.Id,
                            Name = currentcellvalue.Trim(),
                            DataType = cellDataType,
                            DisplayOrder = displayOrder,
                            IsChosenFromList = false,
                            OnScenarioEventList = true,
                            OnExerciseView = true,
                            OnFacilitatorView = true,
                            CellMetadata = ServiceUtilities.CellMetadata(cellColor, cellTint, "bold", cellDataType),
                            ColumnMetadata = columnMetadata
                        };
                        msel.DataFields.Add(dataField);
                        layout.DataFieldColumns[dataField.Id] = columnIndex;
                    }
                }
                displayOrder++;
            }

            return layout;
        }

        private int GetColumnIndex(string columnRef)
        {
            if (string.IsNullOrEmpty(columnRef)) throw new ArgumentNullException("columnName");

            columnRef = columnRef.ToUpperInvariant();

            int columnIndex = 0;

            for (int i = 0; i < columnRef.Length; i++)
            {
                if (columnRef[i] >= 'A' && columnRef[i] <= 'Z')
                {
                    columnIndex *= 26;
                    columnIndex += (columnRef[i] - 'A' + 1);
                }
            }

            return columnIndex;
        }

        private async Task CreateScenarioEventsAsync(Guid mselId, SheetData dataRows, WorkbookPart workbookPart, ICollection<DataFieldEntity> dataFields, SheetLayout layout)
        {
            foreach (Row dataRow in dataRows)
            {
                var cellColor = "";
                var cells = dataRow.Elements<Cell>();
                var cellReference = GetCellReference(1, (int)dataRow.RowIndex.Value);
                var cell = cells.FirstOrDefault(c => c.CellReference == cellReference);
                double cellTint = 0.0;
                if (cell != null)
                {
                    // get the cell format from the style index
                    int cellStyleIndex;
                    if (cell.StyleIndex == null)
                    {
                        cellStyleIndex = 0;
                    }
                    else
                    {
                        cellStyleIndex = (int)cell.StyleIndex.Value;
                    }
                    WorkbookStylesPart styles = (WorkbookStylesPart)workbookPart.WorkbookStylesPart;
                    CellFormat cellFormat = (CellFormat)styles.Stylesheet.CellFormats.ChildElements[cellStyleIndex];
                    Fill fill = (Fill)styles.Stylesheet.Fills.ChildElements[(int)cellFormat.FillId.Value];
                    PatternFill patternFill = fill.PatternFill;
                    var pfType = patternFill.PatternType;
                    var colorType = (ColorType)patternFill.ForegroundColor;
                    if (colorType != null)
                    {
                        if (colorType.Rgb != null)
                        {
                            cellColor = colorType.Rgb.Value;
                        }
                        else if (colorType.Theme != null)
                        {
                            var themeChild = (DocumentFormat.OpenXml.Drawing.Color2Type)workbookPart.ThemePart.Theme.ThemeElements.ColorScheme.ChildElements[(int)colorType.Theme.Value];
                            cellColor = themeChild.RgbColorModelHex == null ? "" : themeChild.RgbColorModelHex.Val;
                        }
                        cellTint = colorType.Tint == null ? 0.0 : colorType.Tint.Value;
                    }
                    Font font = (Font)styles.Stylesheet.Fonts.ChildElements[(int)cellFormat.FontId.Value];
                    var fontWeight = font.Bold == null ? "normal" : "bold";
                }
                var rowMetadata = dataRow.Height != null ? dataRow.Height.Value.ToString() : "";
                rowMetadata = rowMetadata + "," + GetTintedColor(cellColor, cellTint);
                var rowIndex = (int)dataRow.RowIndex.Value - 1;     // header row was index 1
                // The Time column holds the event's real schedule, so read it back rather than
                // inventing one — an exported MSEL that is imported again must keep its timings.
                // Only when the sheet has no usable Time value is there nothing to schedule from,
                // and then one minute per row at least preserves the order of the rows.
                var deltaSeconds = rowIndex * 60;
                if (layout.TimeColumnIndex.HasValue)
                {
                    var timeCellReference = GetCellReference(layout.TimeColumnIndex.Value, (int)dataRow.RowIndex.Value);
                    var timeCell = cells.FirstOrDefault(c => c.CellReference == timeCellReference);
                    if (TryParseDeltaSeconds(GetCellText(timeCell, workbookPart), out var parsedDeltaSeconds))
                    {
                        deltaSeconds = parsedDeltaSeconds;
                    }
                }
                var scenarioEvent = new ScenarioEventEntity()
                {
                    Id = Guid.NewGuid(),
                    MselId = mselId,
                    ScenarioEventType = EventType.Inject,
                    DeltaSeconds = deltaSeconds,
                    RowMetadata = rowMetadata
                };
                await _context.ScenarioEvents.AddAsync(scenarioEvent);
                await CreateDataValuesAsync(scenarioEvent, dataRow, workbookPart, dataFields, layout);
            }
        }

        private async Task CreateDataValuesAsync(ScenarioEventEntity scenarioEvent, Row dataRow, WorkbookPart workbookPart, ICollection<DataFieldEntity> dataFields, SheetLayout layout)
        {
            // loop through each DataField
            var cells = dataRow.Elements<Cell>();
            foreach (var dataField in dataFields)
            {
                string currentCellValue = string.Empty;
                string cellMetadata = ",0,normal," + (int)dataField.DataType;
                // Use the column this field was actually found in. Its DisplayOrder is an ordering
                // among Data Fields, which stops matching the spreadsheet column as soon as the
                // sheet also carries a system column. A field with no column in the sheet keeps the
                // same outcome as an empty cell: an empty DataValue.
                Cell cell = null;
                if (layout.DataFieldColumns.TryGetValue(dataField.Id, out var dataFieldColumnIndex))
                {
                    var cellReference = GetCellReference(dataFieldColumnIndex, (int)dataRow.RowIndex.Value);
                    cell = cells.FirstOrDefault(c => c.CellReference == cellReference);
                }
                if (cell != null)
                {
                    // get the cell format from the style index
                    int cellStyleIndex;
                    if (cell.StyleIndex == null)
                    {
                        cellStyleIndex = 0;
                    }
                    else
                    {
                        cellStyleIndex = (int)cell.StyleIndex.Value;
                    }
                    WorkbookStylesPart styles = (WorkbookStylesPart)workbookPart.WorkbookStylesPart;
                    CellFormat cellFormat = (CellFormat)styles.Stylesheet.CellFormats.ChildElements[cellStyleIndex];

                    // get the cell data type and value
                    DataFieldType dataFieldType = DataFieldType.String;
                    if (cell.DataType != null)
                    {
                        switch (cell.DataType.Value)
                        {
                            case CellValues.SharedString:
                                int id;
                                if (Int32.TryParse(cell.InnerText, out id))
                                {
                                    SharedStringItem item = workbookPart.SharedStringTablePart.SharedStringTable.Elements<SharedStringItem>().ElementAt(id);
                                    if (item.Text != null)
                                    {
                                        currentCellValue = item.Text.Text;
                                    }
                                    else if (item.InnerText != null)
                                    {
                                        currentCellValue = item.InnerText;
                                    }
                                    else if (item.InnerXml != null)
                                    {
                                        currentCellValue = item.InnerXml;
                                    }
                                }
                                break;
                            case CellValues.Boolean:
                                dataFieldType = DataFieldType.Boolean;
                                currentCellValue = cell.CellValue.Text;
                                break;
                            case CellValues.Number:
                                dataFieldType = DataFieldType.Double;
                                currentCellValue = cell.CellValue.Text;
                                break;
                            case CellValues.Date:
                                dataFieldType = DataFieldType.DateTime;
                                currentCellValue = cell.CellValue.Text;
                                break;
                            case CellValues.InlineString:
                                if (cell.InlineString != null)
                                {
                                    currentCellValue = InlineStringToHtml(cell.InlineString);
                                }
                                else if (cell.CellValue != null)
                                {
                                    currentCellValue = cell.CellValue.Text;
                                }
                                break;
                            case CellValues.String:
                            default:
                                currentCellValue = cell.CellValue != null ? cell.CellValue.Text : cell.InnerText;
                                break;
                        }
                    }
                    else
                    {
                        currentCellValue = cell.InnerText;
                    }
                    if (cellFormat.ApplyNumberFormat != null && cellFormat.ApplyNumberFormat && cellFormat.NumberFormatId != null)
                    {
                        int numberFormatId = (int)cellFormat.NumberFormatId.Value;
                        dataFieldType = GetDataFieldDataTypeFromCellNumberFormat(numberFormatId);
                    }
                    if (dataFieldType != DataFieldType.String && dataFieldType != dataField.DataType)
                    {
                        dataField.DataType = dataFieldType;
                    }
                    if (dataFieldType == DataFieldType.DateTime)
                    {
                        try
                        {
                            var dateTime = DateTime.FromOADate(double.Parse(currentCellValue, CultureInfo.InvariantCulture));
                            currentCellValue = dateTime.TimeOfDay == TimeSpan.Zero
                                ? dateTime.ToString("M/d/yyyy", CultureInfo.InvariantCulture)
                                : dateTime.ToString("M/d/yyyy H:mm", CultureInfo.InvariantCulture);
                        }
                        catch (System.Exception)
                        {
                            // value is not a valid date, so just use the value
                        }
                    }
                    Fill fill = (Fill)styles.Stylesheet.Fills.ChildElements[(int)cellFormat.FillId.Value];
                    PatternFill patternFill = fill.PatternFill;
                    var cellColor = "";
                    double cellTint = 0.0;
                    var pfType = patternFill.PatternType;
                    var colorType = (ColorType)patternFill.ForegroundColor;
                    if (colorType != null)
                    {
                        if (colorType.Rgb != null)
                        {
                            cellColor = colorType.Rgb.Value;
                        }
                        else if (colorType.Theme != null)
                        {
                            var themeChild = (DocumentFormat.OpenXml.Drawing.Color2Type)workbookPart.ThemePart.Theme.ThemeElements.ColorScheme.ChildElements[(int)colorType.Theme.Value];
                            cellColor = themeChild.RgbColorModelHex == null ? "" : themeChild.RgbColorModelHex.Val;
                        }
                        cellTint = colorType.Tint == null ? 0.0 : colorType.Tint.Value;
                    }
                    Font font = (Font)styles.Stylesheet.Fonts.ChildElements[(int)cellFormat.FontId.Value];
                    var fontWeight = font.Bold == null ? "normal" : "bold";
                    cellMetadata = ServiceUtilities.CellMetadata(cellColor, cellTint, fontWeight, dataField.DataType);
                }

                var dataValue = new DataValueEntity()
                {
                    Id = Guid.NewGuid(),
                    ScenarioEventId = scenarioEvent.Id,
                    DataFieldId = dataField.Id,
                    Value = currentCellValue,
                    CellMetadata = cellMetadata
                };
                await _context.DataValues.AddAsync(dataValue);
            }
        }

        private async Task<DataTable> GetMselDataAsync(Guid mselId, List<ScenarioEventEntity> scenarioEventList, CancellationToken ct)
        {
            var msel = await _context.Msels
                .Where(m => m.Id == mselId)
                .SingleOrDefaultAsync(ct);

            // create data table to hold all of the scenarioEvent data
            DataTable dataTable = new DataTable();
            dataTable.Clear();
            // get all data fields
            var dataFieldList = await _context.DataFields
                .Where(df => df.MselId == mselId)
                .OrderBy(df => df.DisplayOrder)
                .ToListAsync(ct);

            // Build combined list of columns (data fields + system fields) sorted by display order
            var allColumns = new List<(string Name, int DisplayOrder, bool IsSystem)>();
            foreach (var df in dataFieldList)
            {
                allColumns.Add((df.Name, df.DisplayOrder, false));
            }
            var systemColumns = GetSystemColumns(msel, dataFieldList.Select(df => df.Name).ToList());
            foreach (var systemColumn in systemColumns)
            {
                allColumns.Add((systemColumn.Name, systemColumn.DisplayOrder, true));
            }
            var systemColumnNames = systemColumns.Select(c => c.Name).ToHashSet();
            allColumns = allColumns.OrderBy(c => c.DisplayOrder).ToList();

            foreach (var col in allColumns)
            {
                dataTable.Columns.Add(col.Name);
            }

            // Load moves for move number calculation
            var moves = await _context.Moves
                .Where(m => m.MselId == mselId)
                .OrderBy(m => m.DeltaSeconds)
                .ThenBy(m => m.MoveNumber)
                .ToListAsync(ct);

            // Load cards for GUID-to-name resolution
            var cards = await _context.Cards
                .Where(c => c.MselId == mselId)
                .ToListAsync(ct);
            var cardMap = cards.ToDictionary(c => c.Id.ToString(), c => c.Name);
            var cardFieldIds = new HashSet<Guid>(
                dataFieldList.Where(df => df.DataType == DataFieldType.Card).Select(df => df.Id));

            // Compute move and group numbers (mirroring UI logic)
            var moveAndGroupNumbers = ComputeMoveAndGroupNumbers(scenarioEventList, moves);

            // add a row for each scenarioEvent
            foreach (var scenarioEvent in scenarioEventList)
            {
                var dataRow = dataTable.NewRow();
                var dataValueList = await _context.DataValues
                    .Where(dv => dv.ScenarioEventId == scenarioEvent.Id)
                    .OrderBy(dv => dv.DataField.DisplayOrder)
                    .Select(dv => new { Name = dv.DataField.Name, Value = dv.Value, DataFieldId = dv.DataFieldId })
                    .ToListAsync(ct);
                foreach (var dataValue in dataValueList)
                {
                    var displayValue = dataValue.Value;
                    // Resolve Card GUIDs to card names
                    if (cardFieldIds.Contains(dataValue.DataFieldId) &&
                        !string.IsNullOrEmpty(displayValue) &&
                        cardMap.ContainsKey(displayValue))
                    {
                        displayValue = cardMap[displayValue];
                    }
                    dataRow[dataValue.Name] = displayValue;
                }
                // Populate system columns
                if (systemColumnNames.Contains(SystemColumnTime))
                {
                    dataRow[SystemColumnTime] = FormatDeltaSeconds(scenarioEvent.DeltaSeconds);
                }
                if (systemColumnNames.Contains(SystemColumnMove) && moveAndGroupNumbers.ContainsKey(scenarioEvent.Id))
                {
                    var moveNumber = moveAndGroupNumbers[scenarioEvent.Id].Item1;
                    dataRow[SystemColumnMove] = moveNumber >= 0 ? moveNumber.ToString() : "";
                }
                if (systemColumnNames.Contains(SystemColumnGroup) && moveAndGroupNumbers.ContainsKey(scenarioEvent.Id))
                {
                    dataRow[SystemColumnGroup] = moveAndGroupNumbers[scenarioEvent.Id].Item2.ToString();
                }
                dataTable.Rows.Add(dataRow);
            }

            return dataTable;
        }

        // Columns the xlsx carries that are not Data Fields. Both the export and the import key off
        // these names, so they have to agree — hence the constants.
        private const string SystemColumnTime = "Time";
        private const string SystemColumnMove = "Move";
        private const string SystemColumnGroup = "Group";

        private static bool IsSystemColumnName(string name) =>
            name == SystemColumnTime || name == SystemColumnMove || name == SystemColumnGroup;

        /// <summary>
        /// The system columns to write into an exported sheet, with the display order each takes
        /// among the Data Field columns.
        /// </summary>
        /// <remarks>
        /// Time is always written. It is the only system column whose value cannot be recomputed
        /// from the sheet — Move and Group are derived from the events' own ordering — so omitting
        /// it makes an export/import round trip silently lose every event's schedule. Move and
        /// Group stay opt-in, as before.
        ///
        /// A Data Field of the same name takes precedence: it is the user's own column, and
        /// DataTable throws on a duplicate column name. The import applies the same precedence, so
        /// a MSEL whose fields shadow a system name round-trips as plain Data Fields.
        /// </remarks>
        private static List<(string Name, int DisplayOrder)> GetSystemColumns(MselEntity msel, ICollection<string> dataFieldNames)
        {
            var takenNames = dataFieldNames.Select(n => n == null ? string.Empty : n.Trim()).ToHashSet();
            var systemColumns = new List<(string Name, int DisplayOrder)>();
            if (!takenNames.Contains(SystemColumnTime))
                systemColumns.Add((SystemColumnTime, msel.TimeDisplayOrder));
            if (msel.ShowMoveOnScenarioEventList && !takenNames.Contains(SystemColumnMove))
                systemColumns.Add((SystemColumnMove, msel.MoveDisplayOrder));
            if (msel.ShowGroupOnScenarioEventList && !takenNames.Contains(SystemColumnGroup))
                systemColumns.Add((SystemColumnGroup, msel.GroupDisplayOrder));
            return systemColumns;
        }

        /// <summary>
        /// Reads a Time column value back into seconds — the inverse of <see cref="FormatDeltaSeconds"/>.
        /// Anything that is not in that format is refused rather than guessed at, leaving the caller
        /// to fall back to row order.
        /// </summary>
        private static bool TryParseDeltaSeconds(string value, out int deltaSeconds)
        {
            deltaSeconds = 0;
            if (string.IsNullOrWhiteSpace(value))
                return false;

            var text = value.Trim();
            var sign = 1;
            if (text.StartsWith("-"))
            {
                sign = -1;
                text = text.Substring(1).Trim();
            }
            else if (text.StartsWith("+"))
            {
                text = text.Substring(1).Trim();
            }

            // an optional leading day count, as written for anything a day or more out
            var days = 0;
            var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2)
            {
                if (!int.TryParse(parts[0], out days) || days < 0)
                    return false;
                text = parts[1];
            }
            else if (parts.Length == 1)
            {
                text = parts[0];
            }
            else
            {
                return false;
            }

            var hoursMinutesSeconds = text.Split(':');
            if (hoursMinutesSeconds.Length != 3)
                return false;
            if (!int.TryParse(hoursMinutesSeconds[0], out var hours) || hours < 0)
                return false;
            if (!int.TryParse(hoursMinutesSeconds[1], out var minutes) || minutes < 0)
                return false;
            if (!int.TryParse(hoursMinutesSeconds[2], out var seconds) || seconds < 0)
                return false;

            var total = (long)days * 86400 + (long)hours * 3600 + (long)minutes * 60 + seconds;
            if (total > int.MaxValue)
                return false;

            deltaSeconds = sign * (int)total;
            return true;
        }

        /// <summary>
        /// The text of a cell, resolving the shared string table. Enough for the system columns,
        /// which are always written as plain strings.
        /// </summary>
        private static string GetCellText(Cell cell, WorkbookPart workbookPart)
        {
            if (cell == null)
                return string.Empty;

            if (cell.DataType != null && cell.DataType == CellValues.SharedString &&
                int.TryParse(cell.InnerText, out var sharedStringId) &&
                workbookPart.SharedStringTablePart != null)
            {
                var item = workbookPart.SharedStringTablePart.SharedStringTable
                    .Elements<SharedStringItem>().ElementAtOrDefault(sharedStringId);
                if (item == null)
                    return string.Empty;
                return item.Text != null ? item.Text.Text : item.InnerText;
            }

            return cell.CellValue != null ? cell.CellValue.Text : cell.InnerText;
        }

        /// <summary>
        /// Where each column of an imported sheet ended up, so values can be read from the column a
        /// heading was actually found in rather than from an assumed position.
        /// </summary>
        private sealed class SheetLayout
        {
            public Dictionary<Guid, int> DataFieldColumns { get; } = new Dictionary<Guid, int>();
            public int? TimeColumnIndex { get; set; }
        }

        private string FormatDeltaSeconds(int deltaSeconds)
        {
            var prefix = deltaSeconds >= 0 ? "+ " : "- ";
            var absDelta = Math.Abs(deltaSeconds);
            var days = absDelta / 86400;
            var remaining = absDelta % 86400;
            var hours = remaining / 3600;
            var minutes = (remaining % 3600) / 60;
            var seconds = remaining % 60;
            if (days > 0)
                return $"{prefix}{days} {hours:D2}:{minutes:D2}:{seconds:D2}";
            return $"{prefix}{hours:D2}:{minutes:D2}:{seconds:D2}";
        }

        private Dictionary<Guid, System.Tuple<int, int>> ComputeMoveAndGroupNumbers(
            List<ScenarioEventEntity> scenarioEvents, List<MoveEntity> moves)
        {
            var result = new Dictionary<Guid, System.Tuple<int, int>>();
            int m = -1;
            int group = 0;
            int groupSeconds = -1;

            foreach (var se in scenarioEvents)
            {
                while (m + 1 < moves.Count && se.DeltaSeconds >= moves[m + 1].DeltaSeconds)
                {
                    m++;
                    group = 0;
                    groupSeconds = -1;
                }
                if (se.DeltaSeconds > groupSeconds)
                {
                    group++;
                    groupSeconds = se.DeltaSeconds;
                }

                var moveNumber = m < 0 || moves.Count == 0 ? -1 : moves[m].MoveNumber;
                result[se.Id] = System.Tuple.Create(moveNumber, group);
            }

            return result;
        }

        private async Task<Dictionary<string, int>> GetUniqueStylesAsync(Guid mselId, CancellationToken ct)
        {
            var uniqueStyles = new Dictionary<string, int>();
            var dataFields = await _context.DataFields
                .Where(df => df.MselId == mselId)
                .ToListAsync();
            var dataFieldStyles = dataFields.Where(df => df.CellMetadata != null).DistinctBy(df => df.CellMetadata).Select(df => df.CellMetadata);
            var dataFieldIds = dataFields.Select(df => df.Id);
            var dataValueStyles = await _context.DataValues
                .Where(dv => dataFieldIds.Contains(dv.DataFieldId) && dv.CellMetadata != null)
                .Select(dv => dv.CellMetadata)
                .ToListAsync();
            var allStyles = dataFieldStyles.Union(dataValueStyles);
            foreach (var style in allStyles)
            {
                uniqueStyles[style] = uniqueStyles.Count + 1;
            }

            return uniqueStyles;
        }

        private Stylesheet CreateStylesheet(List<string> uniqueStyles)
        {
            Stylesheet stylesheet = new Stylesheet() { MCAttributes = new MarkupCompatibilityAttributes() { Ignorable = "x14ac" } };
            stylesheet.AddNamespaceDeclaration("mc", "http://schemas.openxmlformats.org/markup-compatibility/2006");
            stylesheet.AddNamespaceDeclaration("x14ac", "http://schemas.microsoft.com/office/spreadsheetml/2009/9/ac");

            Fonts fonts = new Fonts();

            Font font = new Font();
            Font boldFont = new Font();
            boldFont.Append(new Bold());
            fonts.Append(font);
            fonts.Append(boldFont);
            fonts.Count = (UInt32Value)(uint)fonts.ChildElements.Count;

            Fills fills = new Fills();

            // FillId = 0
            Fill fill1 = new Fill();
            PatternFill patternFill1 = new PatternFill() { PatternType = PatternValues.None };
            fill1.Append(patternFill1);
            fills.Append(fill1);

            // FillId = 1
            Fill fill2 = new Fill();
            PatternFill patternFill2 = new PatternFill() { PatternType = PatternValues.Gray125 };
            fill2.Append(patternFill2);
            fills.Append(fill2);

            for (var i = 0; i < uniqueStyles.Count; i++)
            {
                var styleParts = uniqueStyles[i].Split(',');
                Fill newFill = new Fill();
                PatternFill patternFill = new PatternFill() { PatternType = PatternValues.Solid };
                var rgb = styleParts[0] == "" ? "FFFFFF" : styleParts[0];
                Double tint;
                double.TryParse(styleParts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out tint);
                ForegroundColor foregroundColor = new ForegroundColor() { Rgb = rgb, Tint = tint };
                BackgroundColor backgroundColor = new BackgroundColor() { Indexed = (UInt32Value)64U };
                patternFill.Append(foregroundColor);
                patternFill.Append(backgroundColor);
                newFill.Append(patternFill);
                fills.Append(newFill);
            }
            fills.Count = (UInt32Value)(uint)fills.ChildElements.Count;

            // borders
            Borders borders = new Borders();
            Border noBorder = new Border();
            Border border = new Border();
            LeftBorder leftBorder = new LeftBorder() { Style = BorderStyleValues.Thin };
            leftBorder.Append(new Color() { Indexed = (UInt32Value)64U });
            RightBorder rightBorder = new RightBorder() { Style = BorderStyleValues.Thin };
            rightBorder.Append(new Color() { Indexed = (UInt32Value)64U });
            TopBorder topBorder = new TopBorder() { Style = BorderStyleValues.Thin };
            topBorder.Append(new Color() { Indexed = (UInt32Value)64U });
            BottomBorder bottomBorder = new BottomBorder() { Style = BorderStyleValues.Thin };
            bottomBorder.Append(new Color() { Indexed = (UInt32Value)64U });
            border.Append(leftBorder);
            border.Append(rightBorder);
            border.Append(topBorder);
            border.Append(bottomBorder);
            borders.Append(noBorder);
            borders.AppendChild(border);
            borders.Count = (UInt32Value)2U;

            CellStyleFormats cellStyleFormats = new CellStyleFormats() { Count = (UInt32Value)1U };
            CellFormat cellFormat1 = new CellFormat() { NumberFormatId = (UInt32Value)0U, FontId = (UInt32Value)0U, FillId = (UInt32Value)0U, BorderId = (UInt32Value)1U };

            cellStyleFormats.Append(cellFormat1);

            CellFormats cellFormats = new CellFormats();
            CellFormat cellFormat2 = new CellFormat() { NumberFormatId = (UInt32Value)0U, FontId = (UInt32Value)0U, FillId = (UInt32Value)0U, BorderId = (UInt32Value)1U, FormatId = (UInt32Value)0U };
            cellFormats.Append(cellFormat2);
            for (int i = 0; i < uniqueStyles.Count; i++)
            {
                var styleParts = uniqueStyles[i].Split(',');
                UInt32 fontId = styleParts[2] == "bold" ? 1U : 0U;
                UInt32 numberFormatId = 0;
                var applyNumberFormat = false;
                GetCellNumberFormatFromDataFieldDataType((DataFieldType)int.Parse(styleParts[3]), out numberFormatId, out applyNumberFormat);
                CellFormat cellFormat = new CellFormat(new Alignment() { WrapText = true })
                {
                    NumberFormatId = (UInt32Value)numberFormatId,
                    FontId = (UInt32Value)fontId,
                    FillId = (UInt32Value)((UInt32)i + 2),
                    BorderId = (UInt32Value)1U,
                    FormatId = (UInt32Value)0U,
                    ApplyFill = true,
                    ApplyBorder = true,
                    ApplyAlignment = true
                };
                if (applyNumberFormat)
                {
                    cellFormat.ApplyNumberFormat = true;
                }
                if (fontId != 0)
                {
                    cellFormat.ApplyFont = true;
                }
                cellFormats.Append(cellFormat);
            }
            cellFormats.Count = (uint)cellFormats.ChildElements.Count;

            CellStyles cellStyles = new CellStyles() { Count = (UInt32Value)1U };
            CellStyle cellStyle1 = new CellStyle() { Name = "Normal", FormatId = (UInt32Value)0U, BuiltinId = (UInt32Value)0U };
            cellStyles.Append(cellStyle1);
            DifferentialFormats differentialFormats = new DifferentialFormats() { Count = (UInt32Value)0U };
            TableStyles tableStyles = new TableStyles() { Count = (UInt32Value)0U, DefaultTableStyle = "TableStyleMedium2", DefaultPivotStyle = "PivotStyleMedium9" };

            StylesheetExtensionList stylesheetExtensionList = new StylesheetExtensionList();
            StylesheetExtension stylesheetExtension1 = new StylesheetExtension() { Uri = "{EB79DEF2-80B8-43e5-95BD-54CBDDF9020C}" };
            stylesheetExtension1.AddNamespaceDeclaration("x14", "http://schemas.microsoft.com/office/spreadsheetml/2009/9/main");
            StylesheetExtension stylesheetExtension2 = new StylesheetExtension() { Uri = "{9260A510-F301-46a8-8635-F512D64BE5F5}" };
            stylesheetExtension2.AddNamespaceDeclaration("x14", "http://schemas.microsoft.com/office/spreadsheetml/2010/11/main");
            // X14.SlicerStyles slicerStyles1 = new X14.SlicerStyles() { DefaultSlicerStyle = "SlicerStyleLight1" };
            // stylesheetExtension1.Append(slicerStyles1);
            stylesheetExtensionList.Append(stylesheetExtension1);
            stylesheetExtensionList.Append(stylesheetExtension2);

            stylesheet.Append(fonts);
            stylesheet.Append(fills);
            stylesheet.Append(borders);
            stylesheet.Append(cellStyleFormats);
            stylesheet.Append(cellFormats);
            stylesheet.Append(cellStyles);
            stylesheet.Append(differentialFormats);
            stylesheet.Append(tableStyles);
            stylesheet.Append(stylesheetExtensionList);

            return stylesheet;
        }

        private CellValues GetCellDataTypeFromDataFieldType(DataFieldType dataFieldType)
        {
            var cellDataType = CellValues.String;
            switch (dataFieldType)
            {
                case DataFieldType.Boolean:
                    cellDataType = CellValues.Boolean;
                    break;
                case DataFieldType.DateTime:
                    cellDataType = CellValues.Date;
                    break;
                case DataFieldType.Double:
                case DataFieldType.Integer:
                    cellDataType = CellValues.Number;
                    break;
                default:
                    break;
            }
            return cellDataType;
        }

        /**
            the GetDataFieldDataTypeFromCellNumberFormat method makes use of these built-in number formats to determine a date value
            in particular IDs 14-22, 30, and 45-47
            0 = 'General';
            1 = '0';
            2 = '0.00';
            3 = '#,##0';
            4 = '#,##0.00';
            5 = '$#,##0;\-$#,##0';
            6 = '$#,##0;[Red]\-$#,##0';
            7 = '$#,##0.00;\-$#,##0.00';
            8 = '$#,##0.00;[Red]\-$#,##0.00';
            9 = '0%';
            10 = '0.00%';
            11 = '0.00E+00';
            12 = '# ?/?';
            13 = '# ??/??';
            14 = 'mm-dd-yy';
            15 = 'd-mmm-yy';
            16 = 'd-mmm';
            17 = 'mmm-yy';
            18 = 'h:mm AM/PM';
            19 = 'h:mm:ss AM/PM';
            20 = 'h:mm';
            21 = 'h:mm:ss';
            22 = 'm/d/yy h:mm';
            27 = '[$-404]e/m/d';
            30 = 'm/d/yy';
            36 = '[$-404]e/m/d';
            37 = '#,##0 ;(#,##0)';
            38 = '#,##0 ;[Red](#,##0)';
            39 = '#,##0.00;(#,##0.00)';
            40 = '#,##0.00;[Red](#,##0.00)';
            44 = '_("$"* #,##0.00_);_("$"* \(#,##0.00\);_("$"* "-"??_);_(@_)';
            45 = 'mm:ss';
            46 = '[h]:mm:ss';
            47 = 'mmss.0';
            48 = '##0.0E+0';
            49 = '@';
            50 = '[$-404]e/m/d';
            57 = '[$-404]e/m/d';
            59 = 't0';
            60 = 't0.00';
            61 = 't#,##0';
            62 = 't#,##0.00';
            67 = 't0%';
            68 = 't0.00%';
            69 = 't# ?/?';
            70 = 't# ??/??';
        **/
        private DataFieldType GetDataFieldDataTypeFromCellNumberFormat(int numberFormatId)
        {
            DataFieldType dataFieldType;
            switch (numberFormatId)
            {
                case 1:
                    dataFieldType = DataFieldType.Integer;
                    break;
                case 2:
                case 3:
                case 4:
                case 5:
                case 6:
                case 7:
                case 8:
                case 9:
                case 10:
                case 11:
                    dataFieldType = DataFieldType.Double;
                    break;
                case 14:
                case 15:
                case 16:
                case 17:
                case 30:
                case 45:
                case 46:
                case 47:
                    dataFieldType = DataFieldType.DateTime;
                    break;
                default:
                    dataFieldType = DataFieldType.String;
                    break;
            }
            return dataFieldType;
        }

        private void GetCellNumberFormatFromDataFieldDataType(DataFieldType dataFieldType, out UInt32 numberFormatId, out bool applyNumberFormat)
        {
            switch (dataFieldType)
            {
                case DataFieldType.Double:
                    numberFormatId = 1;
                    applyNumberFormat = true;
                    break;
                case DataFieldType.Integer:
                    numberFormatId = 1;
                    applyNumberFormat = true;
                    break;
                case DataFieldType.DateTime:
                    numberFormatId = 14;
                    applyNumberFormat = true;
                    break;
                default:
                    numberFormatId = 0;
                    applyNumberFormat = false;
                    break;
            }
        }

        private string GetCellReference(int columnIndex, int rowIndex)
        {
            string columnRef = "";
            while (columnIndex > 0)
            {
                columnIndex--;
                columnRef = (char)('A' + columnIndex % 26) + columnRef;
                columnIndex /= 26;
            }

            return columnRef + rowIndex.ToString();
        }

        private string GetTintedColor(string hexColor, double tint)
        {
            var rhex = "";
            var ghex = "";
            var bhex = "";
            if (hexColor.Length == 6)
            {
                rhex = hexColor.Substring(0, 2);
                ghex = hexColor.Substring(2, 2);
                bhex = hexColor.Substring(4, 2);
            }
            else if (hexColor.Length == 8)
            {
                rhex = hexColor.Substring(2, 2);
                ghex = hexColor.Substring(4, 2);
                bhex = hexColor.Substring(6, 2);
            }
            else
            {
                return "";
            }
            var rint = Convert.ToInt32(rhex, 16);
            var gint = Convert.ToInt32(ghex, 16);
            var bint = Convert.ToInt32(bhex, 16);
            var r = rint.ToString();
            var g = gint.ToString();
            var b = bint.ToString();
            return r + "," + g + "," + b;
        }

        private bool ContainsHtml(string value)
        {
            return Regex.IsMatch(value, @"<[a-zA-Z][^>]*>");
        }

        private InlineString HtmlToInlineString(string html)
        {
            var inlineString = new InlineString();

            // Convert block-level elements to newlines
            html = Regex.Replace(html, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"</(?:p|div|tr)>", "\n", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"<li[^>]*>", "\n\u2022 ", RegexOptions.IgnoreCase);

            // Track bold/italic state
            bool bold = false;
            bool italic = false;

            // Split into tags and text segments
            var parts = Regex.Split(html, @"(<[^>]+>)");
            foreach (var part in parts)
            {
                if (string.IsNullOrEmpty(part)) continue;

                if (part.StartsWith("<"))
                {
                    var tagLower = part.ToLower();
                    if (Regex.IsMatch(tagLower, @"^<b[\s>]") || Regex.IsMatch(tagLower, @"^<strong[\s>]"))
                        bold = true;
                    else if (tagLower.StartsWith("</b>") || tagLower.StartsWith("</strong>"))
                        bold = false;
                    else if (Regex.IsMatch(tagLower, @"^<i[\s>]") || Regex.IsMatch(tagLower, @"^<em[\s>]"))
                        italic = true;
                    else if (tagLower.StartsWith("</i>") || tagLower.StartsWith("</em>"))
                        italic = false;
                    continue;
                }

                var text = System.Net.WebUtility.HtmlDecode(part);
                if (string.IsNullOrEmpty(text)) continue;

                var run = new Run();
                if (bold || italic)
                {
                    var runProps = new RunProperties();
                    if (bold) runProps.Append(new Bold());
                    if (italic) runProps.Append(new Italic());
                    run.Append(runProps);
                }
                var textElement = new Text(text) { Space = SpaceProcessingModeValues.Preserve };
                run.Append(textElement);
                inlineString.Append(run);
            }

            if (!inlineString.Elements<Run>().Any())
            {
                var run = new Run();
                run.Append(new Text(""));
                inlineString.Append(run);
            }

            return inlineString;
        }

        private string InlineStringToHtml(InlineString inlineString)
        {
            var sb = new StringBuilder();
            foreach (var run in inlineString.Elements<Run>())
            {
                var props = run.RunProperties;
                bool isBold = props?.Elements<Bold>().Any() ?? false;
                bool isItalic = props?.Elements<Italic>().Any() ?? false;

                var text = run.Elements<Text>().FirstOrDefault()?.Text ?? "";

                if (isBold) sb.Append("<b>");
                if (isItalic) sb.Append("<i>");
                sb.Append(System.Net.WebUtility.HtmlEncode(text));
                if (isItalic) sb.Append("</i>");
                if (isBold) sb.Append("</b>");
            }
            // Handle plain Text elements not inside runs
            foreach (var text in inlineString.Elements<Text>())
            {
                sb.Append(System.Net.WebUtility.HtmlEncode(text.Text ?? ""));
            }
            return sb.ToString().Replace("\n", "<br>");
        }

        public async Task<Tuple<MemoryStream, string>> DownloadJsonAsync(Guid mselId, CancellationToken ct)
        {
            // A Caster directory's id is local to this Caster, so the file carries a copy of the directory, taken
            // now so it is the topology as it is; the copy replaces the one the MSEL had
            await _casterExportService.RefreshForDownloadAsync(mselId, ct);
            var msel = await _context.Msels
                .AsNoTracking()
                .Include(m => m.DataFields)
                .ThenInclude(df => df.DataOptions)
                .Include(m => m.ScenarioEvents)
                .ThenInclude(se => se.DataValues)
                .Include(m => m.ScenarioEvents)
                .ThenInclude(se => se.AutomationTasks)
                .Include(m => m.Teams)
                .ThenInclude(t => t.TeamUsers)
                .Include(m => m.Teams)
                .ThenInclude(t => t.UserTeamRoles)
                .Include(m => m.Teams)
                .ThenInclude(t => t.TeamCompetencies)
                .Include(m => m.Moves)
                .Include(m => m.Organizations)
                .Include(m => m.Networks)
                .ThenInclude(n => n.Links)
                .Include(m => m.Hosts)
                .ThenInclude(h => h.Interfaces)
                .Include(m => m.Hosts)
                .ThenInclude(h => h.Links)
                .Include(m => m.Cards)
                .ThenInclude(c => c.CardTeams)
                .Include(m => m.CiteActions)
                .Include(m => m.CiteDuties)
                .Include(m => m.PlayerApplications)
                .ThenInclude(pa => pa.PlayerApplicationTeams)
                .Include(m => m.PlayerFiles)
                .ThenInclude(f => f.PlayerFileTeams)
                .Include(m => m.MselCompetencies)
                .Include(m => m.MselTechniques)
                .Include(m => m.Pages)
                .Include(m => m.ScoringModel)
                .ThenInclude(sm => sm.Categories)
                .ThenInclude(c => c.Options)
                .Include(m => m.CasterExport)
                .ThenInclude(e => e.Directories)
                .ThenInclude(d => d.Files)
                .AsSplitQuery()
                .SingleOrDefaultAsync(m => m.Id == mselId);
            if (msel == null)
            {
                throw new EntityNotFoundException<MselEntity>("MSEL not found " + mselId);
            }

            // Record the scoring model's name so the import on another installation can find the model
            // there by name - its id is local to this CITE. Best effort: if CITE can't be reached, export
            // whatever name is already stored. The entity is not tracked, so this is not saved.
            if (msel.UseCite && msel.CiteScoringModelId.HasValue)
            {
                try
                {
                    var scoringModel = await _citeApiClient.GetScoringModelAsync(msel.CiteScoringModelId.Value, ct);
                    if (!string.IsNullOrWhiteSpace(scoringModel?.Description))
                    {
                        msel.CiteScoringModelName = scoringModel.Description;
                    }
                }
                catch (System.Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning("Could not read CITE scoring model {ScoringModelId} for the export of MSEL {MselId}; exporting the stored name. Error: {ErrorMessage}",
                        msel.CiteScoringModelId.Value, msel.Id, ex.Message);
                }
            }

            // A competency id is local to this Blueprint, so each competency link also carries the codes the
            // import on another Blueprint finds the competency by there: its own and its framework's. Only those
            // and the names the import report shows are exported, not the whole framework.
            var linkedCompetencyIds = msel.MselCompetencies.Select(mc => mc.CompetencyId)
                .Concat(msel.Teams.SelectMany(t => t.TeamCompetencies).Select(tc => tc.CompetencyId))
                .Distinct()
                .ToList();
            if (linkedCompetencyIds.Count > 0)
            {
                var competencies = await _context.Competencies
                    .AsNoTracking()
                    .Where(c => linkedCompetencyIds.Contains(c.Id))
                    .Select(c => new CompetencyEntity
                    {
                        Id = c.Id,
                        CompetencyFrameworkId = c.CompetencyFrameworkId,
                        IdNumber = c.IdNumber,
                        ShortName = c.ShortName,
                        CompetencyFramework = new CompetencyFrameworkEntity
                        {
                            Id = c.CompetencyFramework.Id,
                            Name = c.CompetencyFramework.Name,
                            IdNumber = c.CompetencyFramework.IdNumber,
                            Version = c.CompetencyFramework.Version
                        }
                    })
                    .ToDictionaryAsync(c => c.Id, ct);
                foreach (var mselCompetency in msel.MselCompetencies)
                    mselCompetency.Competency = competencies.GetValueOrDefault(mselCompetency.CompetencyId);
                foreach (var teamCompetency in msel.Teams.SelectMany(t => t.TeamCompetencies))
                    teamCompetency.Competency = competencies.GetValueOrDefault(teamCompetency.CompetencyId);
            }

            var mselJson = "";
            var options = new JsonSerializerOptions()
            {
                ReferenceHandler = ReferenceHandler.IgnoreCycles
            };
            // a task's secrets stay in this installation: they are encrypted with its keys, and would not decrypt
            // elsewhere. The file names them, empty, so an import can say which tasks need them entered again.
            foreach (var task in msel.ScenarioEvents.SelectMany(se => se.AutomationTasks))
                task.SecretParameters = SecretNamesOnly(task.SecretParameters);
            mselJson = JsonSerializer.Serialize(msel, options);
            // convert string to stream
            byte[] byteArray = Encoding.ASCII.GetBytes(mselJson);
            MemoryStream memoryStream = new MemoryStream(byteArray);
            var filename = msel.Name.ToLower().EndsWith(".json") ? msel.Name : msel.Name + ".json";

            return System.Tuple.Create(memoryStream, filename);
        }

        public async Task<Msel> UploadJsonAsync(FileForm form, CancellationToken ct)
        {
            return (await ImportJsonAsync(form, ct)).Msel;
        }

        /// <summary>A task's secret parameters as their names alone, each with an empty value; null when it has none.</summary>
        private static string SecretNamesOnly(string secretParameters)
        {
            if (string.IsNullOrWhiteSpace(secretParameters))
                return null;
            try
            {
                var secrets = JsonSerializer.Deserialize<Dictionary<string, string>>(secretParameters);
                return secrets == null || secrets.Count == 0
                    ? null
                    : JsonSerializer.Serialize(secrets.Keys.ToDictionary(k => k, _ => string.Empty));
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>
        /// An explicit null for a collection in an imported file leaves the entity's empty collection in
        /// place, as leaving the collection out does, instead of a null the import then fails on.
        /// </summary>
        private static void KeepEmptyCollectionForNull(JsonTypeInfo typeInfo)
        {
            if (typeInfo.Kind != JsonTypeInfoKind.Object)
                return;
            foreach (var property in typeInfo.Properties)
            {
                if (property.Set is not { } set || property.PropertyType == typeof(string) ||
                    !typeof(System.Collections.IEnumerable).IsAssignableFrom(property.PropertyType))
                    continue;
                property.Set = (entity, value) =>
                {
                    if (value != null)
                        set(entity, value);
                };
            }
        }

        public async Task<MselImportResult> ImportJsonAsync(FileForm form, CancellationToken ct)
        {
            var result = new MselImportResult();
            var uploadItem = form.ToUpload;
            var mselJson = "";
            using (StreamReader reader = new StreamReader(uploadItem.OpenReadStream()))
            {
                // convert stream to string
                mselJson = reader.ReadToEnd();
            }
            var options = new JsonSerializerOptions()
            {
                ReferenceHandler = ReferenceHandler.Preserve,
                TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { KeepEmptyCollectionForNull } }
            };
            // a file from before Blueprint ran automation tasks carries Steamfitter tasks: they become automation tasks
            var (upgradedJson, upgradeNotes) = MselJsonUpgrader.Upgrade(mselJson);
            mselJson = upgradedJson;
            MselEntity mselEntity;
            try
            {
                mselEntity = JsonSerializer.Deserialize<MselEntity>(mselJson, options);
            }
            catch (System.Exception ex) when (ex is JsonException or NotSupportedException)
            {
                // the serializer's message names Blueprint's types; say where the file went wrong instead
                var where = ex is JsonException { LineNumber: long line } json
                    ? $" (line {line + 1}{(json.Path is null or "$" ? "" : $", at {json.Path}")})"
                    : "";
                throw new BadRequestException($"The file is not a Blueprint MSEL JSON file{where}.");
            }
            // Any JSON object deserializes, so a file that is not a MSEL would become an empty MSEL.
            // Every export carries the MSEL's id; a hand-written file at least gives it a name.
            if (mselEntity == null || (mselEntity.Id == Guid.Empty && string.IsNullOrWhiteSpace(mselEntity.Name)))
                throw new BadRequestException("The file is not a Blueprint MSEL. Upload a file downloaded from Blueprint.");
            // The file carries no image, only its source MSEL's ID and image date. Both are the
            // importer's to write, so keeping the date would copy whatever image that ID has here,
            // even one of a MSEL the importer cannot view.
            mselEntity.ImageDateModified = null;
            ClearAiBuild(mselEntity);
            // the file's marking is read straight into the entity, so it is cleaned as a create or save cleans it
            (mselEntity.ArticleMarking, mselEntity.ArticleMarkingText) = ArticleMarkings.CleanRequested(mselEntity.ArticleMarking, mselEntity.ArticleMarkingText);
            var droppedTeamUsers = mselEntity.Teams.Sum(t => t.TeamUsers?.Count ?? 0);
            if (droppedTeamUsers > 0)
                AddChange(result, "teams", $"{droppedTeamUsers} team members were not imported. Add users to the teams before pushing.");
            foreach (var team in mselEntity.Teams)
            {
                team.TeamUsers = [];
                team.UserTeamRoles = [];
            }
            // A file carries no secrets, only their names. Whatever a hand-edited file puts there is not stored: a
            // secret is entered in Blueprint, which encrypts it.
            var tasksWithoutSecrets = 0;
            var importedTasks = mselEntity.ScenarioEvents.SelectMany(se => se.AutomationTasks ?? []).ToList();
            foreach (var task in importedTasks)
            {
                var definition = Enum.IsDefined(task.Action) ? _catalog.Get(task.Action) : null;
                if (definition == null)
                {
                    // an action this Blueprint does not have cannot run, and nothing it carries is known to be safe to keep
                    task.Enabled = false;
                    task.SecretParameters = null;
                    task.ActionParameters = new();
                    AddChange(result, "automationTasks", $"{task.Name} was disabled: its action {task.Action} is not one this Blueprint has.");
                    continue;
                }
                var hadSecrets = SecretNamesOnly(task.SecretParameters) != null;
                task.SecretParameters = null;
                // the action's own parameters only, as the task writer keeps them: a secret put among them is dropped too
                var secretKeys = _catalog.SecretKeys(task.Action);
                var secretInParameters = (task.ActionParameters ?? new()).Any(kv => secretKeys.Contains(kv.Key) && !string.IsNullOrEmpty(kv.Value));
                task.ActionParameters = _catalog.Normalize(task.Action, task.ActionParameters);
                if (AutomationTaskWriter.BringWithinLimits(task))
                    AddChange(result, "automationTasks", $"{task.Name} had values a task cannot hold, which were brought within its limits.");
                var missingRequired = definition.Parameters.Any(p => p.Secret && p.Required);
                if (hadSecrets || secretInParameters || missingRequired)
                    tasksWithoutSecrets++;
            }
            foreach (var name in AutomationTaskCopier.BreakTriggerLoops(importedTasks))
                AddChange(result, "automationTasks", $"{name} now runs by hand: its triggers led back to it.");
            await MatchImportedCompetenciesAsync(mselEntity, result, ct);

            // The file's model is read straight into the entity, so it is checked as the editor's save checks it
            if (mselEntity.ScoringModel != null)
                MselScoringModelService.Validate(mselEntity.ScoringModel);

            var automationNotes = upgradeNotes.ToList();
            if (tasksWithoutSecrets > 0)
                automationNotes.Add($"{tasksWithoutSecrets} automation task(s) need a password or key entered again: a file carries no secrets.");
            return await ImportEntityAsync(mselEntity, result, ct, automationNotes: automationNotes);
        }

        public async Task<MselImportResult> CreateFromDesignAsync(MselDesignBuild build, bool hasEditMselsPermission, CancellationToken ct)
        {
            var result = new MselImportResult();
            var draft = build.Draft ?? throw new ArgumentException("The design is empty.");
            var template = await MselDraftService.LoadTemplateAsync(_context, _user.GetId(), build.TemplateMselId, ct);

            // the planner may have edited the design, so check it again; the injects come later
            var warnings = new List<string>();
            var competencies = await MselDraftService.LoadCompetencyChoicesAsync(_context, template.Id, build.CompetencyFrameworkIds, ct);
            draft.Injects = new List<MselDraftInject>();
            draft.CiteActions = new List<MselDraftCiteAction>();
            draft.ReadIn = null;
            MselDraftRules.Normalize(draft, template, _aiOptions.MaxInjects, competencies, warnings, designOnly: true);
            MselDraftRules.AddPreAndPostMoves(draft);
            foreach (var warning in warnings)
                AddChange(result, "draft", warning);

            var mselEntity = await LoadMselGraphAsync(template.Id, ct);
            await WithholdCasterCopyAsync(mselEntity, template.Id, hasEditMselsPermission, ct);
            MselDraftRules.AddDraftFields(mselEntity);
            MselDraftBuilder.PrepareShell(mselEntity, draft, competencies);
            // what the next stages write from, kept on the MSEL so they can run, or resume, in later requests
            mselEntity.AiDraft = MselBuildState.Serialize(new MselBuildState
            {
                TemplateMselId = template.Id,
                Prompt = build.Prompt,
                CompetencyFrameworkIds = build.CompetencyFrameworkIds ?? new List<Guid>(),
                Answers = build.Answers ?? new List<MselDesignAnswer>(),
                Draft = draft
            });
            mselEntity.AiDraftStage = MselBuildStage.Injects;
            AddChange(result, "draft", $"Created from the AI design and the \"{template.Name}\" template. Its injects, articles and profiles are written into it next.");
            foreach (var note in draft.PlannerNotes)
                AddChange(result, "plannerNotes", note);

            // the browser opens the MSEL's page under its ID while it is created; one already taken is not reused
            // the teams are all here now, and the import below gives any team still without a CITE type the default one, so
            // the types the build means them to have are set before it rather than at Finish
            if (mselEntity.UseCite)
                await MselDraftCite.SetTeamTypesAsync(mselEntity, _citeApiClient, (field, message) => AddChange(result, field, message), ct);
            var mselId = build.MselId is Guid wanted && wanted != Guid.Empty && !await _context.Msels.AnyAsync(m => m.Id == wanted, ct) ? wanted : (Guid?)null;
            var imported = await ImportEntityAsync(mselEntity, result, ct, mselId);
            await ShareDraftAsync(imported, ct);
            if (draft.DraftId != Guid.Empty)
                await _aiUsageService.LinkDraftAsync(draft.DraftId, imported.Msel.Id, ct);
            return imported;
        }

        public async Task<MselImportResult> ImportDraftAsync(MselDraftImport draftImport, bool hasEditMselsPermission, CancellationToken ct)
        {
            var result = new MselImportResult();
            var draft = draftImport.Draft ?? throw new ArgumentException("The draft is empty.");
            var template = await MselDraftService.LoadTemplateAsync(_context, _user.GetId(), draftImport.TemplateMselId, ct);

            // the planner may have edited the draft since it was generated, so check it again
            var warnings = new List<string>();
            var competencies = await MselDraftService.LoadCompetencyChoicesAsync(_context, template.Id, draftImport.CompetencyFrameworkIds, ct);
            MselDraftRules.Normalize(draft, template, _aiOptions.MaxInjects, competencies, warnings);
            MselDraftRules.AddPreAndPostMoves(draft);
            foreach (var warning in warnings)
                AddChange(result, "draft", warning);

            // the template supplies the columns, teams, integrations and pages; the draft supplies the moves and rows
            var mselEntity = await LoadMselGraphAsync(template.Id, ct);
            await WithholdCasterCopyAsync(mselEntity, template.Id, hasEditMselsPermission, ct);
            // a source built with AI hands over no build: the draft imported here is the whole MSEL
            ClearAiBuild(mselEntity);
            MselDraftRules.AddDraftFields(mselEntity);
            MselDraftBuilder.PrepareShell(mselEntity, draft, competencies);
            // the ATT&CK techniques the injects name go into the MSEL's pool and its technique column
            await MselDraftTechniques.ApplyAsync(_context, mselEntity, draft, mselEntity.MselTechniques.Select(t => t.TechniqueId).ToList(),
                techniqueId => mselEntity.MselTechniques.Add(new MselTechniqueEntity { Id = Guid.NewGuid(), TechniqueId = techniqueId }),
                message => AddChange(result, "techniques", message), ct);
            var readInPage = MselDraftBuilder.AddInjects(mselEntity, draft, competencies);
            MselDraftBuilder.Finish(mselEntity, draft, readInPage);

            // CITE team types and the scoring model the planner chose, made in CITE now so the push finds them
            await MselDraftCite.ApplyAsync(mselEntity, draft, _citeApiClient, (field, message) => AddChange(result, field, message), ct);

            AddChange(result, "draft", $"Drafted with AI from the \"{template.Name}\" template. Review every row before pushing.");
            foreach (var note in draft.PlannerNotes)
                AddChange(result, "plannerNotes", note);

            var imported = await ImportEntityAsync(mselEntity, result, ct);
            await ShareDraftAsync(imported, ct);
            // the calls that wrote the draft now count toward the MSEL
            if (draft.DraftId != Guid.Empty)
                await _aiUsageService.LinkDraftAsync(draft.DraftId, imported.Msel.Id, ct);
            return imported;
        }

        // as for a copy, the source's copy of its Caster directory goes only to a caller who may read its files
        private async Task WithholdCasterCopyAsync(MselEntity mselEntity, Guid sourceId, bool hasEditMselsPermission, CancellationToken ct)
        {
            var userId = _user.GetId();
            if (mselEntity.CasterExport == null || hasEditMselsPermission ||
                await MselOwnerRequirement.IsMet(userId, sourceId, _context) ||
                await MselEditorRequirement.IsMet(userId, sourceId, _context))
                return;
            mselEntity.CasterExport = null;
        }

        // the planner's units contribute to the drafted MSEL, and the planner sits on exercise control, so their unit
        // can work on it and they can run it without setting either up by hand
        private async Task ShareDraftAsync(MselImportResult result, CancellationToken ct)
        {
            var userId = _user.GetId();
            var mselId = result.Msel.Id;
            var units = await _context.UnitUsers.Where(uu => uu.UserId == userId).Select(uu => uu.Unit).ToListAsync(ct);
            var linked = new HashSet<Guid>(await _context.MselUnits.Where(mu => mu.MselId == mselId).Select(mu => mu.UnitId).ToListAsync(ct));
            foreach (var unit in units.Where(u => !linked.Contains(u.Id)))
                _context.MselUnits.Add(new MselUnitEntity(unit.Id, mselId) { Id = Guid.NewGuid() });
            if (units.Any())
                AddChange(result, "units", $"Added your {(units.Count == 1 ? "unit" : "units")} {string.Join(", ", units.Select(u => u.ShortName ?? u.Name))} to the contributors.");

            var teams = await _context.Teams.Where(t => t.MselId == mselId).ToListAsync(ct);
            var control = teams.FirstOrDefault(MselDraftCite.IsControl);
            var onATeam = await _context.TeamUsers.AnyAsync(tu => tu.UserId == userId && tu.Team.MselId == mselId, ct);
            if (control != null && !onATeam)
            {
                _context.TeamUsers.Add(new TeamUserEntity(userId, control.Id) { Id = Guid.NewGuid() });
                AddChange(result, "teams", $"Put you on {control.ShortName}, the exercise control team.");
            }
            // exercise control watches every team: in CITE as a facilitator, who also advances the moves, and in Gallery as an observer
            if (control != null)
            {
                var roles = await _context.UserMselRoles.Where(r => r.MselId == mselId && r.UserId == userId).ToListAsync(ct);
                if (!roles.Any())
                {
                    var owner = new UserMselRoleEntity(userId, mselId, MselRole.Owner) { Id = Guid.NewGuid() };
                    _context.UserMselRoles.Add(owner);
                    roles.Add(owner);
                }
                foreach (var role in roles)
                {
                    role.CiteEvaluationRole ??= "Facilitator";
                    role.GalleryExhibitRole ??= "Observer";
                }
                AddChange(result, "roles", "Made you a CITE facilitator and a Gallery observer, so exercise control can watch every team.");
            }
            await _context.SaveChangesAsync(ct);
        }

        private static string OneLine(string text) =>
            string.IsNullOrEmpty(text) || text.Length <= 200 ? text : text[..200] + "...";

        // Checks an incoming MSEL against this environment (CITE, Caster, names) and saves it as a new copy.
        // Shared by JSON import and AI draft import so both report the same way. A file's notes about its automation
        // tasks (automationNotes) come last, after the integrations, as a file import has always listed them.
        private async Task<MselImportResult> ImportEntityAsync(MselEntity mselEntity, MselImportResult result, CancellationToken ct, Guid? mselId = null,
            IReadOnlyList<string> automationNotes = null)
        {
            // A file carrying the MSEL's own scoring model pushes that one, so a CITE model it also links is dropped
            if (mselEntity.ScoringModel != null)
            {
                mselEntity.CiteScoringModelId = null;
                mselEntity.CiteScoringModelName = null;
            }
            // A technique's id is the same on every installation that imported its release, so the pool carries
            // over wherever that release is loaded. Drop the rest rather than fail the import.
            foreach (var mselTechnique in mselEntity.MselTechniques)
            {
                mselTechnique.Msel = null;
                mselTechnique.Technique = null;
            }
            // A pool holds a technique once; a file listing one twice (a hand-merged export) keeps the first.
            var distinctTechniques = mselEntity.MselTechniques.DistinctBy(t => t.TechniqueId).ToList();
            if (distinctTechniques.Count < mselEntity.MselTechniques.Count)
            {
                AddChange(result, "techniques", $"{mselEntity.MselTechniques.Count - distinctTechniques.Count} techniques were listed more than once; each was imported once.");
                mselEntity.MselTechniques = distinctTechniques;
            }
            if (mselEntity.MselTechniques.Count > 0)
            {
                var fileTechniqueIds = mselEntity.MselTechniques.Select(t => t.TechniqueId).ToList();
                var known = await _context.Techniques
                    .Where(t => fileTechniqueIds.Contains(t.Id))
                    .Select(t => new { t.Id, t.TechniqueReleaseId, t.TechniqueRelease.Domain, t.TechniqueRelease.Version, t.TechniqueRelease.ReleaseDate })
                    .ToListAsync(ct);
                var knownTechniqueIds = known.Select(t => t.Id).ToHashSet();
                var missingTechniques = fileTechniqueIds.Count(id => !knownTechniqueIds.Contains(id));
                if (missingTechniques > 0)
                {
                    mselEntity.MselTechniques = mselEntity.MselTechniques
                        .Where(t => knownTechniqueIds.Contains(t.TechniqueId))
                        .ToList();
                    AddChange(result, "techniques", $"{missingTechniques} techniques were not imported because their release is not loaded here. Import the release, then add them to the MSEL.");
                }

                // A pool holds one release per domain, as adding to it checks. A file naming techniques of two keeps
                // the release most of them are from (the newer on a tie) and drops the rest.
                foreach (var domain in known.GroupBy(t => t.Domain).Where(g => g.Select(t => t.TechniqueReleaseId).Distinct().Count() > 1))
                {
                    var keep = domain
                        .GroupBy(t => t.TechniqueReleaseId)
                        .OrderByDescending(g => g.Count())
                        .ThenByDescending(g => g.First().ReleaseDate.HasValue)
                        .ThenByDescending(g => g.First().ReleaseDate)
                        .First();
                    var dropped = domain.Where(t => t.TechniqueReleaseId != keep.Key).Select(t => t.Id).ToHashSet();
                    mselEntity.MselTechniques = mselEntity.MselTechniques.Where(t => !dropped.Contains(t.TechniqueId)).ToList();
                    AddChange(result, "techniques", $"{dropped.Count} {domain.Key} techniques were not imported because they are from another release than the MSEL's other {domain.Key} techniques ({keep.First().Version}).");
                }
            }

            // Validate and fix scoring model linkage if MSEL uses CITE integration.
            // Mirror team type handling by allowing plain-name remap when the ID is
            // missing or stale after moving content between environments.
            if (mselEntity.UseCite && (mselEntity.CiteScoringModelId.HasValue || !string.IsNullOrWhiteSpace(mselEntity.CiteScoringModelName)))
            {
                try
                {
                    // Get scoring models from CITE API (uses user's auth token from HTTP context)
                    var scoringModels = await _citeApiClient.GetScoringModelsAsync(null, null, null, ct);
                    // Group by description to handle duplicates - take first of each group
                    var scoringModelMapping = scoringModels
                        .GroupBy(sm => sm.Description, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(
                            g => g.Key,
                            g => g.First().Id,
                            StringComparer.OrdinalIgnoreCase);
                    var scoringModelIds = new HashSet<Guid>(scoringModels.Select(sm => sm.Id));

                    if (!mselEntity.CiteScoringModelId.HasValue)
                    {
                        if (!string.IsNullOrEmpty(mselEntity.CiteScoringModelName) &&
                            scoringModelMapping.TryGetValue(mselEntity.CiteScoringModelName, out var newId))
                        {
                            mselEntity.CiteScoringModelId = newId;
                            mselEntity.CiteScoringModelName = scoringModels.FirstOrDefault(sm => sm.Id == newId)?.Description ?? mselEntity.CiteScoringModelName;
                            _logger.LogInformation("Auto-mapped MSEL {MselId} scoring model by name to {NewId}",
                                mselEntity.Id, newId);
                            AddChange(result, "citeScoringModel", $"Linked to the CITE scoring model \"{mselEntity.CiteScoringModelName}\" by name.");
                        }
                        else
                        {
                            mselEntity.CiteScoringModelId = null;
                            AddChange(result, "citeScoringModel", $"Scoring model \"{mselEntity.CiteScoringModelName}\" was not found in CITE. Choose one before pushing.");
                        }
                    }
                    // Check if the scoring model ID exists in CITE
                    else if (!scoringModelIds.Contains(mselEntity.CiteScoringModelId.Value))
                    {
                        var oldId = mselEntity.CiteScoringModelId.Value;

                        // Try to map by name first (if CiteScoringModelName is populated)
                        if (!string.IsNullOrEmpty(mselEntity.CiteScoringModelName) &&
                            scoringModelMapping.TryGetValue(mselEntity.CiteScoringModelName, out var newId))
                        {
                            mselEntity.CiteScoringModelId = newId;
                            mselEntity.CiteScoringModelName = scoringModels.FirstOrDefault(sm => sm.Id == newId)?.Description ?? mselEntity.CiteScoringModelName;
                            _logger.LogInformation("Auto-mapped MSEL {MselId} scoring model from {OldId} to {NewId}",
                                mselEntity.Id, oldId, newId);
                            AddChange(result, "citeScoringModel", $"The file's scoring model id is not in CITE; linked to \"{mselEntity.CiteScoringModelName}\" by name.");
                        }
                        else
                        {
                            // Invalid scoring model ID - clear only the ID so user can
                            // still see the intended scoring model name in the UI.
                            _logger.LogWarning("MSEL {MselId} has invalid CITE scoring model ID {ScoringModelId}, clearing for manual selection",
                                mselEntity.Id, oldId);
                            mselEntity.CiteScoringModelId = null;
                            AddChange(result, "citeScoringModel", string.IsNullOrWhiteSpace(mselEntity.CiteScoringModelName)
                                ? "The file's scoring model was not found in CITE. Choose one before pushing."
                                : $"Scoring model \"{mselEntity.CiteScoringModelName}\" was not found in CITE. Choose one before pushing.");
                        }
                    }
                    else
                    {
                        // Valid ID - populate name from CITE if not already set
                        if (string.IsNullOrEmpty(mselEntity.CiteScoringModelName))
                        {
                            var nameEntry = scoringModelMapping.FirstOrDefault(kvp => kvp.Value == mselEntity.CiteScoringModelId.Value);
                            if (!string.IsNullOrEmpty(nameEntry.Key))
                            {
                                mselEntity.CiteScoringModelName = nameEntry.Key;
                            }
                        }
                    }
                }
                catch (System.Exception ex)
                {
                    _logger.LogWarning("Failed to validate CITE scoring model for MSEL {MselId}, clearing scoring model ID. Error: {ErrorMessage}", mselEntity.Id, ex.Message);
                    // Don't block import on validation failure - CITE might be unavailable or client out of sync
                    // Clear the scoring model ID so user can set it manually in the UI.
                    // Keep the imported name for context.
                    mselEntity.CiteScoringModelId = null;
                    AddFailure(result, "citeScoringModel", "Could not check the scoring model in CITE, so it was not linked. Choose one before pushing.");
                }
            }

            // Validate and fix team type IDs if MSEL uses CITE integration
            if (mselEntity.UseCite && mselEntity.Teams.Any())
            {
                try
                {
                    // Get team types from CITE API (uses user's auth token from HTTP context)
                    var teamTypes = await _citeApiClient.GetTeamTypesAsync(ct);
                    var teamTypeMapping = teamTypes.ToDictionary(
                        tt => tt.Name,
                        tt => tt.Id,
                        StringComparer.OrdinalIgnoreCase);
                    var teamTypeIds = new HashSet<Guid>(teamTypes.Select(tt => tt.Id));

                    // Get default team type: prefer "Standard", otherwise use first available
                    var defaultTeamType = teamTypes.FirstOrDefault(tt => tt.Name.Equals("Standard", StringComparison.OrdinalIgnoreCase))
                                       ?? teamTypes.FirstOrDefault();
                    var defaultTeamTypeId = defaultTeamType?.Id ?? Guid.Empty;
                    var defaultTeamTypeName = defaultTeamType?.Name;

                    foreach (var team in mselEntity.Teams)
                    {
                        if (!team.CiteTeamTypeId.HasValue)
                        {
                            // Assign default team type to teams missing one
                            if (defaultTeamTypeId != Guid.Empty)
                            {
                                team.CiteTeamTypeId = defaultTeamTypeId;
                                team.CiteTeamTypeName = defaultTeamTypeName;
                                _logger.LogInformation("Team {TeamId} had no CITE team type, defaulted to {DefaultName} ({DefaultId})",
                                    team.Id, defaultTeamTypeName, defaultTeamTypeId);
                                AddChange(result, "teams", $"Team {TeamLabel(team)} had no CITE team type; set to \"{defaultTeamTypeName}\".");
                            }
                        }
                        else if (!teamTypeIds.Contains(team.CiteTeamTypeId.Value))
                        {
                            var oldId = team.CiteTeamTypeId.Value;

                            // Try to map by name first (if CiteTeamTypeName is populated)
                            if (!string.IsNullOrEmpty(team.CiteTeamTypeName) &&
                                teamTypeMapping.TryGetValue(team.CiteTeamTypeName, out var newId))
                            {
                                team.CiteTeamTypeId = newId;
                                _logger.LogInformation("Auto-mapped team {TeamId} type from {OldId} to {NewId}",
                                    team.Id, oldId, newId);
                                continue;
                            }

                            // Fall back to default team type (Standard preferred, or first available)
                            if (defaultTeamTypeId != Guid.Empty)
                            {
                                var fileTeamTypeName = team.CiteTeamTypeName;
                                team.CiteTeamTypeId = defaultTeamTypeId;
                                team.CiteTeamTypeName = defaultTeamTypeName;
                                _logger.LogWarning("Team {TeamId} had invalid CITE team type ID {OldId}, defaulted to {NewId}",
                                    team.Id, oldId, defaultTeamTypeId);
                                AddChange(result, "teams", string.IsNullOrWhiteSpace(fileTeamTypeName)
                                    ? $"Team {TeamLabel(team)}'s CITE team type was not found; set to \"{defaultTeamTypeName}\"."
                                    : $"Team {TeamLabel(team)}'s CITE team type \"{fileTeamTypeName}\" was not found; set to \"{defaultTeamTypeName}\".");
                            }
                            else
                            {
                                _logger.LogError("Team {TeamId} has invalid CITE team type ID {TeamTypeId} and no team types found in CITE",
                                    team.Id, oldId);
                                AddChange(result, "teams", $"Team {TeamLabel(team)}'s CITE team type was not found, and CITE has no team types to use instead.");
                            }
                        }
                        else
                        {
                            // Valid ID - populate name from CITE if not already set
                            if (string.IsNullOrEmpty(team.CiteTeamTypeName))
                            {
                                var nameEntry = teamTypeMapping.FirstOrDefault(kvp => kvp.Value == team.CiteTeamTypeId.Value);
                                if (!string.IsNullOrEmpty(nameEntry.Key))
                                {
                                    team.CiteTeamTypeName = nameEntry.Key;
                                }
                            }
                        }
                    }
                }
                catch (System.Exception ex)
                {
                    _logger.LogWarning("Failed to validate CITE team types for MSEL {MselId}, continuing with import. Error: {ErrorMessage}", mselEntity.Id, ex.Message);
                    // Don't block import on validation failure - CITE might be unavailable
                    AddFailure(result, "citeTeamTypes", "Could not check the teams' CITE team types, so they were imported unchecked.");
                }
            }

            // The file's copy of its Caster directory is read straight into the entity, so it is checked as an
            // import into Caster checks it.
            if (mselEntity.CasterExport != null)
                CasterExportService.Validate(mselEntity.CasterExport);

            // A directory ID from another environment, or one this user cannot view in Caster, is dropped
            // rather than failing the import. The push imports the file's copy of the directory in its place;
            // without one, the planner picks a directory afterwards.
            var casterCopy = mselEntity.CasterExport == null ? null : $"the MSEL's copy of it (from the Caster project \"{mselEntity.CasterExport.ProjectName}\")";
            if (mselEntity.CasterDirectoryId != null)
            {
                try
                {
                    await _casterService.GetDirectoryAsync((Guid)mselEntity.CasterDirectoryId, ct);
                }
                catch (System.Exception ex)
                {
                    _logger.LogWarning("Dropping Caster directory {DirectoryId} from imported MSEL {MselId}: {ErrorMessage}", mselEntity.CasterDirectoryId, mselEntity.Id, ex.Message);
                    mselEntity.CasterDirectoryId = null;
                    if (casterCopy != null)
                        AddChange(result, "casterDirectoryId", $"The Caster directory is not in this Caster, or you cannot view it, so pushing imports {casterCopy} as a new Caster project.");
                    else if (mselEntity.UseCaster)
                        AddChange(result, "casterDirectoryId", "The Caster directory is not in this Caster, or you cannot view it. Select the MSEL's Caster directory before pushing.");
                }
            }
            else if (mselEntity.UseCaster && casterCopy != null)
            {
                AddChange(result, "casterDirectoryId", $"The MSEL has no Caster directory, so pushing imports {casterCopy} as a new Caster project.");
            }

            // A Player view template from another environment, or one this user cannot view in Player, is dropped
            // rather than failing the import; the push then builds the view from the MSEL's own applications and files.
            if (mselEntity.PlayerViewTemplateId != null)
            {
                try
                {
                    mselEntity.PlayerViewTemplateName = (await _playerViewTemplateService.GetTemplateAsync((Guid)mselEntity.PlayerViewTemplateId, ct)).Name;
                }
                catch (System.Exception ex)
                {
                    _logger.LogWarning("Dropping Player view template {TemplateId} from imported MSEL {MselId}: {ErrorMessage}", mselEntity.PlayerViewTemplateId, mselEntity.Id, ex.Message);
                    var name = string.IsNullOrWhiteSpace(mselEntity.PlayerViewTemplateName) ? "" : $" \"{mselEntity.PlayerViewTemplateName}\"";
                    mselEntity.PlayerViewTemplateId = null;
                    mselEntity.PlayerViewTemplateName = null;
                    AddChange(result, "playerViewTemplateId", $"The Player view template{name} is not in this Player, is not a template, or you cannot view it, so pushing builds the view from the MSEL's own Player applications and files. Select a view template to clone one instead.");
                }
            }

            // make a copy and add it to the database. An import keeps the file's name, which every pushed
            // app inherits, unless a MSEL here already has that name; only then add the importer's name.
            var fileName = mselEntity.Name;
            var nameInUse = await _context.Msels
                .AnyAsync(m => m.Name.ToLower() == (mselEntity.Name ?? "").ToLower(), ct);
            try
            {
                mselEntity = await privateMselCopyAsync(mselEntity, null, ct, keepName: !nameInUse, newId: mselId);
            }
            catch (DbUpdateException ex)
            {
                // the save is one transaction, so nothing was imported; say what the database refused
                // instead of EF's "see the inner exception", which a planner never sees
                // the name comes from the uploaded file, so a line break in it cannot start a forged log line
                _logger.LogWarning(ex, "The import of MSEL {MselName} could not be saved", mselEntity.Name?.Replace("\r", " ").Replace("\n", " "));
                throw new BadRequestException(ImportSaveFailure(ex));
            }
            if (nameInUse)
                AddChange(result, "name", $"A MSEL named \"{fileName}\" already exists, so this one was named \"{mselEntity.Name}\".");
            // a file from before every move had its own start time is imported as it is, and the planner told
            foreach (var problem in MoveOrder.FindProblems(mselEntity.Moves))
                AddChange(result, "moves", $"{problem} Each move must start after the move before it; fix the start times on the Moves tab before pushing.");

            // Integrations stay as the file had them; pushing creates content in each app that is on.
            if (mselEntity.UsePlayer) AddChange(result, "usePlayer", "Player integration is on.");
            if (mselEntity.UseGallery) AddChange(result, "useGallery", "Gallery integration is on.");
            if (mselEntity.UseCite) AddChange(result, "useCite", "CITE integration is on.");
            if (mselEntity.UseCaster) AddChange(result, "useCaster", "Caster integration is on.");
            foreach (var note in automationNotes ?? [])
                AddChange(result, "automationTasks", note);

            result.Imported = new MselImportCounts
            {
                Moves = mselEntity.Moves.Count,
                ScenarioEvents = mselEntity.ScenarioEvents.Count,
                Cards = mselEntity.Cards.Count,
                Teams = mselEntity.Teams.Count,
                DataFields = mselEntity.DataFields.Count,
                Pages = mselEntity.Pages.Count
            };
            result.Msel = mselEntity.ToMsel();
            return result;
        }

        private static void AddChange(MselImportResult result, string field, string message)
        {
            result.Changes.Add(new MselImportMessage { Field = field, Message = message });
        }

        private static void AddFailure(MselImportResult result, string step, string message)
        {
            result.Failures.Add(new MselImportFailure { Step = step, Message = message });
        }

        /// <summary>
        /// What the database refused in a failed import, by table and constraint name. Nothing from the
        /// database's own message goes out, as its detail can quote the file's values.
        /// </summary>
        private static string ImportSaveFailure(DbUpdateException ex)
        {
            if (ex.InnerException is not Npgsql.PostgresException postgres)
                return "The MSEL could not be imported because the database refused to save it. Nothing was imported.";
            var table = string.IsNullOrEmpty(postgres.TableName) ? "" : $" in {postgres.TableName}";
            var what = postgres.SqlState switch
            {
                Npgsql.PostgresErrorCodes.ForeignKeyViolation => $"a row{table} refers to something this Blueprint does not have",
                Npgsql.PostgresErrorCodes.UniqueViolation => $"the file has the same row twice{table}",
                Npgsql.PostgresErrorCodes.NotNullViolation when !string.IsNullOrEmpty(postgres.ColumnName) => $"a row{table} has no {postgres.ColumnName}",
                Npgsql.PostgresErrorCodes.CheckViolation => $"a row{table} breaks a database rule",
                _ => $"the database refused a row{table}"
            };
            var constraint = string.IsNullOrEmpty(postgres.ConstraintName) ? "" : $" ({postgres.ConstraintName})";
            return $"The MSEL could not be imported because {what}{constraint}. Nothing was imported.";
        }

        private static string TeamLabel(TeamEntity team)
        {
            return string.IsNullOrWhiteSpace(team.ShortName) ? team.Name : team.ShortName;
        }

        /// <summary>
        /// Points the file's competency links, the MSEL's and its teams', at this Blueprint's competencies.
        /// A competency id is local to the Blueprint that exported it, so a link keeps its id only when that
        /// competency is here; otherwise it is matched by the framework code and competency code the export
        /// carries. A link with no match, or from an older file that carries no codes, is dropped rather
        /// than failing the whole import on its foreign key, and the report says how many and which
        /// frameworks are missing. Competency data fields are then held to the competencies that were kept.
        /// </summary>
        private async Task MatchImportedCompetenciesAsync(MselEntity mselEntity, MselImportResult result, CancellationToken ct)
        {
            var teamLinks = mselEntity.Teams.SelectMany(t => t.TeamCompetencies).ToList();
            var carried = mselEntity.MselCompetencies.Select(l => (l.CompetencyId, l.Competency))
                .Concat(teamLinks.Select(l => (l.CompetencyId, l.Competency)))
                .ToList();
            // a file from before MSELs had competencies has none to hold its data fields to
            var hasMselCompetencies = mselEntity.MselCompetencies.Count > 0;
            if (carried.Count == 0)
            {
                await RemoveUnknownCompetencyCodesAsync(mselEntity, null, result, ct);
                return;
            }

            var fileIds = carried.Select(c => c.CompetencyId).Distinct().ToList();
            var localCodesById = await _context.Competencies
                .AsNoTracking()
                .Where(c => fileIds.Contains(c.Id))
                .Select(c => new { c.Id, c.IdNumber })
                .ToDictionaryAsync(c => c.Id, c => c.IdNumber, ct);
            var frameworkCodes = carried.Select(c => c.Competency?.CompetencyFramework?.IdNumber)
                .Where(code => !string.IsNullOrEmpty(code)).Distinct().ToList();
            var competencyCodes = carried.Select(c => c.Competency?.IdNumber)
                .Where(code => !string.IsNullOrEmpty(code)).Distinct().ToList();
            var localByCode = new Dictionary<(string, string), Guid>();
            var localFrameworkCodes = new HashSet<string>();
            if (frameworkCodes.Count > 0 && competencyCodes.Count > 0)
            {
                var matches = await _context.Competencies
                    .AsNoTracking()
                    .Where(c => frameworkCodes.Contains(c.CompetencyFramework.IdNumber) && competencyCodes.Contains(c.IdNumber))
                    .Select(c => new { Framework = c.CompetencyFramework.IdNumber, c.IdNumber, c.Id })
                    .ToListAsync(ct);
                foreach (var match in matches)
                    localByCode[(match.Framework, match.IdNumber)] = match.Id;
                localFrameworkCodes = (await _context.CompetencyFrameworks
                    .AsNoTracking()
                    .Where(f => frameworkCodes.Contains(f.IdNumber))
                    .Select(f => f.IdNumber)
                    .ToListAsync(ct)).ToHashSet();
            }

            var dropped = 0;
            var missingFrameworks = new List<string>();
            // the codes of the competencies kept, which are what Competency data fields name
            var keptCodes = new HashSet<string>();
            Guid? Match(Guid competencyId, CompetencyEntity competency)
            {
                if (localCodesById.TryGetValue(competencyId, out var localCode))
                {
                    keptCodes.Add(localCode);
                    return competencyId;
                }
                var frameworkCode = competency?.CompetencyFramework?.IdNumber;
                if (!string.IsNullOrEmpty(frameworkCode) && !string.IsNullOrEmpty(competency.IdNumber) &&
                    localByCode.TryGetValue((frameworkCode, competency.IdNumber), out var localId))
                {
                    keptCodes.Add(competency.IdNumber);
                    return localId;
                }
                dropped++;
                if (!string.IsNullOrEmpty(frameworkCode) && !localFrameworkCodes.Contains(frameworkCode))
                {
                    var framework = competency.CompetencyFramework;
                    var label = string.IsNullOrWhiteSpace(framework.Name) ? framework.IdNumber : framework.Name;
                    if (!string.IsNullOrWhiteSpace(framework.Version))
                        label += $" {framework.Version}";
                    if (!missingFrameworks.Contains(label))
                        missingFrameworks.Add(label);
                }
                return null;
            }

            var mselLinks = new List<MselCompetencyEntity>();
            foreach (var link in mselEntity.MselCompetencies)
            {
                var competencyId = Match(link.CompetencyId, link.Competency);
                link.Msel = null;
                link.Competency = null;
                // two of the file's competencies can be one competency here; the link is unique per MSEL
                if (competencyId == null || mselLinks.Any(l => l.CompetencyId == competencyId))
                    continue;
                link.CompetencyId = competencyId.Value;
                mselLinks.Add(link);
            }
            mselEntity.MselCompetencies = mselLinks;
            foreach (var team in mselEntity.Teams)
            {
                var teamCompetencies = new List<TeamCompetencyEntity>();
                foreach (var link in team.TeamCompetencies)
                {
                    var competencyId = Match(link.CompetencyId, link.Competency);
                    link.Team = null;
                    link.Competency = null;
                    if (competencyId == null || teamCompetencies.Any(l => l.CompetencyId == competencyId))
                        continue;
                    link.CompetencyId = competencyId.Value;
                    teamCompetencies.Add(link);
                }
                team.TeamCompetencies = teamCompetencies;
            }

            if (dropped > 0)
            {
                var message = dropped == 1
                    ? "1 competency link to the MSEL or a team was not imported because its competency is not in this Blueprint."
                    : $"{dropped} competency links to the MSEL or its teams were not imported because their competencies are not in this Blueprint.";
                if (missingFrameworks.Count > 0)
                    message += $" Missing competency framework{(missingFrameworks.Count == 1 ? "" : "s")}: {string.Join(", ", missingFrameworks)}.";
                AddChange(result, "competencies", message);
            }

            await RemoveUnknownCompetencyCodesAsync(mselEntity, hasMselCompetencies ? keptCodes : null, result, ct);
        }

        /// <summary>
        /// A Competency data field's options and its scenario event values name competencies by code (an
        /// option's name, a comma-separated value), with no foreign key to catch a code that names nothing
        /// here. Codes of competencies the import kept stay; the rest are removed and counted in the report.
        /// <paramref name="keptCodes"/> null means the file had no MSEL competencies to hold the codes to, as
        /// files from before competencies were exported do; a code then stays if any competency here has it.
        /// </summary>
        private async Task RemoveUnknownCompetencyCodesAsync(MselEntity mselEntity, HashSet<string> keptCodes, MselImportResult result, CancellationToken ct)
        {
            var fieldIds = mselEntity.DataFields
                .Where(df => df.DataType == DataFieldType.Competency)
                .Select(df => df.Id)
                .ToHashSet();
            if (fieldIds.Count == 0)
                return;
            var options = mselEntity.DataFields.Where(df => fieldIds.Contains(df.Id)).SelectMany(df => df.DataOptions).ToList();
            var values = mselEntity.ScenarioEvents
                .SelectMany(se => se.DataValues)
                .Where(dv => fieldIds.Contains(dv.DataFieldId) && !string.IsNullOrWhiteSpace(dv.Value))
                .ToList();
            static List<string> Codes(string value) =>
                value.Split(',').Select(code => code.Trim()).Where(code => code.Length > 0).ToList();
            if (keptCodes == null)
            {
                var named = options.Select(o => o.OptionName)
                    .Concat(values.SelectMany(v => Codes(v.Value)))
                    .Where(code => !string.IsNullOrEmpty(code))
                    .Distinct()
                    .ToList();
                keptCodes = named.Count == 0 ? [] : (await _context.Competencies
                    .AsNoTracking()
                    .Where(c => named.Contains(c.IdNumber))
                    .Select(c => c.IdNumber)
                    .ToListAsync(ct)).ToHashSet();
            }

            var droppedOptions = 0;
            foreach (var dataField in mselEntity.DataFields.Where(df => fieldIds.Contains(df.Id)))
            {
                var kept = dataField.DataOptions.Where(o => o.OptionName != null && keptCodes.Contains(o.OptionName)).ToList();
                droppedOptions += dataField.DataOptions.Count - kept.Count;
                dataField.DataOptions = kept;
            }
            var droppedValueCodes = 0;
            foreach (var value in values)
            {
                var codes = Codes(value.Value);
                var kept = codes.Where(keptCodes.Contains).ToList();
                if (kept.Count == codes.Count)
                    continue;
                droppedValueCodes += codes.Count - kept.Count;
                value.Value = string.Join(", ", kept);
            }

            if (droppedOptions == 0 && droppedValueCodes == 0)
                return;
            var removed = new List<string>();
            if (droppedOptions > 0)
                removed.Add(droppedOptions == 1 ? "1 option" : $"{droppedOptions} options");
            if (droppedValueCodes > 0)
                removed.Add(droppedValueCodes == 1 ? "1 entry in scenario event values" : $"{droppedValueCodes} entries in scenario event values");
            AddChange(result, "competencies",
                $"Competencies that are not in this Blueprint were removed from Competency data fields: {string.Join(" and ", removed)}.");
        }

        // Moves and events can be saved out of order while a MSEL is edited, but a push needs them valid.
        private async Task ValidateMovesAsync(Guid mselId, CancellationToken ct)
        {
            var moves = await _context.Moves.AsNoTracking().Where(m => m.MselId == mselId).ToListAsync(ct);
            var eventStarts = await _context.ScenarioEvents.AsNoTracking()
                .Where(e => e.MselId == mselId).Select(e => e.DeltaSeconds).ToListAsync(ct);
            var problems = MoveOrder.FindPushProblems(moves, eventStarts);
            if (problems.Count > 0)
                throw new ConflictException(
                    $"Fix the moves before pushing. {string.Join(" ", problems)} Each move must start after the move before it, and every scenario event must start in a move.");
        }

        // The CITE push makes an evaluation from the MSEL's scoring model and a CITE move from each move, at its
        // situation time. The MSEL can be saved without either, but the push needs both.
        private async Task ValidateCiteSetupAsync(MselEntity msel, CancellationToken ct)
        {
            var problems = new List<string>();
            if (msel.CiteScoringModelId == null &&
                !await _context.MselScoringModels.AnyAsync(sm => sm.MselId == msel.Id, ct))
                problems.Add("The MSEL has no CITE scoring model. Choose one from CITE or author one in Blueprint.");
            var untimedMoves = await _context.Moves.AsNoTracking()
                .Where(m => m.MselId == msel.Id && m.SituationTime == null)
                .OrderBy(m => m.MoveNumber)
                .Select(m => m.MoveNumber)
                .ToListAsync(ct);
            if (untimedMoves.Count == 1)
                problems.Add($"Move {untimedMoves[0]} has no situation time.");
            else if (untimedMoves.Count > 1)
                problems.Add($"Moves {string.Join(", ", untimedMoves)} have no situation time.");
            if (problems.Count > 0)
                throw new ConflictException($"Fix the CITE setup before pushing. {string.Join(" ", problems)}");
        }

        // Player refuses an application url with a scheme other than http(s). A MSEL's applications are checked
        // when they are saved, but a copied or imported MSEL brings its own, so the push checks them all first
        // rather than leave Player's refusal to the background push, which only logs it.
        private async Task ValidatePlayerApplicationUrlsAsync(MselEntity msel, CancellationToken ct)
        {
            // a clone of a view template has the template's applications, which Player already accepted
            if (msel.PlayerViewTemplateId != null)
                return;
            var applications = await _context.PlayerApplications.AsNoTracking()
                .Where(a => a.MselId == msel.Id)
                .ToListAsync(ct);
            // the template, and then the url as the push fills it in from this installation's UI addresses
            var problems = applications
                .Select(a => (a.Name, Problem: PlayerApplicationUrls.Problem(a.Url) ??
                    PlayerApplicationUrls.PushProblem(a.Url, msel, _clientOptions)))
                .Where(x => x.Problem != null)
                .Select(x => $"\"{x.Name}\": {x.Problem}")
                .ToList();
            if (problems.Count > 0)
                throw new ConflictException($"Fix the Player applications before pushing. {string.Join(" ", problems)}");
        }

        // Gallery refuses an article url that is not empty or an absolute http(s) url. The push sends each
        // Gallery scenario event's Url value as it was typed, so it checks them all first rather than leave
        // Gallery's refusal to the background push, which only logs it.
        private async Task ValidateGalleryArticleUrlsAsync(Guid mselId, CancellationToken ct)
        {
            var dataFields = await _context.DataFields.AsNoTracking()
                .Where(df => df.MselId == mselId)
                .ToListAsync(ct);
            // the article push reads each parameter from the one field mapped to it, and fails on two
            var duplicated = dataFields
                .Where(df => !string.IsNullOrEmpty(df.GalleryArticleParameter))
                .GroupBy(df => df.GalleryArticleParameter)
                .Where(g => g.Count() > 1)
                .Select(g => $"{g.Key} ({string.Join(", ", g.Select(df => $"\"{df.Name}\""))})")
                .ToList();
            if (duplicated.Count > 0)
                throw new ConflictException(
                    $"Fix the Gallery articles before pushing. Each Gallery article parameter can be mapped to one data field, but these are mapped to more than one: {string.Join("; ", duplicated)}.");
            var urlKey = GalleryArticleParameter.Url.ToString();
            if (!dataFields.Any(df => df.GalleryArticleParameter == urlKey))
                return;

            var scenarioEvents = await _context.ScenarioEvents.AsNoTracking()
                .Where(se => se.MselId == mselId && se.IntegrationTarget != null && se.IntegrationTarget.Contains("Gallery"))
                .Include(se => se.DataValues)
                .ToListAsync(ct);
            var refused = scenarioEvents
                .Where(se => !GalleryArticleUrls.IsAllowed(
                    IntegrationGalleryExtensions.GetArticleValue(urlKey, se.DataValues, dataFields)))
                .Select(se =>
                {
                    var name = IntegrationGalleryExtensions.GetArticleValue(
                        GalleryArticleParameter.Name.ToString(), se.DataValues, dataFields);
                    return string.IsNullOrWhiteSpace(name) ? "one with no name" : $"\"{name}\"";
                })
                .ToList();
            if (refused.Count > 0)
                throw new ConflictException(
                    $"Fix the Gallery articles before pushing. {(refused.Count == 1 ? "The article" : "The articles")} {string.Join(", ", refused)}: {GalleryArticleUrls.InvalidMessage}");
        }

        public async Task<ViewModels.Msel> PushIntegrationsAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct)
        {
            // user must be a Content Developer or a MSEL owner
            if (!hasSystemPermission && !(await MselOwnerRequirement.IsMet(_user.GetId(), mselId, _context)))
                throw new ForbiddenException();
            // get the MSEL and verify data state
            var msel = await _context.Msels
                .Include(m => m.PlayerApplications)
                .ThenInclude(pa => pa.PlayerApplicationTeams)
                .AsSplitQuery()
                .SingleOrDefaultAsync(m => m.Id == mselId);
            if (msel == null)
                throw new EntityNotFoundException<MselEntity>($"MSEL {mselId} was not found when attempting to push integrations.");
            if (msel.PlayerViewId != null)
                throw new ConflictException($"MSEL {mselId} is already deployed.");
            if (msel.UseCaster)
                await ValidateCasterSetupAsync(msel, true, ct);
            await ValidateMovesAsync(mselId, ct);
            if (msel.UseCite)
                await ValidateCiteSetupAsync(msel, ct);
            if (msel.UsePlayer)
                await ValidatePlayerApplicationUrlsAsync(msel, ct);
            // the push clones the template as the service account, so it must still be one the pusher can view
            if (msel.UsePlayer && msel.PlayerViewTemplateId != null)
                await _playerViewTemplateService.GetTemplateAsync((Guid)msel.PlayerViewTemplateId, ct);
            if (msel.UseGallery)
                await ValidateGalleryArticleUrlsAsync(mselId, ct);
            // verify that no users are on more than one team
            var userVerificationErrorMessage = await FindDuplicateMselUsersAsync(mselId, ct);
            if (!String.IsNullOrWhiteSpace(userVerificationErrorMessage))
                throw new ConflictException(userVerificationErrorMessage);
            if (msel.UseCaster)
            {
                // A MSEL with only its copy of a directory, from another Caster, has it imported now as the pusher,
                // never as the service account: the copy can come from an uploaded file, so Caster checks that the
                // pusher may create a project, and the pusher owns it. The MSEL then links the new directory.
                if (msel.CasterDirectoryId == null)
                    await _casterExportService.ImportForPushAsync(msel, ct);
                // also covers a directory that arrived by copy rather than through UpdateAsync
                await _casterService.GetDirectoryAsync((Guid)msel.CasterDirectoryId, ct);
            }
            msel.Status = MselItemStatus.Pushing;
            msel.IntegrationStatus = "Pushing Integrations";
            // The run is the push from the moment it is asked for, so a push cancelled or failed before it
            // makes anything still has its row. Only one request may start it: a MSEL whose run is under way
            // or live is refused, and a failed push is pushed again on its own run, as it reuses its ids.
            var openRun = await _context.MselRuns.AsNoTracking()
                .Where(r => r.MselId == mselId)
                .Where(IntegrationRunExtensions.IsOpen)
                .Select(r => new { r.Id, r.Status })
                .FirstOrDefaultAsync(ct);
            if (openRun != null && openRun.Status != MselRunStatus.Failed)
                throw new ConflictException(openRun.Status == MselRunStatus.Deploying
                    ? $"MSEL {mselId} is already being pushed."
                    : $"MSEL {mselId} is already deployed.");
            // The run and the MSEL's Pushing status commit together, and only for the request that wins the
            // run: a failed run is claimed in one conditional update, and a new one is always inserted, so
            // the open-run index refuses it if another request started one since the read above.
            await using (var transaction = await _context.Database.BeginTransactionAsync(ct))
            {
                if (openRun != null && await IntegrationRunExtensions.RetryRunAsync(_context, mselId, ct) == 0)
                    throw new ConflictException($"MSEL {mselId} is already being pushed.");
                if (openRun == null)
                    IntegrationRunExtensions.AddRun(_context, msel, _user.GetId());
                try
                {
                    await _context.SaveChangesAsync(ct);
                }
                catch (DbUpdateException ex) when (ex.GetBaseException().Message.Contains(MselRunConfiguration.OpenRunIndex))
                {
                    throw new ConflictException($"MSEL {mselId} is already being pushed.");
                }
                await transaction.CommitAsync(ct);
            }
            _integrationQueue.Add(new IntegrationInformation { MselId = mselId, PlayerViewId = null, IsPush = true, FinalStatus = MselItemStatus.Deployed, UserId = _user.GetId() });

            // Track xAPI - Exercise Started
            if (_xApiService.IsConfigured())
            {
                await _xApiService.ExerciseStartedAsync(msel, ct);
            }

            return msel.ToMsel();
        }

        /// <summary>
        /// Redoes the Caster step of a push that failed there. Caster runs last, so everything else the push
        /// makes is already in place, and a fix made in Caster since is picked up by the new run.
        /// </summary>
        public async Task<ViewModels.Msel> RetryCasterAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct)
        {
            // user must be a Content Developer or a MSEL owner
            if (!hasSystemPermission && !(await MselOwnerRequirement.IsMet(_user.GetId(), mselId, _context)))
                throw new ForbiddenException();
            var msel = await _context.Msels.SingleOrDefaultAsync(m => m.Id == mselId, ct);
            if (msel == null)
                throw new EntityNotFoundException<MselEntity>($"MSEL {mselId} was not found.");
            // a pull's Caster errors read "ERROR: Caster - pull ...", but a pull never leaves the MSEL Pushing
            if (msel.Status != MselItemStatus.Pushing || msel.IntegrationStatus?.StartsWith(CasterPushErrorPrefix) != true ||
                !msel.UseCaster || msel.CasterDirectoryId == null)
                throw new ConflictException("Only a push that failed at its Caster step can retry Caster.");
            await _casterService.GetDirectoryAsync((Guid)msel.CasterDirectoryId, ct);
            // Claim the retry in one conditional update, and only queue it if this request won. Two retries
            // (a double-click, or two planners) would run two Caster threads on the same workspace, and a
            // cancel would reach only one of them.
            // The claim and the run's return to Deploying commit together: a claim left behind by a request
            // that stopped between the two would refuse every later retry with nothing queued.
            var failedStatus = msel.IntegrationStatus;
            await using (var transaction = await _context.Database.BeginTransactionAsync(ct))
            {
                // the run first, then the MSEL: the order a push request writes them in, so the two cannot deadlock
                await IntegrationRunExtensions.RetryRunAsync(_context, mselId, ct);
                var claimed = await _context.Msels
                    .Where(m => m.Id == mselId && m.Status == MselItemStatus.Pushing && m.IntegrationStatus == failedStatus)
                    .ExecuteUpdateAsync(s => s.SetProperty(m => m.IntegrationStatus, "Retrying Caster"), ct);
                if (claimed == 0)
                    throw new ConflictException("This push is no longer waiting for a Caster retry; one may already be running.");
                await transaction.CommitAsync(ct);
            }
            msel.IntegrationStatus = "Retrying Caster";
            _integrationQueue.Add(new IntegrationInformation { MselId = mselId, PlayerViewId = null, IsPush = true, CasterOnly = true, FinalStatus = MselItemStatus.Deployed, UserId = _user.GetId() });

            return msel.ToMsel();
        }

        // the start of the status a push leaves when its Caster step fails
        public const string CasterPushErrorPrefix = "ERROR: Caster - ";

        public async Task<ViewModels.Msel> PullIntegrationsAsync(Guid mselId, MselItemStatus finalStatus, bool hasSystemPermission, CancellationToken ct)
        {
            // user must be a Content Developer or a MSEL owner
            if (!hasSystemPermission && !(await MselOwnerRequirement.IsMet(_user.GetId(), mselId, _context)))
                throw new ForbiddenException();
            // get the MSEL and verify data state
            var msel = await _context.Msels.FindAsync(mselId);
            if (msel == null)
                throw new EntityNotFoundException<MselEntity>($"MSEL {mselId} was not found.");
            // add msel to process queue
            msel.Status = MselItemStatus.Pulling;
            msel.IntegrationStatus = "Pulling Integrations";
            await _context.SaveChangesAsync(ct);
            _integrationQueue.Add(new IntegrationInformation { MselId = mselId, PlayerViewId = null, IsPush = false, FinalStatus = finalStatus });

            // Track xAPI - Exercise Stopped
            if (_xApiService.IsConfigured())
            {
                await _xApiService.ExerciseStoppedAsync(msel, ct);
            }

            return msel.ToMsel();
        }

        public async Task CancelIntegrationsAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct)
        {
            // user must be a Content Developer or a MSEL owner
            if (!hasSystemPermission && !(await MselOwnerRequirement.IsMet(_user.GetId(), mselId, _context)))
                throw new ForbiddenException();
            _integrationService.CancelPush(mselId);
        }

        public async Task<ViewModels.Msel> ArchiveAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct)
        {
            // permissions will be checked in PullIntegrationsAsync
            await PullIntegrationsAsync(mselId, MselItemStatus.Archived, hasSystemPermission, ct);
            // get the MSEL and set status to aarchived
            var msel = await _context.Msels.FindAsync(mselId);
            msel.Status = MselItemStatus.Archived;
            await _context.SaveChangesAsync(ct);

            return msel.ToMsel();
        }

        // Checks a Caster MSEL without calling Caster, so an invitee with no Caster access can run them too.
        // Fails here, where the planner can fix the MSEL, not minutes into the push. A push imports a MSEL's copy
        // of a directory as the pusher (copyImports); a launch pushes as the service account, which never imports
        // one, so a template needs its directory.
        private async Task ValidateCasterSetupAsync(MselEntity msel, bool copyImports, CancellationToken ct)
        {
            // terraform attaches the VMs to the Player view and its teams
            if (!msel.UsePlayer)
                throw new ConflictException($"MSEL {msel.Id} uses Caster, which requires Player.");
            if (msel.CasterDirectoryId == null)
            {
                var hasCopy = await _context.MselCasterExports.AnyAsync(e => e.MselId == msel.Id, ct);
                if (hasCopy && !copyImports)
                    throw new ConflictException($"MSEL {msel.Id} has only a copy of its Caster directory. Use Import into Caster on its Caster tab before launching it.");
                if (!hasCopy)
                    throw new ConflictException($"MSEL {msel.Id} uses Caster but has no Caster directory selected.");
            }
            var teams = await _context.Teams.Where(t => t.MselId == msel.Id).Select(t => new { t.Name, t.CasterTeamVariable }).ToListAsync(ct);
            // Unless a MSEL team takes its place, Player gives the view its own Admin team,
            // which writes "admin" unless a MSEL team is mapped to it
            var teamVariables = teams.Select(t => (t.Name, t.CasterTeamVariable)).ToList();
            if (!teams.Any(t => IntegrationPlayerExtensions.IsAdminTeam(t.Name)))
                teamVariables.Add((IntegrationPlayerExtensions.PlayerAdminTeamName, null));
            var duplicates = IntegrationCasterExtensions.FindDuplicateTeamVariables(teamVariables);
            if (duplicates.Count > 0)
                throw new ConflictException(IntegrationCasterExtensions.DuplicateTeamVariablesMessage(duplicates));
        }

        private async Task<string> FindDuplicateMselUsersAsync(Guid mselId, CancellationToken ct)
        {
            var duplicateResultList = await _context.Teams
                .AsNoTracking()
                .Where(t => t.MselId == mselId && t.CiteTeamTypeId != null)
                .SelectMany(t => t.TeamUsers)
                .Select(tu => new DuplicateResult
                {
                    TeamId = tu.TeamId,
                    UserId = tu.UserId,
                    TeamName = tu.Team.ShortName,
                    UserName = tu.User.Name
                })
                .ToListAsync(ct);
            var duplicates = duplicateResultList
                .GroupBy(tu => tu.UserId)
                .Where(x => x.Count() > 1)
                .ToList();
            var explanation = "";
            if (duplicates.Any())
            {
                explanation = "Users can only be on one team.  The following users are on more than one team.  ";
                foreach (var dup in duplicates)
                {
                    var dupTeamUsers = dup.ToList();
                    explanation = explanation + "[" + dupTeamUsers[0].UserName + " is on teams ";
                    foreach (var teamUser in dupTeamUsers)
                    {
                        explanation = explanation + teamUser.TeamName + ", ";
                    }
                    explanation = explanation + "],   ";
                }
            }

            return explanation;
        }

        public async Task<IEnumerable<ViewModels.Msel>> GetMyJoinInvitationMselsAsync(CancellationToken ct)
        {
            var userId = _user.GetId();
            // get the user's teams
            var teamIdList = await _context.TeamUsers
                .Where(tu => tu.UserId == userId)
                .Select(tu => tu.TeamId)
                .ToListAsync(ct);
            // get the teams' deployed msels
            var teamMselList = await _context.Teams
                .Where(t =>
                    t.Msel.PlayerViewId != null &&
                    t.Msel.Status == MselItemStatus.Deployed &&
                    teamIdList.Contains(t.Id)
                )
                .Select(mt => mt.Msel)
                .ToListAsync(ct);
            // DISABLED: Auto-discovery based on email domain matching
            // Users must now use invitation links directly to join MSELs
            // Only return MSELs where the user is already on a team
            var mselList = teamMselList.OrderByDescending(m => m.DateCreated);

            return mselList.Select(x => x.ToMsel()).ToList();
        }

        public async Task<IEnumerable<ViewModels.Msel>> GetMyLaunchInvitationMselsAsync(CancellationToken ct)
        {
            // DISABLED: Auto-discovery based on email domain matching
            // Users must now use invitation links directly to launch MSELs
            return new List<ViewModels.Msel>();
        }

        /// <summary>
        /// Joins the current user to a MSEL that has already been launched
        /// </summary>
        /// <param name="mselId"></param>
        /// <param name="teamId"></param>
        /// <param name="ct"></param>
        /// <returns>The Player View ID</returns>
        public async Task<Guid> JoinMselByInvitationAsync(Guid mselId, Guid? teamId, CancellationToken ct)
        {
            var msel = await _context.Msels.SingleOrDefaultAsync(m => m.Id == mselId);
            if (msel == null)
                throw new EntityNotFoundException<MselEntity>($"MSEL {mselId} was not found when attempting to join.");

            var userId = _user.GetId();
            // A user who is already in this MSEL's Player View has joined before. They must not be
            // locked out of their own event by an invitation that has since expired or filled up, so
            // the invitation is optional for them - but their Blueprint team membership is still
            // reconciled below, because that is the one thing the Player View does not prove.
            var myDeployedMselIds = await GetMyDeployedMselIdsAsync(ct);
            var isAlreadyInPlayerView = myDeployedMselIds.Contains(mselId);

            var invitation = await GetValidInvitationAsync(mselId, teamId, !isAlreadyInPlayerView, ct);
            if (invitation != null)
            {
                // Add the user to the Blueprint team on every join, not just a first one. The
                // Player/Gallery/Cite joins below are queued only for a first join, so a user who
                // reached the Player View some other way would otherwise be a member of every
                // application except Blueprint, with no way for the invitation link to fix it.
                var citeTeamRole = await AddUserToMselTeamAsync(mselId, invitation, userId, ct);

                // Only a first join consumes an invitation seat and needs the other applications
                // updated - a returning user is already counted and already on those teams.
                if (!isAlreadyInPlayerView)
                {
                    // increment the invitation use count
                    invitation.UserCount++;
                }

                await _context.SaveChangesAsync(ct);

                if (!isAlreadyInPlayerView)
                {
                    // add the join data to the join queue
                    var joinInformation = new JoinInformation
                    {
                        UserId = userId,
                        TeamId = invitation.TeamId,
                        UsePlayer = msel.UsePlayer,
                        UseGallery = msel.UseGallery,
                        UseCite = msel.UseCite && invitation.Team.CiteTeamTypeId != null,
                        CiteTeamRole = citeTeamRole
                    };
                    _joinQueue.Add(joinInformation);
                }
            }

            // Track xAPI - MSEL Joined
            if (_xApiService.IsConfigured())
            {
                await _xApiService.MselJoinedAsync(msel, ct);
            }

            return (Guid)msel.PlayerViewId;
        }

        /// <summary>
        /// Finds the invitation that entitles the current user to join a MSEL, optionally restricted to
        /// one team. When <paramref name="isRequired"/> is false, an unusable invitation returns null
        /// instead of throwing.
        /// </summary>
        private async Task<InvitationEntity> GetValidInvitationAsync(Guid mselId, Guid? teamId, bool isRequired, CancellationToken ct)
        {
            var emailClaim = _user.Claims.FirstOrDefault(c => c.Type == "email");
            var email = emailClaim == null ? "" : emailClaim.Value;
            var now = DateTime.UtcNow;

            var allInvitations = await _context.Invitations
                .Where(i => i.MselId == mselId)
                .Include(i => i.Msel)
                .Include(i => i.Team)
                .ToListAsync(ct);

            if (!allInvitations.Any())
            {
                if (!isRequired) return null;
                throw new ForbiddenException($"No invitations exist for MSEL {mselId}.");
            }

            // an invitation can only enroll the user in a team of its own MSEL
            var invitationList = allInvitations
                .Where(i =>
                    !i.WasDeactivated &&
                    i.ExpirationDateTime > now &&
                    i.UserCount < i.MaxUsersAllowed &&
                    i.Msel.Status == MselItemStatus.Deployed &&
                    i.Team != null && i.Team.MselId == mselId &&
                    (teamId == null || teamId == i.TeamId))
                .ToList();

            if (!invitationList.Any())
            {
                if (!isRequired) return null;
                var inv = allInvitations.First();
                var reasons = new List<string>();
                if (inv.WasDeactivated) reasons.Add("deactivated");
                if (inv.ExpirationDateTime <= now) reasons.Add($"expired (expiration: {inv.ExpirationDateTime}, now: {now})");
                if (inv.UserCount >= inv.MaxUsersAllowed) reasons.Add($"at capacity ({inv.UserCount}/{inv.MaxUsersAllowed})");
                if (inv.Msel.Status != MselItemStatus.Deployed) reasons.Add($"MSEL not deployed (status: {inv.Msel.Status})");
                if (inv.Team == null || inv.Team.MselId != mselId) reasons.Add("team is not in this MSEL");
                if (teamId != null && inv.TeamId != teamId) reasons.Add($"team mismatch (invitation team: {inv.TeamId}, requested: {teamId})");
                throw new ForbiddenException($"Invitation is not valid: {string.Join(", ", reasons)}");
            }

            var invitation = invitationList
                .SingleOrDefault(i =>
                    i.EmailDomain == null ||
                    i.EmailDomain.Length == 0 ||
                    (
                        i.EmailDomain.Contains('@') &&
                        email.EndsWith(i.EmailDomain)
                    )
                );
            if (invitation == null)
            {
                if (!isRequired) return null;
                var requiredDomains = string.Join(", ", invitationList.Select(i => i.EmailDomain).Distinct());
                throw new ForbiddenException($"Your email ({email}) does not match the invitation requirements. Required domain(s): {requiredDomains}");
            }

            return invitation;
        }

        /// <summary>
        /// Makes the user a member of the invited Blueprint team and gives them a MSEL role, if they do
        /// not have those already. Membership is checked across every team of the MSEL, because an
        /// invitation must not put a user on a second team of the same MSEL. A user on the invitation's
        /// team with no team role there is given the invitation's. Changes are staged only - the caller
        /// saves them.
        /// </summary>
        /// <returns>The user's team role on the invitation's team, or null for none, which CITE makes Member.</returns>
        private async Task<string> AddUserToMselTeamAsync(Guid mselId, InvitationEntity invitation, Guid userId, CancellationToken ct)
        {
            var teamId = invitation.TeamId;
            var mselTeamIds = await _context.Teams
                .Where(t => t.MselId == mselId)
                .Select(t => t.Id)
                .ToListAsync(ct);
            var isOnAMselTeam = await _context.TeamUsers
                .AnyAsync(tu => mselTeamIds.Contains(tu.TeamId) && tu.UserId == userId, ct);
            if (!isOnAMselTeam)
            {
                _context.TeamUsers.Add(new TeamUserEntity
                {
                    TeamId = teamId,
                    UserId = userId
                });
            }

            // add Viewer role to MSEL if user doesn't already have a role
            var hasMselRole = await _context.UserMselRoles
                .AnyAsync(umr => umr.MselId == mselId && umr.UserId == userId, ct);
            if (!hasMselRole)
            {
                _context.UserMselRoles.Add(new UserMselRoleEntity
                {
                    MselId = mselId,
                    UserId = userId,
                    Role = MselRole.Viewer
                });
            }

            // Someone joining through an invitation gets its team role, unless they already hold one on
            // that team; a planner's choice on the Teams tab is not overwritten by a join.
            var teamRole = await _context.UserTeamRoles
                .Where(utr => utr.TeamId == teamId && utr.UserId == userId)
                .Select(utr => utr.Role)
                .FirstOrDefaultAsync(ct);
            // Only for the invitation's team: a user already on another team of the MSEL stays there.
            var isOnInvitationTeam = !isOnAMselTeam ||
                await _context.TeamUsers.AnyAsync(tu => tu.TeamId == teamId && tu.UserId == userId, ct);
            if (teamRole == null && isOnInvitationTeam && !string.IsNullOrWhiteSpace(invitation.CiteTeamRole))
            {
                teamRole = invitation.CiteTeamRole;
                _context.UserTeamRoles.Add(new UserTeamRoleEntity(userId, teamId, teamRole));
            }
            return teamRole;
        }

        public async Task<Msel> LaunchMselByInvitationAsync(Guid mselId, Guid? teamId, CancellationToken ct)
        {
            //check to see if the MSEL exists
            var exists = await _context.Msels.AnyAsync(m => m.Id == mselId);
            if (!exists)
                throw new EntityNotFoundException<Msel>($"Msel {mselId} not found when attempting to launch.");

            // determine if the user has a valid invitation
            var email = _user.Claims.First(c => c.Type == "email")?.Value;
            var now = DateTime.UtcNow;
            var invitationList = await _context.Invitations
                .Where(i =>
                    !i.WasDeactivated &&
                    i.ExpirationDateTime > now &&
                    i.UserCount < i.MaxUsersAllowed &&
                    i.Msel.IsTemplate &&
                    i.MselId == mselId &&
                    i.Team.MselId == mselId &&
                    (teamId == null || i.TeamId == teamId))
                .ToListAsync(ct);
            var invitation = invitationList
                .SingleOrDefault(i =>
                    i.EmailDomain == null ||
                    i.EmailDomain.Length == 0 ||
                    (
                        i.EmailDomain.Contains('@') &&
                        email.EndsWith(i.EmailDomain)
                    )
                );
            if (invitation == null)
                throw new ForbiddenException();

            // the copy gets the template's teams and Caster settings, so check the template before using up an invitation
            var template = await _context.Msels.AsNoTracking().SingleAsync(m => m.Id == mselId, ct);
            if (template.UseCaster)
                await ValidateCasterSetupAsync(template, false, ct);
            // the launch pushes, so a template with moves out of order fails here for the planner to fix, not later for the participant
            await ValidateMovesAsync(mselId, ct);
            if (template.UseCite)
                await ValidateCiteSetupAsync(template, ct);
            // the copy keeps the template's application and article urls, and its push sends them
            if (template.UsePlayer)
                await ValidatePlayerApplicationUrlsAsync(template, ct);
            if (template.UseGallery)
                await ValidateGalleryArticleUrlsAsync(mselId, ct);

            // clone the template MSEL
            // A launch needs the template's directory, so it has no use for the copy, and the invitee, who owns the
            // launched MSEL, may not read the template's files
            // nor the template's task secrets, which the invitee, owning the launch, could use in a task of their own
            var mselEntity = await privateMselCopyAsync(mselId, invitation.TeamId, ct, keepCasterCopy: false, keepTaskSecrets: false);
            // create the new player view ID, so that the UI will be able to look for it to be created
            var playerViewId = Guid.NewGuid();
            // store it now, as a push does, so the view, its teams and the MSEL all use the same ID
            if (mselEntity.UsePlayer)
                mselEntity.PlayerViewId = playerViewId;
            // set the start time to the current time
            mselEntity.StartTime = DateTime.UtcNow;
            // increment the invitation use count
            invitation.UserCount++;
            // the launch is a push request, so its run exists before the queue takes it
            IntegrationRunExtensions.AddRun(_context, mselEntity, _user.GetId());
            await _context.SaveChangesAsync(ct);
            // add the launch data to the launch queue
            _integrationQueue.Add(new IntegrationInformation { MselId = mselEntity.Id, PlayerViewId = playerViewId, IsPush = true, UserId = _user.GetId() });
            // get the MSEL to return with the new Player View ID
            var launchedMsel = mselEntity.ToMsel();
            launchedMsel.PlayerViewId = playerViewId;

            return launchedMsel;
        }

        private async Task<IEnumerable<Guid>> GetMyDeployedMselIdsAsync(CancellationToken ct)
        {
            // get the IDs for MSELs where user is already on a team in a Player View
            var myViewIds = (await _playerService.GetMyViewsAsync(ct)).Select(v => v.Id).ToList();
            var myDeployedMselIds = await _context.Msels
                .Where(m => m.PlayerViewId != null && myViewIds.Contains((Guid)m.PlayerViewId))
                .Select(umr => umr.Id)
                .ToListAsync(ct);
            return myDeployedMselIds;
        }

    }

    public class DuplicateResult
    {
        public Guid TeamId { get; set; }
        public Guid UserId { get; set; }
        public string TeamName { get; set; }
        public string UserName { get; set; }
    }
}
