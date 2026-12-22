// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using System.Threading;
using System.Threading.Tasks;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Infrastructure.Exceptions;

namespace Blueprint.Api.Infrastructure.Authorization
{
    /// <summary>
    /// UseAI is checked on top of whatever the request already needs, because an AI call costs money and sends the MSEL's
    /// content to an outside model, so who may make one is decided apart from who may edit MSELs.
    /// </summary>
    public static class AiPermission
    {
        /// <summary>Refuses a caller without UseAI</summary>
        /// <exception cref="ForbiddenException"></exception>
        public static async Task RequireUseAIAsync(IBlueprintAuthorizationService authorizationService, CancellationToken ct)
        {
            if (!await authorizationService.AuthorizeAsync([SystemPermission.UseAI], ct))
                throw new ForbiddenException();
        }
    }
}
