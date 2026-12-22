// Copyright 2022 Carnegie Mellon University. All Rights Reserved.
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
    public interface ICardTeamService
    {
        Task<ViewModels.CardTeam> GetAsync(Guid id, bool hasSystemPermission, CancellationToken ct);
        Task<IEnumerable<ViewModels.CardTeam>> GetByCardAsync(Guid cardId, bool hasSystemPermission, CancellationToken ct);
        Task<IEnumerable<ViewModels.CardTeam>> GetByMselAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct);
        Task<ViewModels.CardTeam> CreateAsync(ViewModels.CardTeamCreate cardTeam, bool hasSystemPermission, CancellationToken ct);
        Task<ViewModels.CardTeam> UpdateAsync(Guid id, ViewModels.CardTeamEdit cardTeam, bool hasSystemPermission, CancellationToken ct);
        Task<bool> DeleteAsync(Guid id, bool hasSystemPermission, CancellationToken ct);
        Task<bool> DeleteByIdsAsync(Guid cardId, Guid teamId, bool hasSystemPermission, CancellationToken ct);
    }

    public class CardTeamService : ICardTeamService
    {
        private readonly BlueprintContext _context;
        private readonly ClaimsPrincipal _user;

        public CardTeamService(BlueprintContext context, IPrincipal team)
        {
            _context = context;
            _user = team as ClaimsPrincipal;
        }

        public async Task<ViewModels.CardTeam> GetAsync(Guid id, bool hasSystemPermission, CancellationToken ct)
        {
            var item = await _context.CardTeams
                .Include(ct => ct.Card)
                .SingleOrDefaultAsync(o => o.Id == id, ct);
            if (!hasSystemPermission && !(await MselViewRequirement.IsMet(_user.GetId(), item.Card.MselId, _context)))
            {
                var mselCheck = await _context.Msels.FindAsync(item.Card.MselId);
                if (!mselCheck.IsTemplate)
                    throw new ForbiddenException();
            }
            // the MSEL's participants are shown only the Exercise View, which does not include these
            if (!hasSystemPermission && await MselParticipantScope.IsLimitedAsync(_user.GetId(), item.Card.MselId, hasSystemPermission, _context))
                throw new ForbiddenException();

            return item.ToCardTeam();
        }

        public async Task<IEnumerable<ViewModels.CardTeam>> GetByCardAsync(Guid cardId, bool hasSystemPermission, CancellationToken ct)
        {
            var card = await _context.Cards.FirstOrDefaultAsync(c => c.Id == cardId, ct);
            if (!hasSystemPermission && !(await MselViewRequirement.IsMet(_user.GetId(), card.MselId, _context)))
            {
                var mselCheck = await _context.Msels.FindAsync(card.MselId);
                if (!mselCheck.IsTemplate)
                    throw new ForbiddenException();
            }
            // the MSEL's participants are shown only the Exercise View, which does not include these
            if (!hasSystemPermission && await MselParticipantScope.IsLimitedAsync(_user.GetId(), card.MselId, hasSystemPermission, _context))
                return new List<CardTeam>();
            var items = await _context.CardTeams
                .Where(et => et.CardId == cardId)
                .ToListAsync(ct);

            return items.Select(x => x.ToCardTeam()).ToList();
        }

        public async Task<IEnumerable<ViewModels.CardTeam>> GetByMselAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct)
        {
            if (!hasSystemPermission && !(await MselViewRequirement.IsMet(_user.GetId(), mselId, _context)))
            {
                var mselCheck = await _context.Msels.FindAsync(mselId);
                if (!mselCheck.IsTemplate)
                    throw new ForbiddenException();
            }
            // the MSEL's participants are shown only the Exercise View, which does not include these
            if (await MselParticipantScope.IsLimitedAsync(_user.GetId(), mselId, hasSystemPermission, _context))
                return new List<CardTeam>();
            var cardIds = await _context.Cards
                .Where(c => c.MselId == mselId)
                .Select(c => c.Id)
                .ToListAsync(ct);
            var items = await _context.CardTeams
                .Where(et => cardIds.Contains(et.CardId))
                .ToListAsync(ct);

            return items.Select(x => x.ToCardTeam()).ToList();
        }

        public async Task<ViewModels.CardTeam> CreateAsync(ViewModels.CardTeamCreate cardTeam, bool hasSystemPermission, CancellationToken ct)
        {
            // the card and the team must belong to the same MSEL
            var card = await _context.Cards.SingleOrDefaultAsync(c => c.Id == cardTeam.CardId, ct);
            await EnsureCanEditAsync(card?.MselId, hasSystemPermission);
            if (card == null)
                throw new EntityNotFoundException<Card>();
            await ServiceUtilities.EnsureTeamIsInMselAsync(cardTeam.TeamId, card.MselId, _context, ct);

            var cardTeamEntity = cardTeam.ToEntity();
            cardTeamEntity.Id = cardTeamEntity.Id != Guid.Empty ? cardTeamEntity.Id : Guid.NewGuid();

            _context.CardTeams.Add(cardTeamEntity);
            await _context.SaveChangesAsync(ct);

            return await GetAsync(cardTeamEntity.Id, true, ct);
        }

        public async Task<ViewModels.CardTeam> UpdateAsync(Guid id, ViewModels.CardTeamEdit cardTeam, bool hasSystemPermission, CancellationToken ct)
        {
            var cardTeamToUpdate = await _context.CardTeams.Include(v => v.Card).Include(v => v.Team).SingleOrDefaultAsync(v => v.Id == id, ct);
            await EnsureCanEditAsync(cardTeamToUpdate?.Card.MselId, hasSystemPermission);
            // a stored assignment can join a team on another MSEL, and then that MSEL changes too
            if (cardTeamToUpdate?.Team.MselId != cardTeamToUpdate?.Card.MselId)
                await EnsureCanEditAsync(cardTeamToUpdate.Team.MselId, hasSystemPermission);
            if (cardTeamToUpdate == null)
                throw new EntityNotFoundException<CardTeam>();

            cardTeam.ApplyTo(cardTeamToUpdate);

            _context.CardTeams.Update(cardTeamToUpdate);
            await _context.SaveChangesAsync(ct);

            return await GetAsync(cardTeamToUpdate.Id, true, ct);
        }

        public async Task<bool> DeleteAsync(Guid id, bool hasSystemPermission, CancellationToken ct)
        {
            var cardTeamToDelete = await _context.CardTeams.Include(v => v.Card).Include(v => v.Team).SingleOrDefaultAsync(v => v.Id == id, ct);
            await EnsureCanEditAsync(cardTeamToDelete?.Card.MselId, hasSystemPermission);
            // a stored assignment can join a team on another MSEL, and then that MSEL changes too
            if (cardTeamToDelete?.Team.MselId != cardTeamToDelete?.Card.MselId)
                await EnsureCanEditAsync(cardTeamToDelete.Team.MselId, hasSystemPermission);
            if (cardTeamToDelete == null)
                throw new EntityNotFoundException<CardTeam>();

            _context.CardTeams.Remove(cardTeamToDelete);
            await _context.SaveChangesAsync(ct);

            return true;
        }

        public async Task<bool> DeleteByIdsAsync(Guid cardId, Guid teamId, bool hasSystemPermission, CancellationToken ct)
        {
            var cardTeamToDelete = await _context.CardTeams.Include(v => v.Card).Include(v => v.Team).SingleOrDefaultAsync(v => (v.TeamId == teamId) && (v.CardId == cardId), ct);
            await EnsureCanEditAsync(cardTeamToDelete?.Card.MselId, hasSystemPermission);
            // a stored assignment can join a team on another MSEL, and then that MSEL changes too
            if (cardTeamToDelete?.Team.MselId != cardTeamToDelete?.Card.MselId)
                await EnsureCanEditAsync(cardTeamToDelete.Team.MselId, hasSystemPermission);
            if (cardTeamToDelete == null)
                throw new EntityNotFoundException<CardTeam>();

            _context.CardTeams.Remove(cardTeamToDelete);
            await _context.SaveChangesAsync(ct);

            return true;
        }

        // the same rule as the card itself; an id that is not there is a 403 without the permission
        private async Task EnsureCanEditAsync(Guid? mselId, bool hasSystemPermission)
        {
            if (hasSystemPermission)
                return;
            // a template card, or a row that is not there, has no MSEL and so no owner
            if (!mselId.HasValue || !(await MselOwnerRequirement.IsMet(_user.GetId(), mselId, _context) ||
                await MselEditorRequirement.IsMet(_user.GetId(), mselId, _context)))
                throw new ForbiddenException();
        }
    }
}
