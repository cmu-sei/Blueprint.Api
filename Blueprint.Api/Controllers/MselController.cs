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
using Blueprint.Api.Infrastructure.Extensions;
using Blueprint.Api.Infrastructure.Exceptions;
using Blueprint.Api.Infrastructure.Authorization;
using Blueprint.Api.Infrastructure.QueryParameters;
using Blueprint.Api.Services;
using Blueprint.Api.ViewModels;
using Swashbuckle.AspNetCore.Annotations;

namespace Blueprint.Api.Controllers
{
    public class MselController : BaseController
    {
        private readonly IMselService _mselService;
        private readonly IMselDraftService _mselDraftService;
        private readonly IDataValueDraftService _dataValueDraftService;
        private readonly IMselAssistantService _mselAssistantService;
        private readonly IPageDraftService _pageDraftService;
        private readonly IMoveDraftService _moveDraftService;
        private readonly IAudioDraftService _audioDraftService;
        private readonly IArticleDraftService _articleDraftService;
        private readonly IProfileDraftService _profileDraftService;
        private readonly IIntegrationNameService _integrationNameService;
        private readonly IBlueprintAuthorizationService _authorizationService;

        public MselController(
            IMselService mselService,
            IMselDraftService mselDraftService,
            IDataValueDraftService dataValueDraftService,
            IMselAssistantService mselAssistantService,
            IPageDraftService pageDraftService,
            IMoveDraftService moveDraftService,
            IAudioDraftService audioDraftService,
            IArticleDraftService articleDraftService,
            IProfileDraftService profileDraftService,
            ICiteService citeService,
            IPlayerService playerService,
            IIntegrationNameService integrationNameService,
            IBlueprintAuthorizationService authorizationService)
        {
            _mselService = mselService;
            _mselDraftService = mselDraftService;
            _dataValueDraftService = dataValueDraftService;
            _mselAssistantService = mselAssistantService;
            _pageDraftService = pageDraftService;
            _moveDraftService = moveDraftService;
            _audioDraftService = audioDraftService;
            _articleDraftService = articleDraftService;
            _profileDraftService = profileDraftService;
            _integrationNameService = integrationNameService;
            _authorizationService = authorizationService;
        }

