// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Player.Api.Client;
using Blueprint.Api.Data;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Infrastructure.Authorization;
using Blueprint.Api.Infrastructure.Exceptions;
using Blueprint.Api.Infrastructure.Extensions;

namespace Blueprint.Api.Services
{
    public interface IPlayerViewTemplateService
    {
        /// <summary>The Player view templates the caller can see in Player.</summary>
        Task<IEnumerable<ViewModels.PlayerViewTemplate>> GetTemplatesAsync(CancellationToken ct);
        /// <summary>The template, if the caller can see it in Player and it is a template; ForbiddenException or ConflictException otherwise.</summary>
        Task<ViewModels.PlayerViewTemplate> GetTemplateAsync(Guid templateId, CancellationToken ct);
        /// <summary>Player's team roles, which a MSEL team or team member can be given.</summary>
        Task<IEnumerable<ViewModels.PlayerTeamRole>> GetTeamRolesAsync(CancellationToken ct);
        /// <summary>What the MSEL's linked template holds, as the caller sees it in Player; null when it links none.</summary>
        Task<ViewModels.PlayerViewTemplateContents> GetContentsAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct);
        /// <summary>Copies the linked template's applications, team roles, team members and files into the MSEL, and unlinks it.</summary>
        Task StoreAsync(Guid mselId, Guid? templateId, bool hasSystemPermission, CancellationToken ct);

