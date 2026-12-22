// Copyright 2022 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Infrastructure.Authorization;
using Blueprint.Api.Infrastructure.Extensions;
using Blueprint.Api.Infrastructure.Exceptions;
using Blueprint.Api.Services;
using Blueprint.Api.ViewModels;
using Swashbuckle.AspNetCore.Annotations;

namespace Blueprint.Api.Controllers
{
    public class DataOptionController : BaseController
    {
        private readonly IDataOptionService _dataOptionService;
        private readonly IBlueprintAuthorizationService _authorizationService;

        public DataOptionController(IDataOptionService dataOptionService, IBlueprintAuthorizationService authorizationService)
        {
            _dataOptionService = dataOptionService;
            _authorizationService = authorizationService;
        }

        /// <summary>
        /// Gets DataOptions by msel
        /// </summary>
        /// <remarks>
        /// Returns a list of DataOptions for the msel.
        /// </remarks>
        /// <param name="mselId"></param>
        /// <param name="ct"></param>
        /// <returns></returns>
        [HttpGet("msels/{mselId}/dataOptions")]
        [ProducesResponseType(typeof(IEnumerable<DataOption>), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getDataOptionsByMsel")]
        public async Task<IActionResult> GetByMsel(Guid mselId, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewMsels], ct);
            var hasCreateMselsPermission = await _authorizationService.AuthorizeAsync([SystemPermission.CreateMsels], ct);
            var list = await _dataOptionService.GetByMselAsync(mselId, hasSystemPermission, hasCreateMselsPermission, ct);
            return Ok(list);
        }

        /// <summary>
        /// Gets DataOptions by DataField
        /// </summary>
        /// <remarks>
        /// Returns a list of DataOptions for the DataField.
        /// </remarks>
        /// <param name="dataFieldId"></param>
        /// <param name="ct"></param>
        /// <returns></returns>
        [HttpGet("datafields/{dataFieldId}/dataOptions")]
        [ProducesResponseType(typeof(IEnumerable<DataOption>), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getByDataField")]
        public async Task<IActionResult> GetByDataField(Guid dataFieldId, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewMsels], ct);
            var hasCreateMselsPermission = await _authorizationService.AuthorizeAsync([SystemPermission.CreateMsels], ct);
            var list = await _dataOptionService.GetByDataFieldAsync(dataFieldId, hasSystemPermission, hasCreateMselsPermission, ct);
            return Ok(list);
        }

        /// <summary>
        /// Gets a specific DataOption by id
        /// </summary>
        /// <remarks>
        /// Returns the DataOption with the id specified
        /// </remarks>
        /// <param name="id">The id of the DataOption</param>
        /// <param name="ct"></param>
        /// <returns></returns>
        [HttpGet("dataOptions/{id}")]
        [ProducesResponseType(typeof(DataOption), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getDataOption")]
        public async Task<IActionResult> Get(Guid id, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewMsels], ct);
            var hasCreateMselsPermission = await _authorizationService.AuthorizeAsync([SystemPermission.CreateMsels], ct);
            var dataOption = await _dataOptionService.GetAsync(id, hasSystemPermission, hasCreateMselsPermission, ct);

            if (dataOption == null)
                throw new EntityNotFoundException<DataOption>();

            return Ok(dataOption);
        }

        /// <summary>
        /// Creates a new DataOption
        /// </summary>
        /// <remarks>
        /// Creates a new DataOption with the attributes specified
        /// <para />
        /// Requires the EditMsels permission, or being the MSEL's Owner or an Editor; for a template, the ManageDataFields permission
        /// </remarks>
        /// <param name="dataOption">The data used to create the DataOption</param>
        /// <param name="ct"></param>
        [HttpPost("dataOptions")]
        [ProducesResponseType(typeof(DataOption), (int)HttpStatusCode.Created)]
        [SwaggerOperation(OperationId = "createDataOption")]
        public async Task<IActionResult> Create([FromBody] DataOptionCreate dataOption, CancellationToken ct)
        {
            var hasMselPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var hasDataFieldPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ManageDataFields], ct);
            var createdDataOption = await _dataOptionService.CreateAsync(dataOption, hasMselPermission, hasDataFieldPermission, ct);
            return CreatedAtAction(nameof(this.Get), new { id = createdDataOption.Id }, createdDataOption);
        }

        /// <summary>
        /// Updates a  DataOption
        /// </summary>
        /// <remarks>
        /// Updates a DataOption with the attributes specified.
        /// The DataOption stays on its DataField; that cannot be changed.
        /// <para />
        /// Requires the EditMsels permission, or being the MSEL's Owner or an Editor; for a template, the ManageDataFields permission
        /// </remarks>
        /// <param name="id">The Id of the DataOption to update</param>
        /// <param name="dataOption">The updated DataOption values</param>
        /// <param name="ct"></param>
        [HttpPut("dataOptions/{id}")]
        [ProducesResponseType(typeof(DataOption), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "updateDataOption")]
        public async Task<IActionResult> Update([FromRoute] Guid id, [FromBody] DataOptionEdit dataOption, CancellationToken ct)
        {
            var hasMselPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var hasDataFieldPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ManageDataFields], ct);
            var updatedDataOption = await _dataOptionService.UpdateAsync(id, dataOption, hasMselPermission, hasDataFieldPermission, ct);
            return Ok(updatedDataOption);
        }

        /// <summary>
        /// Deletes a  DataOption
        /// </summary>
        /// <remarks>
        /// Deletes a  DataOption with the specified id
        /// <para />
        /// Requires the EditMsels permission, or being the MSEL's Owner or an Editor; for a template, the ManageDataFields permission
        /// </remarks>
        /// <param name="id">The id of the DataOption to delete</param>
        /// <param name="ct"></param>
        [HttpDelete("dataOptions/{id}")]
        [ProducesResponseType((int)HttpStatusCode.NoContent)]
        [SwaggerOperation(OperationId = "deleteDataOption")]
        public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
        {
            var hasMselPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var hasDataFieldPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ManageDataFields], ct);
            await _dataOptionService.DeleteAsync(id, hasMselPermission, hasDataFieldPermission, ct);
            return NoContent();
        }

        /// <summary>
        /// Preview imported DataOptions from a file
        /// </summary>
        /// <remarks>
        /// Parses a JSON, CSV, or XLSX file and returns a preview of data options that would be imported.
        /// Shows which options already exist and which are new.
        /// Supports formats: JSON (arrays or NICE Framework), CSV, XLSX/XLS.
        /// <para />
        /// Requires the EditMsels permission, or being able to view the MSEL; for a template, the ManageDataFields permission
        /// </remarks>
        /// <param name="dataFieldId">The id of the DataField to import options for</param>
        /// <param name="file">The file to parse (JSON, CSV, or XLSX)</param>
        /// <param name="ct"></param>
        [HttpPost("datafields/{dataFieldId}/options/preview")]
        [ProducesResponseType(typeof(DataOptionImportPreview), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "previewDataOptionImport")]
        public async Task<IActionResult> PreviewImport(Guid dataFieldId, IFormFile file, CancellationToken ct)
        {
            var hasMselPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var hasDataFieldPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ManageDataFields], ct);

            if (file == null || file.Length == 0)
                return BadRequest("No file provided.");

            var preview = await _dataOptionService.PreviewImportAsync(dataFieldId, file, hasMselPermission, hasDataFieldPermission, ct);
            return Ok(preview);
        }

    }
}
