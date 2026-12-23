// Copyright 2024 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Linq;
using System.Security.Claims;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Blueprint.Api.Data;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Infrastructure;
using Blueprint.Api.Infrastructure.Authorization;
using Blueprint.Api.Infrastructure.Exceptions;
using Blueprint.Api.Infrastructure.Extensions;
using Blueprint.Api.Infrastructure.Options;
using Blueprint.Api.ViewModels;
using Blueprint.Api.Infrastructure.Mappings;

namespace Blueprint.Api.Services
{
    public interface ICatalogService
    {
        Task<IEnumerable<ViewModels.Catalog>> GetAsync(CancellationToken ct);
        Task<IEnumerable<ViewModels.Catalog>> GetMineAsync(CancellationToken ct);
        Task<IEnumerable<ViewModels.Catalog>> GetUserCatalogsAsync(Guid userId, bool hasManageUsersPermission, CancellationToken ct);
        Task<ViewModels.Catalog> GetAsync(Guid id, bool hasSystemPermission, CancellationToken ct);
        Task<ViewModels.Catalog> CreateAsync(ViewModels.Catalog catalog, CancellationToken ct);
        Task<ViewModels.Catalog> CopyAsync(Guid catalogId, CancellationToken ct);
        Task<ViewModels.Catalog> UpdateAsync(Guid id, ViewModels.Catalog catalog, CancellationToken ct);
        Task<bool> DeleteAsync(Guid id, CancellationToken ct);
        Task<Catalog> UploadJsonAsync(FileForm form, CancellationToken ct);
        Task<Tuple<MemoryStream, string>> DownloadJsonAsync(Guid catalogId, CancellationToken ct);
    }

    public class CatalogService : ICatalogService
    {
        private readonly BlueprintContext _context;
        private readonly ClaimsPrincipal _user;
        private readonly ILogger<CatalogService> _logger;
        private readonly ClientOptions _clientOptions;
        private readonly IScenarioEventService _scenarioEventService;
        private readonly IIntegrationQueue _integrationQueue;
        private readonly IPlayerService _playerService;
        private readonly IJoinQueue _joinQueue;

        public CatalogService(
            BlueprintContext context,
            ClientOptions clientOptions,
            IScenarioEventService scenarioEventService,
            IIntegrationQueue integrationQueue,
            IPlayerService playerService,
            IJoinQueue joinQueue,
            IPrincipal user,
            ILogger<CatalogService> logger)
        {
            _context = context;
            _clientOptions = clientOptions;
            _scenarioEventService = scenarioEventService;
            _user = user as ClaimsPrincipal;
            _logger = logger;
            _integrationQueue = integrationQueue;
            _playerService = playerService;
            _joinQueue = joinQueue;
        }

        public async Task<IEnumerable<ViewModels.Catalog>> GetAsync(CancellationToken ct)
        {
            var catalogs = await _context.Catalogs.ToListAsync(ct);

            return catalogs.Select(x => x.ToCatalog()).ToList();
        }

        public async Task<IEnumerable<ViewModels.Catalog>> GetMineAsync(CancellationToken ct)
        {
            var userId = _user.GetId();
            // true for hasManageUsersPermission since this is self-access
            return await GetUserCatalogsAsync(userId, true, ct);
        }

        public async Task<IEnumerable<ViewModels.Catalog>> GetUserCatalogsAsync(Guid userId, bool hasManageUsersPermission, CancellationToken ct)
        {
            var currentUserId = _user.GetId();
            if (currentUserId != userId && !hasManageUsersPermission)
                throw new ForbiddenException();
            // get the user's units
            var unitIdList = await _context.UnitUsers
                .Where(tu => tu.UserId == userId)
                .Select(tu => tu.UnitId)
                .ToListAsync(ct);
            // get the units' catalogs
            var unitCatalogList = await _context.CatalogUnits
                .Where(mu => unitIdList.Contains(mu.UnitId))
                .Select(mu => mu.Catalog)
                .ToListAsync(ct);
            // get catalogs created by user
            var myCatalogList = await _context.Catalogs
                .Where(m => m.CreatedBy == userId)
                .ToListAsync(ct);
            // get all public catalogs
            var publicCatalogList = await _context.Catalogs
                .Where(m => m.IsPublic)
                .ToListAsync(ct);
            // combine lists
            var catalogList = unitCatalogList.Union(myCatalogList).Union(publicCatalogList).OrderBy(m => m.Name);

            return catalogList.Select(x => x.ToCatalog()).ToList();
        }

