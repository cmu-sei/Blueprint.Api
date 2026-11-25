// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Linq;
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
    public class MselImageController : BaseController
    {
        private readonly IMselImageService _mselImageService;
        private readonly IBlueprintAuthorizationService _authorizationService;

        public MselImageController(IMselImageService mselImageService, IBlueprintAuthorizationService authorizationService)
        {
            _mselImageService = mselImageService;
            _authorizationService = authorizationService;
        }

        /// <summary>
        /// Gets the image of a Msel
        /// </summary>
        /// <remarks>
        /// Returns the image shown on the Msel's card. A Msel without one answers 404.
        /// </remarks>
        /// <param name="id">The id of the Msel</param>
        /// <param name="ct"></param>
        [HttpGet("msels/{id}/image")]
        [ProducesResponseType(typeof(FileResult), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getMselImage")]
        public async Task<IActionResult> Get(Guid id, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewMsels], ct);
            var image = await _mselImageService.GetAsync(id, hasSystemPermission, ct);
            // the browser keeps the image but asks each time whether it changed, so a replaced or regenerated one shows at once
            var etag = new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(image.Data))}\"");
            Response.Headers.CacheControl = "private, no-cache";
            if (Request.Headers.IfNoneMatch.Any(tag => tag == etag.ToString()))
                return StatusCode((int)HttpStatusCode.NotModified);
            return File(image.Data, image.ContentType, lastModified: null, entityTag: etag);
        }

        /// <summary>
        /// Sets the image of a Msel
        /// </summary>
        /// <remarks>
        /// Replaces the Msel's image with a PNG, JPEG, GIF or WebP file of 2 MB or less, and returns the updated Msel.
        /// A larger file answers 400, except that a request body over 2 MB + 64 KB is refused with 413 before it is read.
        /// </remarks>
        /// <param name="id">The id of the Msel</param>
        /// <param name="form">The image to upload</param>
        /// <param name="ct"></param>
        [HttpPut("msels/{id}/image")]
        [ProducesResponseType(typeof(Msel), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "setMselImage")]
        [RequestSizeLimit(MselImageService.MaxImageBytes + 64 * 1024)]
        public async Task<IActionResult> Set(Guid id, [FromForm] FileForm form, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var msel = await _mselImageService.SetAsync(id, form.ToUpload, hasSystemPermission, ct);
            return Ok(msel);
        }

        /// <summary>
        /// Makes the image of a Msel with AI
        /// </summary>
        /// <remarks>
        /// Asks the server's image model for a picture of the MSEL's scenario, and of what the planner asks for, replaces the
        /// MSEL's image with it, and returns the updated Msel. A server without an image model answers 400.
        /// </remarks>
        /// <param name="id">The id of the Msel</param>
        /// <param name="request">What the picture should show or change; optional</param>
        /// <param name="ct"></param>
        [HttpPost("msels/{id}/image/generate")]
        [ProducesResponseType(typeof(Msel), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "generateMselImage")]
        public async Task<IActionResult> Generate(Guid id, [FromBody] MselImageRequest request, CancellationToken ct)
        {
            await AiPermission.RequireUseAiAsync(_authorizationService, ct);
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var msel = await _mselImageService.GenerateAsync(id, request?.Prompt, hasSystemPermission, ct);
            return Ok(msel);
        }

        /// <summary>
        /// Makes a new picture for a Msel without saving it
        /// </summary>
        /// <remarks>
        /// Makes the picture as generate does and returns it as a data URI, so the planner sees it before keeping it; setting
        /// it with PUT msels/{id}/image saves it. Each call is recorded as AI usage.
        /// </remarks>
        /// <param name="id">The id of the Msel</param>
        /// <param name="request">What the picture should show or change; optional</param>
        /// <param name="ct"></param>
        [HttpPost("msels/{id}/image/preview")]
        [ProducesResponseType(typeof(MselImagePreview), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "previewMselImage")]
        public async Task<IActionResult> Preview(Guid id, [FromBody] MselImageRequest request, CancellationToken ct)
        {
            await AiPermission.RequireUseAiAsync(_authorizationService, ct);
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            return Ok(await _mselImageService.PreviewAsync(id, request?.Prompt, hasSystemPermission, ct));
        }

        /// <summary>
        /// Removes the image of a Msel
        /// </summary>
        /// <remarks>
        /// Removes the Msel's image, so its card falls back to the generated pattern, and returns the updated Msel.
        /// </remarks>
        /// <param name="id">The id of the Msel</param>
        /// <param name="ct"></param>
        [HttpDelete("msels/{id}/image")]
        [ProducesResponseType(typeof(Msel), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "deleteMselImage")]
        public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var msel = await _mselImageService.DeleteAsync(id, hasSystemPermission, ct);
            return Ok(msel);
        }
    }
}
