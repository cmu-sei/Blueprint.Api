// Copyright 2022 Carnegie Mellon University. All Rights Reserved.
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
    public interface IOrganizationService
    {
        Task<IEnumerable<ViewModels.Organization>> GetTemplatesAsync(bool hasSystemPermission, CancellationToken ct);
        Task<IEnumerable<ViewModels.Organization>> GetByMselAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct);
        Task<ViewModels.Organization> GetAsync(Guid id, bool hasSystemPermission, bool hasCreateMselsPermission, CancellationToken ct);
        Task<ViewModels.Organization> CreateAsync(ViewModels.OrganizationCreate organization, bool hasMselPermission, bool hasOrganizationPermission, CancellationToken ct);
        Task<ViewModels.Organization> UpdateAsync(Guid id, ViewModels.OrganizationEdit organization, bool hasMselPermission, bool hasOrganizationPermission, CancellationToken ct);
        Task<bool> DeleteAsync(Guid id, bool hasMselPermission, bool hasOrganizationPermission, CancellationToken ct);
        Task<IEnumerable<ViewModels.Organization>> UploadJsonAsync(FileForm form, CancellationToken ct);
        Task<Tuple<MemoryStream, string>> DownloadJsonAsync(IEnumerable<Guid> ids, CancellationToken ct);
    }

    public class OrganizationService : IOrganizationService
    {
        private readonly BlueprintContext _context;
        private readonly ClaimsPrincipal _user;

        public OrganizationService(
            BlueprintContext context,
            IPrincipal user)
        {
            _context = context;
            _user = user as ClaimsPrincipal;
        }

        public async Task<IEnumerable<ViewModels.Organization>> GetTemplatesAsync(bool hasSystemPermission, CancellationToken ct)
        {
            // a library no MSEL owns: the permissions that manage it, or working on some MSEL
            if (!hasSystemPermission && !await AnyMselRequirement.IsMetAsync(_user.GetId(), _context, ct))
                throw new ForbiddenException();

            var organizationEntities = await _context.Organizations
                .Where(organization => organization.Msel == null)
                .ToListAsync(ct);

            return organizationEntities.Select(x => x.ToOrganization()).ToList();;
        }

        public async Task<IEnumerable<ViewModels.Organization>> GetByMselAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct)
        {
            if (!hasSystemPermission && !(await MselViewRequirement.IsMet(_user.GetId(), mselId, _context)))
            {
                var msel = await _context.Msels.FindAsync(mselId);
                if (!msel.IsTemplate)
                    throw new ForbiddenException();
            }

            // the MSEL's participants are shown only the Exercise View, which does not include these
            if (await MselParticipantScope.IsLimitedAsync(_user.GetId(), mselId, hasSystemPermission, _context))
                return new List<Organization>();

            var organizationEntities = await _context.Organizations
                .Where(organization => organization.MselId == mselId)
                .ToListAsync(ct);

            return organizationEntities.Select(x => x.ToOrganization()).ToList();;
        }

        public async Task<ViewModels.Organization> GetAsync(Guid id, bool hasSystemPermission, bool hasCreateMselsPermission, CancellationToken ct)
        {
            var item = await _context.Organizations.SingleAsync(organization => organization.Id == id, ct);
            if (item == null)
                throw new EntityNotFoundException<DataValueEntity>("DataValue not found: " + id);

            // Templates (null MselId) can be viewed by anyone. One on a MSEL is for its contributors only,
            // as the MSEL's participants are shown only the Exercise View
            if (item.MselId.HasValue)
            {
                if (!hasSystemPermission && !await MselContributorRequirement.IsMet(_user.GetId(), item.MselId, hasCreateMselsPermission, _context))
                    throw new ForbiddenException();
            }

            return item.ToOrganization();
        }

        public async Task<ViewModels.Organization> CreateAsync(ViewModels.OrganizationCreate organization, bool hasMselPermission, bool hasOrganizationPermission, CancellationToken ct)
        {
            // a template belongs to no MSEL, so a MSEL's organization cannot be listed as one
            if (organization.MselId.HasValue && organization.IsTemplate)
                throw new ConflictException("A organization cannot belong to a MSEL and be a template.");

            if (organization.MselId.HasValue)
            {
                if (!hasMselPermission &&
                    !await MselOwnerRequirement.IsMet(_user.GetId(), organization.MselId, _context) &&
                    !await MselEditorRequirement.IsMet(_user.GetId(), organization.MselId, _context))
                    throw new ForbiddenException();
            }
            else
            {
                if (!hasOrganizationPermission)
                    throw new ForbiddenException();
            }

            // start a transaction, because we may also update other data fields
            await _context.Database.BeginTransactionAsync(ct);
            var organizationEntity = organization.ToEntity();
            organizationEntity.Id = organization.Id != Guid.Empty ? organization.Id : Guid.NewGuid();
            organizationEntity.CreatedBy = _user.GetId();
            _context.Organizations.Add(organizationEntity);
            await _context.SaveChangesAsync(ct);
            // update the MSEL modified info
            if (organizationEntity.MselId != null)
            {
                await ServiceUtilities.SetMselModifiedAsync((Guid)organizationEntity.MselId, organizationEntity.CreatedBy, organizationEntity.DateCreated, _context, ct);
            }
            // commit the transaction
            await _context.Database.CommitTransactionAsync(ct);
            var created = await GetAsync(organizationEntity.Id, true, false, ct);

            return created;
        }

        public async Task<ViewModels.Organization> UpdateAsync(Guid id, ViewModels.OrganizationEdit organization, bool hasMselPermission, bool hasOrganizationPermission, CancellationToken ct)
        {
            var organizationToUpdate = await _context.Organizations.SingleOrDefaultAsync(v => v.Id == id, ct);

            if (organizationToUpdate == null)
                throw new EntityNotFoundException<Organization>();

            // decided on the stored row: a MSEL's organization needs the MSEL permission or an owner or editor
            // of that MSEL, and a template needs the template permission
            if (organizationToUpdate.MselId.HasValue)
            {
                if (!hasMselPermission &&
                    !await MselOwnerRequirement.IsMet(_user.GetId(), organizationToUpdate.MselId, _context) &&
                    !await MselEditorRequirement.IsMet(_user.GetId(), organizationToUpdate.MselId, _context))
                    throw new ForbiddenException();
            }
            else
            {
                if (!hasOrganizationPermission)
                    throw new ForbiddenException();
            }

            // start a transaction, because we may also update other data fields
            await _context.Database.BeginTransactionAsync(ct);
            organization.ApplyTo(organizationToUpdate);
            organizationToUpdate.ModifiedBy = _user.GetId();
            _context.Organizations.Update(organizationToUpdate);
            await _context.SaveChangesAsync(ct);
            // update the MSEL modified info
            if (organizationToUpdate.MselId != null)
            {
                await ServiceUtilities.SetMselModifiedAsync((Guid)organizationToUpdate.MselId, organizationToUpdate.ModifiedBy, organizationToUpdate.DateModified, _context, ct);
            }
            // commit the transaction
            await _context.Database.CommitTransactionAsync(ct);
            var updated = await GetAsync(organizationToUpdate.Id, true, false, ct);

            return updated;
        }

        public async Task<bool> DeleteAsync(Guid id, bool hasMselPermission, bool hasOrganizationPermission, CancellationToken ct)
        {
            var organizationToDelete = await _context.Organizations.SingleOrDefaultAsync(v => v.Id == id, ct);

            if (organizationToDelete == null)
                throw new EntityNotFoundException<Organization>();

            if (organizationToDelete.MselId.HasValue)
            {
                if (!hasMselPermission &&
                    !await MselOwnerRequirement.IsMet(_user.GetId(), organizationToDelete.MselId, _context) &&
                    !await MselEditorRequirement.IsMet(_user.GetId(), organizationToDelete.MselId, _context))
                    throw new ForbiddenException();
            }
            else
            {
                if (!hasOrganizationPermission)
                    throw new ForbiddenException();
            }

            // start a transaction, because we may also update other data fields
            await _context.Database.BeginTransactionAsync(ct);
            _context.Organizations.Remove(organizationToDelete);
            await _context.SaveChangesAsync(ct);
            // update the MSEL modified info
            if (organizationToDelete.MselId != null)
            {
                await ServiceUtilities.SetMselModifiedAsync((Guid)organizationToDelete.MselId, _user.GetId(), DateTime.UtcNow, _context, ct);
            }
            // commit the transaction
            await _context.Database.CommitTransactionAsync(ct);

            return true;
        }

        public async Task<Tuple<MemoryStream, string>> DownloadJsonAsync(IEnumerable<Guid> ids, CancellationToken ct)
        {
            var idList = ids?.ToList() ?? new List<Guid>();
            // only templates are exported: a MSEL's own rows are read through the MSEL
            var organizationEntities = await _context.Organizations
                .Where(o => idList.Contains(o.Id) && o.MselId == null)
                .ToListAsync(ct);
            var organizations = organizationEntities.Select(x => x.ToOrganization()).ToList();

            var json = JsonSerializer.Serialize(organizations, new JsonSerializerOptions
            {
                ReferenceHandler = ReferenceHandler.Preserve,
                WriteIndented = true,
            });
            var memoryStream = new MemoryStream(Encoding.UTF8.GetBytes(json));

            return Tuple.Create(memoryStream, "organization-templates.json");
        }

        public async Task<IEnumerable<ViewModels.Organization>> UploadJsonAsync(FileForm form, CancellationToken ct)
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
            var incoming = JsonSerializer.Deserialize<List<ViewModels.Organization>>(json, options) ?? new List<ViewModels.Organization>();

            var created = new List<ViewModels.Organization>();
            var userId = _user.GetId();
            foreach (var item in incoming)
            {
                item.Id = Guid.NewGuid();
                item.IsTemplate = true;
                item.MselId = null;
                item.CreatedBy = userId;
                item.DateCreated = DateTime.UtcNow;
                item.ModifiedBy = null;
                item.DateModified = null;
                var entity = item.ToEntity();
                _context.Organizations.Add(entity);
                created.Add(entity.ToOrganization());
            }
            await _context.SaveChangesAsync(ct);

            return created;
        }

    }
}

