// Copyright 2024 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using IdentityModel.Client;
using Player.Api.Client;
using Blueprint.Api.Data;
using Blueprint.Api.Data.Models;

namespace Blueprint.Api.Infrastructure.Extensions
{
    public static class IntegrationPlayerExtensions
    {
        // the team Player creates for a view's creator, unless asked not to
        public const string PlayerAdminTeamName = "Admin";
        // Player's Roles:DefaultViewCreatorRole, the role it gives that team
        private const string ViewAdminRoleName = "View Admin";

        // A MSEL team with Player's Admin team's name takes its place, so the view has one Admin team
        public static bool IsAdminTeam(string teamName)
        {
            return string.Equals(teamName?.Trim(), PlayerAdminTeamName, StringComparison.OrdinalIgnoreCase);
        }

        public static PlayerApiClient GetPlayerApiClient(IHttpClientFactory httpClientFactory, string apiUrl, TokenResponse tokenResponse)
        {
            var client = ApiClientsExtensions.GetHttpClient(httpClientFactory, apiUrl, tokenResponse);
            var apiClient = new PlayerApiClient(client);
            return apiClient;
        }

        public static async Task PullFromPlayerAsync(Guid playerViewId, PlayerApiClient playerApiClient, CancellationToken ct)
        {
            try
            {
                // delete
                await playerApiClient.DeleteViewAsync(playerViewId, ct);
            }
            catch (System.Exception)
            {
            }
        }

        // Create a Player View for this MSEL
        public static async Task CreateViewAsync(MselEntity msel, Guid? playerViewId, PlayerApiClient playerApiClient, BlueprintContext blueprintContext, CancellationToken ct)
        {
            var viewForm = new CreateViewCommand() {
                Id = (Guid)msel.PlayerViewId,
                Name = msel.Name,
                Description = msel.Description,
                Status = ViewStatus.Active,
                CreateAdminTeam = !msel.Teams.Any(t => IsAdminTeam(t.Name))
            };
            if (playerViewId != null) viewForm.Id = (Guid)playerViewId;
            await playerApiClient.CreateViewAsync(viewForm, ct);
        }

        // Clone the MSEL's view template as its Player view. Player gives the clone, and each of its teams, ids
        // of its own; it copies the template's teams, team roles, applications and files, but none of its members.
        public static async Task<View> CloneViewAsync(MselEntity msel, PlayerApiClient playerApiClient, CancellationToken ct)
        {
            var command = new CloneViewCommand()
            {
                Name = msel.Name,
                Description = msel.Description,
                IsTemplate = false
            };
            return await playerApiClient.CloneViewAsync((Guid)msel.PlayerViewTemplateId, command, ct);
        }

        // Player's team roles, by name, for the roles the MSEL's teams and team members are given
        public static async Task<IReadOnlyDictionary<string, Guid>> GetTeamRoleIdsAsync(PlayerApiClient playerApiClient, CancellationToken ct)
        {
            var roles = await playerApiClient.GetTeamRolesAsync(ct);
            return roles
                .Where(r => !string.IsNullOrWhiteSpace(r.Name))
                .GroupBy(r => r.Name.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);
        }

        // Whether the push needs Player's team roles: a team or a team member is given one, or a MSEL Admin team
        // takes the place of Player's own and gets the role Player gives that team
        public static bool NeedsTeamRoles(MselEntity msel) =>
            msel.Teams.Any(t => IsAdminTeam(t.Name) || !string.IsNullOrWhiteSpace(t.PlayerTeamRoleName) ||
                t.TeamUsers.Any(tu => !string.IsNullOrWhiteSpace(tu.PlayerTeamRoleName)));

        // The role Player gives its own Admin team, for a MSEL Admin team that takes its place
        public static Guid GetViewAdminRoleId(IReadOnlyDictionary<string, Guid> teamRoleIds) =>
            teamRoleIds.TryGetValue(ViewAdminRoleName, out var id) ? id
                : throw new Exception($"Player has no \"{ViewAdminRoleName}\" team role to give the MSEL's {PlayerAdminTeamName} team.");

