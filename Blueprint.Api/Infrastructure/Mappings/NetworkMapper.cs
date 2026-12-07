// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using Blueprint.Api.Data.Models;
using Blueprint.Api.ViewModels;
using Riok.Mapperly.Abstractions;

namespace Blueprint.Api.Infrastructure.Mappings;

/// <summary>Networks' mappings.</summary>
[Mapper]
public static partial class NetworkMapper
{
    /// <remarks>The linked teams and organizations are read from the loaded links, in id order, and are empty when none are loaded.</remarks>
    [MapProperty(nameof(NetworkEntity.Links), nameof(Network.TeamIds), Use = nameof(TeamIds))]
    [MapProperty(nameof(NetworkEntity.Links), nameof(Network.OrganizationIds), Use = nameof(OrganizationIds))]
    public static partial Network ToNetwork(this NetworkEntity source);

    private static List<Guid> TeamIds(ICollection<NetworkLinkEntity> links) =>
        links == null ? [] : links.Where(l => l.TeamId.HasValue).Select(l => l.TeamId.Value).Order().ToList();

    private static List<Guid> OrganizationIds(ICollection<NetworkLinkEntity> links) =>
        links == null ? [] : links.Where(l => l.OrganizationId.HasValue).Select(l => l.OrganizationId.Value).Order().ToList();
}
