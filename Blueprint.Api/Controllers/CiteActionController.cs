// Copyright 2023 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Infrastructure.Authorization;
using Blueprint.Api.Infrastructure.Extensions;
using Blueprint.Api.Infrastructure.Exceptions;
using Blueprint.Api.Infrastructure.OperationFilters;
using Blueprint.Api.Services;
using Blueprint.Api.ViewModels;
using Swashbuckle.AspNetCore.Annotations;

namespace Blueprint.Api.Controllers
{
    public class CiteActionController : BaseController
    {
        private readonly ICiteActionService _citeActionService;
        private readonly IBlueprintAuthorizationService _authorizationService;

        public CiteActionController(ICiteActionService citeActionService, IBlueprintAuthorizationService authorizationService)
        {
            _citeActionService = citeActionService;
            _authorizationService = authorizationService;
        }

        /// <summary>
        /// Gets CiteAction Templates
        /// </summary>
        /// <remarks>
        /// Returns a list of CiteAction Templates
        /// </remarks>
        /// <param name="ct"></param>
        /// <returns></returns>
        [HttpGet("citeActions/templates")]
        [ProducesResponseType(typeof(IEnumerable<CiteAction>), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getCiteActionTemplates")]
        public async Task<IActionResult> GetCiteActionTemplates(CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewCiteActions, SystemPermission.ManageCiteActions, SystemPermission.ViewMsels, SystemPermission.CreateMsels], ct);
            var list = await _citeActionService.GetTemplatesAsync(hasSystemPermission, ct);
            return Ok(list);
        }

        /// <summary>
        /// Gets CiteActions by msel
        /// </summary>
        /// <remarks>
        /// Returns a list of CiteActions for the msel.
        /// </remarks>
        /// <param name="mselId"></param>
        /// <param name="ct"></param>
        /// <returns></returns>
        [HttpGet("msels/{mselId}/citeActions")]
        [ProducesResponseType(typeof(IEnumerable<CiteAction>), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getActionsByMsel")]
        public async Task<IActionResult> GetByMsel(Guid mselId, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewMsels], ct);
            var list = await _citeActionService.GetByMselAsync(mselId, hasSystemPermission, ct);
            return Ok(list);
        }

        /// <summary>
        /// Gets a specific CiteAction by id
        /// </summary>
        /// <remarks>
        /// Returns the CiteAction with the id specified
        /// </remarks>
        /// <param name="id">The id of the CiteAction</param>
        /// <param name="ct"></param>
        /// <returns></returns>
        [HttpGet("citeActions/{id}")]
        [ProducesResponseType(typeof(CiteAction), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getCiteAction")]
        public async Task<IActionResult> Get(Guid id, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewMsels], ct);
            var hasCreateMselsPermission = await _authorizationService.AuthorizeAsync([SystemPermission.CreateMsels], ct);
            var citeAction = await _citeActionService.GetAsync(id, hasSystemPermission, hasCreateMselsPermission, ct);

            if (citeAction == null)
                throw new EntityNotFoundException<CiteAction>();

            return Ok(citeAction);
        }

        /// <summary>
        /// Creates a new CiteAction
        /// </summary>
        /// <remarks>
        /// Creates a new CiteAction with the attributes specified
        /// <para />
        /// Requires the EditMsels permission, or being the MSEL's Owner or an Editor; for a template, the ManageCiteActions permission
        /// </remarks>
        /// <param name="citeAction">The data used to create the CiteAction</param>
        /// <param name="ct"></param>
        [HttpPost("citeActions")]
        [ProducesResponseType(typeof(CiteAction), (int)HttpStatusCode.Created)]
        [SwaggerOperation(OperationId = "createCiteAction")]
        public async Task<IActionResult> Create([FromBody] CiteActionCreate citeAction, CancellationToken ct)
        {
            var hasMselPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var hasCiteActionPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ManageCiteActions], ct);
            var createdCiteAction = await _citeActionService.CreateAsync(citeAction, hasMselPermission, hasCiteActionPermission, ct);
            return CreatedAtAction(nameof(this.Get), new { id = createdCiteAction.Id }, createdCiteAction);
        }

        /// <summary>
        /// Updates a  CiteAction
        /// </summary>
        /// <remarks>
        /// Updates a CiteAction with the attributes specified.
        /// The CiteAction stays where it is: its MSEL and template flag cannot be changed
        /// <para />
        /// Requires the EditMsels permission, or being the MSEL's Owner or an Editor; for a template, the ManageCiteActions permission
        /// </remarks>
        /// <param name="id">The Id of the CiteAction to update</param>
        /// <param name="citeAction">The updated CiteAction values</param>
        /// <param name="ct"></param>
        [HttpPut("citeActions/{id}")]
        [ProducesResponseType(typeof(CiteAction), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "updateCiteAction")]
        public async Task<IActionResult> Update([FromRoute] Guid id, [FromBody] CiteActionEdit citeAction, CancellationToken ct)
        {
            var hasMselPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var hasCiteActionPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ManageCiteActions], ct);
            var updatedCiteAction = await _citeActionService.UpdateAsync(id, citeAction, hasMselPermission, hasCiteActionPermission, ct);
            return Ok(updatedCiteAction);
        }

        /// <summary>
        /// Deletes a  CiteAction
        /// </summary>
        /// <remarks>
        /// Deletes a  CiteAction with the specified id
        /// <para />
        /// Requires the EditMsels permission, or being the MSEL's Owner or an Editor; for a template, the ManageCiteActions permission
        /// </remarks>
        /// <param name="id">The id of the CiteAction to delete</param>
        /// <param name="ct"></param>
        [HttpDelete("citeActions/{id}")]
        [ProducesResponseType((int)HttpStatusCode.NoContent)]
        [SwaggerOperation(OperationId = "deleteCiteAction")]
        public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
        {
            var hasMselPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var hasCiteActionPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ManageCiteActions], ct);
            await _citeActionService.DeleteAsync(id, hasMselPermission, hasCiteActionPermission, ct);
            return NoContent();
        }

        /// <summary> Upload a json file containing a list of CiteAction templates </summary>
        /// <param name="form"> The file to upload and its settings </param>
        /// <param name="ct"></param>
        [HttpPost("citeActions/json")]
        [ProducesResponseType(typeof(IEnumerable<CiteAction>), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "uploadJsonCiteActions")]
        public async Task<IActionResult> UploadJsonAsync([FromForm] FileForm form, CancellationToken ct)
        {
            if (!await _authorizationService.AuthorizeAsync([SystemPermission.ManageCiteActions], ct))
                throw new ForbiddenException();
            var result = await _citeActionService.UploadJsonAsync(form, ct);
            return Ok(result);
        }

        /// <summary> Download the selected CiteAction templates as a json file </summary>
        /// <param name="ids"> The ids of the CiteActions to download </param>
        /// <param name="ct"></param>
        [HttpPost("citeActions/json/download")]
        [ProducesResponseType(typeof(FileResult), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "downloadJsonCiteActions")]
        [RequestBodyName("ids")]
        public async Task<IActionResult> DownloadJsonAsync([FromBody, Required] List<Guid> ids, CancellationToken ct)
        {
            if (!await _authorizationService.AuthorizeAsync([SystemPermission.ManageCiteActions], ct))
                throw new ForbiddenException();
            (var stream, var fileName) = await _citeActionService.DownloadJsonAsync(ids, ct);

            return File(stream, "application/octet-stream", fileName);
        }

    }
}
