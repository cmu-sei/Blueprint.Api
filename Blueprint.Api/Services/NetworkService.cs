// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Blueprint.Api.Data;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Infrastructure.Authorization;
using Blueprint.Api.Infrastructure.Exceptions;
using Blueprint.Api.Infrastructure.Extensions;
using Blueprint.Api.Infrastructure.Mappings;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Blueprint.Api.Services
{
    public interface INetworkService
    {
        Task<IEnumerable<ViewModels.Network>> GetByMselAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct);
        Task<ViewModels.Network> CreateAsync(ViewModels.Network network, bool hasSystemPermission, CancellationToken ct);
        Task<ViewModels.Network> UpdateAsync(Guid id, ViewModels.Network network, bool hasSystemPermission, CancellationToken ct);
        Task<bool> DeleteAsync(Guid id, bool hasSystemPermission, CancellationToken ct);
    }

    /// <summary>
    /// A MSEL's networks. Anyone who may view the MSEL reads them, except its participants, who are shown only
    /// the Exercise View; its owners and editors, or a caller with EditMsels, change them.
    /// </summary>
    public class NetworkService : INetworkService
    {
        private readonly BlueprintContext _context;
        private readonly ClaimsPrincipal _user;

        public NetworkService(BlueprintContext context, IPrincipal user)
        {
            _context = context;
            _user = user as ClaimsPrincipal;
        }

        public async Task<IEnumerable<ViewModels.Network>> GetByMselAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct)
        {
            await RangeAccess.RequireViewAsync(_user.GetId(), mselId, hasSystemPermission, _context, ct);
            if (await MselParticipantScope.IsLimitedAsync(_user.GetId(), mselId, hasSystemPermission, _context))
                return [];

            var networks = await _context.Networks
                .Where(n => n.MselId == mselId)
                .Include(n => n.Links)
                .OrderBy(n => n.Name)
                .ToListAsync(ct);

            return networks.Select(n => n.ToNetwork()).ToList();
        }

        public async Task<ViewModels.Network> CreateAsync(ViewModels.Network network, bool hasSystemPermission, CancellationToken ct)
        {
            await RangeAccess.RequireEditAsync(_user.GetId(), network.MselId, hasSystemPermission, _context, ct);
            var entity = new NetworkEntity
            {
                Id = network.Id != Guid.Empty ? network.Id : Guid.NewGuid(),
                MselId = network.MselId,
                CreatedBy = _user.GetId()
            };
            await ApplyAsync(entity, network, ct);
            _context.Networks.Add(entity);
            await SaveAsync(entity.MselId, entity.CreatedBy, ct);

            return entity.ToNetwork();
        }

        public async Task<ViewModels.Network> UpdateAsync(Guid id, ViewModels.Network network, bool hasSystemPermission, CancellationToken ct)
        {
            var entity = await _context.Networks.Include(n => n.Links).SingleOrDefaultAsync(n => n.Id == id, ct)
                ?? throw new EntityNotFoundException<NetworkEntity>("Network not found: " + id);
            // decided on the stored row, so the body cannot move it to another MSEL
            await RangeAccess.RequireEditAsync(_user.GetId(), entity.MselId, hasSystemPermission, _context, ct);
            await ApplyAsync(entity, network, ct);
            entity.ModifiedBy = _user.GetId();
            // a link-only edit leaves the row itself unchanged, so stamp it
            entity.DateModified = DateTime.UtcNow;
            await SaveAsync(entity.MselId, _user.GetId(), ct);

            return entity.ToNetwork();
        }

        public async Task<bool> DeleteAsync(Guid id, bool hasSystemPermission, CancellationToken ct)
        {
            var entity = await _context.Networks.SingleOrDefaultAsync(n => n.Id == id, ct)
                ?? throw new EntityNotFoundException<NetworkEntity>("Network not found: " + id);
            await RangeAccess.RequireEditAsync(_user.GetId(), entity.MselId, hasSystemPermission, _context, ct);
            // its links and the host interfaces on it go with it
            _context.Networks.Remove(entity);
            await SaveAsync(entity.MselId, _user.GetId(), ct);

            return true;
        }

        private async Task ApplyAsync(NetworkEntity entity, ViewModels.Network network, CancellationToken ct)
        {
            var name = RangeRules.RequiredName(network.Name, "network");
            if (await _context.Networks.AnyAsync(n => n.MselId == entity.MselId && n.Id != entity.Id && n.Name.ToLower() == name.ToLower(), ct))
                throw new BadRequestException($"The MSEL already has a network named {name}.");
            // every check runs before the tracked row changes, so a refused edit leaves nothing for a later save to write
            var range = RangeRules.Range(network.Range, name);
            // a new range must still hold the addresses of the hosts already on the network
            // a network being created has no hosts yet (it is not tracked until after this), and a caller-chosen id must not
            // read another MSEL's hosts, so only a stored network of this MSEL is checked
            if (range != null && _context.Entry(entity).State is EntityState.Unchanged or EntityState.Modified)
            {
                var outside = await _context.HostInterfaces
                    .Where(i => i.NetworkId == entity.Id && i.Host.MselId == entity.MselId && i.Address != null)
                    .Select(i => new { i.Address, HostName = i.Host.Name })
                    .ToListAsync(ct);
                var first = outside.FirstOrDefault(i => !RangeRules.InRange(i.Address, range));
                if (first != null)
                    throw new BadRequestException($"The address {first.Address} of host {first.HostName} is not in network {name}'s range {range}; change or remove the host's address first.");
            }
            var (teamIds, organizationIds) = await RangeAccess.LinkIdsAsync(entity.MselId, network.TeamIds, network.OrganizationIds, _context, ct);
            entity.Name = name;
            entity.Range = range;
            entity.Purpose = RangeRules.Text(network.Purpose);
            entity.CasterId = RangeRules.Text(network.CasterId);
            foreach (var link in entity.Links.Where(l => !(l.TeamId.HasValue ? teamIds.Contains(l.TeamId.Value) : organizationIds.Contains(l.OrganizationId.Value))).ToList())
                _context.NetworkLinks.Remove(link);
            foreach (var teamId in teamIds.Where(t => !entity.Links.Any(l => l.TeamId == t)))
                entity.Links.Add(new NetworkLinkEntity { TeamId = teamId });
            foreach (var organizationId in organizationIds.Where(o => !entity.Links.Any(l => l.OrganizationId == o)))
                entity.Links.Add(new NetworkLinkEntity { OrganizationId = organizationId });
        }

        private async Task SaveAsync(Guid mselId, Guid userId, CancellationToken ct)
        {
            try
            {
                await _context.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // the name check before the save cannot see a network another request saved in between, or an id that is taken
                throw new BadRequestException("The network's name or id is already used in the MSEL.");
            }
            await ServiceUtilities.SetMselModifiedAsync(mselId, userId, DateTime.UtcNow, _context, ct);
        }
    }
}