        // The id of the role a team or team member is given by name; null when it is given none
        public static Guid? GetTeamRoleId(string roleName, IReadOnlyDictionary<string, Guid> teamRoleIds, string givenTo)
        {
            if (string.IsNullOrWhiteSpace(roleName))
                return null;
            if (teamRoleIds != null && teamRoleIds.TryGetValue(roleName.Trim(), out var id))
                return id;
            throw new Exception($"Player has no \"{roleName.Trim()}\" team role to give {givenTo}.");
        }

        // Throws for the first role a MSEL team or team member is given that Player does not have, so the push stops
        // before it makes a view
        public static void CheckTeamRoles(MselEntity msel, IReadOnlyDictionary<string, Guid> teamRoleIds)
        {
            foreach (var team in msel.Teams)
            {
                GetTeamRoleId(team.PlayerTeamRoleName, teamRoleIds, $"the team {team.Name}");
                foreach (var teamUser in team.TeamUsers)
                    GetTeamRoleId(teamUser.PlayerTeamRoleName, teamRoleIds, $"{teamUser.User?.Name} on the team {team.Name}");
            }
        }

        // Create Player Teams for this MSEL, with their members, and return the Player team of each MSEL team.
        // viewAdminRoleId is the role for a MSEL Admin team that has no role of its own; teamRoleIds are Player's
        // team roles by name, for the roles the MSEL's teams and members are given. clonedTeams are the teams of a
        // view cloned from a view template: a MSEL team joins the one of its name, which keeps the template's role,
        // and a MSEL team the template lacks is created as in a view Blueprint builds, with its own id.
        public static async Task<Dictionary<Guid, Guid>> CreateTeamsAsync(MselEntity msel, PlayerApiClient playerApiClient, BlueprintContext blueprintContext, HashSet<Guid> playerUserIds, Guid? viewAdminRoleId, CancellationToken ct,
            IReadOnlyDictionary<string, Guid> teamRoleIds = null, IReadOnlyCollection<Team> clonedTeams = null)
        {
            var playerTeamIds = new Dictionary<Guid, Guid>();
            // use eager-loaded teams from the MSEL
            var teams = msel.Teams.ToList();
            foreach (var team in teams)
            {
                var cloned = clonedTeams?.FirstOrDefault(t => Services.PlayerViewTemplateService.SameName(t.Name, team.Name));
                var playerTeamId = cloned?.Id ?? team.Id;
                if (cloned == null)
                {
                    // create team in Player using the Blueprint team ID
                    var playerTeamForm = new CreateTeamCommand() {
                        Id = team.Id,
                        Name = team.Name,
                        RoleId = GetTeamRoleId(team.PlayerTeamRoleName, teamRoleIds, $"the team {team.Name}") ??
                            (IsAdminTeam(team.Name) ? viewAdminRoleId : null)
                    };
                    await playerApiClient.CreateTeamAsync((Guid)msel.PlayerViewId, playerTeamForm, ct);
                }
                playerTeamIds[team.Id] = playerTeamId;
                // use eager-loaded users from the team
                var teamUsers = team.TeamUsers.ToList();

                // Create users and add to team in parallel
                var userTasks = teamUsers.Select(async teamUser => {
                    var user = teamUser.User;
                    // if this user is not in Player, add it
                    if (!playerUserIds.Contains(user.Id))
                    {
                        var newUser = new CreateUserCommand() {
                            Id = user.Id,
                            Name = user.Name
                        };
                        await playerApiClient.CreateUserAsync(newUser, ct);
                        playerUserIds.Add(user.Id);
                    }
                    // create Player TeamUsers
                    await playerApiClient.AddUserToTeamAsync(playerTeamId, user.Id, ct);
                    // and give the member their own role, on top of the team's
                    var roleId = GetTeamRoleId(teamUser.PlayerTeamRoleName, teamRoleIds, $"{user.Name} on the team {team.Name}");
                    if (roleId != null)
                    {
                        var memberships = await playerApiClient.GetTeamMembershipsAsync(user.Id, (Guid)msel.PlayerViewId, ct);
                        var membership = memberships.FirstOrDefault(m => m.TeamId == playerTeamId)
                            ?? throw new Exception($"Player did not add {user.Name} to the team {team.Name}.");
                        await playerApiClient.UpdateTeamMembershipAsync(membership.Id, new EditTeamMembershipCommand { RoleId = roleId }, ct);
                    }
                });
                await Task.WhenAll(userTasks);
            }
            return playerTeamIds;
        }

