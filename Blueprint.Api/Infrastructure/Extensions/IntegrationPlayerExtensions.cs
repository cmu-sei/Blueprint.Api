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
        public static async Task CreateViewAsync(MselEntity msel, Guid? playerViewId, PlayerApiClient playerApiClient, BlueprintContext blueprintContext, CancellationToken ct, IReadOnlyCollection<Guid> adminUserIds = null)
        {
            CreateViewCommand viewForm = new CreateViewCommand() {
                Id = (Guid)msel.PlayerViewId,
                Name = msel.Name,
                Description = msel.Description,
                Status = ViewStatus.Active,
                CreateAdminTeam = !msel.Teams.Any(t => IsAdminTeam(t.Name))
            };
            // Player puts these users on the view's admin team. A MSEL Admin team takes that team's place and is
            // made later, so CreateTeamsAsync adds them to it instead.
            if (viewForm.CreateAdminTeam && adminUserIds is { Count: > 0 })
                viewForm.AdminUserIds = [.. adminUserIds];
            if (playerViewId != null) viewForm.Id = (Guid)playerViewId;
            await playerApiClient.CreateViewAsync(viewForm, ct);
        }

        // The role Player gives its own Admin team, for a MSEL Admin team that takes its place.
        public static async Task<Guid> GetViewAdminRoleIdAsync(PlayerApiClient playerApiClient, CancellationToken ct)
        {
            var roles = await playerApiClient.GetTeamRolesAsync(ct);
            return roles.FirstOrDefault(r => r.Name == ViewAdminRoleName)?.Id
                ?? throw new Exception($"Player has no \"{ViewAdminRoleName}\" team role to give the MSEL's {PlayerAdminTeamName} team.");
        }

        // Create Player Teams for this MSEL. viewAdminRoleId is the role for a MSEL Admin team.
        public static async Task CreateTeamsAsync(MselEntity msel, PlayerApiClient playerApiClient, BlueprintContext blueprintContext, HashSet<Guid> playerUserIds, Guid? viewAdminRoleId, CancellationToken ct, IReadOnlyCollection<Guid> adminUserIds = null)
        {
            // use eager-loaded teams from the MSEL
            var teams = msel.Teams.ToList();
            foreach (var team in teams)
            {
                // create team in Player using the Blueprint team ID
                var playerTeamForm = new CreateTeamCommand() {
                    Id = team.Id,
                    Name = team.Name,
                    RoleId = IsAdminTeam(team.Name) ? viewAdminRoleId : null
                };
                await playerApiClient.CreateTeamAsync((Guid)msel.PlayerViewId, playerTeamForm, ct);
                // use eager-loaded users from the team
                var users = team.TeamUsers.Select(tu => tu.User).ToList();

                // Create users and add to team in parallel
                var userTasks = users.Select(async user => {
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
                    await playerApiClient.AddUserToTeamAsync(team.Id, user.Id, ct);
                });
                await Task.WhenAll(userTasks);

                // the MSEL's Admin team took the place of Player's own, so it is the one the admin users join
                if (IsAdminTeam(team.Name) && adminUserIds != null)
                {
                    var memberIds = users.Select(u => u.Id).ToHashSet();
                    foreach (var adminUserId in adminUserIds.Where(id => !memberIds.Contains(id)))
                        await playerApiClient.AddUserToTeamAsync(team.Id, adminUserId, ct);
                }
            }
        }

        // Player needs a user record before it can put someone on a team, and a service account may never have signed in.
        public static async Task EnsureUsersAsync(IEnumerable<Guid> userIds, PlayerApiClient playerApiClient, HashSet<Guid> playerUserIds, CancellationToken ct)
        {
            foreach (var userId in userIds.Distinct().Where(id => !playerUserIds.Contains(id)))
            {
                try
                {
                    await playerApiClient.CreateUserAsync(new CreateUserCommand() { Id = userId, Name = userId.ToString() }, ct);
                }
                catch (ApiException)
                {
                    // Another push may have created the same user since the user list was read, and Player reports a
                    // duplicate as a server error. If the user is there, that's all this needed; if not, the create
                    // error is the one worth reporting.
                    bool exists;
                    try
                    {
                        await playerApiClient.GetUserAsync(userId, ct);
                        exists = true;
                    }
                    catch (ApiException)
                    {
                        exists = false;
                    }

                    if (!exists)
                        throw;
                }
                playerUserIds.Add(userId);
            }
        }

        // Create Player Applications for this MSEL
        public static async Task CreateApplicationsAsync(MselEntity msel, PlayerApiClient playerApiClient, BlueprintContext blueprintContext, int batchSize, Infrastructure.Options.ClientOptions clientOptions, CancellationToken ct)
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
                var applicationUrl = PlayerApplicationUrls.ToPlayerUri(
                    PlayerApplicationUrls.Resolve(application.Url, msel, clientOptions));
                var iconString = PlayerApplicationUrls.Resolve(application.Icon, msel, clientOptions);

                var applicationCommand = new CreateApplicationCommand() {
                    Name = application.Name,
                    Embeddable = application.Embeddable,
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
                        TeamId = applicationTeam.Team.Id,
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
            await playerApiClient.AddUserToTeamAsync(teamId, userId, ct);
        }

    }
}