        public async Task<ViewModels.Catalog> GetAsync(Guid id, bool hasSystemPermission, CancellationToken ct)
        {
            if (!hasSystemPermission && !await CatalogViewRequirement.IsMet(_user.GetId(), id, _context))
                throw new ForbiddenException();

            var catalogEntity = await _context.Catalogs
                .SingleOrDefaultAsync(sm => sm.Id == id, ct);

            return catalogEntity.ToCatalog();
        }

        public async Task<ViewModels.Catalog> CreateAsync(ViewModels.Catalog catalog, CancellationToken ct)
        {
            catalog.Id = catalog.Id != Guid.Empty ? catalog.Id : Guid.NewGuid();
            catalog.CreatedBy = _user.GetId();
            var catalogEntity = catalog.ToEntity();

            _context.Catalogs.Add(catalogEntity);
            await _context.SaveChangesAsync(ct);
            catalog = await GetAsync(catalogEntity.Id, true, ct);

            return catalog;
        }

        public async Task<ViewModels.Catalog> CopyAsync(Guid catalogId, CancellationToken ct)
        {
            var newCatalogEntity = await _context.Catalogs
                .Include(m => m.InjectType)
                    .ThenInclude(m => m.DataFields)
                        .ThenInclude(m => m.DataOptions)
                .Include(m => m.CatalogInjects)
                    .ThenInclude(m => m.Inject)
                        .ThenInclude(m => m.InjectType)
                .Include(m => m.CatalogInjects)
                    .ThenInclude(m => m.Inject)
                        .ThenInclude(m => m.DataValues)
                .AsSplitQuery()
                .AsNoTracking()
                .SingleOrDefaultAsync(m => m.Id == catalogId);
            newCatalogEntity = await privateCatalogCopyAsync(newCatalogEntity, ct);
            var catalog = newCatalogEntity.ToCatalog();

            return catalog;
        }

        private async Task<CatalogEntity> privateCatalogCopyAsync(CatalogEntity catalogEntity, CancellationToken ct)
        {
            // set new catalog entity values
            var currentUserId = _user.GetId();
            var username = (await _context.Users.SingleOrDefaultAsync(u => u.Id == currentUserId, ct)).Name;
            catalogEntity.Id = Guid.NewGuid();
            catalogEntity.CreatedBy = currentUserId;
            catalogEntity.Name = catalogEntity.Name + " - " + username;
            catalogEntity.IsPublic = false;
            // update all CatalogInjects to have a new ID, new catalog ID, and correct InjectId
            var injectIdCrossReference = new Dictionary<Guid, Guid>();
            foreach (var catalogInject in catalogEntity.CatalogInjects)
            {
                var injectExists = await _context.Injects
                    .AnyAsync(m => m.Id == catalogInject.InjectId, ct);
                if (injectExists)
                {
                    injectIdCrossReference[catalogInject.InjectId] = catalogInject.InjectId;
                    catalogInject.Inject = null;
                }
                else
                {
                    injectIdCrossReference[catalogInject.InjectId] = Guid.NewGuid();
                    // null the objects that would have caused exceptions by creating a duplicate
                    catalogInject.Inject.InjectType = null;
                    catalogInject.Inject.RequiresInject = null;
                    catalogInject.Inject.CreatedBy = currentUserId;
                    // loop through the inject data values
                    foreach (var dataValue in catalogInject.Inject.DataValues)
                    {
                        dataValue.Inject = null;
                        dataValue.DataField = null;
                        dataValue.ScenarioEvent = null;
                        dataValue.CreatedBy = currentUserId;
                    }
                }
                catalogInject.Id = Guid.NewGuid();
                catalogInject.CatalogId = catalogEntity.Id;
                catalogInject.InjectId = injectIdCrossReference[catalogInject.InjectId];
            }
            // update the inject type and data fields, if necessary
            var sourceInjectTypeId = catalogEntity.InjectTypeId;
            var dataFieldIdCrossReference = new Dictionary<Guid, Guid>();
            var existingInjectType = await _context.InjectTypes
                .Include(m => m.DataFields)
                .SingleOrDefaultAsync(m => m.Id == catalogEntity.InjectTypeId || m.Name == catalogEntity.InjectType.Name, ct);
            if (existingInjectType != null)
            {
                var usedDataFieldIds = catalogEntity.CatalogInjects.Where(m => m.Inject != null)
                    .SelectMany(m => m.Inject.DataValues)
                    // an inject has a value row for every field, blank ones included
                    .Where(m => !string.IsNullOrEmpty(m.Value))
                    .Select(m => m.DataFieldId).ToHashSet();
                var isSameType = existingInjectType.Id == catalogEntity.InjectTypeId;
                var missingDataFields = "";
                // match each data field to one of its own, because a type can have several of the same name
                var unmatchedDataFields = existingInjectType.DataFields.OrderBy(m => m.DisplayOrder).ToList();
                foreach (var dataField in catalogEntity.InjectType.DataFields
                    .OrderByDescending(m => unmatchedDataFields.Any(n => n.Id == m.Id)).ThenBy(m => m.DisplayOrder).ToList())
                {
                    var match = unmatchedDataFields.FirstOrDefault(m => m.Id == dataField.Id) ??
                        unmatchedDataFields.FirstOrDefault(m => m.Name == dataField.Name && m.DataType == dataField.DataType);
                    if (match != null)
                    {
                        unmatchedDataFields.Remove(match);
                        dataFieldIdCrossReference[dataField.Id] = match.Id;
                    }
                    // the same type can have changed since the export, which only matters for the fields that are filled in
                    else if (!isSameType || usedDataFieldIds.Contains(dataField.Id))
                    {
                        missingDataFields = missingDataFields + " '" + dataField.Name + "'";
                    }
                }
                if (missingDataFields != "")
                {
                    throw new BadRequestException("There is an existing Inject Type with the same name, but without matching Data Fields for (" + missingDataFields + ")");
                }
                catalogEntity.InjectTypeId = existingInjectType.Id;
                catalogEntity.InjectType = null;
            }
            else
            {
                var newId = Guid.NewGuid();
                catalogEntity.InjectTypeId = newId;
                catalogEntity.InjectType.Id = newId;
                catalogEntity.InjectType.CreatedBy = currentUserId;
                foreach (var df in catalogEntity.InjectType.DataFields)
                {
                    var fileDataFieldId = df.Id;
                    df.Id = Guid.NewGuid();
                    dataFieldIdCrossReference[fileDataFieldId] = df.Id;
                    df.InjectTypeId = newId;
                    df.InjectType = null;
                    // the field belongs to the inject type, not to the shared templates
                    df.IsTemplate = false;
                    df.CreatedBy = currentUserId;
                    foreach (var dataOption in df.DataOptions)
                    {
                        dataOption.Id = Guid.NewGuid();
                        dataOption.DataFieldId = df.Id;
                        dataOption.CreatedBy = currentUserId;
                    }
                }

            }
            catalogEntity.ListDataFields = RemapDataFieldIds(catalogEntity.ListDataFields, dataFieldIdCrossReference);
            var newInjects = catalogEntity.CatalogInjects.Select(m => m.Inject).Where(m => m != null).ToList();
            await JoinInjectsAsync(newInjects, sourceInjectTypeId, catalogEntity, dataFieldIdCrossReference, ct);
            await _context.Catalogs.AddAsync(catalogEntity);
            await _context.SaveChangesAsync();
            return catalogEntity;
        }

