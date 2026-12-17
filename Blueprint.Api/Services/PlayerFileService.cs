// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;
using Blueprint.Api.Data;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Infrastructure.Authorization;
using Blueprint.Api.Infrastructure.Exceptions;
using Blueprint.Api.Infrastructure.Extensions;

namespace Blueprint.Api.Services
{
    public interface IPlayerFileService
    {
        Task<IEnumerable<ViewModels.PlayerFile>> GetByMselAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct);
        Task<PlayerFileEntity> GetForDownloadAsync(Guid id, bool hasSystemPermission, CancellationToken ct);
        Task<IEnumerable<ViewModels.PlayerFile>> UploadAsync(Guid mselId, ViewModels.PlayerFileUploadForm form, bool hasSystemPermission, CancellationToken ct);
        Task<ViewModels.PlayerFile> UpdateAsync(Guid id, ViewModels.PlayerFileEdit edit, bool hasSystemPermission, CancellationToken ct);
        Task<bool> DeleteAsync(Guid id, bool hasSystemPermission, CancellationToken ct);
    }

    /// <summary>
    /// The files a MSEL gives the teams of its Player view. They are kept in Blueprint, and a push of a MSEL that
    /// links no Player view template uploads them to the view it creates.
    /// </summary>
    public class PlayerFileService : IPlayerFileService
    {
        // A MSEL file carries its Player files as base64 beside the Caster copy (CasterExportService.MaxArchiveBytes),
        // within CasterExportService.MaxMselFileBytes
        public const int MaxFileBytes = 25 * 1024 * 1024;
        public const long MaxTotalBytes = 50L * 1024 * 1024;
        // a multipart upload of files up to the MSEL's limit, and the form fields around them
        public const long MaxUploadBytes = MaxTotalBytes + 1024 * 1024;
        // Player's default FileUpload:allowedExtensions, so a push does not fail on a file Player refuses
        public static readonly IReadOnlyList<string> AllowedExtensions = [".pdf", ".png", ".jpg", ".jpeg", ".doc", ".docx", ".gif", ".txt", ".svg"];

        private static readonly FileExtensionContentTypeProvider _contentTypes = new();

        private readonly BlueprintContext _context;
        private readonly ClaimsPrincipal _user;

        public PlayerFileService(BlueprintContext context, IPrincipal user)
        {
            _context = context;
            _user = user as ClaimsPrincipal;
        }

        public async Task<IEnumerable<ViewModels.PlayerFile>> GetByMselAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct)
        {
            await CheckReaderAsync(mselId, hasSystemPermission, ct);
            return await ListAsync(mselId, ct);
        }

        public async Task<PlayerFileEntity> GetForDownloadAsync(Guid id, bool hasSystemPermission, CancellationToken ct)
        {
            var mselId = await _context.PlayerFiles.Where(f => f.Id == id).Select(f => (Guid?)f.MselId).SingleOrDefaultAsync(ct)
                ?? throw new EntityNotFoundException<PlayerFileEntity>();
            await CheckReaderAsync(mselId, hasSystemPermission, ct);
            return await _context.PlayerFiles.AsNoTracking().SingleAsync(f => f.Id == id, ct);
        }

        public async Task<IEnumerable<ViewModels.PlayerFile>> UploadAsync(Guid mselId, ViewModels.PlayerFileUploadForm form, bool hasSystemPermission, CancellationToken ct)
        {
            await GetEditableMselAsync(mselId, hasSystemPermission, ct);
            var files = form?.ToUpload?.Where(f => f != null).ToList() ?? [];
            if (files.Count == 0)
                throw new BadRequestException("No file was uploaded.");
            var teamIds = await CheckTeamsAsync(mselId, form.TeamIds, ct);

            var names = files.Select(f => CheckName(f.FileName)).ToList();
            foreach (var file in files)
            {
                if (file.Length == 0)
                    throw new BadRequestException($"{file.FileName} is empty.");
                if (file.Length > MaxFileBytes)
                    throw new BadRequestException($"{file.FileName} is larger than {MaxFileBytes / (1024 * 1024)} MB.");
            }
            var stored = await _context.PlayerFiles.Where(f => f.MselId == mselId).SumAsync(f => f.Size, ct);
            if (stored + files.Sum(f => f.Length) > MaxTotalBytes)
                throw new BadRequestException($"A MSEL's Player files can total at most {MaxTotalBytes / (1024 * 1024)} MB.");

            var userId = _user.GetId();
            for (var i = 0; i < files.Count; i++)
            {
                using var stream = new MemoryStream();
                await files[i].CopyToAsync(stream, ct);
                var entity = NewFile(mselId, names[i], stream.ToArray(), userId);
                foreach (var teamId in teamIds)
                    entity.PlayerFileTeams.Add(new PlayerFileTeamEntity { TeamId = teamId });
                _context.PlayerFiles.Add(entity);
            }
            await _context.SaveChangesAsync(ct);
            return await ListAsync(mselId, ct);
        }

        public async Task<ViewModels.PlayerFile> UpdateAsync(Guid id, ViewModels.PlayerFileEdit edit, bool hasSystemPermission, CancellationToken ct)
        {
            var file = await _context.PlayerFiles
                .Include(f => f.PlayerFileTeams)
                .SingleOrDefaultAsync(f => f.Id == id, ct)
                ?? throw new EntityNotFoundException<PlayerFileEntity>();
            await GetEditableMselAsync(file.MselId, hasSystemPermission, ct);
            var teamIds = await CheckTeamsAsync(file.MselId, edit?.TeamIds, ct);

            // a rename keeps the extension, as Player's own rename does, so the file stays one Player accepts
            var name = CheckName(edit.Name);
            if (!string.Equals(Path.GetExtension(name), Path.GetExtension(file.Name), StringComparison.OrdinalIgnoreCase))
                throw new BadRequestException($"A renamed file keeps its extension, {Path.GetExtension(file.Name)}.");

            file.Name = name;
            file.ModifiedBy = _user.GetId();
            file.DateModified = DateTime.UtcNow;
            foreach (var removed in file.PlayerFileTeams.Where(t => !teamIds.Contains(t.TeamId)).ToList())
                _context.PlayerFileTeams.Remove(removed);
            foreach (var added in teamIds.Except(file.PlayerFileTeams.Select(t => t.TeamId)))
                file.PlayerFileTeams.Add(new PlayerFileTeamEntity { TeamId = added });
            await _context.SaveChangesAsync(ct);
            return (await ListAsync(file.MselId, ct)).Single(f => f.Id == id);
        }

        public async Task<bool> DeleteAsync(Guid id, bool hasSystemPermission, CancellationToken ct)
        {
            var file = await _context.PlayerFiles
                .Where(f => f.Id == id)
                .Select(f => new { f.Id, f.MselId })
                .SingleOrDefaultAsync(ct)
                ?? throw new EntityNotFoundException<PlayerFileEntity>();
            await GetEditableMselAsync(file.MselId, hasSystemPermission, ct);
            // the bytes are never read back to delete the row
            await _context.PlayerFiles.Where(f => f.Id == id).ExecuteDeleteAsync(ct);
            return true;
        }

        /// <summary>A new file row, with its size and the content type Player would serve it with.</summary>
        public static PlayerFileEntity NewFile(Guid mselId, string name, byte[] data, Guid createdBy) => new()
        {
            MselId = mselId,
            Name = name,
            Data = data,
            Size = data.LongLength,
            ContentType = ContentTypeFor(name),
            CreatedBy = createdBy,
        };

        public static string ContentTypeFor(string name) =>
            _contentTypes.TryGetContentType(name, out var contentType) ? contentType : "application/octet-stream";

        /// <summary>
        /// The file name as it is kept: trimmed and without a path. An upload's extension must be one Player accepts by
        /// default; a file stored from a view template is already in Player, so it keeps whatever extension it has.
        /// </summary>
        public static string CheckName(string name, bool requireAllowedExtension = true)
        {
            name = Path.GetFileName(name?.Trim() ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(Path.GetFileNameWithoutExtension(name)))
                throw new BadRequestException("A file needs a name.");
            if (name.Length > 255)
                throw new BadRequestException("A file name can be at most 255 characters.");
            if (name.Any(c => char.IsControl(c) || Path.GetInvalidFileNameChars().Contains(c)))
                throw new BadRequestException($"{name} has a character a file name cannot hold.");
            var extension = Path.GetExtension(name);
            if (requireAllowedExtension && !AllowedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
                throw new BadRequestException($"Player accepts only {string.Join(", ", AllowedExtensions)} files, not {(string.IsNullOrEmpty(extension) ? "a file with no extension" : extension)}.");
            return name;
        }

        private Task<List<ViewModels.PlayerFile>> ListAsync(Guid mselId, CancellationToken ct) =>
            _context.PlayerFiles
                .AsNoTracking()
                .Where(f => f.MselId == mselId)
                .OrderBy(f => f.Name)
                .Select(f => new ViewModels.PlayerFile
                {
                    Id = f.Id,
                    MselId = f.MselId,
                    Name = f.Name,
                    ContentType = f.ContentType,
                    Size = f.Size,
                    TeamIds = f.PlayerFileTeams.Select(t => t.TeamId).ToList(),
                    DateCreated = f.DateCreated,
                    DateModified = f.DateModified,
                    CreatedBy = f.CreatedBy,
                    ModifiedBy = f.ModifiedBy,
                })
                .ToListAsync(ct);

        // every file goes to at least one team, as Player requires, and only to the MSEL's own teams
        private async Task<HashSet<Guid>> CheckTeamsAsync(Guid mselId, IEnumerable<Guid> requested, CancellationToken ct)
        {
            var teamIds = (requested ?? []).ToHashSet();
            if (teamIds.Count == 0)
                throw new BadRequestException("Give the file to at least one team.");
            var mselTeams = await _context.Teams.Where(t => t.MselId == mselId && teamIds.Contains(t.Id)).CountAsync(ct);
            if (mselTeams != teamIds.Count)
                throw new BadRequestException("A file can be given only to the MSEL's own teams.");
            return teamIds;
        }

        // those who can read the MSEL's Player applications, as in PlayerApplicationService.GetByMselAsync
        private async Task CheckReaderAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct)
        {
            var msel = await _context.Msels.AsNoTracking()
                .Where(m => m.Id == mselId)
                .Select(m => new { m.IsTemplate })
                .SingleOrDefaultAsync(ct)
                ?? throw new EntityNotFoundException<MselEntity>();
            if (!hasSystemPermission && !msel.IsTemplate && !await MselViewRequirement.IsMet(_user.GetId(), mselId, _context))
                throw new ForbiddenException();
        }

        // those who can change the MSEL's Player applications, as in PlayerApplicationService.CreateAsync, under the
        // integrations' lock: a file added to a pushed MSEL would never reach its view
        private async Task<MselEntity> GetEditableMselAsync(Guid mselId, bool hasSystemPermission, CancellationToken ct)
        {
            var msel = await _context.Msels.SingleOrDefaultAsync(m => m.Id == mselId, ct)
                ?? throw new EntityNotFoundException<MselEntity>();
            if (!hasSystemPermission && !await MselOwnerRequirement.IsMet(_user.GetId(), mselId, _context))
                throw new ForbiddenException();
            if (MselService.HasIntegrations(msel))
                throw new ConflictException("The MSEL's Player files cannot be changed while the MSEL is pushed, or is being pushed or pulled. Remove Integrations first.");
            return msel;
        }
    }
}
