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
    public interface IHostService
    {
        Task<IEnumerable<ViewModels.Host>> GetByMselAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct);
        Task<ViewModels.Host> CreateAsync(ViewModels.Host host, bool hasSystemPermission, CancellationToken ct);
        Task<ViewModels.Host> UpdateAsync(Guid id, ViewModels.Host host, bool hasSystemPermission, CancellationToken ct);
        Task<bool> DeleteAsync(Guid id, bool hasSystemPermission, CancellationToken ct);
    }

    /// <summary>
    /// A MSEL's hosts, read and changed by the same callers as its networks (<see cref="RangeAccess"/>).
    /// </summary>
    public class HostService : IHostService
    {
        private readonly BlueprintContext _context;
        private readonly ClaimsPrincipal _user;

        public HostService(BlueprintContext context, IPrincipal user)
        {
            _context = context;
            _user = user as ClaimsPrincipal;
        }

        public async Task<IEnumerable<ViewModels.Host>> GetByMselAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct)
        {
            await RangeAccess.RequireViewAsync(_user.GetId(), mselId, hasSystemPermission, _context, ct);
            if (await MselParticipantScope.IsLimitedAsync(_user.GetId(), mselId, hasSystemPermission, _context))
                return [];

            var hosts = await _context.Hosts
                .Where(h => h.MselId == mselId)
                .Include(h => h.Interfaces)
                .Include(h => h.Links)
                .AsSplitQuery()
                .OrderBy(h => h.Name)
                .ToListAsync(ct);

            return hosts.Select(h => h.ToHost()).ToList();
        }

        public async Task<ViewModels.Host> CreateAsync(ViewModels.Host host, bool hasSystemPermission, CancellationToken ct)
        {
            await RangeAccess.RequireEditAsync(_user.GetId(), host.MselId, hasSystemPermission, _context, ct);
            var entity = new HostEntity
            {
                Id = host.Id != Guid.Empty ? host.Id : Guid.NewGuid(),
                MselId = host.MselId,
                CreatedBy = _user.GetId()
            };
            await ApplyAsync(entity, host, ct);
            _context.Hosts.Add(entity);
            await SaveAsync(entity.MselId, entity.CreatedBy, ct);

            return entity.ToHost();
        }

        public async Task<ViewModels.Host> UpdateAsync(Guid id, ViewModels.Host host, bool hasSystemPermission, CancellationToken ct)
        {
            var entity = await _context.Hosts
                .Include(h => h.Interfaces)
                .Include(h => h.Links)
                .AsSplitQuery()
                .SingleOrDefaultAsync(h => h.Id == id, ct)
                ?? throw new EntityNotFoundException<HostEntity>("Host not found: " + id);
            // decided on the stored row, so the body cannot move it to another MSEL
            await RangeAccess.RequireEditAsync(_user.GetId(), entity.MselId, hasSystemPermission, _context, ct);
            await ApplyAsync(entity, host, ct);
            entity.ModifiedBy = _user.GetId();
            // an edit of only its interfaces or links leaves the row itself unchanged, so stamp it
            entity.DateModified = DateTime.UtcNow;
            await SaveAsync(entity.MselId, _user.GetId(), ct);

            return entity.ToHost();
        }

        public async Task<bool> DeleteAsync(Guid id, bool hasSystemPermission, CancellationToken ct)
        {
            var entity = await _context.Hosts.SingleOrDefaultAsync(h => h.Id == id, ct)
                ?? throw new EntityNotFoundException<HostEntity>("Host not found: " + id);
            await RangeAccess.RequireEditAsync(_user.GetId(), entity.MselId, hasSystemPermission, _context, ct);
            // its interfaces and links go with it
            _context.Hosts.Remove(entity);
            await SaveAsync(entity.MselId, _user.GetId(), ct);

            return true;
        }

        private async Task ApplyAsync(HostEntity entity, ViewModels.Host host, CancellationToken ct)
        {
            var name = RangeRules.RequiredName(host.Name, "host");
            if (await _context.Hosts.AnyAsync(h => h.MselId == entity.MselId && h.Id != entity.Id && h.Name.ToLower() == name.ToLower(), ct))
                throw new BadRequestException($"The MSEL already has a host named {name}.");
            entity.Name = name;
            entity.Role = RangeRules.Text(host.Role);
            entity.OperatingSystem = RangeRules.Text(host.OperatingSystem);
            entity.Description = RangeRules.Text(host.Description);
            entity.CasterId = RangeRules.Text(host.CasterId);

            // interfaces: one per network of the MSEL, with an address inside the network's range
            var networks = await _context.Networks.Where(n => n.MselId == entity.MselId).ToDictionaryAsync(n => n.Id, ct);
            var wanted = new List<(Guid NetworkId, string Address)>();
            foreach (var hostInterface in host.Interfaces ?? [])
            {
                if (hostInterface == null)
                    continue;
                if (!networks.TryGetValue(hostInterface.NetworkId, out var network))
                    throw new BadRequestException($"Each interface of host {name} must be on one of the MSEL's networks.");
                if (wanted.Any(w => w.NetworkId == network.Id))
                    throw new BadRequestException($"Host {name} has two interfaces on network {network.Name}.");
                var address = RangeRules.Address(hostInterface.Address, name, network.Name);
                if (!RangeRules.InRange(address, network.Range))
                    throw new BadRequestException($"The address {address} of host {name} is not in network {network.Name}'s range {network.Range}.");
                wanted.Add((network.Id, address));
            }
            foreach (var stale in entity.Interfaces.Where(i => !wanted.Any(w => w.NetworkId == i.NetworkId)).ToList())
                _context.HostInterfaces.Remove(stale);
            foreach (var (networkId, address) in wanted)
            {
                var existing = entity.Interfaces.FirstOrDefault(i => i.NetworkId == networkId);
                if (existing != null)
                    existing.Address = address;
                else
                    entity.Interfaces.Add(new HostInterfaceEntity { NetworkId = networkId, Address = address });
            }

            var (teamIds, organizationIds) = await RangeAccess.LinkIdsAsync(entity.MselId, host.TeamIds, host.OrganizationIds, _context, ct);
            foreach (var link in entity.Links.Where(l => !(l.TeamId.HasValue ? teamIds.Contains(l.TeamId.Value) : organizationIds.Contains(l.OrganizationId.Value))).ToList())
                _context.HostLinks.Remove(link);
            foreach (var teamId in teamIds.Where(t => !entity.Links.Any(l => l.TeamId == t)))
                entity.Links.Add(new HostLinkEntity { TeamId = teamId });
            foreach (var organizationId in organizationIds.Where(o => !entity.Links.Any(l => l.OrganizationId == o)))
                entity.Links.Add(new HostLinkEntity { OrganizationId = organizationId });
        }

        private async Task SaveAsync(Guid mselId, Guid userId, CancellationToken ct)
        {
            try
            {
                await _context.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // the name check before the save cannot see a host another request saved in between, or an id that is taken
                throw new BadRequestException("The host's name or id is already used in the MSEL.");
            }
            await ServiceUtilities.SetMselModifiedAsync(mselId, userId, DateTime.UtcNow, _context, ct);
        }
    }
}
