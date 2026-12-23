// Copyright 2022 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using System;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Blueprint.Api.Data;

namespace Blueprint.Api.Infrastructure.Authorization
{
    public static class MselUserRequirement
    {
        public static Task<Boolean> IsMet(Guid userId, Guid? mselId, BlueprintContext blueprintContext)
        {
            return IsMet(userId, mselId, false, blueprintContext);
        }

        public static async Task<Boolean> IsMet(Guid userId, Guid? mselId, bool hasCreateMselsPermission, BlueprintContext blueprintContext)
        {
            var msel = await blueprintContext.Msels.FirstOrDefaultAsync(m => m.Id == mselId);
            if (msel == null)
            {
                // a MSEL that is not there grants nothing; the caller answers 404 for it
                return false;
            }
            if (hasCreateMselsPermission && msel.IsTemplate)
            {
                return true;
            }
            if (msel.CreatedBy == userId)
            {
                return true;
            }
            else
            {
                // Check if user is on a team in the MSEL
                var isOnTeam = await blueprintContext.TeamUsers
                    .Where(tu => tu.UserId == userId && tu.Team.MselId == mselId)
                    .AnyAsync();
                if (isOnTeam)
                {
                    return true;
                }

                // Fallback to unit-based authorization
                var mselUnitIdList = await blueprintContext.MselUnits
                    .Where(t => t.MselId == mselId)
                    .Select(t => t.UnitId)
                    .ToListAsync();
                var isSuccess = await blueprintContext.UnitUsers
                    .Where(tu => tu.UserId == userId && mselUnitIdList.Contains(tu.UnitId))
                    .AnyAsync();
                return isSuccess;
            }
        }
    }
}