        /// <summary>
        /// Points the new injects of a catalog at the inject type, data fields and prerequisites that are here now.
        /// </summary>
        private async Task JoinInjectsAsync(
            List<InjectEntity> injects,
            Guid sourceInjectTypeId,
            CatalogEntity catalog,
            Dictionary<Guid, Guid> dataFieldIds,
            CancellationToken ct)
        {
            var otherTypeIds = injects.Select(m => m.InjectTypeId).Where(m => m != sourceInjectTypeId).ToHashSet();
            var otherTypeIdsHere = await _context.InjectTypes
                .Where(m => otherTypeIds.Contains(m.Id))
                .Select(m => m.Id)
                .ToListAsync(ct);
            foreach (var inject in injects)
            {
                // a catalog can also hold injects of another type, which keep it if it is here
                if (!otherTypeIdsHere.Contains(inject.InjectTypeId))
                {
                    if (inject.InjectTypeId != sourceInjectTypeId && inject.DataValues.Any(m => !string.IsNullOrEmpty(m.Value)))
                        throw new BadRequestException("The Inject Type of the inject '" + inject.Name + "' is not on this installation");
                    inject.InjectTypeId = catalog.InjectTypeId;
                }
                foreach (var dataValue in inject.DataValues)
                    dataValue.DataFieldId = dataFieldIds.GetValueOrDefault(dataValue.DataFieldId, dataValue.DataFieldId);
            }
            // leave out values of data fields that the inject's type doesn't have
            var usedDataFieldIds = injects.SelectMany(m => m.DataValues).Select(m => m.DataFieldId).ToHashSet();
            var injectTypeIds = await _context.DataFields
                .Where(m => usedDataFieldIds.Contains(m.Id))
                .ToDictionaryAsync(m => m.Id, m => m.InjectTypeId, ct);
            foreach (var dataField in catalog.InjectType?.DataFields ?? [])
                injectTypeIds[dataField.Id] = catalog.InjectTypeId;
            foreach (var inject in injects)
            {
                // the inject's type can have lost a field since the export
                if (inject.DataValues.Any(m => !string.IsNullOrEmpty(m.Value) && !injectTypeIds.ContainsKey(m.DataFieldId)))
                    throw new BadRequestException("The inject '" + inject.Name + "' has a value for a Data Field that is not on this installation");
                inject.DataValues = inject.DataValues
                    .Where(m => injectTypeIds.GetValueOrDefault(m.DataFieldId) == inject.InjectTypeId)
                    .ToList();
            }
            // a prerequisite can be missing from both the file and this installation
            var requiredInjectIds = injects.Select(m => m.RequiresInjectId).ToHashSet();
            var availableInjectIds = await _context.Injects
                .Where(m => requiredInjectIds.Contains(m.Id))
                .Select(m => m.Id)
                .ToListAsync(ct);
            availableInjectIds.AddRange(injects.Select(m => m.Id));
            foreach (var inject in injects.Where(m => m.RequiresInjectId != null && !availableInjectIds.Contains(m.RequiresInjectId.Value)))
                inject.RequiresInjectId = null;
        }

