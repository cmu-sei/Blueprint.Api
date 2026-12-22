// Copyright 2024 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Infrastructure.Authorization;
using Blueprint.Api.Services;
using Blueprint.Api.ViewModels;
using Swashbuckle.AspNetCore.Annotations;

namespace Blueprint.Api.Controllers
{
    public class XApiController : BaseController
    {
        private readonly IXApiService _xApiService;
        private readonly IBlueprintAuthorizationService _authorizationService;

        public XApiController(IXApiService xApiService, IBlueprintAuthorizationService authorizationService)
        {
            _xApiService = xApiService;
            _authorizationService = authorizationService;
        }

        /// <summary>
        /// Gets xAPI statements for an MSEL from the LRS
        /// </summary>
        /// <remarks>
        /// Queries the LRS for xAPI statements related to the MSEL's integrations.
        /// When source is omitted, queries all configured integrations (Blueprint, CITE, Steamfitter, Player, Gallery).
        /// When source is specified, queries only that integration's activity ID.
        /// An LRS that cannot be reached or refuses the query is a 502.
        /// </remarks>
        [HttpGet("xapi/statements")]
        [ProducesResponseType(typeof(string), (int)HttpStatusCode.OK)]
        [ProducesResponseType((int)HttpStatusCode.BadGateway)]
        [SwaggerOperation(OperationId = "getXApiStatements")]
        public async Task<IActionResult> GetStatements(
            [FromQuery] Guid mselId,
            [FromQuery] DateTime? since,
            [FromQuery] DateTime? until,
            [FromQuery] int limit = 100,
            [FromQuery] string source = null,
            CancellationToken ct = default)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewMsels], ct);
            var result = await _xApiService.GetStatementsAsync(mselId, since, until, limit, source, hasSystemPermission, ct);
            return Content(result, "application/json");
        }

        /// <summary>
        /// Creates competency assertion xAPI statements, one per assessed team member
        /// </summary>
        /// <remarks>
        /// Queues one xAPI "asserted" statement per assessed member of the team, recording an assessor's
        /// competency rating. The member is the actor and the assessor is the context instructor. By default
        /// every member except observers and the assessor is assessed; <c>UserIds</c> narrows it, and an id
        /// that is not an eligible member of the team is a 400, as is a group number without its move number.
        /// When xAPI is off nothing is queued and the answer is a 204.
        /// </remarks>
        [HttpPost("xapi/assertions")]
        [ProducesResponseType((int)HttpStatusCode.OK)]
        [ProducesResponseType((int)HttpStatusCode.NoContent)]
        [ProducesResponseType((int)HttpStatusCode.NotFound)]
        [SwaggerOperation(OperationId = "createCompetencyAssertion")]
        public async Task<IActionResult> CreateAssertion([FromBody] CompetencyAssertion assertion, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            return Recorded(await _xApiService.AssertCompetencyAsync(assertion, hasSystemPermission, ct));
        }

        /// <summary>
        /// Logs an MSEL viewed xAPI statement
        /// </summary>
        /// <remarks>
        /// Writes an xAPI statement with the "viewed" verb to the LRS when a user views an MSEL.
        /// This endpoint is called explicitly from the UI when viewing an MSEL, not when building.
        /// When xAPI is off nothing is queued and the answer is a 204.
        /// </remarks>
        [HttpPost("xapi/viewed/msel/{id}")]
        [ProducesResponseType((int)HttpStatusCode.OK)]
        [ProducesResponseType((int)HttpStatusCode.NoContent)]
        [ProducesResponseType((int)HttpStatusCode.NotFound)]
        [SwaggerOperation(OperationId = "viewedMsel")]
        public async Task<IActionResult> Viewed(Guid id, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewMsels], ct);
            return Recorded(await _xApiService.MselViewedAsync(id, hasSystemPermission, ct));
        }

        /// <summary>
        /// Writes an xAPI statement when a user views the join page
        /// </summary>
        /// <remarks>
        /// When xAPI is off nothing is queued and the answer is a 204.
        /// </remarks>
        [HttpPost("xapi/viewed/joinpage")]
        [ProducesResponseType((int)HttpStatusCode.OK)]
        [ProducesResponseType((int)HttpStatusCode.NoContent)]
        [SwaggerOperation(OperationId = "viewedJoinPage")]
        public async Task<IActionResult> ViewedJoinPage(CancellationToken ct)
        {
            return Recorded(await _xApiService.JoinPageViewedAsync(ct));
        }

        /// <summary>200 when a statement was queued, 204 when xAPI is off or not fully configured and none was.</summary>
        private IActionResult Recorded(bool queued) => queued ? Ok() : NoContent();
    }
}