        // Upload the MSEL's Player files to its view, each to the Player teams of its MSEL teams, and return the
        // Player file of each MSEL file. Player's upload answers no ids, so each file is uploaded alone and found
        // among its first team's files.
        public static async Task<Dictionary<Guid, Guid>> UploadFilesAsync(MselEntity msel, PlayerApiClient playerApiClient, BlueprintContext blueprintContext, IReadOnlyDictionary<Guid, Guid> playerTeamIds, CancellationToken ct)
        {
            var playerFileIds = new Dictionary<Guid, Guid>();
            var files = await blueprintContext.PlayerFiles
                .AsNoTracking()
                .Where(f => f.MselId == msel.Id)
                .OrderBy(f => f.Name)
                .Select(f => new { f.Id, f.Name, f.ContentType, TeamIds = f.PlayerFileTeams.Select(t => t.TeamId).ToList() })
                .ToListAsync(ct);
            foreach (var file in files)
            {
                var teamIds = file.TeamIds.Where(playerTeamIds.ContainsKey).Select(t => playerTeamIds[t]).Distinct().ToList();
                // Player refuses a file with no team, and a file whose teams are all gone reaches no one
                if (teamIds.Count == 0)
                    continue;
                // one file's bytes at a time, so a push holds at most one in memory
                var data = await blueprintContext.PlayerFiles.AsNoTracking().Where(f => f.Id == file.Id).Select(f => f.Data).SingleAsync(ct);
                var before = (await playerApiClient.GetTeamFilesAsync(teamIds[0], ct)).Select(f => f.Id).ToHashSet();
                using (var stream = new System.IO.MemoryStream(data))
                {
                    await playerApiClient.UploadMultipleFilesAsync((Guid)msel.PlayerViewId, teamIds, [new FileParameter(stream, file.Name, file.ContentType)], ct);
                }
                var added = (await playerApiClient.GetTeamFilesAsync(teamIds[0], ct)).Where(f => !before.Contains(f.Id)).ToList();
                if (added.Count != 1)
                    throw new Exception($"Player did not answer which file it stored for {file.Name}.");
                playerFileIds[file.Id] = added[0].Id;
            }
            return playerFileIds;
        }

