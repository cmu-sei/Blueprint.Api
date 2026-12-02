// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using Blueprint.Api.Data.Models;
using Blueprint.Api.ViewModels;
using Riok.Mapperly.Abstractions;

namespace Blueprint.Api.Infrastructure.Mappings;

/// <summary>Hosts' mappings.</summary>
[Mapper]
public static partial class HostMapper
{
    /// <remarks>
    /// The interfaces, in network id order, and the linked teams and organizations, in id order, are read from what is loaded
    /// and are empty when nothing is.
    /// </remarks>
    [MapProperty(nameof(HostEntity.Interfaces), nameof(Host.Interfaces), Use = nameof(MapInterfaces))]
    [MapProperty(nameof(HostEntity.Links), nameof(Host.TeamIds), Use = nameof(TeamIds))]
    [MapProperty(nameof(HostEntity.Links), nameof(Host.OrganizationIds), Use = nameof(OrganizationIds))]
    public static partial Host ToHost(this HostEntity source);

    private static List<HostInterface> MapInterfaces(ICollection<HostInterfaceEntity> interfaces) =>
        interfaces == null
            ? []
            : interfaces.Select(i => new HostInterface { NetworkId = i.NetworkId, Address = i.Address }).OrderBy(i => i.NetworkId).ToList();

    private static List<Guid> TeamIds(ICollection<HostLinkEntity> links) =>
        links == null ? [] : links.Where(l => l.TeamId.HasValue).Select(l => l.TeamId.Value).Order().ToList();

    private static List<Guid> OrganizationIds(ICollection<HostLinkEntity> links) =>
        links == null ? [] : links.Where(l => l.OrganizationId.HasValue).Select(l => l.OrganizationId.Value).Order().ToList();
}
