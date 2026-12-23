// Copyright 2022 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Blueprint.Api.Data;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Infrastructure.Authorization;
using Blueprint.Api.Infrastructure.Exceptions;
using Blueprint.Api.Infrastructure.Extensions;
using Blueprint.Api.ViewModels;
using Blueprint.Api.Infrastructure.Mappings;

namespace Blueprint.Api.Services
{
    public interface ITeamUserService
    {
        Task<IEnumerable<ViewModels.TeamUser>> GetByMselAsync(Guid mselId, bool hasSystemPermission, bool hasCreateMselsPermission, CancellationToken ct);
        Task<IEnumerable<ViewModels.TeamUser>> GetByTeamAsync(Guid teamId, bool hasSystemPermission, bool hasCreateMselsPermission, CancellationToken ct);
        Task<ViewModels.TeamUser> GetAsync(Guid id, bool hasSystemPermission, bool hasCreateMselsPermission, CancellationToken ct);
        Task<ViewModels.TeamUser> CreateAsync(ViewModels.TeamUser teamUser, bool hasSystemPermission, CancellationToken ct);
        Task<bool> DeleteAsync(Guid id, bool hasSystemPermission, CancellationToken ct);
        Task<bool> DeleteByIdsAsync(Guid teamId, Guid userId, bool hasSystemPermission, CancellationToken ct);
    }

    public class TeamUserService : ITeamUserService
    {
        private readonly BlueprintContext _context;
        private readonly ClaimsPrincipal _user;
        private readonly ILogger<ITeamUserService> _logger;

        public TeamUserService(BlueprintContext context, IPrincipal user, ILogger<ITeamUserService> logger)
        {
            _context = context;
            _user = user as ClaimsPrincipal;
            _logger = logger;
        }

        public async Task<IEnumerable<ViewModels.TeamUser>> GetByMselAsync(Guid mselId, bool hasSystemPermission, bool hasCreateMselsPermission, CancellationToken ct)
        {
            if (!hasSystemPermission && !(await MselUserRequirement.IsMet(_user.GetId(), mselId, hasCreateMselsPermission, _context)))
                throw new ForbiddenException();

            var items = await _context.TeamUsers
                .Where(tu => tu.Team.MselId == mselId)
                .ToListAsync(ct);

            return items.Select(x => x.ToTeamUser()).ToList();
        }

        public async Task<IEnumerable<ViewModels.TeamUser>> GetByTeamAsync(Guid teamId, bool hasSystemPermission, bool hasCreateMselsPermission, CancellationToken ct)
        {
            var team = await _context.Teams.SingleOrDefaultAsync(t => t.Id == teamId);
            if (team == null)
                throw new EntityNotFoundException<Team>();

            if (!hasSystemPermission && !(await MselUserRequirement.IsMet(_user.GetId(), team.MselId, hasCreateMselsPermission, _context)))
                throw new ForbiddenException();

            var items = await _context.TeamUsers
                .Where(tu => tu.TeamId == teamId)
                .Include(tu => tu.User)
                .ToListAsync(ct);

            return items.Select(x => x.ToTeamUser()).ToList();
        }

        public async Task<ViewModels.TeamUser> GetAsync(Guid id, bool hasSystemPermission, bool hasCreateMselsPermission, CancellationToken ct)
        {
            var item = await _context.TeamUsers
                .Include(tu => tu.User)
                .SingleOrDefaultAsync(o => o.Id == id, ct);
            if (item == null)
                throw new EntityNotFoundException<TeamUser>("TeamUser not found " + id.ToString());

            var mselId = (await _context.Teams.SingleOrDefaultAsync(t => t.Id == item.TeamId)).MselId;
            if (!hasSystemPermission && !(await MselViewRequirement.IsMet(_user.GetId(), mselId, hasCreateMselsPermission, _context)))
                throw new ForbiddenException();

            return item.ToTeamUser();
        }

        public async Task<ViewModels.TeamUser> CreateAsync(ViewModels.TeamUser teamUser, bool hasSystemPermission, CancellationToken ct)
        {
            var requestedTeam = await _context.Teams.FindAsync(teamUser.TeamId);
            if (requestedTeam == null)
                throw new EntityNotFoundException<TeamEntity>("Team not found");

            if (!hasSystemPermission && !(await MselOwnerRequirement.IsMet(_user.GetId(), requestedTeam.MselId, _context)))
                throw new ForbiddenException();

            // okay to add this TeamUser
            teamUser.Id = teamUser.Id != Guid.Empty ? teamUser.Id : Guid.NewGuid();
            teamUser.CreatedBy = _user.GetId();
            var teamUserEntity = teamUser.ToEntity();

            _context.TeamUsers.Add(teamUserEntity);
            await _context.SaveChangesAsync(ct);
            _logger.LogWarning($"User {teamUser.UserId} added to team {teamUser.TeamId} by {_user.GetId()}");
            return await GetAsync(teamUserEntity.Id, true, false, ct);
        }

        public async Task<bool> DeleteAsync(Guid id, bool hasSystemPermission, CancellationToken ct)
        {
            var teamUserToDelete = await _context.TeamUsers
                .Include(tu => tu.Team)
                .SingleOrDefaultAsync(v => v.Id == id, ct);

            if (teamUserToDelete == null)
                throw new EntityNotFoundException<TeamUser>();

            if (!hasSystemPermission && !(await MselOwnerRequirement.IsMet(_user.GetId(), teamUserToDelete.Team.MselId, _context)))
                throw new ForbiddenException();

            _context.TeamUsers.Remove(teamUserToDelete);
            await _context.SaveChangesAsync(ct);
            _logger.LogWarning($"User {teamUserToDelete.UserId} removed from team {teamUserToDelete.TeamId} by {_user.GetId()}");
            return true;
        }

        public async Task<bool> DeleteByIdsAsync(Guid teamId, Guid userId, bool hasSystemPermission, CancellationToken ct)
        {
            var teamUserToDelete = await _context.TeamUsers
                .Include(tu => tu.Team)
                .SingleOrDefaultAsync(v => (v.UserId == userId) && (v.TeamId == teamId), ct);

            if (teamUserToDelete == null)
                throw new EntityNotFoundException<TeamUser>();

            if (!hasSystemPermission && !(await MselOwnerRequirement.IsMet(_user.GetId(), teamUserToDelete.Team.MselId, _context)))
                throw new ForbiddenException();

            _context.TeamUsers.Remove(teamUserToDelete);
            await _context.SaveChangesAsync(ct);
            _logger.LogWarning($"User {teamUserToDelete.UserId} removed from team {teamUserToDelete.TeamId} by {_user.GetId()}");
            return true;
        }

    }
}

