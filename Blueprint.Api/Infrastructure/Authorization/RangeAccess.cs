// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Blueprint.Api.Data;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Infrastructure.Exceptions;
using Blueprint.Api.Infrastructure.Extensions;
using Microsoft.EntityFrameworkCore;

namespace Blueprint.Api.Infrastructure.Authorization
{
    /// <summary>
    /// Who may read and change a MSEL's networks and hosts: those who may view the MSEL read them, and its
    /// owners and editors change them, as with its organizations. A system permission stands in for both.
    /// </summary>
    public static class RangeAccess
    {
        public static async Task RequireViewAsync(Guid userId, Guid mselId, bool hasSystemPermission, BlueprintContext context, CancellationToken ct)
        {
            var msel = await context.Msels.AsNoTracking().SingleOrDefaultAsync(m => m.Id == mselId, ct)
                ?? throw new EntityNotFoundException<MselEntity>("MSEL not found: " + mselId);
            if (!hasSystemPermission && !msel.IsTemplate && !await MselViewRequirement.IsMet(userId, mselId, context))
                throw new ForbiddenException();
        }

        public static async Task RequireEditAsync(Guid userId, Guid mselId, bool hasSystemPermission, BlueprintContext context, CancellationToken ct)
        {
            if (!await context.Msels.AnyAsync(m => m.Id == mselId, ct))
                throw new EntityNotFoundException<MselEntity>("MSEL not found: " + mselId);
            if (!hasSystemPermission &&
                !await MselOwnerRequirement.IsMet(userId, mselId, context) &&
                !await MselEditorRequirement.IsMet(userId, mselId, context))
                throw new ForbiddenException();
        }

        /// <summary>The teams and organizations to link, each checked to be the MSEL's.</summary>
        public static async Task<(List<Guid> TeamIds, List<Guid> OrganizationIds)> LinkIdsAsync(
            Guid mselId, IEnumerable<Guid> teamIds, IEnumerable<Guid> organizationIds, BlueprintContext context, CancellationToken ct)
        {
            var mselTeams = await context.Teams.Where(t => t.MselId == mselId).Select(t => t.Id).ToListAsync(ct);
            var mselOrganizations = await context.Organizations.Where(o => o.MselId == mselId).Select(o => o.Id).ToListAsync(ct);

            return (RangeRules.Ids(teamIds, mselTeams, "team"), RangeRules.Ids(organizationIds, mselOrganizations, "organization"));
        }
    }
}
