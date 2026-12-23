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
    public class CardController : BaseController
    {
        private readonly ICardService _cardService;
        private readonly IBlueprintAuthorizationService _authorizationService;

        public CardController(ICardService cardService, IBlueprintAuthorizationService authorizationService)
        {
            _cardService = cardService;
            _authorizationService = authorizationService;
        }

        /// <summary>
        /// Gets Card Templates
        /// </summary>
        /// <remarks>
        /// Returns a list of Card Templates
        /// </remarks>
        /// <param name="ct"></param>
        /// <returns></returns>
        [HttpGet("cards/templates")]
        [ProducesResponseType(typeof(IEnumerable<Card>), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getCardTemplates")]
        public async Task<IActionResult> GetCardTemplates(CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewGalleryCards, SystemPermission.ManageGalleryCards, SystemPermission.ViewMsels, SystemPermission.CreateMsels], ct);
            var list = await _cardService.GetTemplatesAsync(hasSystemPermission, ct);
            return Ok(list);
        }

        /// <summary>
        /// Gets Cards by msel
        /// </summary>
        /// <remarks>
        /// Returns a list of Cards for the msel.
        /// </remarks>
        /// <param name="mselId"></param>
        /// <param name="ct"></param>
        /// <returns></returns>
        [HttpGet("msels/{mselId}/cards")]
        [ProducesResponseType(typeof(IEnumerable<Card>), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getCardsByMsel")]
        public async Task<IActionResult> GetByMsel(Guid mselId, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewMsels], ct);
            var list = await _cardService.GetByMselAsync(mselId, hasSystemPermission, ct);
            return Ok(list);
        }

        /// <summary>
        /// Gets a specific Card by id
        /// </summary>
        /// <remarks>
        /// Returns the Card with the id specified
        /// </remarks>
        /// <param name="id">The id of the Card</param>
        /// <param name="ct"></param>
        /// <returns></returns>
        [HttpGet("cards/{id}")]
        [ProducesResponseType(typeof(Card), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getCard")]
        public async Task<IActionResult> Get(Guid id, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewMsels], ct);
            var hasCreateMselsPermission = await _authorizationService.AuthorizeAsync([SystemPermission.CreateMsels], ct);
            var card = await _cardService.GetAsync(id, hasSystemPermission, hasCreateMselsPermission, ct);

            if (card == null)
                throw new EntityNotFoundException<Card>();

            return Ok(card);
        }

        /// <summary>
        /// Creates a new Card
        /// </summary>
        /// <remarks>
        /// Creates a new Card with the attributes specified
        /// <para />
        /// Requires the EditMsels permission, or being the MSEL's Owner or an Editor; for a template, the ManageGalleryCards permission
        /// </remarks>
        /// <param name="card">The data used to create the Card</param>
        /// <param name="ct"></param>
        [HttpPost("cards")]
        [ProducesResponseType(typeof(Card), (int)HttpStatusCode.Created)]
        [SwaggerOperation(OperationId = "createCard")]
        public async Task<IActionResult> Create([FromBody] CardCreate card, CancellationToken ct)
        {
            var hasMselPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var hasGalleryCardPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ManageGalleryCards], ct);
            var createdCard = await _cardService.CreateAsync(card, hasMselPermission, hasGalleryCardPermission, ct);
            return CreatedAtAction(nameof(this.Get), new { id = createdCard.Id }, createdCard);
        }

        /// <summary>
        /// Updates a  Card
        /// </summary>
        /// <remarks>
        /// Updates a Card with the attributes specified.
        /// The Card stays where it is: its MSEL and template flag cannot be changed
        /// <para />
        /// Requires the EditMsels permission, or being the MSEL's Owner or an Editor; for a template, the ManageGalleryCards permission
        /// </remarks>
        /// <param name="id">The Id of the Card to update</param>
        /// <param name="card">The updated Card values</param>
        /// <param name="ct"></param>
        [HttpPut("cards/{id}")]
        [ProducesResponseType(typeof(Card), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "updateCard")]
        public async Task<IActionResult> Update([FromRoute] Guid id, [FromBody] CardEdit card, CancellationToken ct)
        {
            var hasMselPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var hasGalleryCardPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ManageGalleryCards], ct);
            var updatedCard = await _cardService.UpdateAsync(id, card, hasMselPermission, hasGalleryCardPermission, ct);
            return Ok(updatedCard);
        }

        /// <summary>
        /// Deletes a  Card
        /// </summary>
        /// <remarks>
        /// Deletes a  Card with the specified id
        /// <para />
        /// Requires the EditMsels permission, or being the MSEL's Owner or an Editor; for a template, the ManageGalleryCards permission
        /// </remarks>
        /// <param name="id">The id of the Card to delete</param>
        /// <param name="ct"></param>
        [HttpDelete("cards/{id}")]
        [ProducesResponseType((int)HttpStatusCode.NoContent)]
        [SwaggerOperation(OperationId = "deleteCard")]
        public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
        {
            var hasMselPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var hasGalleryCardPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ManageGalleryCards], ct);
            await _cardService.DeleteAsync(id, hasMselPermission, hasGalleryCardPermission, ct);
            return NoContent();
        }

        /// <summary> Upload a json file containing a list of Card templates </summary>
        /// <param name="form"> The file to upload and its settings </param>
        /// <param name="ct"></param>
        [HttpPost("cards/json")]
        [ProducesResponseType(typeof(IEnumerable<Card>), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "uploadJsonCards")]
        public async Task<IActionResult> UploadJsonAsync([FromForm] FileForm form, CancellationToken ct)
        {
            if (!await _authorizationService.AuthorizeAsync([SystemPermission.ManageGalleryCards], ct))
                throw new ForbiddenException();
            var result = await _cardService.UploadJsonAsync(form, ct);
            return Ok(result);
        }

        /// <summary> Download the selected Card templates as a json file </summary>
        /// <param name="ids"> The ids of the Cards to download </param>
        /// <param name="ct"></param>
        [HttpPost("cards/json/download")]
        [ProducesResponseType(typeof(FileResult), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "downloadJsonCards")]
        [RequestBodyName("ids")]
        public async Task<IActionResult> DownloadJsonAsync([FromBody, Required] List<Guid> ids, CancellationToken ct)
        {
            if (!await _authorizationService.AuthorizeAsync([SystemPermission.ManageGalleryCards], ct))
                throw new ForbiddenException();
            (var stream, var fileName) = await _cardService.DownloadJsonAsync(ids, ct);

            return File(stream, "application/octet-stream", fileName);
        }

    }
}