        /// <summary>
        /// Gets Msels
        /// </summary>
        /// <remarks>
        /// Returns a list of Msels.
        /// </remarks>
        /// <param name="queryParameters">Result filtering criteria</param>
        /// <param name="ct"></param>
        /// <returns></returns>
        [HttpGet("msels")]
        [ProducesResponseType(typeof(IEnumerable<Msel>), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getMsels")]
        public async Task<IActionResult> Get([FromQuery] MselGet queryParameters, CancellationToken ct)
        {
            if (!await _authorizationService.AuthorizeAsync([SystemPermission.ViewMsels], ct))
                throw new ForbiddenException();

            var list = await _mselService.GetAsync(queryParameters, ct);
            return Ok(list);
        }

        /// <summary>
        /// Gets Msels for the current user
        /// </summary>
        /// <remarks>
        /// Returns a list of the current user's active Msels.
        /// </remarks>
        /// <param name="ct"></param>
        /// <returns></returns>
        [HttpGet("my-msels")]
        [ProducesResponseType(typeof(IEnumerable<Msel>), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getMyMsels")]
        public async Task<IActionResult> GetMine(CancellationToken ct)
        {
            var hasViewMselsPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewMsels], ct);
            var hasCreateMselsPermission = await _authorizationService.AuthorizeAsync([SystemPermission.CreateMsels], ct);
            var list = await _mselService.GetMineAsync(hasViewMselsPermission, hasCreateMselsPermission, ct);
            return Ok(list);
        }

        /// <summary>
        /// Gets Msels the current user can join
        /// </summary>
        /// <remarks>
        /// Returns a list of the current user's Msels to join.
        /// </remarks>
        /// <param name="ct"></param>
        /// <returns></returns>
        [HttpGet("my-join-msels")]
        [ProducesResponseType(typeof(IEnumerable<Msel>), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getMyJoinMsels")]
        public async Task<IActionResult> GetMyJoinMsels(CancellationToken ct)
        {
            var list = await _mselService.GetMyJoinInvitationMselsAsync(ct);
            return Ok(list);
        }

        /// <summary>
        /// Gets Msels the current user can launch
        /// </summary>
        /// <remarks>
        /// Returns a list of the current user's Msels to launch.
        /// </remarks>
        /// <param name="ct"></param>
        /// <returns></returns>
        [HttpGet("my-launch-msels")]
        [ProducesResponseType(typeof(IEnumerable<Msel>), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getMyLaunchMsels")]
        public async Task<IActionResult> GetMyLaunchMsels(CancellationToken ct)
        {
            var list = await _mselService.GetMyLaunchInvitationMselsAsync(ct);
            return Ok(list);
        }

        /// <summary>
        /// Gets Msels for requested user
        /// </summary>
        /// <remarks>
        /// Returns a list of the requested user's active Msels.
        /// </remarks>
        /// <param name="userId"></param>
        /// <param name="ct"></param>
        /// <returns></returns>
        [HttpGet("users/{userId}/msels")]
        [ProducesResponseType(typeof(IEnumerable<Msel>), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getUserMsels")]
        public async Task<IActionResult> GetUserMsels(Guid userId, CancellationToken ct)
        {
            var hasManageUsersPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ManageUsers], ct);
            var hasViewMselsPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewMsels], ct);
            var hasCreateMselsPermission = await _authorizationService.AuthorizeAsync([SystemPermission.CreateMsels], ct);
            var list = await _mselService.GetUserMselsAsync(userId, hasManageUsersPermission, hasViewMselsPermission, hasCreateMselsPermission, ct);
            return Ok(list);
        }

        /// <summary>
        /// Gets a specific Msel by id
        /// </summary>
        /// <remarks>
        /// Returns the Msel with the id specified
        /// </remarks>
        /// <param name="id">The id of the Msel</param>
        /// <param name="ct"></param>
        /// <returns></returns>
        [HttpGet("msels/{id}")]
        [ProducesResponseType(typeof(Msel), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getMsel")]
        public async Task<IActionResult> Get(Guid id, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewMsels], ct);
            var msel = await _mselService.GetAsync(id, hasSystemPermission, ct);
            return Ok(msel);
        }

        /// <summary>
        /// Creates a new Msel
        /// </summary>
        /// <remarks>
        /// Creates a new Msel with the attributes specified
        /// <para />
        /// Accessible only to a ContentDeveloper or an Administrator
        /// </remarks>
        /// <param name="msel">The data used to create the Msel</param>
        /// <param name="ct"></param>
        [HttpPost("msels")]
        [ProducesResponseType(typeof(Msel), (int)HttpStatusCode.Created)]
        [SwaggerOperation(OperationId = "createMsel")]
        public async Task<IActionResult> Create([FromBody] MselCreate msel, CancellationToken ct)
        {
            if (!await _authorizationService.AuthorizeAsync([SystemPermission.CreateMsels], ct))
                throw new ForbiddenException();

            var createdMsel = await _mselService.CreateAsync(msel, ct);
            return CreatedAtAction(nameof(this.Get), new { id = createdMsel.Id }, createdMsel);
        }

        /// <summary>
        /// Creates a new MSEL by copying an existing MSEL
        /// </summary>
        /// <remarks>
        /// Creates a new MSEL from the specified existing MSEL
        /// <para />
        /// Accessible only to a ContentDeveloper or an Administrator
        /// </remarks>
        /// <param name="id">The ID of the MSEL to be copied</param>
        /// <param name="ct"></param>
        [HttpPost("msels/{id}/copy")]
        [ProducesResponseType(typeof(Msel), (int)HttpStatusCode.Created)]
        [SwaggerOperation(OperationId = "copyMsel")]
        public async Task<IActionResult> Copy(Guid id, CancellationToken ct)
        {
            if (!await _authorizationService.AuthorizeAsync([SystemPermission.CreateMsels], ct))
                throw new ForbiddenException();

            var hasViewMselsPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewMsels], ct);
            var hasEditMselsPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var createdMsel = await _mselService.CopyAsync(id, hasViewMselsPermission, hasEditMselsPermission, ct);
            return CreatedAtAction(nameof(this.Get), new { id = createdMsel.Id }, createdMsel);
        }

        /// <summary>
        /// Updates a Msel
        /// </summary>
        /// <remarks>
        /// Updates a Msel with the attributes specified.
        /// The integration IDs and the Pushing, Pulling and Deployed statuses are set only by the integration pipeline.
        /// <para />
        /// Accessible only to a ContentDeveloper or an Administrator
        /// </remarks>
        /// <param name="id">The Id of the Msel to update</param>
        /// <param name="msel">The updated Msel values</param>
        /// <param name="ct"></param>
        [HttpPut("msels/{id}")]
        [ProducesResponseType(typeof(Msel), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "updateMsel")]
        public async Task<IActionResult> Update([FromRoute] Guid id, [FromBody] MselEdit msel, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var updatedMsel = await _mselService.UpdateAsync(id, msel, hasSystemPermission, ct);
            return Ok(updatedMsel);
        }

        /// <summary>
        /// Adds a User Role to a Msel
        /// </summary>
        /// <remarks>
        /// Adds the User Role specified to the MSEL specified
        /// <para />
        /// Accessible only to a ContentDeveloper or a MSEL owner
        /// </remarks>
        /// <param name="userId">The ID of the User</param>
        /// <param name="mselId">The ID of the Msel to update</param>
        /// <param name="mselRole">The MSEL Role to add</param>
        /// <param name="ct"></param>
        [HttpPut("msels/{mselId}/user/{userId}/role/{mselRole}/add")]
        [ProducesResponseType(typeof(Msel), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "AddUserMselRole")]
        public async Task<IActionResult> AddUserMselRole([FromRoute] Guid userId, [FromRoute] Guid mselId, [FromRoute] MselRole mselRole, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var msel = await _mselService.AddUserMselRoleAsync(mselId, userId, mselRole, hasSystemPermission, ct);
            return Ok(msel);
        }

        /// <summary>
        /// Removes a User Role from a Msel
        /// </summary>
        /// <remarks>
        /// Removes the User Role specified from the MSEL specified
        /// <para />
        /// Accessible only to a ContentDeveloper or a MSEL owner
        /// </remarks>
        /// <param name="userId">The ID of the User</param>
        /// <param name="mselId">The ID of the Msel to update</param>
        /// <param name="mselRole">The MSEL Role to add</param>
        /// <param name="ct"></param>
        [HttpPut("msels/{mselId}/user/{userId}/role/{mselRole}/remove")]
        [ProducesResponseType(typeof(Msel), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "RemoveUserMselRole")]
        public async Task<IActionResult> RemoveUserMselRole([FromRoute] Guid userId, [FromRoute] Guid mselId, [FromRoute] MselRole mselRole, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var msel = await _mselService.RemoveUserMselRoleAsync(mselId, userId, mselRole, hasSystemPermission, ct);
            return Ok(msel);
        }

        /// <summary>
        /// Deletes a Msel
        /// </summary>
        /// <remarks>
        /// Deletes a Msel with the specified id
        /// <para />
        /// Accessible only to a ContentDeveloper or an Administrator
        /// </remarks>
        /// <param name="id">The id of the Msel to delete</param>
        /// <param name="ct"></param>
        [HttpDelete("msels/{id}")]
        [ProducesResponseType((int)HttpStatusCode.NoContent)]
        [SwaggerOperation(OperationId = "deleteMsel")]
        public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            await _mselService.DeleteAsync(id, hasSystemPermission, ct);
            return NoContent();
        }

        /// <summary> Upload file </summary>
        /// <remarks> File objects will be returned in the same order as their respective files within the form. </remarks>
        /// <param name="form"> The files to upload and their settings </param>
        /// <param name="ct"></param>
        [HttpPost("msels/xlsx")]
        [ProducesResponseType((int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "uploadXlsx")]
        public async Task<IActionResult> UploadXlsxAsync([FromForm] FileForm form, CancellationToken ct)
        {
            if (!await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct))
                throw new ForbiddenException();

            var result = await _mselService.UploadXlsxAsync(form, ct);
            return Ok(result);
        }

        /// <summary> Replace a msel by id with data in xlsx file </summary>
        /// <param name="form"> The file to upload</param>
        /// <param name="id"> The id of the msel </param>
        /// <param name="ct"></param>
        [HttpPut("msels/{id}/xlsx")]
        [ProducesResponseType(typeof(Guid), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "replaceWithXlsxFile")]
        public async Task<IActionResult> ReplaceAsync([FromForm] MselFileForm form, Guid id, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var result = await _mselService.ReplaceAsync(form, id, hasSystemPermission, ct);
            return Ok(result);
        }

        /// <summary> Download a msel by id as xlsx file </summary>
        /// <param name="id"> The id of the msel </param>
        /// <param name="ct"></param>
        [HttpGet("msels/{id}/xlsx")]
        [ProducesResponseType(typeof(FileResult), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "downloadXlsx")]
        public async Task<IActionResult> DownloadXlsxAsync(Guid id, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewMsels], ct);
            var hasCreateMselsPermission = await _authorizationService.AuthorizeAsync([SystemPermission.CreateMsels], ct);
            (var stream, var fileName) = await _mselService.DownloadXlsxAsync(id, hasSystemPermission, hasCreateMselsPermission, ct);

