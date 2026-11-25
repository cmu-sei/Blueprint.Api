// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Infrastructure.Exceptions;

namespace Blueprint.Api.Infrastructure.Extensions
{
    /// <summary>
    /// What a MSEL's networks and hosts are checked against, and how they are read out. The services and
    /// the MSEL copy share it, so an imported file is held to what a save is.
    /// </summary>
    public static class RangeRules
    {
        public static string Text(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        public static string RequiredName(string name, string what)
        {
            var text = Text(name);
            if (text == null)
                throw new BadRequestException($"A {what} needs a name.");

            return text;
        }

        /// <summary>
        /// A range in CIDR notation, written as its network address (10.20.0.7/24 is 10.20.0.0/24), or null
        /// for none.
        /// </summary>
        public static string Range(string range, string networkName)
        {
            var text = Text(range);
            if (text == null)
                return null;
            if (!TryParseNetwork(text, out var network))
                throw new BadRequestException($"The range of network {networkName} must be CIDR notation, such as 10.20.0.0/24.");

            return network.ToString();
        }

        /// <summary>A single IPv4 or IPv6 address, or null for none.</summary>
        public static string Address(string address, string hostName, string networkName)
        {
            var text = Text(address);
            if (text == null)
                return null;
            if (text.Contains('/') || !IPAddress.TryParse(text, out var parsed))
                throw new BadRequestException($"The address of host {hostName} on network {networkName} must be a single IP address, such as 10.20.0.10.");

            return parsed.ToString();
        }

        /// <summary>Whether <paramref name="address"/> is inside <paramref name="range"/>; true when either is not planned.</summary>
        public static bool InRange(string address, string range) =>
            address == null || range == null ||
            (TryParseNetwork(range, out var network) && IPAddress.TryParse(address, out var ip) && network.Contains(ip));

        /// <summary>The ids that are in <paramref name="allowed"/>, without repeats; any other id is refused.</summary>
        public static List<Guid> Ids(IEnumerable<Guid> ids, ICollection<Guid> allowed, string what)
        {
            var result = (ids ?? []).Distinct().ToList();
            if (result.Any(id => !allowed.Contains(id)))
                throw new BadRequestException($"Each linked {what} must be one of the MSEL's.");

            return result;
        }

        private static bool TryParseNetwork(string cidr, out IPNetwork network)
        {
            network = default;
            var slash = cidr.IndexOf('/');
            if (slash <= 0 || !IPAddress.TryParse(cidr[..slash], out var address) || !int.TryParse(cidr[(slash + 1)..], out var prefix))
                return false;
            var bytes = address.GetAddressBytes();
            if (prefix < 0 || prefix > bytes.Length * 8)
                return false;
            // IPNetwork refuses an address with host bits set (10.20.0.7/24); a planner means its network
            for (var bit = prefix; bit < bytes.Length * 8; bit++)
                bytes[bit / 8] &= (byte)~(0x80 >> (bit % 8));
            network = new IPNetwork(new IPAddress(bytes), prefix);

            return true;
        }

        public static ViewModels.Network ToNetwork(this NetworkEntity entity) => new()
        {
            Id = entity.Id,
            MselId = entity.MselId,
            Name = entity.Name,
            Range = entity.Range,
            Purpose = entity.Purpose,
            CasterId = entity.CasterId,
            TeamIds = entity.Links.Where(l => l.TeamId.HasValue).Select(l => l.TeamId.Value).Order().ToList(),
            OrganizationIds = entity.Links.Where(l => l.OrganizationId.HasValue).Select(l => l.OrganizationId.Value).Order().ToList(),
            DateCreated = entity.DateCreated,
            DateModified = entity.DateModified,
            CreatedBy = entity.CreatedBy,
            ModifiedBy = entity.ModifiedBy
        };

        public static ViewModels.Host ToHost(this HostEntity entity) => new()
        {
            Id = entity.Id,
            MselId = entity.MselId,
            Name = entity.Name,
            Role = entity.Role,
            OperatingSystem = entity.OperatingSystem,
            Description = entity.Description,
            CasterId = entity.CasterId,
            Interfaces = entity.Interfaces
                .Select(i => new ViewModels.HostInterface { NetworkId = i.NetworkId, Address = i.Address })
                .OrderBy(i => i.NetworkId)
                .ToList(),
            TeamIds = entity.Links.Where(l => l.TeamId.HasValue).Select(l => l.TeamId.Value).Order().ToList(),
            OrganizationIds = entity.Links.Where(l => l.OrganizationId.HasValue).Select(l => l.OrganizationId.Value).Order().ToList(),
            DateCreated = entity.DateCreated,
            DateModified = entity.DateModified,
            CreatedBy = entity.CreatedBy,
            ModifiedBy = entity.ModifiedBy
        };
    }
}