        Task DeleteStoredAsync(Guid mselId, bool applications, bool files, bool teams, bool hasSystemPermission, CancellationToken ct);
    }

    /// <summary>
    /// A MSEL's Player view template: a Player view marked as a template, which a push clones instead of building
    /// a view from the MSEL's own applications and files. Everything here asks Player as the caller, so a planner
    /// sees and stores only what Player shows them.
    /// </summary>
    public class PlayerViewTemplateService : IPlayerViewTemplateService
    {
        private readonly BlueprintContext _context;
        private readonly ClaimsPrincipal _user;
        private readonly IPlayerApiClient _playerApiClient;
        private readonly ILogger<PlayerViewTemplateService> _logger;

        public PlayerViewTemplateService(BlueprintContext context, IPrincipal user, IPlayerApiClient playerApiClient, ILogger<PlayerViewTemplateService> logger)
        {
            _context = context;
            _user = user as ClaimsPrincipal;
            _playerApiClient = playerApiClient;
            _logger = logger;
        }

        public async Task<IEnumerable<ViewModels.PlayerViewTemplate>> GetTemplatesAsync(CancellationToken ct)
        {
            ICollection<View> views;
            try
            {
                // every view needs Player's ViewViews permission ...
                views = await _playerApiClient.GetViewsAsync(ct);
            }
            catch (ApiException ex) when (ex.StatusCode == (int)HttpStatusCode.Forbidden)
            {
                // ... otherwise the views this user is a member of
                views = await _playerApiClient.GetMyViewsAsync(ct);
            }
            return views
                .Where(v => v.IsTemplate)
                .OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
                .Select(ToViewModel)
                .ToList();
        }

        public async Task<ViewModels.PlayerViewTemplate> GetTemplateAsync(Guid templateId, CancellationToken ct)
        {
            var view = await GetViewAsync(templateId, ct);
            if (!view.IsTemplate)
                throw new ConflictException($"Player view {view.Name} is not a template. Mark it as one in Player first.");
            return ToViewModel(view);
        }

        public async Task<IEnumerable<ViewModels.PlayerTeamRole>> GetTeamRolesAsync(CancellationToken ct)
        {
            var roles = await _playerApiClient.GetTeamRolesAsync(ct);
            return roles
                .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .Select(r => new ViewModels.PlayerTeamRole { Id = r.Id, Name = r.Name })
                .ToList();
        }

        public async Task<ViewModels.PlayerViewTemplateContents> GetContentsAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct)
        {
            var msel = await _context.Msels.AsNoTracking().SingleOrDefaultAsync(m => m.Id == mselId, ct)
                ?? throw new EntityNotFoundException<MselEntity>();
            // those who can read the MSEL's own Player applications (PlayerApplicationService.GetByMselAsync)
            if (!hasSystemPermission && !msel.IsTemplate && !await MselViewRequirement.IsMet(_user.GetId(), mselId, _context))
                throw new ForbiddenException();
            if (msel.PlayerViewTemplateId == null)
                return null;

            var template = await ReadTemplateAsync((Guid)msel.PlayerViewTemplateId, false, ct);
            var mselTeams = await _context.Teams.AsNoTracking()
                .Where(t => t.MselId == mselId)
                .Select(t => new { t.Id, t.Name })
                .ToListAsync(ct);
            return new ViewModels.PlayerViewTemplateContents
            {
                TemplateId = template.View.Id,
                TemplateName = template.View.Name,
                Teams = template.Teams.Select(t => new ViewModels.PlayerViewTemplateTeam
                {
                    Id = t.Id,
                    Name = t.Name,
                    RoleName = t.RoleName,
                    MselTeamId = mselTeams.FirstOrDefault(m => SameName(m.Name, t.Name))?.Id,
                }).ToList(),
                Applications = template.Applications.Select(a => new ViewModels.PlayerViewTemplateApplication
                {
                    Id = a.Id,
                    Name = a.Name,
                    Url = a.Url,
                    Icon = a.Icon,
                    Embeddable = a.Embeddable,
                    LoadInBackground = a.LoadInBackground,
                    Teams = a.Teams.Select(t => new ViewModels.PlayerViewTemplateApplicationTeam
                    {
                        TeamId = t.TeamId,
                        TeamName = template.Teams.FirstOrDefault(team => team.Id == t.TeamId)?.Name,
                        DisplayOrder = t.DisplayOrder,
                    }).OrderBy(t => t.TeamName, StringComparer.OrdinalIgnoreCase).ToList(),
                }).ToList(),
                Files = template.Files.Select(f => new ViewModels.PlayerViewTemplateFile
                {
                    Id = f.Id,
                    Name = f.Name,
                    TeamIds = f.TeamIds.ToList(),
                }).ToList(),
            };
        }

        // a template given is stored in place of the linked one, which is unlinked all the same
        public async Task StoreAsync(Guid mselId, Guid? templateId, bool hasSystemPermission, CancellationToken ct)
        {
            var msel = await GetEditableMselAsync(mselId, hasSystemPermission, ct);
            var sourceId = templateId ?? msel.PlayerViewTemplateId
                ?? throw new ConflictException("The MSEL links no Player view template to store. Select one first.");

            var template = await ReadTemplateAsync(sourceId, true, ct);
            foreach (var application in template.Applications)
            {
                var problem = PlayerApplicationUrls.Problem(application.Url);
                if (problem != null)
                    throw new ConflictException($"The template's application {application.Name} cannot be stored. {problem}");
            }

            var userId = _user.GetId();
            var now = DateTime.UtcNow;

            // the template's teams become the MSEL teams of the same names; the MSEL keeps teams the template lacks,
            // since a team carries the MSEL's cards, CITE actions and duties, invitations and competencies
            var mselTeams = await _context.Teams
                .Include(t => t.TeamUsers)
                .Where(t => t.MselId == mselId)
                .ToListAsync(ct);
            var teamFor = new Dictionary<Guid, TeamEntity>();
            foreach (var templateTeam in template.Teams)
            {
                var team = mselTeams.FirstOrDefault(t => SameName(t.Name, templateTeam.Name));
                if (team == null)
                {
                    team = new TeamEntity
                    {
                        Id = Guid.NewGuid(),
                        MselId = mselId,
                        Name = templateTeam.Name.Trim(),
                        ShortName = templateTeam.Name.Trim(),
                        CreatedBy = userId,
                    };
                    _context.Teams.Add(team);
                    mselTeams.Add(team);
                }
                else
                {
                    team.ModifiedBy = userId;
                    team.DateModified = now;
                }
                team.PlayerTeamRoleName = templateTeam.RoleName;
                teamFor[templateTeam.Id] = team;
            }

            // the template's members join the matching teams, as Blueprint users under their Player names
            var memberIds = template.Members.Select(m => m.UserId).Distinct().ToList();
            var knownUsers = (await _context.Users.Where(u => memberIds.Contains(u.Id)).Select(u => u.Id).ToListAsync(ct)).ToHashSet();
            foreach (var member in template.Members.GroupBy(m => m.UserId).Select(g => g.First()).Where(m => !knownUsers.Contains(m.UserId)))
            {
                _context.Users.Add(new UserEntity { Id = member.UserId, Name = member.UserName, CreatedBy = userId });
                knownUsers.Add(member.UserId);
            }
            foreach (var member in template.Members)
            {
                if (!teamFor.TryGetValue(member.TeamId, out var team))
                    continue;
                var teamUser = team.TeamUsers.FirstOrDefault(tu => tu.UserId == member.UserId);
                if (teamUser == null)
                {
                    teamUser = new TeamUserEntity(member.UserId, team.Id);
                    team.TeamUsers.Add(teamUser);
                }
                teamUser.PlayerTeamRoleName = member.RoleName;
            }

            // the MSEL's applications and files are replaced by the template's. The files are removed by key, so
            // their contents are never read back.
            var applications = await _context.PlayerApplications.Where(a => a.MselId == mselId).ToListAsync(ct);
            _context.PlayerApplications.RemoveRange(applications);
            var fileIds = await _context.PlayerFiles.Where(f => f.MselId == mselId).Select(f => f.Id).ToListAsync(ct);
            foreach (var fileId in fileIds)
                _context.PlayerFiles.Remove(new PlayerFileEntity { Id = fileId });

            // a stored file keeps the template file's id, so an application whose url names the file still finds it,
            // unless another MSEL already stored that file under that id
            var takenIds = (await _context.PlayerFiles
                .Where(f => f.MselId != mselId && template.Files.Select(t => t.Id).Contains(f.Id))
                .Select(f => f.Id)
                .ToListAsync(ct)).ToHashSet();
            var newFileIds = new Dictionary<Guid, Guid>();
            foreach (var file in template.Files)
            {
                var entity = PlayerFileService.NewFile(mselId, file.Name, file.Data, userId);
                entity.Id = takenIds.Contains(file.Id) ? Guid.NewGuid() : file.Id;
                newFileIds[file.Id] = entity.Id;
                foreach (var teamId in file.TeamIds.Where(teamFor.ContainsKey).Select(t => teamFor[t].Id).Distinct())
                    entity.PlayerFileTeams.Add(new PlayerFileTeamEntity { TeamId = teamId });
                _context.PlayerFiles.Add(entity);
            }

            foreach (var application in template.Applications)
            {
                var url = application.Url;
                foreach (var (from, to) in newFileIds.Where(p => p.Key != p.Value))
                    url = url?.Replace(from.ToString(), to.ToString(), StringComparison.OrdinalIgnoreCase);
                var entity = new PlayerApplicationEntity
                {
                    Id = Guid.NewGuid(),
                    MselId = mselId,
                    Name = application.Name,
                    Url = url,
                    Icon = application.Icon,
                    Embeddable = application.Embeddable,
                    LoadInBackground = application.LoadInBackground,
                    CreatedBy = userId,
                };
                foreach (var instance in application.Teams.Where(t => teamFor.ContainsKey(t.TeamId)).DistinctBy(t => teamFor[t.TeamId].Id))
                    entity.PlayerApplicationTeams.Add(new PlayerApplicationTeamEntity(entity.Id, teamFor[instance.TeamId].Id) { DisplayOrder = instance.DisplayOrder });
                _context.PlayerApplications.Add(entity);
            }

            // the MSEL now deploys what it stored, so the template is unlinked; one save, so a failure leaves nothing
            // half stored, and so the MselUpdated broadcast tells an open MSEL page
            msel.PlayerViewTemplateId = null;
            msel.PlayerViewTemplateName = null;
            msel.PlayerViewStoredFromName = template.View.Name;
            msel.PlayerViewStoredDate = now;
            msel.PlayerViewStoredBy = userId;
            msel.ModifiedBy = userId;
            msel.DateModified = now;
            await _context.SaveChangesAsync(ct);
            _logger.LogInformation("User {UserId} stored Player view template {TemplateId} in MSEL {MselId}: {Teams} teams, {Applications} applications, {Files} files",
                userId, template.View.Id, mselId, template.Teams.Count, template.Applications.Count, template.Files.Count);
        }

        // What Store put in the MSEL, deleted so it can link a view template: its Player applications with their team
        // instances, its files, and its teams with their Player roles and members, each as asked. Deleting a team also
        // deletes what the MSEL gave it (cards, CITE actions and duties, invitations, competencies), so teams are kept
        // unless asked for, and only EditMsels or the MSEL's owner may delete them, as for one team.
        public async Task DeleteStoredAsync(Guid mselId, bool applications, bool files, bool teams, bool hasSystemPermission, CancellationToken ct)
        {
            var msel = await GetEditableMselAsync(mselId, hasSystemPermission, ct);
            var userId = _user.GetId();
            if (teams && !hasSystemPermission && !await MselOwnerRequirement.IsMet(userId, mselId, _context))
                throw new ForbiddenException("Only the MSEL's owner, or a user who can edit all MSELs, can delete its teams.");
            if (applications)
                _context.PlayerApplications.RemoveRange(await _context.PlayerApplications.Where(a => a.MselId == mselId).ToListAsync(ct));
            if (files)
            {
                // by key alone, so the files' bytes are not read to delete them
                var fileIds = await _context.PlayerFiles.Where(f => f.MselId == mselId).Select(f => f.Id).ToListAsync(ct);
                _context.PlayerFiles.RemoveRange(fileIds.Select(id => new PlayerFileEntity { Id = id }));
            }
            if (teams)
                _context.Teams.RemoveRange(await _context.Teams.Where(t => t.MselId == mselId).ToListAsync(ct));
            // the record of what was stored goes with the applications and files it describes
            if (applications && files)
            {
                msel.PlayerViewStoredFromName = null;
                msel.PlayerViewStoredDate = null;
                msel.PlayerViewStoredBy = null;
            }
            msel.ModifiedBy = userId;
            msel.DateModified = DateTime.UtcNow;
            // one save, so a failure deletes nothing, and the MselUpdated broadcast tells an open MSEL page
            await _context.SaveChangesAsync(ct);
            _logger.LogInformation("User {UserId} deleted from MSEL {MselId} its stored Player applications: {Applications}, files: {Files}, teams: {Teams}",
                userId, mselId, applications, files, teams);
        }

        private record TemplateApplicationTeam(Guid TeamId, int DisplayOrder);
        private record TemplateApplication(Guid Id, string Name, string Url, string Icon, bool? Embeddable, bool? LoadInBackground, List<TemplateApplicationTeam> Teams);
        private record TemplateMember(Guid TeamId, Guid UserId, string UserName, string RoleName);
        private record TemplateFile(Guid Id, string Name, ICollection<Guid> TeamIds, byte[] Data);
        private record Template(View View, List<Team> Teams, List<TemplateApplication> Applications, List<TemplateMember> Members, List<TemplateFile> Files);

        // the template as the caller sees it in Player; withContents also reads its members and its files' bytes
        private async Task<Template> ReadTemplateAsync(Guid templateId, bool withContents, CancellationToken ct)
        {
            var view = await GetViewAsync(templateId, ct);
            if (!view.IsTemplate)
                throw new ConflictException($"Player view {view.Name} is no longer a template. Select another view template, or none.");
            try
            {
                var teams = (await _playerApiClient.GetViewTeamsAsync(templateId, ct))
                    .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                // an application left unset takes its Player application template's name, url and icon, as Player
                // shows it; Player's own placeholders, such as {viewId}, stay for the clone to fill in
                var viewApplications = await _playerApiClient.GetViewApplicationsAsync(templateId, ct);
                var applicationTemplates = viewApplications.Any(a => a.ApplicationTemplateId != null)
                    ? (await _playerApiClient.GetApplicationTemplatesAsync(ct)).ToDictionary(t => t.Id)
                    : new Dictionary<Guid, ApplicationTemplate>();
                var instances = new List<(Guid TeamId, ApplicationInstance Instance)>();
                foreach (var team in teams)
                    instances.AddRange((await _playerApiClient.GetTeamApplicationInstancesAsync(team.Id, ct)).Select(i => (team.Id, i)));
                var applications = viewApplications.Select(a =>
                {
                    applicationTemplates.TryGetValue(a.ApplicationTemplateId ?? Guid.Empty, out var source);
                    return new TemplateApplication(
                        a.Id,
                        a.Name ?? source?.Name,
                        (a.Url ?? source?.Url)?.OriginalString,
                        a.Icon ?? source?.Icon,
                        a.Embeddable ?? source?.Embeddable,
                        a.LoadInBackground ?? source?.LoadInBackground,
                        instances.Where(i => i.Instance.ApplicationId == a.Id)
                            .Select(i => new TemplateApplicationTeam(i.TeamId, (int)i.Instance.DisplayOrder))
                            .ToList());
                })
                .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

                // Player requires every file to have a team, so the teams' files are all of the view's
                var files = new Dictionary<Guid, FileModel>();
                foreach (var team in teams)
                    foreach (var file in await _playerApiClient.GetTeamFilesAsync(team.Id, ct))
                        files.TryAdd(file.Id, file);

                var members = new List<TemplateMember>();
                var contents = new List<TemplateFile>();
                if (withContents)
                {
                    var teamIds = teams.Select(t => t.Id).ToHashSet();
                    var users = new Dictionary<Guid, string>();
                    foreach (var team in teams)
                        foreach (var user in await _playerApiClient.GetTeamUsersAsync(team.Id, ct))
                            users.TryAdd(user.Id, user.Name);
                    foreach (var (userId, userName) in users)
                        foreach (var membership in await _playerApiClient.GetTeamMembershipsAsync(userId, templateId, ct))
                            if (teamIds.Contains(membership.TeamId))
                                members.Add(new TemplateMember(membership.TeamId, userId, userName, membership.RoleId == null ? null : membership.RoleName));

                    long total = 0;
                    foreach (var file in files.Values.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        var data = await DownloadAsync(file, ct);
                        total += data.LongLength;
                        if (total > PlayerFileService.MaxTotalBytes)
                            throw new ConflictException($"The template's files total more than {PlayerFileService.MaxTotalBytes / (1024 * 1024)} MB, more than a MSEL can store.");
                        contents.Add(new TemplateFile(file.Id, PlayerFileService.CheckName(file.Name, false), file.TeamIds ?? [], data));
                    }
                }
                else
                {
                    contents = files.Values
                        .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                        .Select(f => new TemplateFile(f.Id, f.Name, f.TeamIds ?? [], null))
                        .ToList();
                }
                return new Template(view, teams, applications, members, contents);
            }
            catch (ApiException ex) when (ex.StatusCode == (int)HttpStatusCode.Unauthorized || ex.StatusCode == (int)HttpStatusCode.Forbidden)
            {
                throw new ForbiddenException($"Player does not let you read all of view template {view.Name}.");
            }
        }

        private async Task<byte[]> DownloadAsync(FileModel file, CancellationToken ct)
        {
            using var response = await _playerApiClient.DownloadAsync(file.Id, ct);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await response.Stream.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + read > PlayerFileService.MaxFileBytes)
                    throw new ConflictException($"The template's file {file.Name} is larger than {PlayerFileService.MaxFileBytes / (1024 * 1024)} MB, more than a MSEL can store.");
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }

        private async Task<View> GetViewAsync(Guid templateId, CancellationToken ct)
        {
            try
            {
                return await _playerApiClient.GetViewAsync(templateId, ct);
            }
            catch (ApiException ex) when (
                ex.StatusCode == (int)HttpStatusCode.Unauthorized ||
                ex.StatusCode == (int)HttpStatusCode.Forbidden ||
                ex.StatusCode == (int)HttpStatusCode.NotFound)
            {
                throw new ForbiddenException($"Player view template {templateId} does not exist or you cannot view it in Player.");
            }
        }

        // EditMsels, the MSEL's owner or an editor of it, as for its Caster copy, under the integrations' lock
        private async Task<MselEntity> GetEditableMselAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct)
        {
            var msel = await _context.Msels.SingleOrDefaultAsync(m => m.Id == mselId, ct)
                ?? throw new EntityNotFoundException<MselEntity>();
            var userId = _user.GetId();
            if (!hasSystemPermission &&
                !await MselOwnerRequirement.IsMet(userId, mselId, _context) &&
                !await MselEditorRequirement.IsMet(userId, mselId, _context))
                throw new ForbiddenException();
            if (MselService.HasIntegrations(msel))
                throw new ConflictException("The MSEL's Player view cannot be stored while the MSEL is pushed, or is being pushed or pulled. Remove Integrations first.");
            return msel;
        }

        /// <summary>Whether a MSEL team and a Player team are the same team: the same name, ignoring case and the spaces around it.</summary>
        public static bool SameName(string a, string b) =>
            string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

        private static ViewModels.PlayerViewTemplate ToViewModel(View view) => new()
        {
            Id = view.Id,
            Name = view.Name,
            Description = view.Description,
        };
    }
}
