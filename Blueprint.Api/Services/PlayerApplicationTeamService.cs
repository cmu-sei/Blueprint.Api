// Copyright 2024 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Blueprint.Api.Data;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Infrastructure.Authorization;
using Blueprint.Api.Infrastructure.Exceptions;
using Blueprint.Api.Infrastructure.Extensions;
using Blueprint.Api.ViewModels;
using Blueprint.Api.Infrastructure.Mappings;

namespace Blueprint.Api.Services
{
    public interface IPlayerApplicationTeamService
    {
        Task<IEnumerable<ViewModels.PlayerApplicationTeam>> GetAsync(CancellationToken ct);
        Task<ViewModels.PlayerApplicationTeam> GetAsync(Guid id, bool hasSystemPermission, CancellationToken ct);
        Task<IEnumerable<ViewModels.PlayerApplicationTeam>> GetByPlayerApplicationAsync(Guid playerApplicationId, bool hasSystemPermission, CancellationToken ct);
        Task<IEnumerable<ViewModels.PlayerApplicationTeam>> GetByMselAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct);
        Task<ViewModels.PlayerApplicationTeam> CreateAsync(ViewModels.PlayerApplicationTeamCreate playerApplicationTeam, bool hasSystemPermission, CancellationToken ct);
        Task<ViewModels.PlayerApplicationTeam> UpdateAsync(Guid id, ViewModels.PlayerApplicationTeamEdit playerApplicationTeam, bool hasSystemPermission, CancellationToken ct);
        Task<bool> DeleteAsync(Guid id, bool hasSystemPermission, CancellationToken ct);
        Task<bool> DeleteByIdsAsync(Guid playerApplicationId, Guid teamId, bool hasSystemPermission, CancellationToken ct);
    }

    public class PlayerApplicationTeamService : IPlayerApplicationTeamService
    {
        private readonly BlueprintContext _context;
        private readonly ClaimsPrincipal _user;

        public PlayerApplicationTeamService(BlueprintContext context, IPrincipal team)
        {
            _context = context;
            _user = team as ClaimsPrincipal;
        }

        public async Task<IEnumerable<ViewModels.PlayerApplicationTeam>> GetAsync(CancellationToken ct)
        {
            var items = await _context.PlayerApplicationTeams
                .ToListAsync(ct);

            return items.Select(x => x.ToPlayerApplicationTeam()).ToList();
        }

        public async Task<ViewModels.PlayerApplicationTeam> GetAsync(Guid id, bool hasSystemPermission, CancellationToken ct)
        {
            var item = await _context.PlayerApplicationTeams
                .Include(ct => ct.PlayerApplication)
                .SingleOrDefaultAsync(o => o.Id == id, ct);
            if (!hasSystemPermission && !(await MselViewRequirement.IsMet(_user.GetId(), item.PlayerApplication.MselId, _context)))
            {
                var mselCheck = await _context.Msels.FindAsync(item.PlayerApplication.MselId);
                if (!mselCheck.IsTemplate)
                    throw new ForbiddenException();
            }

            return item.ToPlayerApplicationTeam();
        }

        public async Task<IEnumerable<ViewModels.PlayerApplicationTeam>> GetByPlayerApplicationAsync(Guid playerApplicationId, bool hasSystemPermission, CancellationToken ct)
        {
            var playerApplication = await _context.PlayerApplications.FirstOrDefaultAsync(c => c.Id == playerApplicationId, ct);
            // a template belongs to no MSEL, so it is on no team
            if (playerApplication != null && !playerApplication.MselId.HasValue)
                return new List<PlayerApplicationTeam>();
            if (!hasSystemPermission && !(await MselViewRequirement.IsMet(_user.GetId(), playerApplication.MselId, _context)))
            {
                var mselCheck = await _context.Msels.FindAsync(playerApplication.MselId);
                if (!mselCheck.IsTemplate)
                    throw new ForbiddenException();
            }
            var items = await _context.PlayerApplicationTeams
                .Where(et => et.PlayerApplicationId == playerApplicationId)
                .ToListAsync(ct);

            return items.Select(x => x.ToPlayerApplicationTeam()).ToList();
        }

        public async Task<IEnumerable<ViewModels.PlayerApplicationTeam>> GetByMselAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct)
        {
            if (!hasSystemPermission && !(await MselViewRequirement.IsMet(_user.GetId(), mselId, _context)))
            {
                var mselCheck = await _context.Msels.FindAsync(mselId);
                if (!mselCheck.IsTemplate)
                    throw new ForbiddenException();
            }
            var playerApplicationIds = await _context.PlayerApplications
                .Where(c => c.MselId == mselId)
                .Select(c => c.Id)
                .ToListAsync(ct);
            var items = await _context.PlayerApplicationTeams
                .Where(et => playerApplicationIds.Contains(et.PlayerApplicationId))
                .ToListAsync(ct);

            return items.Select(x => x.ToPlayerApplicationTeam()).ToList();
        }

        public async Task<ViewModels.PlayerApplicationTeam> CreateAsync(ViewModels.PlayerApplicationTeamCreate playerApplicationTeam, bool hasSystemPermission, CancellationToken ct)
        {
            // the application and the team must belong to the same MSEL
            var playerApplication = await _context.PlayerApplications.SingleOrDefaultAsync(pa => pa.Id == playerApplicationTeam.PlayerApplicationId, ct);
            await EnsureCanEditAsync(playerApplication?.MselId, hasSystemPermission);
            if (playerApplication == null)
                throw new EntityNotFoundException<PlayerApplication>();
            await ServiceUtilities.EnsureTeamIsInMselAsync(playerApplicationTeam.TeamId, playerApplication.MselId, _context, ct);

            await using var transaction = await _context.Database.BeginTransactionAsync(ct);
            await LockTeamOrderAsync(playerApplicationTeam.TeamId, ct);
            // checked under the team's lock, so two requests cannot both add a view the team does not have yet
            await PlayerApplicationViews.EnsureTeamHasNoSameViewAsync(_context, playerApplicationTeam.TeamId, playerApplication, ct);
            // make sure that the display order is valid
            var itemList = await TeamOrderAsync(playerApplicationTeam.TeamId, null, ct);
            if (playerApplicationTeam.DisplayOrder > itemList.Count + 1 || playerApplicationTeam.DisplayOrder < 1)
            {
                playerApplicationTeam.DisplayOrder = itemList.Count + 1;
            }
            // create the new item
            var playerApplicationTeamEntity = playerApplicationTeam.ToEntity();
            playerApplicationTeamEntity.Id = playerApplicationTeamEntity.Id != Guid.Empty ? playerApplicationTeamEntity.Id : Guid.NewGuid();
            // save the new item and the shifted order together
            _context.PlayerApplicationTeams.Add(playerApplicationTeamEntity);
            ShiftSiblings(playerApplicationTeamEntity, itemList);
            await _context.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);

            return await GetAsync(playerApplicationTeamEntity.Id, true, ct);
        }

        public async Task<ViewModels.PlayerApplicationTeam> UpdateAsync(Guid id, ViewModels.PlayerApplicationTeamEdit playerApplicationTeam, bool hasSystemPermission, CancellationToken ct)
        {
            var playerApplicationTeamToUpdate = await _context.PlayerApplicationTeams.Include(v => v.PlayerApplication).Include(v => v.Team).SingleOrDefaultAsync(v => v.Id == id, ct);
            await EnsureCanEditAsync(playerApplicationTeamToUpdate?.PlayerApplication.MselId, hasSystemPermission);
            // a stored assignment can join a team on another MSEL, and then that MSEL changes too
            if (playerApplicationTeamToUpdate?.Team.MselId != playerApplicationTeamToUpdate?.PlayerApplication.MselId)
                await EnsureCanEditAsync(playerApplicationTeamToUpdate.Team.MselId, hasSystemPermission);
            if (playerApplicationTeamToUpdate == null)
                throw new EntityNotFoundException<PlayerApplicationTeam>();

            await using var transaction = await _context.Database.BeginTransactionAsync(ct);
            await LockTeamOrderAsync(playerApplicationTeamToUpdate.TeamId, ct);
            // make sure that the display order is valid among the stored team's other applications
            var itemList = await TeamOrderAsync(playerApplicationTeamToUpdate.TeamId, id, ct);
            if (playerApplicationTeam.DisplayOrder > itemList.Count + 1 || playerApplicationTeam.DisplayOrder < 1)
                throw new BadRequestException($"The requested display order is not valid. It must be from 1 to {itemList.Count + 1}.");

            // save the moved item and the shifted order together
            playerApplicationTeam.ApplyTo(playerApplicationTeamToUpdate);
            _context.PlayerApplicationTeams.Update(playerApplicationTeamToUpdate);
            ShiftSiblings(playerApplicationTeamToUpdate, itemList);
            await _context.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);

            return await GetAsync(playerApplicationTeamToUpdate.Id, true, ct);
        }

        public async Task<bool> DeleteAsync(Guid id, bool hasSystemPermission, CancellationToken ct)
        {
            var playerApplicationTeamToDelete = await _context.PlayerApplicationTeams.Include(v => v.PlayerApplication).Include(v => v.Team).SingleOrDefaultAsync(v => v.Id == id, ct);
            await EnsureCanEditAsync(playerApplicationTeamToDelete?.PlayerApplication.MselId, hasSystemPermission);
            // a stored assignment can join a team on another MSEL, and then that MSEL changes too
            if (playerApplicationTeamToDelete?.Team.MselId != playerApplicationTeamToDelete?.PlayerApplication.MselId)
                await EnsureCanEditAsync(playerApplicationTeamToDelete.Team.MselId, hasSystemPermission);
            if (playerApplicationTeamToDelete == null)
                throw new EntityNotFoundException<PlayerApplicationTeam>();

            await using var transaction = await _context.Database.BeginTransactionAsync(ct);
            await LockTeamOrderAsync(playerApplicationTeamToDelete.TeamId, ct);
            // close the gap the removed item leaves, in the same save as the removal
            var itemList = await TeamOrderAsync(playerApplicationTeamToDelete.TeamId, id, ct);
            _context.PlayerApplicationTeams.Remove(playerApplicationTeamToDelete);
            playerApplicationTeamToDelete.DisplayOrder = itemList.Count + 1;
            ShiftSiblings(playerApplicationTeamToDelete, itemList);
            await _context.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);

            return true;
        }

        public async Task<bool> DeleteByIdsAsync(Guid playerApplicationId, Guid teamId, bool hasSystemPermission, CancellationToken ct)
        {
            var playerApplicationTeamToDelete = await _context.PlayerApplicationTeams.Include(v => v.PlayerApplication).Include(v => v.Team).SingleOrDefaultAsync(v => (v.TeamId == teamId) && (v.PlayerApplicationId == playerApplicationId), ct);
            await EnsureCanEditAsync(playerApplicationTeamToDelete?.PlayerApplication.MselId, hasSystemPermission);
            // a stored assignment can join a team on another MSEL, and then that MSEL changes too
            if (playerApplicationTeamToDelete?.Team.MselId != playerApplicationTeamToDelete?.PlayerApplication.MselId)
                await EnsureCanEditAsync(playerApplicationTeamToDelete.Team.MselId, hasSystemPermission);
            if (playerApplicationTeamToDelete == null)
                throw new EntityNotFoundException<PlayerApplicationTeam>();

            _context.PlayerApplicationTeams.Remove(playerApplicationTeamToDelete);
            await _context.SaveChangesAsync(ct);

            return true;
        }

        /// <summary>
        /// Holds the team's row until the transaction ends, so requests that change the same team's
        /// application order run one after another instead of each shifting an order the other has
        /// already changed. FOR NO KEY UPDATE, unlike FOR UPDATE, does not block inserts of other rows
        /// that reference the team. Only PostgreSQL has migrations, so the other providers skip the lock.
        /// </summary>
        private async Task LockTeamOrderAsync(Guid teamId, CancellationToken ct)
        {
            if (_context.Database.IsNpgsql())
                await _context.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT 1 FROM teams WHERE id = {teamId} FOR NO KEY UPDATE", ct);
        }

        // the team's applications in display order, leaving out the one being placed
        private Task<List<PlayerApplicationTeamEntity>> TeamOrderAsync(Guid teamId, Guid? excludedId, CancellationToken ct) =>
            _context.PlayerApplicationTeams
                .Where(m => m.TeamId == teamId && m.Id != excludedId)
                .OrderBy(m => m.DisplayOrder)
                .ToListAsync(ct);

        // renumbers the team's other applications around the placed one; the caller saves
        private static void ShiftSiblings(PlayerApplicationTeamEntity newItem, List<PlayerApplicationTeamEntity> itemList)
        {
            // update pre-existing items that come before the new item, if necessary
            for (int index = 0; index < newItem.DisplayOrder - 1; index++)
            {
                var item = itemList[index];
                if (item.DisplayOrder != index + 1)
                {
                    item.DisplayOrder = index + 1;
                }
            }
            // update pre-existing items that come after the new item, if necessary
            for (int index = newItem.DisplayOrder - 1; index < itemList.Count; index++)
            {
                var item = itemList[index];
                if (item.DisplayOrder != index + 2)
                {
                    item.DisplayOrder = index + 2;
                }
            }
        }

        // the same rule as the application itself; an id that is not there is a 403 without the permission
        private async Task EnsureCanEditAsync(Guid? mselId, bool hasSystemPermission)
        {
            if (hasSystemPermission)
                return;
            // a template, or a row that is not there, has no MSEL and so no owner
            if (!mselId.HasValue || !await MselOwnerRequirement.IsMet(_user.GetId(), mselId, _context))
                throw new ForbiddenException();
        }
    }
}