            // If this is wrapped in an Ok, it throws an exception
            return File(stream, "application/octet-stream", fileName);
        }

        /// <summary> Upload a json MSEL file </summary>
        /// <param name="form"> The files to upload and their settings </param>
        /// <param name="ct"></param>
        [HttpPost("msels/json")]
        [RequestSizeLimit(CasterExportService.MaxMselFileBytes)]
        [RequestFormLimits(MultipartBodyLengthLimit = CasterExportService.MaxMselFileBytes)]
        [ProducesResponseType(typeof(Msel), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "uploadJsonMsel")]
        public async Task<IActionResult> UploadJsonAsync([FromForm] FileForm form, CancellationToken ct)
        {
            if (!await _authorizationService.AuthorizeAsync([SystemPermission.CreateMsels], ct))
                throw new ForbiddenException();

            var result = await _mselService.UploadJsonAsync(form, ct);
            return Ok(result);
        }

        /// <summary> Import a json MSEL file and report what was imported, changed and skipped </summary>
        /// <param name="form"> The files to upload and their settings </param>
        /// <param name="ct"></param>
        [HttpPost("msels/json/import")]
        [RequestSizeLimit(CasterExportService.MaxMselFileBytes)]
        [RequestFormLimits(MultipartBodyLengthLimit = CasterExportService.MaxMselFileBytes)]
        [ProducesResponseType(typeof(MselImportResult), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "importJsonMsel")]
        public async Task<IActionResult> ImportJsonAsync([FromForm] FileForm form, CancellationToken ct)
        {
            if (!await _authorizationService.AuthorizeAsync([SystemPermission.CreateMsels], ct))
                throw new ForbiddenException();

            var result = await _mselService.ImportJsonAsync(form, ct);
            return Ok(result);
        }

