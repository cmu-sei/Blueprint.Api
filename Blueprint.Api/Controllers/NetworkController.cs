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
    /// A MSEL's networks. Viewing the MSEL (or ViewMsels) reads them; being its owner or editor (or EditMsels)
    /// changes them.
    /// </summary>
    public class NetworkController : BaseController
    {
        private readonly INetworkService _networkService;
        private readonly IBlueprintAuthorizationService _authorizationService;

        public NetworkController(INetworkService networkService, IBlueprintAuthorizationService authorizationService)
        {
            _networkService = networkService;
            _authorizationService = authorizationService;
        }

        /// <summary>Gets a MSEL's networks, in name order</summary>
        /// <param name="mselId">The MSEL</param>
        /// <param name="ct"></param>
        [HttpGet("msels/{mselId}/networks")]
        [ProducesResponseType(typeof(IEnumerable<ViewModels.Network>), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getNetworksByMsel")]
        public async Task<IActionResult> GetByMsel(Guid mselId, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewMsels], ct);
            return Ok(await _networkService.GetByMselAsync(mselId, hasSystemPermission, ct));
        }

        /// <summary>Creates a network on a MSEL</summary>
        /// <param name="network">The network, naming its MSEL</param>
        /// <param name="ct"></param>
        [HttpPost("networks")]
        [ProducesResponseType(typeof(ViewModels.Network), (int)HttpStatusCode.Created)]
        [SwaggerOperation(OperationId = "createNetwork")]
        public async Task<IActionResult> Create([FromBody] ViewModels.Network network, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var created = await _networkService.CreateAsync(network, hasSystemPermission, ct);
            return StatusCode((int)HttpStatusCode.Created, created);
        }

        /// <summary>Updates a network; it stays on its MSEL</summary>
        /// <param name="id">The network</param>
        /// <param name="network">Its new values, with the whole lists of linked teams and organizations</param>
        /// <param name="ct"></param>
        [HttpPut("networks/{id}")]
        [ProducesResponseType(typeof(ViewModels.Network), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "updateNetwork")]
        public async Task<IActionResult> Update([FromRoute] Guid id, [FromBody] ViewModels.Network network, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            return Ok(await _networkService.UpdateAsync(id, network, hasSystemPermission, ct));
        }

        /// <summary>Deletes a network, with its links and the host interfaces on it</summary>
        /// <param name="id">The network</param>
        /// <param name="ct"></param>
        [HttpDelete("networks/{id}")]
        [ProducesResponseType((int)HttpStatusCode.NoContent)]
        [SwaggerOperation(OperationId = "deleteNetwork")]
        public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            await _networkService.DeleteAsync(id, hasSystemPermission, ct);
            return NoContent();
        }
    }
}
