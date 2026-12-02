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
            if (!TryParseAddress(text, out var parsed))
                throw new BadRequestException($"The address of host {hostName} on network {networkName} must be a single IP address, such as 10.20.0.10.");

            return parsed.ToString();
        }

        /// <summary>
        /// A full IP address as written: four dotted numbers for IPv4 and colons for IPv6. IPAddress.TryParse on its own reads
        /// "10.20" as 10.0.0.20 and accepts an IPv6 scope id (fe80::1%eth0) and brackets ([::1]), which a planner did not mean.
        /// </summary>
        public static bool TryParseAddress(string text, out IPAddress address)
        {
            address = null;
            if (text.Contains('/') || text.Contains('%') || text.Contains('[') || text.Contains(']') || !IPAddress.TryParse(text, out var parsed))
                return false;
            // IPAddress.TryParse reads an IPv4 part with a leading zero as octal (010 = 8) and 0x0a as hex, so each part must
            // be a plain decimal 0-255; the UI makes the same check
            var wellFormed = parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                ? text.Contains(':')
                : text.Split('.') is { Length: 4 } parts && parts.All(IsDecimalOctet);
            if (!wellFormed)
                return false;
            address = parsed;

            return true;
        }

        private static bool IsDecimalOctet(string part) =>
            part.Length is > 0 and <= 3 && part.All(char.IsAsciiDigit) && (part.Length == 1 || part[0] != '0') && int.Parse(part) <= 255;

        /// <summary>Whether <paramref name="address"/> is inside <paramref name="range"/>; true when either is not planned.</summary>
        public static bool InRange(string address, string range) =>
            address == null || range == null ||
            (TryParseNetwork(range, out var network) && TryParseAddress(address, out var ip) && network.Contains(ip));

        /// <summary>
        /// Holds an imported file's networks and hosts to what a save is: names the MSEL has once (whatever their case),
        /// CIDR ranges, single addresses on a network of the file and inside its range, one interface per network, and links
        /// to exactly one team or organization. The ranges and addresses are written back as a save writes them.
        /// </summary>
        public static void ValidateImported(ICollection<NetworkEntity> networks, ICollection<HostEntity> hosts)
        {
            networks ??= [];
            hosts ??= [];
            // a hand-edited file can hold a null entry ("networks": [null]); refuse it with a message, not a 500
            if (networks.Any(n => n == null || n.Links?.Any(l => l == null) == true) ||
                hosts.Any(h => h == null || h.Links?.Any(l => l == null) == true || h.Interfaces?.Any(i => i == null) == true))
                throw new BadRequestException("The file has an empty network, host, link or interface.");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var network in networks)
            {
                network.Name = RequiredName(network.Name, "network");
                if (!names.Add(network.Name))
                    throw new BadRequestException($"The file has two networks named {network.Name}.");
                network.Range = Range(network.Range, network.Name);
                network.Purpose = Text(network.Purpose);
                network.CasterId = Text(network.CasterId);
                network.Links ??= [];
                if (network.Links.Any(l => l.TeamId.HasValue == l.OrganizationId.HasValue))
                    throw new BadRequestException($"Each link of network {network.Name} must be to one team or one organization.");
            }

            if (networks.Select(n => n.Id).Distinct().Count() != networks.Count)
                throw new BadRequestException("The file has two networks with the same id.");
            var byId = networks.ToDictionary(n => n.Id);
            names.Clear();
            foreach (var host in hosts)
            {
                host.Name = RequiredName(host.Name, "host");
                if (!names.Add(host.Name))
                    throw new BadRequestException($"The file has two hosts named {host.Name}.");
                host.Role = Text(host.Role);
                host.OperatingSystem = Text(host.OperatingSystem);
                host.Description = Text(host.Description);
                host.CasterId = Text(host.CasterId);
                host.Links ??= [];
                if (host.Links.Any(l => l.TeamId.HasValue == l.OrganizationId.HasValue))
                    throw new BadRequestException($"Each link of host {host.Name} must be to one team or one organization.");
                host.Interfaces ??= [];
                var onNetworks = new HashSet<Guid>();
                foreach (var hostInterface in host.Interfaces)
                {
                    if (!byId.TryGetValue(hostInterface.NetworkId, out var network))
                        throw new BadRequestException($"Each interface of host {host.Name} must be on one of the file's networks.");
                    if (!onNetworks.Add(network.Id))
                        throw new BadRequestException($"Host {host.Name} has two interfaces on network {network.Name}.");
                    hostInterface.Address = Address(hostInterface.Address, host.Name, network.Name);
                    if (!InRange(hostInterface.Address, network.Range))
                        throw new BadRequestException($"The address {hostInterface.Address} of host {host.Name} is not in network {network.Name}'s range {network.Range}.");
                }
            }
        }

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
            if (slash <= 0 || !TryParseAddress(cidr[..slash], out var address) ||
                !int.TryParse(cidr[(slash + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var prefix))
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
    }
}