        /// <summary> Draft a MSEL with AI from a template and a description </summary>
        /// <remarks>
        /// Nothing is saved. The planner reviews and edits the draft, then creates the MSEL with importMselDraft.
        /// </remarks>
        /// <param name="request"> The template and the planner's description of the exercise </param>
        /// <param name="ct"></param>
        [HttpPost("msels/ai-draft")]
        [ProducesResponseType(typeof(MselDraftResult), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "draftMsel")]
        public async Task<IActionResult> DraftAsync([FromBody] MselDraftRequest request, CancellationToken ct)
        {
            await AiPermission.RequireUseAiAsync(_authorizationService, ct);
            if (!await _authorizationService.AuthorizeAsync([SystemPermission.CreateMsels], ct))
                throw new ForbiddenException();

            var result = await _mselDraftService.DraftAsync(request, ct);
            return Ok(result);
        }

        /// <summary> Write one of a draft's Gallery articles as a document of its source type </summary>
        /// <remarks>
        /// Nothing is saved. The article comes back as HTML Gallery shows as written, for the planner to review before
        /// creating the MSEL. Each graphic is an SVG data URI image.
        /// </remarks>
        /// <param name="request"> The template, the reviewed draft, and which inject is the article </param>
        /// <param name="ct"></param>
        [HttpPost("msels/ai-draft/article")]
        [ProducesResponseType(typeof(ArticleDraftResult), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "draftMselArticle")]
        public async Task<IActionResult> DraftArticleAsync([FromBody] ArticleDraftRequest request, CancellationToken ct)
        {
            await AiPermission.RequireUseAiAsync(_authorizationService, ct);
            if (!await _authorizationService.AuthorizeAsync([SystemPermission.CreateMsels], ct))
                throw new ForbiddenException();

            var result = await _articleDraftService.DraftAsync(request, ct);
            return Ok(result);
        }

