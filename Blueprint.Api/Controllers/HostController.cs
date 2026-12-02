// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Infrastructure.Authorization;
using Blueprint.Api.Services;
using Swashbuckle.AspNetCore.Annotations;

namespace Blueprint.Api.Controllers
{
    /// <summary>
    /// A MSEL's hosts. Viewing the MSEL (or ViewMsels) reads them; being its owner or editor (or EditMsels)
    /// changes them.
    /// </summary>
    public class HostController : BaseController
    {
        private readonly IHostService _hostService;
        private readonly IBlueprintAuthorizationService _authorizationService;

        public HostController(IHostService hostService, IBlueprintAuthorizationService authorizationService)
        {
            _hostService = hostService;
            _authorizationService = authorizationService;
        }

        /// <summary>Gets a MSEL's hosts, in name order</summary>
        /// <param name="mselId">The MSEL</param>
        /// <param name="ct"></param>
        [HttpGet("msels/{mselId}/hosts")]
        [ProducesResponseType(typeof(IEnumerable<ViewModels.Host>), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getHostsByMsel")]
        public async Task<IActionResult> GetByMsel(Guid mselId, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewMsels], ct);
            return Ok(await _hostService.GetByMselAsync(mselId, hasSystemPermission, ct));
        }

        /// <summary>Creates a host on a MSEL</summary>
        /// <param name="host">The host, naming its MSEL</param>
        /// <param name="ct"></param>
        [HttpPost("hosts")]
        [ProducesResponseType(typeof(ViewModels.Host), (int)HttpStatusCode.Created)]
        [SwaggerOperation(OperationId = "createHost")]
        public async Task<IActionResult> Create([FromBody] ViewModels.Host host, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var created = await _hostService.CreateAsync(host, hasSystemPermission, ct);
            return StatusCode((int)HttpStatusCode.Created, created);
        }

        /// <summary>Updates a host; it stays on its MSEL</summary>
        /// <param name="id">The host</param>
        /// <param name="host">Its new values, with the whole lists of interfaces and linked teams and organizations</param>
        /// <param name="ct"></param>
        [HttpPut("hosts/{id}")]
        [ProducesResponseType(typeof(ViewModels.Host), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "updateHost")]
        public async Task<IActionResult> Update([FromRoute] Guid id, [FromBody] ViewModels.Host host, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            return Ok(await _hostService.UpdateAsync(id, host, hasSystemPermission, ct));
        }

        /// <summary>Deletes a host, with its interfaces and links</summary>
        /// <param name="id">The host</param>
        /// <param name="ct"></param>
        [HttpDelete("hosts/{id}")]
        [ProducesResponseType((int)HttpStatusCode.NoContent)]
        [SwaggerOperation(OperationId = "deleteHost")]
        public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            await _hostService.DeleteAsync(id, hasSystemPermission, ct);
            return NoContent();
        }
    }
}
