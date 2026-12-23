// Copyright 2022 Carnegie Mellon University. All Rights Reserved.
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
    public class DataFieldController : BaseController
    {
        private readonly IDataFieldService _dataFieldService;
        private readonly IBlueprintAuthorizationService _authorizationService;

        public DataFieldController(IDataFieldService dataFieldService, IBlueprintAuthorizationService authorizationService)
        {
            _dataFieldService = dataFieldService;
            _authorizationService = authorizationService;
        }

        /// <summary>
        /// Gets DataField Templates
        /// </summary>
        /// <remarks>
        /// Returns a list of DataField Templates
        /// </remarks>
        /// <param name="ct"></param>
        /// <returns></returns>
        [HttpGet("dataFields/templates")]
        [ProducesResponseType(typeof(IEnumerable<DataField>), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getDataFieldTemplates")]
        public async Task<IActionResult> GetDataFieldTemplates(CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewDataFields, SystemPermission.ManageDataFields, SystemPermission.ViewMsels, SystemPermission.CreateMsels], ct);
            var list = await _dataFieldService.GetTemplatesAsync(hasSystemPermission, ct);
            return Ok(list);
        }

        /// <summary>
        /// Gets DataFields by msel
        /// </summary>
        /// <remarks>
        /// Returns a list of DataFields for the msel.
        /// </remarks>
        /// <param name="mselId"></param>
        /// <param name="ct"></param>
        /// <returns></returns>
        [HttpGet("msels/{mselId}/dataFields")]
        [ProducesResponseType(typeof(IEnumerable<DataField>), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getDataFieldsByMsel")]
        public async Task<IActionResult> GetByMsel(Guid mselId, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewMsels], ct);
            var list = await _dataFieldService.GetByMselAsync(mselId, hasSystemPermission, ct);
            return Ok(list);
        }

        /// <summary>
        /// Gets DataFields by inject type
        /// </summary>
        /// <remarks>
        /// Returns a list of DataFields for the inject type.
        /// </remarks>
        /// <param name="injectTypeId"></param>
        /// <param name="ct"></param>
        /// <returns></returns>
        [HttpGet("injectTypes/{injectTypeId}/dataFields")]
        [ProducesResponseType(typeof(IEnumerable<DataField>), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getDataFieldsByInjectType")]
        public async Task<IActionResult> GetByInjectType(Guid injectTypeId, CancellationToken ct)
        {
            var list = await _dataFieldService.GetByInjectTypeAsync(injectTypeId, ct);
            return Ok(list);
        }

        /// <summary>
        /// Gets a specific DataField by id
        /// </summary>
        /// <remarks>
        /// Returns the DataField with the id specified
        /// </remarks>
        /// <param name="id">The id of the DataField</param>
        /// <param name="ct"></param>
        /// <returns></returns>
        [HttpGet("dataFields/{id}")]
        [ProducesResponseType(typeof(DataField), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getDataField")]
        public async Task<IActionResult> Get(Guid id, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewMsels], ct);
            var hasCreateMselsPermission = await _authorizationService.AuthorizeAsync([SystemPermission.CreateMsels], ct);
            var dataField = await _dataFieldService.GetAsync(id, hasSystemPermission, hasCreateMselsPermission, ct);

            if (dataField == null)
                throw new EntityNotFoundException<DataField>();

            return Ok(dataField);
        }

        /// <summary>
        /// Creates a new DataField
        /// </summary>
        /// <remarks>
        /// Creates a new DataField with the attributes specified. A DataField belongs to at most one of a MSEL, an inject type or the template list.
        /// <para />
        /// Requires the EditMsels permission, or being the MSEL's Owner or an Editor; for a template, the ManageDataFields permission
        /// </remarks>
        /// <param name="dataField">The data used to create the DataField</param>
        /// <param name="ct"></param>
        [HttpPost("dataFields")]
        [ProducesResponseType(typeof(DataField), (int)HttpStatusCode.Created)]
        [SwaggerOperation(OperationId = "createDataField")]
        public async Task<IActionResult> Create([FromBody] DataFieldCreate dataField, CancellationToken ct)
        {
            var hasMselPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var hasDataFieldPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ManageDataFields], ct);
            var result = await _dataFieldService.CreateAsync(dataField, hasMselPermission, hasDataFieldPermission, ct);
            return Ok(result);
        }

        /// <summary>
        /// Updates a  DataField
        /// </summary>
        /// <remarks>
        /// Updates a DataField with the attributes specified.
        /// The DataField stays with its MSEL, inject type or template list; that cannot be changed.
        /// <para />
        /// Requires the EditMsels permission, or being the MSEL's Owner or an Editor; for a template, the ManageDataFields permission
        /// </remarks>
        /// <param name="id">The Id of the DataField to update</param>
        /// <param name="dataField">The updated DataField values</param>
        /// <param name="ct"></param>
        [HttpPut("dataFields/{id}")]
        [ProducesResponseType(typeof(DataField), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "updateDataField")]
        public async Task<IActionResult> Update([FromRoute] Guid id, [FromBody] DataFieldEdit dataField, CancellationToken ct)
        {
            var hasMselPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var hasDataFieldPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ManageDataFields], ct);
            var result = await _dataFieldService.UpdateAsync(id, dataField, hasMselPermission, hasDataFieldPermission, ct);
            return Ok(result);
        }

        /// <summary>
        /// Deletes a  DataField
        /// </summary>
        /// <remarks>
        /// Deletes a  DataField with the specified id
        /// <para />
        /// Requires the EditMsels permission, or being the MSEL's Owner or an Editor; for a template, the ManageDataFields permission
        /// </remarks>
        /// <param name="id">The id of the DataField to delete</param>
        /// <param name="ct"></param>
        [HttpDelete("dataFields/{id}")]
        [ProducesResponseType(typeof(Guid), (int)HttpStatusCode.NoContent)]
        [SwaggerOperation(OperationId = "deleteDataField")]
        public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
        {
            var hasMselPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var hasDataFieldPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ManageDataFields], ct);
            var result = await _dataFieldService.DeleteAsync(id, hasMselPermission, hasDataFieldPermission, ct);
            return Ok(result);
        }

        /// <summary> Upload a json file containing a list of DataField templates </summary>
        /// <param name="form"> The file to upload and its settings </param>
        /// <param name="ct"></param>
        [HttpPost("dataFields/json")]
        [ProducesResponseType(typeof(IEnumerable<DataField>), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "uploadJsonDataFields")]
        public async Task<IActionResult> UploadJsonAsync([FromForm] FileForm form, CancellationToken ct)
        {
            if (!await _authorizationService.AuthorizeAsync([SystemPermission.ManageDataFields], ct))
                throw new ForbiddenException();
            var result = await _dataFieldService.UploadJsonAsync(form, ct);
            return Ok(result);
        }

        /// <summary> Download the selected DataField templates as a json file </summary>
        /// <param name="ids"> The ids of the DataFields to download </param>
        /// <param name="ct"></param>
        [HttpPost("dataFields/json/download")]
        [ProducesResponseType(typeof(FileResult), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "downloadJsonDataFields")]
        [RequestBodyName("ids")]
        public async Task<IActionResult> DownloadJsonAsync([FromBody, Required] List<Guid> ids, CancellationToken ct)
        {
            if (!await _authorizationService.AuthorizeAsync([SystemPermission.ManageDataFields], ct))
                throw new ForbiddenException();
            (var stream, var fileName) = await _dataFieldService.DownloadJsonAsync(ids, ct);

            return File(stream, "application/octet-stream", fileName);
        }

    }
}
