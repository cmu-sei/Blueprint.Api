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
    public class OrganizationController : BaseController
    {
        private readonly IOrganizationService _organizationService;
        private readonly IBlueprintAuthorizationService _authorizationService;

        public OrganizationController(IOrganizationService organizationService, IBlueprintAuthorizationService authorizationService)
        {
            _organizationService = organizationService;
            _authorizationService = authorizationService;
        }

        /// <summary>
        /// Gets Organization Templates
        /// </summary>
        /// <remarks>
        /// Returns a list of Organization Templates
        /// </remarks>
        /// <param name="ct"></param>
        /// <returns></returns>
        [HttpGet("organizations/templates")]
        [ProducesResponseType(typeof(IEnumerable<Organization>), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getOrganizationTemplates")]
        public async Task<IActionResult> GetOrganizationTemplates(CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewOrganizations, SystemPermission.ManageOrganizations, SystemPermission.ViewMsels, SystemPermission.CreateMsels], ct);
            var list = await _organizationService.GetTemplatesAsync(hasSystemPermission, ct);
            return Ok(list);
        }

        /// <summary>
        /// Gets Organizations by msel
        /// </summary>
        /// <remarks>
        /// Returns a list of Organizations for the msel.
        /// </remarks>
        /// <param name="mselId"></param>
        /// <param name="ct"></param>
        /// <returns></returns>
        [HttpGet("msels/{mselId}/organizations")]
        [ProducesResponseType(typeof(IEnumerable<Organization>), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getOrganizationsByMsel")]
        public async Task<IActionResult> GetByMsel(Guid mselId, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewMsels], ct);
            var list = await _organizationService.GetByMselAsync(mselId, hasSystemPermission, ct);
            return Ok(list);
        }

        /// <summary>
        /// Gets a specific Organization by id
        /// </summary>
        /// <remarks>
        /// Returns the Organization with the id specified
        /// </remarks>
        /// <param name="id">The id of the Organization</param>
        /// <param name="ct"></param>
        /// <returns></returns>
        [HttpGet("organizations/{id}")]
        [ProducesResponseType(typeof(Organization), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getOrganization")]
        public async Task<IActionResult> Get(Guid id, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewMsels], ct);
            var hasCreateMselsPermission = await _authorizationService.AuthorizeAsync([SystemPermission.CreateMsels], ct);
            var organization = await _organizationService.GetAsync(id, hasSystemPermission, hasCreateMselsPermission, ct);

            if (organization == null)
                throw new EntityNotFoundException<Organization>();

            return Ok(organization);
        }

        /// <summary>
        /// Creates a new Organization
        /// </summary>
        /// <remarks>
        /// Creates a new Organization with the attributes specified
        /// <para />
        /// Requires the EditMsels permission, or being the MSEL's Owner or an Editor; for a template, the ManageOrganizations permission
        /// </remarks>
        /// <param name="organization">The data used to create the Organization</param>
        /// <param name="ct"></param>
        [HttpPost("organizations")]
        [ProducesResponseType(typeof(Organization), (int)HttpStatusCode.Created)]
        [SwaggerOperation(OperationId = "createOrganization")]
        public async Task<IActionResult> Create([FromBody] OrganizationCreate organization, CancellationToken ct)
        {
            var hasMselPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var hasOrganizationPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ManageOrganizations], ct);
            var createdOrganization = await _organizationService.CreateAsync(organization, hasMselPermission, hasOrganizationPermission, ct);
            return CreatedAtAction(nameof(this.Get), new { id = createdOrganization.Id }, createdOrganization);
        }

        /// <summary>
        /// Updates a  Organization
        /// </summary>
        /// <remarks>
        /// Updates a Organization with the attributes specified.
        /// The Organization stays where it is: its MSEL and template flag cannot be changed
        /// <para />
        /// Requires the EditMsels permission, or being the MSEL's Owner or an Editor; for a template, the ManageOrganizations permission
        /// </remarks>
        /// <param name="id">The Id of the Organization to update</param>
        /// <param name="organization">The updated Organization values</param>
        /// <param name="ct"></param>
        [HttpPut("organizations/{id}")]
        [ProducesResponseType(typeof(Organization), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "updateOrganization")]
        public async Task<IActionResult> Update([FromRoute] Guid id, [FromBody] OrganizationEdit organization, CancellationToken ct)
        {
            var hasMselPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var hasOrganizationPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ManageOrganizations], ct);
            var updatedOrganization = await _organizationService.UpdateAsync(id, organization, hasMselPermission, hasOrganizationPermission, ct);
            return Ok(updatedOrganization);
        }

        /// <summary>
        /// Deletes a  Organization
        /// </summary>
        /// <remarks>
        /// Deletes a  Organization with the specified id
        /// <para />
        /// Requires the EditMsels permission, or being the MSEL's Owner or an Editor; for a template, the ManageOrganizations permission
        /// </remarks>
        /// <param name="id">The id of the Organization to delete</param>
        /// <param name="ct"></param>
        [HttpDelete("organizations/{id}")]
        [ProducesResponseType((int)HttpStatusCode.NoContent)]
        [SwaggerOperation(OperationId = "deleteOrganization")]
        public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
        {
            var hasMselPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var hasOrganizationPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ManageOrganizations], ct);
            await _organizationService.DeleteAsync(id, hasMselPermission, hasOrganizationPermission, ct);
            return NoContent();
        }

        /// <summary> Upload a json file containing a list of Organization templates </summary>
        /// <param name="form"> The file to upload and its settings </param>
        /// <param name="ct"></param>
        [HttpPost("organizations/json")]
        [ProducesResponseType(typeof(IEnumerable<Organization>), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "uploadJsonOrganizations")]
        public async Task<IActionResult> UploadJsonAsync([FromForm] FileForm form, CancellationToken ct)
        {
            if (!await _authorizationService.AuthorizeAsync([SystemPermission.ManageOrganizations], ct))
                throw new ForbiddenException();
            var result = await _organizationService.UploadJsonAsync(form, ct);
            return Ok(result);
        }

        /// <summary> Download the selected Organization templates as a json file </summary>
        /// <param name="ids"> The ids of the Organizations to download </param>
        /// <param name="ct"></param>
        [HttpPost("organizations/json/download")]
        [ProducesResponseType(typeof(FileResult), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "downloadJsonOrganizations")]
        [RequestBodyName("ids")]
        public async Task<IActionResult> DownloadJsonAsync([FromBody, Required] List<Guid> ids, CancellationToken ct)
        {
            if (!await _authorizationService.AuthorizeAsync([SystemPermission.ManageOrganizations], ct))
                throw new ForbiddenException();
            (var stream, var fileName) = await _organizationService.DownloadJsonAsync(ids, ct);

            return File(stream, "application/octet-stream", fileName);
        }

    }
}
