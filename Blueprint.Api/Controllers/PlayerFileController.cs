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
using Blueprint.Api.ViewModels;
using Swashbuckle.AspNetCore.Annotations;

namespace Blueprint.Api.Controllers
{
    public class PlayerFileController : BaseController
    {
        private readonly IPlayerFileService _playerFileService;
        private readonly IBlueprintAuthorizationService _authorizationService;

        public PlayerFileController(IPlayerFileService playerFileService, IBlueprintAuthorizationService authorizationService)
        {
            _playerFileService = playerFileService;
            _authorizationService = authorizationService;
        }

        /// <summary>
        /// Gets a Msel's Player files
        /// </summary>
        /// <remarks>
        /// Returns the files the Msel gives its Player view's teams, without their contents. Open to ViewMsels and
        /// to anyone with a role on the Msel, and, for a template, to anyone.
        /// </remarks>
        /// <param name="mselId">The id of the Msel</param>
        /// <param name="ct"></param>
        [HttpGet("msels/{mselId}/playerfiles")]
        [ProducesResponseType(typeof(IEnumerable<PlayerFile>), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getMselPlayerFiles")]
        public async Task<IActionResult> GetByMsel(Guid mselId, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewMsels], ct);
            return Ok(await _playerFileService.GetByMselAsync(mselId, hasSystemPermission, ct));
        }

        /// <summary>
        /// Downloads a Player file
        /// </summary>
        /// <remarks>
        /// Returns the file's contents, always as an attachment, so a browser never runs what it holds. Open to
        /// whoever can read the Msel's Player files.
        /// </remarks>
        /// <param name="id">The id of the file</param>
        /// <param name="ct"></param>
        [HttpGet("playerfiles/{id}/download")]
        [ProducesResponseType(typeof(FileResult), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "downloadPlayerFile")]
        public async Task<IActionResult> Download(Guid id, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewMsels], ct);
            var file = await _playerFileService.GetForDownloadAsync(id, hasSystemPermission, ct);
            Response.Headers.CacheControl = "private, no-cache";
            return File(file.Data, "application/octet-stream", file.Name);
        }

        /// <summary>
        /// Adds files to a Msel's Player files
        /// </summary>
        /// <remarks>
        /// Stores the uploaded files in the Msel, each given to the teams named. Player accepts only some file types, and
        /// a push uploads these files to the view it creates. Open to EditMsels and the Msel's owner. Not while the Msel
        /// is pushed.
        /// </remarks>
        /// <param name="mselId">The id of the Msel</param>
        /// <param name="form">The files and the teams that get them</param>
        /// <param name="ct"></param>
        [HttpPost("msels/{mselId}/playerfiles")]
        [RequestSizeLimit(PlayerFileService.MaxUploadBytes)]
        [RequestFormLimits(MultipartBodyLengthLimit = PlayerFileService.MaxUploadBytes)]
        [ProducesResponseType(typeof(IEnumerable<PlayerFile>), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "uploadMselPlayerFiles")]
        public async Task<IActionResult> Upload(Guid mselId, [FromForm] PlayerFileUploadForm form, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            return Ok(await _playerFileService.UploadAsync(mselId, form, hasSystemPermission, ct));
        }

        /// <summary>
        /// Renames a Player file or changes its teams
        /// </summary>
        /// <remarks>
        /// A new name keeps the file's extension. Open to EditMsels and the Msel's owner. Not while the Msel is pushed.
        /// </remarks>
        /// <param name="id">The id of the file</param>
        /// <param name="edit">The file's name and teams</param>
        /// <param name="ct"></param>
        [HttpPut("playerfiles/{id}")]
        [ProducesResponseType(typeof(PlayerFile), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "updatePlayerFile")]
        public async Task<IActionResult> Update(Guid id, [FromBody] PlayerFileEdit edit, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            return Ok(await _playerFileService.UpdateAsync(id, edit, hasSystemPermission, ct));
        }

        /// <summary>
        /// Deletes a Player file
        /// </summary>
        /// <remarks>
        /// Open to EditMsels and the Msel's owner. Not while the Msel is pushed.
        /// </remarks>
        /// <param name="id">The id of the file</param>
        /// <param name="ct"></param>
        [HttpDelete("playerfiles/{id}")]
        [ProducesResponseType((int)HttpStatusCode.NoContent)]
        [SwaggerOperation(OperationId = "deletePlayerFile")]
        public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            await _playerFileService.DeleteAsync(id, hasSystemPermission, ct);
            return NoContent();
        }
    }
}