        // Create Player Applications for this MSEL. playerFileIds are the Player files of the MSEL's files, whose ids
        // replace the MSEL files' in the urls of the applications that show them; playerTeamIds are the Player teams of
        // the MSEL's teams, where they are not the MSEL teams' own ids.
        public static async Task CreateApplicationsAsync(MselEntity msel, PlayerApiClient playerApiClient, BlueprintContext blueprintContext, int batchSize, Infrastructure.Options.ClientOptions clientOptions, CancellationToken ct,
            IReadOnlyDictionary<Guid, Guid> playerFileIds = null, IReadOnlyDictionary<Guid, Guid> playerTeamIds = null)
        {
            // Pre-load all application teams to avoid per-application DB queries
            var applicationIds = msel.PlayerApplications.Select(a => a.Id).ToList();
            var allApplicationTeams = await blueprintContext.PlayerApplicationTeams
                .AsNoTracking()
                .Where(apt => applicationIds.Contains(apt.PlayerApplicationId))
                .Include(apt => apt.Team)
                .ToListAsync(ct);
            // a team shows each view once: of two applications for the same view, the team keeps the one it shows first
            // (the lower display order, then the lower application id, so the same one wins on every push)
            var urls = msel.PlayerApplications.ToDictionary(a => a.Id, a => a.Url);
            var keptTeams = allApplicationTeams
                .Where(apt => urls.ContainsKey(apt.PlayerApplicationId))
                .GroupBy(apt => apt.TeamId)
                .SelectMany(g => g.OrderBy(apt => apt.DisplayOrder).ThenBy(apt => apt.PlayerApplicationId)
                    .DistinctBy(apt => Services.PlayerApplicationViews.View(urls[apt.PlayerApplicationId]), StringComparer.OrdinalIgnoreCase))
                .ToList();
            // an application whose every team link was a repeat is left out, not created for nobody
            var droppedOnly = allApplicationTeams.Select(apt => apt.PlayerApplicationId).Except(keptTeams.Select(apt => apt.PlayerApplicationId)).ToHashSet();
            allApplicationTeams = keptTeams;

            // Create applications in parallel batches
            var applicationTasks = msel.PlayerApplications.Where(a => !droppedOnly.Contains(a.Id)).Select(async application => {
                // a url Player would refuse goes as none; the push checks every url first, so only a url
                // that a configured UI address turned bad gets here
                var url = application.Url;
                foreach (var (fileId, playerFileId) in playerFileIds ?? new Dictionary<Guid, Guid>())
                    url = url?.Replace(fileId.ToString(), playerFileId.ToString(), StringComparison.OrdinalIgnoreCase);
                var applicationUrl = PlayerApplicationUrls.ToPlayerUri(
                    PlayerApplicationUrls.Resolve(url, msel, clientOptions));
                var iconString = PlayerApplicationUrls.Resolve(application.Icon, msel, clientOptions);

                var applicationCommand = new CreateApplicationCommand() {
                    Name = application.Name,
                    Embeddable = application.Embeddable,
                    ViewId = (Guid)msel.PlayerViewId,
                    Url = applicationUrl,
                    Icon = iconString,
                    LoadInBackground = application.LoadInBackground
                };
                var playerApplication = await playerApiClient.CreateApplicationAsync((Guid)msel.PlayerViewId, applicationCommand, ct);

                // create the Player Team Applications sequentially to avoid overwhelming the API
                var applicationTeams = allApplicationTeams.Where(apt => apt.PlayerApplicationId == application.Id).ToList();
                foreach (var applicationTeam in applicationTeams)
                {
                    var applicationInstanceForm = new CreateApplicationInstanceCommand() {
                        TeamId = playerTeamIds?.GetValueOrDefault(applicationTeam.Team.Id, applicationTeam.Team.Id) ?? applicationTeam.Team.Id,
                        ApplicationId = (Guid)playerApplication.Id,
                        DisplayOrder = applicationTeam.DisplayOrder
                    };
                    await playerApiClient.CreateApplicationInstanceAsync(applicationInstanceForm.TeamId, applicationInstanceForm, ct);
                }
            }).ToList();

            // Process applications in parallel batches
            for (int i = 0; i < applicationTasks.Count; i += batchSize)
            {
                var batch = applicationTasks.Skip(i).Take(batchSize);
                await Task.WhenAll(batch);
            }
        }

        // Add User to Player Team
        public static async Task AddUserToTeamAsync(Guid userId, Guid teamId, PlayerApiClient playerApiClient, BlueprintContext blueprintContext, CancellationToken ct)
        {
            // create user in Player if they don't exist
            var user = await blueprintContext.Users.FindAsync(userId);
            if (user != null)
            {
                try
                {
                    var playerUser = new CreateUserCommand() { Id = user.Id, Name = user.Name };
                    await playerApiClient.CreateUserAsync(playerUser, ct);
                }
                catch (System.Exception)
                {
                    // User might already exist, continue
                }
            }

            // create Player TeamUsers
            await playerApiClient.AddUserToTeamAsync(await GetPlayerTeamIdAsync(teamId, playerApiClient, blueprintContext, ct), userId, ct);
        }

        // The Player team of a MSEL team: the MSEL team's own id, unless its MSEL's view was cloned from a view
        // template, whose teams have ids of their own and are the MSEL teams of the same names
        public static async Task<Guid> GetPlayerTeamIdAsync(Guid teamId, PlayerApiClient playerApiClient, BlueprintContext blueprintContext, CancellationToken ct)
        {
            var team = await blueprintContext.Teams
                .AsNoTracking()
                .Where(t => t.Id == teamId)
                .Select(t => new { t.Name, t.Msel.PlayerViewId, t.Msel.PlayerIntegrationType })
                .SingleOrDefaultAsync(ct);
            if (team?.PlayerViewId == null || team.PlayerIntegrationType != Data.Enumerations.IntegrationType.Clone)
                return teamId;
            var viewTeams = await playerApiClient.GetViewTeamsAsync((Guid)team.PlayerViewId, ct);
            return viewTeams.FirstOrDefault(t => t.Id == teamId)?.Id
                ?? viewTeams.FirstOrDefault(t => Services.PlayerViewTemplateService.SameName(t.Name, team.Name))?.Id
                ?? teamId;
        }

    }
}
