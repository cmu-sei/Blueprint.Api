// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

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
    public class MselPlayerViewController : BaseController
    {
        private readonly IPlayerViewTemplateService _playerViewTemplateService;
        private readonly IMselService _mselService;
        private readonly IBlueprintAuthorizationService _authorizationService;

        public MselPlayerViewController(IPlayerViewTemplateService playerViewTemplateService, IMselService mselService, IBlueprintAuthorizationService authorizationService)
        {
            _playerViewTemplateService = playerViewTemplateService;
            _mselService = mselService;
            _authorizationService = authorizationService;
        }

        /// <summary>
        /// Gets what a Msel's Player view template holds
        /// </summary>
        /// <remarks>
        /// Returns the teams, applications and files of the view template the Msel links, which its push clones, read
        /// from Player as the caller. A Msel that links none answers 204. Open to whoever can read the Msel's own
        /// Player applications.
        /// </remarks>
        /// <param name="id">The id of the Msel</param>
        /// <param name="ct"></param>
        [HttpGet("msels/{id}/player/template")]
        [ProducesResponseType(typeof(PlayerViewTemplateContents), (int)HttpStatusCode.OK)]
        [ProducesResponseType((int)HttpStatusCode.NoContent)]
        [SwaggerOperation(OperationId = "getMselPlayerViewTemplate")]
        public async Task<IActionResult> GetTemplate(Guid id, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewMsels], ct);
            var contents = await _playerViewTemplateService.GetContentsAsync(id, hasSystemPermission, ct);
            return contents == null ? NoContent() : Ok(contents);
        }

        /// <summary>
        /// Stores a Msel's Player view template in the Msel
        /// </summary>
        /// <remarks>
        /// Reads a view template from Player, as the caller, the one given or else the one the Msel links, and replaces
        /// the Msel's Player applications and files with its own. Its teams become the Msel teams of the same names, which are added where the Msel
        /// has none, with their Player roles and members; the Msel keeps its other teams. The template is then
        /// unlinked, so the Msel deploys what it stored. Open to EditMsels, the Msel's owner and its editors. Not while
        /// the Msel is pushed.
        /// </remarks>
        /// <param name="id">The id of the Msel</param>
        /// <param name="templateId">The view template to store, in place of the one the Msel links</param>
        /// <param name="ct"></param>
        [HttpPost("msels/{id}/player/store")]
        [ProducesResponseType(typeof(Msel), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "storeMselPlayerViewTemplate")]
        public async Task<IActionResult> Store(Guid id, [FromQuery] Guid? templateId, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            await _playerViewTemplateService.StoreAsync(id, templateId, hasSystemPermission, ct);
            return Ok(await _mselService.GetAsync(id, true, ct));
        }

        /// <summary>
        /// Deletes the Player view a Msel stores
        /// </summary>
        /// <remarks>
        /// Deletes what the Msel stores of its Player view, as when it is set to link a view template instead: by
        /// default its Player applications, with their team instances, and its Player files, while its teams, their
        /// Player roles and members stay. Each can be kept or deleted. Deleting the teams also deletes everything the
        /// Msel gives them, such as their cards, CITE actions and duties, and invitations. Open to EditMsels, the Msel's
        /// owner and its editors; only EditMsels and the owner may delete the teams. Not while the Msel is pushed.
        /// </remarks>
        /// <param name="id">The id of the Msel</param>
        /// <param name="applications">Whether to delete the Msel's Player applications</param>
        /// <param name="files">Whether to delete the Msel's Player files</param>
        /// <param name="teams">Whether to delete the Msel's teams, with their Player roles and members</param>
        /// <param name="ct"></param>
        [HttpDelete("msels/{id}/player/store")]
        [ProducesResponseType(typeof(Msel), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "deleteMselPlayerViewStore")]
        public async Task<IActionResult> DeleteStore(Guid id, CancellationToken ct, [FromQuery] bool applications = true, [FromQuery] bool files = true, [FromQuery] bool teams = false)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            await _playerViewTemplateService.DeleteStoredAsync(id, applications, files, teams, hasSystemPermission, ct);
            return Ok(await _mselService.GetAsync(id, true, ct));
        }
    }
}