        private static string RemapDataFieldIds(string dataFieldIds, Dictionary<Guid, Guid> newIds) =>
            dataFieldIds == null
                ? null
                : string.Join(',', dataFieldIds.Split(',')
                    .Select(m => Guid.TryParse(m, out var id) && newIds.TryGetValue(id, out var newId) ? newId.ToString() : m));

        public async Task<ViewModels.Catalog> UpdateAsync(Guid id, ViewModels.Catalog catalog, CancellationToken ct)
        {
            var catalogToUpdate = await _context.Catalogs.SingleOrDefaultAsync(v => v.Id == id, ct);
            if (catalogToUpdate == null)
                throw new EntityNotFoundException<Catalog>();

            // okay to update this catalog
            catalog.ModifiedBy = _user.GetId();
            catalog.ApplyTo(catalogToUpdate);

            _context.Catalogs.Update(catalogToUpdate);
            await _context.SaveChangesAsync(ct);

            catalog = await GetAsync(catalogToUpdate.Id, true, ct);

            return catalog;
        }

        public async Task<bool> DeleteAsync(Guid id, CancellationToken ct)
        {
            // delete the Catalog
            var catalogToDelete = await _context.Catalogs.SingleOrDefaultAsync(v => v.Id == id, ct);
            if (catalogToDelete == null)
                throw new EntityNotFoundException<Catalog>();

            _context.Catalogs.Remove(catalogToDelete);
            await _context.SaveChangesAsync(ct);

            return true;
        }

        public async Task<Tuple<MemoryStream, string>> DownloadJsonAsync(Guid catalogId, CancellationToken ct)
        {
            var catalog = await _context.Catalogs
                .Include(m => m.CatalogInjects)
                .ThenInclude(n => n.Inject)
                .ThenInclude(p => p.DataValues)
                .Include(m => m.InjectType)
                .ThenInclude(n => n.DataFields)
                .ThenInclude(p => p.DataOptions)
                .AsSplitQuery()
                .SingleOrDefaultAsync(m => m.Id == catalogId);
            if (catalog == null)
            {
                throw new EntityNotFoundException<CatalogEntity>("Catalog not found " + catalogId);
            }

            var catalogJson = "";
            var options = new JsonSerializerOptions()
            {
                ReferenceHandler = ReferenceHandler.Preserve
            };
            catalogJson = JsonSerializer.Serialize(catalog, options);
            // convert string to stream
            byte[] byteArray = Encoding.ASCII.GetBytes(catalogJson);
            MemoryStream memoryStream = new MemoryStream(byteArray);
            var filename = catalog.Name.ToLower().EndsWith(".json") ? catalog.Name : catalog.Name + ".json";

            return System.Tuple.Create(memoryStream, filename);
        }

        public async Task<Catalog> UploadJsonAsync(FileForm form, CancellationToken ct)
        {
            var uploadItem = form.ToUpload;
            var catalogJson = "";
            using (StreamReader reader = new StreamReader(uploadItem.OpenReadStream()))
            {
                // convert stream to string
                catalogJson = reader.ReadToEnd();
            }
            var options = new JsonSerializerOptions()
            {
                ReferenceHandler = ReferenceHandler.Preserve,
                TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { ImportFileContent.OfCatalog(_context.Model) } }
            };
            var catalogEntity = JsonSerializer.Deserialize<CatalogEntity>(catalogJson, options);
            // a parent on the installation the file came from may not be here
            if (!await _context.Catalogs.AnyAsync(m => m.Id == catalogEntity.ParentId, ct))
                catalogEntity.ParentId = null;
            // make a copy of the catalog and add it to the database
            catalogEntity = await privateCatalogCopyAsync(catalogEntity, ct);

            return catalogEntity.ToCatalog();
        }

    }
}
