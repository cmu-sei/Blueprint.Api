// Copyright 2023 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Blueprint.Api.Data;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Infrastructure.Authorization;
using Blueprint.Api.Infrastructure.Exceptions;
using Blueprint.Api.Infrastructure.Extensions;
using Blueprint.Api.ViewModels;
using Blueprint.Api.Infrastructure.Mappings;

namespace Blueprint.Api.Services
{
    public interface ICiteActionService
    {
        Task<IEnumerable<ViewModels.CiteAction>> GetTemplatesAsync(bool hasSystemPermission, CancellationToken ct);
        Task<IEnumerable<ViewModels.CiteAction>> GetByMselAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct);
        Task<ViewModels.CiteAction> GetAsync(Guid id, bool hasSystemPermission, bool hasCreateMselsPermission, CancellationToken ct);
        Task<ViewModels.CiteAction> CreateAsync(ViewModels.CiteActionCreate citeAction, bool hasMselPermission, bool hasCiteActionPermission, CancellationToken ct);
        Task<ViewModels.CiteAction> UpdateAsync(Guid id, ViewModels.CiteActionEdit citeAction, bool hasMselPermission, bool hasCiteActionPermission, CancellationToken ct);
        Task<bool> DeleteAsync(Guid id, bool hasMselPermission, bool hasCiteActionPermission, CancellationToken ct);
        Task<IEnumerable<ViewModels.CiteAction>> UploadJsonAsync(FileForm form, CancellationToken ct);
        Task<Tuple<MemoryStream, string>> DownloadJsonAsync(IEnumerable<Guid> ids, CancellationToken ct);
    }

    public class CiteActionService : ICiteActionService
    {
        private readonly BlueprintContext _context;
        private readonly ClaimsPrincipal _user;

        public CiteActionService(
            BlueprintContext context,
            IPrincipal user)
        {
            _context = context;
            _user = user as ClaimsPrincipal;
        }

        public async Task<IEnumerable<ViewModels.CiteAction>> GetTemplatesAsync(bool hasSystemPermission, CancellationToken ct)
        {
            // a library no MSEL owns: the permissions that manage it, or working on some MSEL
            if (!hasSystemPermission && !await AnyMselRequirement.IsMetAsync(_user.GetId(), _context, ct))
                throw new ForbiddenException();

            var citeActionEntities = await _context.CiteActions
                .Where(citeAction => citeAction.IsTemplate && citeAction.MselId == null)
                .ToListAsync(ct);

            return citeActionEntities.Select(x => x.ToCiteAction()).ToList();;
        }

        public async Task<IEnumerable<ViewModels.CiteAction>> GetByMselAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct)
        {
            if (!hasSystemPermission && !(await MselViewRequirement.IsMet(_user.GetId(), mselId, _context)))
            {
                var msel = await _context.Msels.FindAsync(mselId);
                if (!msel.IsTemplate)
                    throw new ForbiddenException();
            }

            // the MSEL's participants are shown only the Exercise View, which does not include these
            if (await MselParticipantScope.IsLimitedAsync(_user.GetId(), mselId, hasSystemPermission, _context))
                return new List<CiteAction>();

            var citeActionEntities = await _context.CiteActions
                .Where(ca => ca.MselId == mselId)
                .Include(ca => ca.Team)
                .ToListAsync(ct);

            return citeActionEntities.Select(x => x.ToCiteAction()).ToList();;
        }

        public async Task<ViewModels.CiteAction> GetAsync(Guid id, bool hasSystemPermission, bool hasCreateMselsPermission, CancellationToken ct)
        {
            var item = await _context.CiteActions
                .Include(ca => ca.Team)
                .SingleAsync(ca => ca.Id == id, ct);

            if (item == null)
                throw new EntityNotFoundException<DataValueEntity>("DataValue not found: " + id);

            // Templates (null MselId) can be viewed by anyone. One on a MSEL is for its contributors only,
            // as the MSEL's participants are shown only the Exercise View
            if (item.MselId.HasValue)
            {
                if (!hasSystemPermission && !await MselContributorRequirement.IsMet(_user.GetId(), item.MselId, hasCreateMselsPermission, _context))
                    throw new ForbiddenException();
            }

            return item.ToCiteAction();
        }

        public async Task<ViewModels.CiteAction> CreateAsync(ViewModels.CiteActionCreate citeAction, bool hasMselPermission, bool hasCiteActionPermission, CancellationToken ct)
        {
            // a template belongs to no MSEL, so a MSEL's CITE action cannot be listed as one
            if (citeAction.MselId.HasValue && citeAction.IsTemplate)
                throw new ConflictException("A CITE action cannot belong to a MSEL and be a template.");

            if (citeAction.MselId.HasValue)
            {
                if (!hasMselPermission &&
                    !await MselOwnerRequirement.IsMet(_user.GetId(), citeAction.MselId, _context) &&
                    !await MselEditorRequirement.IsMet(_user.GetId(), citeAction.MselId, _context))
                    throw new ForbiddenException();
            }
            else
            {
                if (!hasCiteActionPermission)
                    throw new ForbiddenException();
            }

            // a CITE team must be one of the MSEL's own teams, and a template names no team at all
            if (citeAction.TeamId.HasValue)
                await ServiceUtilities.EnsureTeamIsInMselAsync(citeAction.TeamId.Value, citeAction.MselId, _context, ct);

            var citeActionEntity = citeAction.ToEntity();
            citeActionEntity.Id = citeAction.Id != Guid.Empty ? citeAction.Id : Guid.NewGuid();
            citeActionEntity.CreatedBy = _user.GetId();

            _context.CiteActions.Add(citeActionEntity);
            await _context.SaveChangesAsync(ct);
            var created = await GetAsync(citeActionEntity.Id, true, false, ct);

            return created;
        }

        public async Task<ViewModels.CiteAction> UpdateAsync(Guid id, ViewModels.CiteActionEdit citeAction, bool hasMselPermission, bool hasCiteActionPermission, CancellationToken ct)
        {
            var citeActionToUpdate = await _context.CiteActions.SingleOrDefaultAsync(v => v.Id == id, ct);

            if (citeActionToUpdate == null)
                throw new EntityNotFoundException<CiteAction>();

            // decided on the stored row: a MSEL's CITE action needs the MSEL permission or an owner or editor
            // of that MSEL, and a template needs the template permission
            if (citeActionToUpdate.MselId.HasValue)
            {
                if (!hasMselPermission &&
                    !await MselOwnerRequirement.IsMet(_user.GetId(), citeActionToUpdate.MselId, _context) &&
                    !await MselEditorRequirement.IsMet(_user.GetId(), citeActionToUpdate.MselId, _context))
                    throw new ForbiddenException();
            }
            else
            {
                if (!hasCiteActionPermission)
                    throw new ForbiddenException();
            }

            // a CITE team must be one of the MSEL's own teams, and a template names no team at all
            if (citeAction.TeamId.HasValue)
                await ServiceUtilities.EnsureTeamIsInMselAsync(citeAction.TeamId.Value, citeActionToUpdate.MselId, _context, ct);

            citeAction.ApplyTo(citeActionToUpdate);
            citeActionToUpdate.ModifiedBy = _user.GetId();

            _context.CiteActions.Update(citeActionToUpdate);
            await _context.SaveChangesAsync(ct);

            var updated = await GetAsync(citeActionToUpdate.Id, true, false, ct);

            return updated;
        }

        public async Task<bool> DeleteAsync(Guid id, bool hasMselPermission, bool hasCiteActionPermission, CancellationToken ct)
        {
            var citeActionToDelete = await _context.CiteActions.SingleOrDefaultAsync(v => v.Id == id, ct);

            if (citeActionToDelete == null)
                throw new EntityNotFoundException<CiteAction>();

            if (citeActionToDelete.MselId.HasValue)
            {
                if (!hasMselPermission &&
                    !await MselOwnerRequirement.IsMet(_user.GetId(), citeActionToDelete.MselId, _context) &&
                    !await MselEditorRequirement.IsMet(_user.GetId(), citeActionToDelete.MselId, _context))
                    throw new ForbiddenException();
            }
            else
            {
                if (!hasCiteActionPermission)
                    throw new ForbiddenException();
            }

            _context.CiteActions.Remove(citeActionToDelete);
            await _context.SaveChangesAsync(ct);

            return true;
        }

        public async Task<Tuple<MemoryStream, string>> DownloadJsonAsync(IEnumerable<Guid> ids, CancellationToken ct)
        {
            var idList = ids?.ToList() ?? new List<Guid>();
            // only templates are exported: a MSEL's own rows are read through the MSEL
            var citeActionEntities = await _context.CiteActions
                .Where(ca => idList.Contains(ca.Id) && ca.MselId == null)
                .ToListAsync(ct);
            var citeActions = citeActionEntities.Select(x => x.ToCiteAction()).ToList();
            // Strip team navigation; templates have no team and the property pulls in extra context.
            foreach (var ca in citeActions)
            {
                ca.Team = null;
            }

            var json = JsonSerializer.Serialize(citeActions, new JsonSerializerOptions
            {
                ReferenceHandler = ReferenceHandler.Preserve,
                WriteIndented = true,
            });
            var memoryStream = new MemoryStream(Encoding.UTF8.GetBytes(json));

            return Tuple.Create(memoryStream, "cite-action-templates.json");
        }

        public async Task<IEnumerable<ViewModels.CiteAction>> UploadJsonAsync(FileForm form, CancellationToken ct)
        {
            var uploadItem = form.ToUpload;
            string json;
            using (var reader = new StreamReader(uploadItem.OpenReadStream()))
            {
                json = await reader.ReadToEndAsync();
            }
            var options = new JsonSerializerOptions
            {
                ReferenceHandler = ReferenceHandler.Preserve,
                PropertyNameCaseInsensitive = true,
            };
            var incoming = JsonSerializer.Deserialize<List<ViewModels.CiteAction>>(json, options) ?? new List<ViewModels.CiteAction>();

            var created = new List<ViewModels.CiteAction>();
            var userId = _user.GetId();
            foreach (var item in incoming)
            {
                item.Id = Guid.NewGuid();
                item.IsTemplate = true;
                item.MselId = null;
                item.TeamId = null;
                item.Team = null;
                item.CreatedBy = userId;
                item.DateCreated = DateTime.UtcNow;
                item.ModifiedBy = null;
                item.DateModified = null;
                var entity = item.ToEntity();
                _context.CiteActions.Add(entity);
                created.Add(entity.ToCiteAction());
            }
            await _context.SaveChangesAsync(ct);

            return created;
        }

    }
}