        /// <summary> Write a team's or organization's profile with AI </summary>
        /// <remarks>
        /// Nothing is saved. For a MSEL's team or organization, the same roles that may edit it may have it written; for
        /// a draft that is not a MSEL yet, the planner needs CreateMsels. The logo comes back as an SVG data URI image.
        /// </remarks>
        /// <param name="request"> The team or organization, and the MSEL or draft it belongs to </param>
        /// <param name="ct"></param>
        [HttpPost("msels/ai-draft/profile")]
        [ProducesResponseType(typeof(ProfileDraftResult), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "draftProfile")]
        public async Task<IActionResult> DraftProfileAsync([FromBody] ProfileDraftRequest request, CancellationToken ct)
        {
            await AiPermission.RequireUseAiAsync(_authorizationService, ct);
            var permissions = new ProfileDraftPermissions(
                EditMsels: await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct),
                CreateMsels: await _authorizationService.AuthorizeAsync([SystemPermission.CreateMsels], ct));
            var result = await _profileDraftService.DraftAsync(request, permissions, ct);
            return Ok(result);
        }

        /// <summary> Create a MSEL from a reviewed draft and report what was imported, changed and skipped </summary>
        /// <param name="draftImport"> The template and the reviewed draft </param>
        /// <param name="ct"></param>
        [HttpPost("msels/ai-draft/import")]
        [ProducesResponseType(typeof(MselImportResult), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "importMselDraft")]
        public async Task<IActionResult> ImportDraftAsync([FromBody] MselDraftImport draftImport, CancellationToken ct)
        {
            await AiPermission.RequireUseAiAsync(_authorizationService, ct);
            if (!await _authorizationService.AuthorizeAsync([SystemPermission.CreateMsels], ct))
                throw new ForbiddenException();

            var result = await _mselService.ImportDraftAsync(draftImport, ct);
            return Ok(result);
        }

        /// <summary> Write one text field of an inject with AI </summary>
        /// <remarks>
        /// Nothing is saved. The model sees the MSEL's scenario, moves and other injects, and the inject's
        /// current values from the request, and the planner decides whether to use what it writes.
        /// </remarks>
        /// <param name="mselId"> The id of the MSEL the inject belongs to </param>
        /// <param name="request"> The field, the inject's current values, and what to do </param>
        /// <param name="ct"></param>
        [HttpPost("msels/{mselId}/ai-draft/value")]
        [ProducesResponseType(typeof(DataValueDraftResult), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "draftDataValue")]
        public async Task<IActionResult> DraftDataValueAsync([FromRoute] Guid mselId, [FromBody] DataValueDraftRequest request, CancellationToken ct)
        {
            await AiPermission.RequireUseAiAsync(_authorizationService, ct);
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            var result = await _dataValueDraftService.DraftAsync(mselId, request, hasSystemPermission, ct);
            return Ok(result);
        }

        /// <summary> Write a MSEL page with AI </summary>
        /// <remarks>
        /// Nothing is saved. The model sees the MSEL's scenario, moves, teams, organizations and other pages, and the page as the
        /// editor holds it, and the planner decides whether to use what it writes.
        /// </remarks>
        /// <param name="mselId"> The id of the MSEL the page belongs to </param>
        /// <param name="request"> The page's name and current content, and what to do </param>
        /// <param name="ct"></param>
        [HttpPost("msels/{mselId}/ai-draft/page")]
        [ProducesResponseType(typeof(PageDraftResult), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "draftMselPage")]
        public async Task<IActionResult> DraftPageAsync([FromRoute] Guid mselId, [FromBody] PageDraftRequest request, CancellationToken ct)
        {
            await AiPermission.RequireUseAiAsync(_authorizationService, ct);
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            return Ok(await _pageDraftService.DraftAsync(mselId, request, hasSystemPermission, ct));
        }

        /// <summary> Write a move's situation briefing with AI </summary>
        /// <remarks>
        /// Nothing is saved. The model sees the MSEL's scenario, its moves, the injects before the move and those of the move, and
        /// the move as the edit dialog holds it, and the planner decides whether to use what it writes.
        /// </remarks>
        /// <param name="mselId"> The id of the MSEL the move belongs to </param>
        /// <param name="request"> The move's number, title, scenario time and current briefing, and what to do </param>
        /// <param name="ct"></param>
        [HttpPost("msels/{mselId}/ai-draft/move")]
        [ProducesResponseType(typeof(MoveDraftResult), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "draftMoveSituation")]
        public async Task<IActionResult> DraftMoveAsync([FromRoute] Guid mselId, [FromBody] MoveDraftRequest request, CancellationToken ct)
        {
            await AiPermission.RequireUseAiAsync(_authorizationService, ct);
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            return Ok(await _moveDraftService.DraftAsync(mselId, request, hasSystemPermission, ct));
        }

        /// <summary> Which audio and video this server can make for a MSEL's injects </summary>
        /// <remarks>
        /// Available when a speech provider is configured (Ai:Speech); Scripts when a text model is too, for voicemails, calls,
        /// broadcasts and reels; Photos when an image model can make a reel's picture.
        /// </remarks>
        /// <param name="mselId"> The id of the MSEL </param>
        /// <param name="ct"></param>
        [HttpGet("msels/{mselId}/ai-draft/audio/available")]
        [ProducesResponseType(typeof(AudioDraftAvailability), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getAudioDraftAvailability")]
        public async Task<IActionResult> GetAudioDraftAvailabilityAsync([FromRoute] Guid mselId, CancellationToken ct)
        {
            await AiPermission.RequireUseAiAsync(_authorizationService, ct);
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            return Ok(await _audioDraftService.GetAvailabilityAsync(mselId, hasSystemPermission, ct));
        }

        /// <summary> Voice an inject: its article read aloud, or a voicemail, call, broadcast or news reel written with AI </summary>
        /// <remarks>
        /// Nothing is saved. Listen reads the field's article as written, in its outlet's voice, with no text model. The other kinds
        /// have the model write a short script from the inject first. Each line comes back as an MP3 data URI with when its
        /// sentences and words start, for the planner's browser to join into audio or video. 400 when no speech provider is configured.
        /// </remarks>
        /// <param name="mselId"> The id of the MSEL the inject belongs to </param>
        /// <param name="request"> The field, the inject's current values, and the kind of clip </param>
        /// <param name="ct"></param>
        [HttpPost("msels/{mselId}/ai-draft/audio")]
        [ProducesResponseType(typeof(AudioDraftResult), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "draftAudio")]
        public async Task<IActionResult> DraftAudioAsync([FromRoute] Guid mselId, [FromBody] AudioDraftRequest request, CancellationToken ct)
        {
            await AiPermission.RequireUseAiAsync(_authorizationService, ct);
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct);
            return Ok(await _audioDraftService.DraftAsync(mselId, request, hasSystemPermission, ct));
        }

        /// <summary> Ask AI for changes to a MSEL </summary>
        /// <remarks>
        /// Nothing is saved. The model sees the MSEL's teams, organizations, Gallery cards, competencies, moves, columns and
        /// injects, and proposes changes the planner may make for them to review, or asks one question.
        /// </remarks>
        /// <param name="mselId"> The id of the MSEL to change </param>
        /// <param name="request"> What to change, and the conversation so far </param>
        /// <param name="ct"></param>
        [HttpPost("msels/{mselId}/ai-assist")]
        [ProducesResponseType(typeof(MselAssistResult), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "askMselAssistant")]
        public async Task<IActionResult> AskAssistantAsync([FromRoute] Guid mselId, [FromBody] MselAssistRequest request, CancellationToken ct)
        {
            await AiPermission.RequireUseAiAsync(_authorizationService, ct);
            var result = await _mselAssistantService.AskAsync(mselId, request, await AssistPermissionsAsync(ct), ct);
            return Ok(result);
        }

        /// <summary> Apply the AI changes the planner kept </summary>
        /// <remarks>
        /// Each change is checked again against the MSEL as it is now and made through the same rules as the matching
        /// team, organization, card, competency, move, scenario event or data field endpoint. Returns whether each one was applied.
        /// </remarks>
        /// <param name="mselId"> The id of the MSEL to change </param>
        /// <param name="apply"> The changes to make </param>
        /// <param name="ct"></param>
        [HttpPost("msels/{mselId}/ai-assist/apply")]
        [ProducesResponseType(typeof(MselAssistApplyResult), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "applyMselAssistantChanges")]
        public async Task<IActionResult> ApplyAssistantAsync([FromRoute] Guid mselId, [FromBody] MselAssistApply apply, CancellationToken ct)
        {
            await AiPermission.RequireUseAiAsync(_authorizationService, ct);
            var result = await _mselAssistantService.ApplyAsync(mselId, apply, await AssistPermissionsAsync(ct), ct);
            return Ok(result);
        }

        // the permissions the team, organization, card, competency, move and scenario event endpoints check
        private async Task<MselAssistPermissions> AssistPermissionsAsync(CancellationToken ct) => new(
            EditMsels: await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct),
            ManageMsels: await _authorizationService.AuthorizeAsync([SystemPermission.ManageMsels], ct),
            ManageOrganizations: await _authorizationService.AuthorizeAsync([SystemPermission.ManageOrganizations], ct),
            ManageGalleryCards: await _authorizationService.AuthorizeAsync([SystemPermission.ManageGalleryCards], ct));

        /// <summary> Download a msel by id as json file </summary>
        /// <param name="id"> The id of the msel </param>
        /// <param name="ct"></param>
        [HttpGet("msels/{id}/json")]
        [ProducesResponseType(typeof(FileResult), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "downloadJsonMsel")]
        public async Task<IActionResult> DownloadJsonAsync(Guid id, CancellationToken ct)
        {
            if (!await _authorizationService.AuthorizeAsync([SystemPermission.EditMsels], ct))
                throw new ForbiddenException();

            (var stream, var fileName) = await _mselService.DownloadJsonAsync(id, ct);

            // If this is wrapped in an Ok, it throws an exception
            return File(stream, "application/octet-stream", fileName);
        }

        //
        // Integration Section
        //

        /// <summary>
        /// Gets the names of the things a MSEL is integrated with
        /// </summary>
        /// <remarks>
        /// Returns the display name of each of the MSEL's associations, read from the application that
        /// owns it. The browser cannot read these itself — the other applications' APIs do not allow
        /// the Blueprint UI's origin — so Blueprint reads them on the caller's behalf, forwarding the
        /// caller's own token. A name is empty when there is no such association, or when the
        /// application that owns it could not be reached.
        /// </remarks>
        /// <param name="id">The id of the Msel</param>
        /// <param name="ct"></param>
        /// <returns></returns>
        [HttpGet("msels/{id}/integrations/names")]
        [ProducesResponseType(typeof(MselIntegrationNames), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "getMselIntegrationNames")]
        public async Task<IActionResult> GetIntegrationNames(Guid id, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ViewMsels], ct);
            var names = await _integrationNameService.GetAsync(id, hasSystemPermission, ct);
            return Ok(names);
        }

        /// <summary>
        /// Push Integrations
        /// </summary>
        /// <remarks>
        /// Pushes all MSEL Integrations to the associated applications
        /// <para />
        /// Accessible only to a ContentDeveloper or MSEL owner
        /// </remarks>
        /// <param name="id"></param>
        /// <param name="ct"></param>
        [HttpPost("msels/{id}/integrations")]
        [ProducesResponseType(typeof(ViewModels.Msel), (int)HttpStatusCode.Created)]
        [SwaggerOperation(OperationId = "pushIntegrations")]
        public async Task<IActionResult> PushIntegrations(Guid id, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ManageMsels], ct);
            var msel = await _mselService.PushIntegrationsAsync(id, hasSystemPermission, ct);
            return Ok(msel);
        }

        /// <summary>
        /// Pull Integrations
        /// </summary>
        /// <remarks>
        /// Pulls all Integrations from the associated applications
        /// <para />
        /// Accessible only to a ContentDeveloper or Msel Owner
        /// </remarks>
        /// <param name="id">The id of the MSEL</param>
        /// <param name="ct"></param>
        [HttpDelete("msels/{id}/integrations")]
        [ProducesResponseType(typeof(ViewModels.Msel), (int)HttpStatusCode.NoContent)]
        [SwaggerOperation(OperationId = "pullIntegrations")]
        public async Task<IActionResult> PullIntegrations(Guid id, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ManageMsels], ct);
            var msel = await _mselService.PullIntegrationsAsync(id, MselItemStatus.Approved, hasSystemPermission, ct);
            return Ok(msel);
        }

        /// <summary>
        /// Retry the Caster step of a failed push
        /// </summary>
        /// <remarks>
        /// Redoes only the Caster step of a push that failed there: a new run in the push's workspace, or a
        /// new workspace if the push never made one. The other integrations stay as the push left them.
        /// <para />
        /// Accessible only to a ContentDeveloper or MSEL owner
        /// </remarks>
        /// <param name="id">The id of the MSEL</param>
        /// <param name="ct"></param>
        [HttpPost("msels/{id}/integrations/caster/retry")]
        [ProducesResponseType(typeof(ViewModels.Msel), (int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "retryCasterIntegration")]
        public async Task<IActionResult> RetryCasterIntegration(Guid id, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ManageMsels], ct);
            var msel = await _mselService.RetryCasterAsync(id, hasSystemPermission, ct);
            return Ok(msel);
        }

        /// <summary>
        /// Cancel pushing integrations and remove any partial integrations
        /// </summary>
        /// <remarks>
        /// Cancels an in-progress integration push and removes any partially created integrations
        /// <para />
        /// Accessible only to a ContentDeveloper or MSEL owner
        /// </remarks>
        /// <param name="id">The id of the MSEL</param>
        /// <param name="ct"></param>
        [HttpPost("msels/{id}/integrations/cancel")]
        [ProducesResponseType((int)HttpStatusCode.OK)]
        [SwaggerOperation(OperationId = "cancelIntegrations")]
        public async Task<IActionResult> CancelIntegrations(Guid id, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ManageMsels], ct);
            await _mselService.CancelIntegrationsAsync(id, hasSystemPermission, ct);
            return Ok();
        }

        /// <summary>
        /// End the MSEL deployment and archive it
        /// </summary>
        /// <remarks>
        /// Pulls all Integrations from the associated applications and changes MSEL staus to Archived
        /// <para />
        /// Accessible only to a ContentDeveloper or MSEL Owner
        /// </remarks>
        /// <param name="id">The id of the MSEL</param>
        /// <param name="ct"></param>
        [HttpDelete("msels/{id}/archive")]
        [ProducesResponseType(typeof(ViewModels.Msel), (int)HttpStatusCode.NoContent)]
        [SwaggerOperation(OperationId = "archive")]
        public async Task<IActionResult> Archive(Guid id, CancellationToken ct)
        {
            var hasSystemPermission = await _authorizationService.AuthorizeAsync([SystemPermission.ManageMsels], ct);
            var msel = await _mselService.ArchiveAsync(id, hasSystemPermission, ct);
            return Ok(msel);
        }

        /// <summary>
        /// Join a MSEL by invitation
        /// </summary>
        /// <remarks>
        /// Joins the user to the msel based on a valid invitation
        /// <para />
        /// </remarks>
        /// <param name="mselId"></param>
        /// <param name="teamId"></param>
        /// <param name="ct"></param>
        [HttpPost("msels/{mselId}/join")]
        [ProducesResponseType(typeof(Msel), (int)HttpStatusCode.Created)]
        [SwaggerOperation(OperationId = "joinMselByInvitation")]
        public async Task<IActionResult> JoinMsel(Guid mselId, [FromQuery] string teamId, CancellationToken ct)
        {
            Guid playerViewId;
            Guid teamIdGuid;
            if (Guid.TryParse(teamId, out teamIdGuid))
            {
                playerViewId = await _mselService.JoinMselByInvitationAsync(mselId, teamIdGuid, ct);
            }
            else
            {
                playerViewId = await _mselService.JoinMselByInvitationAsync(mselId, null, ct);
            }
            return Ok(playerViewId);
        }

        /// <summary>
        /// Launch a MSEL by invitation
        /// </summary>
        /// <remarks>
        /// Launches the msel and joins the user to the team indicated by a valid invitation
        /// <para />
        /// Returns the Player View ID that is being created
        /// </remarks>
        /// <param name="mselId"></param>
        /// <param name="teamId"></param>
        /// <param name="ct"></param>
        [HttpPost("msels/{mselId}/launch")]
        [ProducesResponseType(typeof(Msel), (int)HttpStatusCode.Created)]
        [SwaggerOperation(OperationId = "launchMselByInvitation")]
        public async Task<IActionResult> LaunchMsel(Guid mselId, [FromQuery] string teamId, CancellationToken ct)
        {
            Msel launchedMsel;
            Guid teamIdGuid;
            if (Guid.TryParse(teamId, out teamIdGuid))
            {
                launchedMsel = await _mselService.LaunchMselByInvitationAsync(mselId, teamIdGuid, ct);
            }
            else
            {
                launchedMsel = await _mselService.LaunchMselByInvitationAsync(mselId, null, ct);
            }
            return Ok(launchedMsel);
        }

    }
}
