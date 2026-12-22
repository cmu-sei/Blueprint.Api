// Copyright 2023 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Principal;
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
    public interface IMselPageService
    {
        Task<IEnumerable<ViewModels.MselPage>> GetByMselAsync(Guid mselId, bool hasSystemPermission, bool hasCreateMselsPermission, CancellationToken ct);
        Task<ViewModels.MselPage> GetAsync(Guid id, bool hasSystemPermission, bool hasCreateMselsPermission, CancellationToken ct);
        Task<ViewModels.MselPage> CreateAsync(ViewModels.MselPageCreate mselPage, bool hasSystemPermission, CancellationToken ct);
        Task<ViewModels.MselPage> UpdateAsync(Guid id, ViewModels.MselPageEdit mselPage, bool hasSystemPermission, CancellationToken ct);
        Task<bool> DeleteAsync(Guid id, bool hasSystemPermission, CancellationToken ct);
    }

    public class MselPageService : IMselPageService
    {
        private readonly BlueprintContext _context;
        private readonly ClaimsPrincipal _user;

        public MselPageService(BlueprintContext context, IPrincipal user)
        {
            _context = context;
            _user = user as ClaimsPrincipal;
        }

        public async Task<IEnumerable<ViewModels.MselPage>> GetByMselAsync(Guid mselId, bool hasSystemPermission, bool hasCreateMselsPermission, CancellationToken ct)
        {
            var msel = await _context.Msels.SingleOrDefaultAsync(v => v.Id == mselId, ct);
            if (msel == null)
                throw new EntityNotFoundException<MselEntity>();

            // user must have ViewMsels permission, be a MSEL owner, or have CreateMsels permission for templates
            var allowTemplateAccess = hasCreateMselsPermission && msel.IsTemplate;
            if (!hasSystemPermission && !allowTemplateAccess && !(await MselOwnerRequirement.IsMet(_user.GetId(), msel.Id, _context)))
                throw new ForbiddenException();

            var items = await _context.MselPages
                .Where(tc => tc.MselId == mselId)
                .ToListAsync(ct);

            return items.Select(x => x.ToMselPage()).ToList();
        }

        public async Task<ViewModels.MselPage> GetAsync(Guid id, bool hasSystemPermission, bool hasCreateMselsPermission, CancellationToken ct)
        {
            var mselPage = await _context.MselPages.SingleOrDefaultAsync(v => v.Id == id, ct);
            if (mselPage == null)
                throw new EntityNotFoundException<MselEntity>();

            // if AllCanView is set, user must be on a MSEL team, or be able to create MSELs if this is a template;
            // otherwise, the user must be a Content Developer or a MSEL contributor. MselViewRequirement
            // would also let in everyone on one of the MSEL's teams, so a participant could read a
            // page meant only for the MSEL's contributors.
            if (mselPage.AllCanView)
            {
                if (!(await MselUserRequirement.IsMet(_user.GetId(), mselPage.MselId, hasCreateMselsPermission, _context)))
                    throw new ForbiddenException();
            }
            else if (!hasSystemPermission && !(await MselContributorRequirement.IsMet(_user.GetId(), mselPage.MselId, hasCreateMselsPermission, _context)))
            {
                throw new ForbiddenException();
            }

            var item = await _context.MselPages
                .Include(o => o.Msel)
                .SingleOrDefaultAsync(o => o.Id == id, ct);

            return item.ToMselPage();
        }

        public async Task<ViewModels.MselPage> CreateAsync(ViewModels.MselPageCreate mselPage, bool hasSystemPermission, CancellationToken ct)
        {
            var msel = await _context.Msels.SingleOrDefaultAsync(v => v.Id == mselPage.MselId, ct);
            if (msel == null)
                throw new EntityNotFoundException<MselEntity>();

            // user must be a Content Developer or a MSEL owner
            if (!hasSystemPermission && !(await MselOwnerRequirement.IsMet(_user.GetId(), msel.Id, _context)))
                throw new ForbiddenException();

            var mselPageEntity = mselPage.ToEntity();
            mselPageEntity.Id = mselPageEntity.Id != Guid.Empty ? mselPageEntity.Id : Guid.NewGuid();

            _context.MselPages.Add(mselPageEntity);
            await _context.SaveChangesAsync(ct);

            return await GetAsync(mselPageEntity.Id, true, false, ct);
        }

        public async Task<ViewModels.MselPage> UpdateAsync(Guid id, ViewModels.MselPageEdit mselPage, bool hasSystemPermission, CancellationToken ct)
        {
            var mselPageToUpdate = await _context.MselPages.SingleOrDefaultAsync(v => v.Id == id, ct);
            if (mselPageToUpdate == null)
                throw new EntityNotFoundException<MselPage>();

            // user must be a Content Developer or an owner of the page's MSEL
            if (!hasSystemPermission && !(await MselOwnerRequirement.IsMet(_user.GetId(), mselPageToUpdate.MselId, _context)))
                throw new ForbiddenException();

            mselPage.ApplyTo(mselPageToUpdate);

            _context.MselPages.Update(mselPageToUpdate);
            await _context.SaveChangesAsync(ct);

            return await GetAsync(mselPageToUpdate.Id, true, false, ct);
        }

        public async Task<bool> DeleteAsync(Guid id, bool hasSystemPermission, CancellationToken ct)
        {
            var mselPageToDelete = await _context.MselPages.SingleOrDefaultAsync(v => v.Id == id, ct);
            if (mselPageToDelete == null)
                throw new EntityNotFoundException<MselPage>();

            // user must be a Content Developer or a MSEL owner
            if (!hasSystemPermission && !(await MselOwnerRequirement.IsMet(_user.GetId(), mselPageToDelete.MselId, _context)))
                throw new ForbiddenException();

            _context.MselPages.Remove(mselPageToDelete);
            await _context.SaveChangesAsync(ct);

            return true;
        }

    }
}

