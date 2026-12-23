// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Blueprint.Api.Automation;
using Blueprint.Api.Data;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Infrastructure.Authorization;
using Blueprint.Api.Infrastructure.Exceptions;
using Blueprint.Api.Infrastructure.Extensions;
using Blueprint.Api.Infrastructure.Mappings;
using Blueprint.Api.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Blueprint.Api.Services
{
    /// <summary>
    /// Running a deployed MSEL from the Facilitator View: where it is, starting a move or a group, and pausing its
    /// scheduled automation. Starting a move or group is what Steamfitter's manual "Move Change" and "Inject Change"
    /// tasks did: it moves the MSEL's CITE evaluation and Gallery exhibit, as Blueprint's service account, then runs the
    /// manual tasks the facilitator chose, one after another.
    /// </summary>
    public interface IMselExecutionService
    {
        Task<MselExecution> GetAsync(Guid mselId, bool hasViewMsels, CancellationToken ct);
        Task<MselAdvanceResult> StartMoveAsync(Guid mselId, int moveNumber, MselAdvanceForm form, bool hasEditMsels, CancellationToken ct);
        Task<MselAdvanceResult> StartGroupAsync(Guid mselId, int moveNumber, int groupNumber, MselAdvanceForm form, bool hasEditMsels, CancellationToken ct);
        Task<MselExecution> SetPausedAsync(Guid mselId, bool paused, bool hasEditMsels, CancellationToken ct);
    }

    public class MselExecutionService : IMselExecutionService
    {
        private readonly BlueprintContext _context;
        private readonly ClaimsPrincipal _user;
        private readonly IAutomationClientFactory _clients;
        private readonly AutomationRunRegistry _registry;
        private readonly TimeProvider _time;
        private readonly IOptionsMonitor<AutomationOptions> _options;
        private readonly ILogger<MselExecutionService> _logger;

        public MselExecutionService(BlueprintContext context, IPrincipal user, IAutomationClientFactory clients,
            AutomationRunRegistry registry, TimeProvider time, IOptionsMonitor<AutomationOptions> options, ILogger<MselExecutionService> logger)
        {
            _options = options;
            _context = context;
            _user = user as ClaimsPrincipal;
            _clients = clients;
            _registry = registry;
            _time = time;
            _logger = logger;
        }

        private DateTime Now => _time.GetUtcNow().UtcDateTime;
        private Guid UserId => _user.GetId();

        public async Task<MselExecution> GetAsync(Guid mselId, bool hasViewMsels, CancellationToken ct)
        {
            var msel = await _context.Msels.AsNoTracking().SingleOrDefaultAsync(m => m.Id == mselId, ct)
                ?? throw new EntityNotFoundException<MselEntity>($"MSEL not found {mselId}.");
            if (!hasViewMsels && !await MselFacilitatorViewRequirement.IsMet(UserId, mselId, _context))
                throw new ForbiddenException();
            return await ExecutionAsync(msel, ct);
        }

        public Task<MselAdvanceResult> StartMoveAsync(Guid mselId, int moveNumber, MselAdvanceForm form, bool hasEditMsels, CancellationToken ct) =>
            AdvanceAsync(mselId, moveNumber, 0, true, form, hasEditMsels, ct);

        public Task<MselAdvanceResult> StartGroupAsync(Guid mselId, int moveNumber, int groupNumber, MselAdvanceForm form, bool hasEditMsels, CancellationToken ct) =>
            AdvanceAsync(mselId, moveNumber, groupNumber, false, form, hasEditMsels, ct);

        public async Task<MselExecution> SetPausedAsync(Guid mselId, bool paused, bool hasEditMsels, CancellationToken ct)
        {
            var (msel, _) = await RequireFacilitatorOfDeployedAsync(mselId, hasEditMsels, ct);
            msel.AutomationPaused = paused;
            msel.ModifiedBy = UserId;
            await _context.SaveChangesAsync(ct);
            return await ExecutionAsync(msel, ct);
        }

        private async Task<MselAdvanceResult> AdvanceAsync(Guid mselId, int moveNumber, int groupNumber, bool isMove,
            MselAdvanceForm form, bool hasEditMsels, CancellationToken ct)
        {
            var (msel, mselRunId) = await RequireFacilitatorOfDeployedAsync(mselId, hasEditMsels, ct);
            var events = await _context.ScenarioEvents.AsNoTracking().Where(e => e.MselId == mselId).ToListAsync(ct);
            var moves = await _context.Moves.AsNoTracking().Where(m => m.MselId == mselId).ToListAsync(ct);
            if (moves.Count > 0 ? !moves.Any(m => m.MoveNumber == moveNumber) : moveNumber != 0)
                throw new BadRequestException($"The MSEL has no move {moveNumber}.");
            var positions = MselTimeline.Positions(events, moves);
            if (!isMove && groupNumber != 0 && !positions.Values.Any(p => p[0] == moveNumber && p[1] == groupNumber))
                throw new BadRequestException($"Move {moveNumber} has no group {groupNumber}.");

            // the manual tasks to run must be the MSEL's own, enabled, and run by hand
            var taskIds = (form?.RunTaskIds ?? new()).Distinct().ToList();
            var tasks = await _context.AutomationTasks.AsNoTracking().Where(t => taskIds.Contains(t.Id)).ToListAsync(ct);
            var refused = taskIds.Where(id =>
            {
                var task = tasks.SingleOrDefault(t => t.Id == id);
                return task == null || task.MselId != mselId || !task.Enabled || task.TriggerCondition != AutomationTrigger.Manual;
            }).ToList();
            if (refused.Count > 0)
                throw new BadRequestException($"Task {refused[0]} is not an enabled manual task of this MSEL.");

            // One start of a MSEL at a time, from before the integrations are moved until the position is saved: two that
            // overlapped could otherwise leave CITE, Gallery and Blueprint at different moves.
            await using var transaction = await _context.Database.BeginTransactionAsync(ct);
            await HoldStartsAsync(mselId, ct);
            // the MSEL as the start before this one, or a removal of its integrations, left it
            await _context.Entry(msel).ReloadAsync(ct);
            if (await AutomationRuns.CurrentRunIdAsync(_context, mselId, ct) != mselRunId)
                throw new ConflictException("The MSEL is not deployed.");

            // move the integrations the MSEL uses, as Blueprint's service account
            var messages = new List<string>();
            var succeeded = true;
            if (isMove && msel.UseCite && msel.CiteEvaluationId != null)
            {
                try
                {
                    var cite = await _clients.CiteAsync(ct);
                    var evaluation = await cite.SetEvaluationCurrentMoveAsync(msel.CiteEvaluationId.Value, moveNumber, ct);
                    messages.Add($"The CITE evaluation is at move {evaluation.CurrentMoveNumber}.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Moving the CITE evaluation of MSEL {MselId} to move {Move} failed", mselId, moveNumber);
                    messages.Add($"The CITE evaluation could not be moved: {AutomationErrors.Describe(ex)}");
                    succeeded = false;
                }
            }
            if (msel.UseGallery && msel.GalleryExhibitId != null)
            {
                try
                {
                    var gallery = await _clients.GalleryAsync(ct);
                    var exhibit = await gallery.SetExhibitMoveAndInjectAsync(msel.GalleryExhibitId.Value, moveNumber, groupNumber, ct);
                    messages.Add($"The Gallery exhibit is at move {exhibit.CurrentMove}, inject {exhibit.CurrentInject}.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Moving the Gallery exhibit of MSEL {MselId} to {Move}/{Group} failed", mselId, moveNumber, groupNumber);
                    messages.Add($"The Gallery exhibit could not be moved: {AutomationErrors.Describe(ex)}");
                    succeeded = false;
                }
            }
            var label = isMove ? $"Start Move {moveNumber}" : $"Start Move {moveNumber} Group {groupNumber}";
            if (messages.Count == 0)
                messages.Add("The MSEL uses no integration that follows its moves.");

            // a record of the start in the run history; its time is set under the MSEL's lock, below
            var record = new AutomationRunEntity
            {
                Id = Guid.NewGuid(),
                MselId = mselId,
                TaskName = label,
                Action = isMove ? AutomationAction.cite_move_set : AutomationAction.gallery_move_inject_set,
                Kind = AutomationRunKind.Exercise,
                Source = AutomationRunSource.GroupStart,
                MselRunId = mselRunId,
                PlayerViewId = msel.PlayerViewId,
                RequestedBy = UserId,
                TriggerChain = false,
                Status = succeeded ? AutomationStatus.Succeeded : AutomationStatus.Failed,
                StatusDetail = string.Join(" ", messages),
                CurrentIteration = 1,
                CreatedBy = UserId,
            };

            // the chosen manual tasks, one after another, in the order given; a task that is already running, or runs once
            // per MSEL run and has succeeded in this one, is left out, as a run by hand would refuse it. The tasks are
            // held while this is decided, as every path that runs them holds them.
            AutomationRunEntity first = null;
            await AutomationRuns.LockTasksAsync(_context, taskIds, ct);
            // the MSEL's position changes in this transaction
            if (!await AutomationRuns.HoldMselRunAsync(_context, mselId, mselRunId, ct, forChange: true))
                throw new ConflictException("The MSEL is not deployed.");

            // the facilitator's position, read again under the lock, as the scheduler may have moved the MSEL on while
            // the integrations answered. Starting the move and group the MSEL is at, when the integrations refused their
            // start, retries it, so the move and group keep their start time; any other start starts it now.
            await _context.Entry(msel).ReloadAsync(ct);
            var retry = msel.CurrentMoveNumber == moveNumber && msel.CurrentGroupNumber == groupNumber &&
                await AutomationRuns.CurrentStartFailedAsync(_context, mselId, mselRunId, ct);
            var at = Now;
            msel.CurrentMoveNumber = moveNumber;
            msel.CurrentGroupNumber = groupNumber;
            if (!retry)
                msel.CurrentGroupStartedAt = at;
            msel.ModifiedBy = UserId;
            record.DueAt = at;
            record.StartedAt = record.EndedAt = at;
            _context.AutomationRuns.Add(record);

            var ordered = new List<AutomationTaskEntity>();
            foreach (var task in taskIds.Select(id => tasks.Single(t => t.Id == id)))
            {
                var why = await AutomationRuns.WhyNotRunAsync(_context, task, mselRunId, ct);
                if (why != null)
                    messages.Add($"{task.Name} {why}, so it was not run again.");
                else
                    ordered.Add(task);
            }
            record.StatusDetail = string.Join(" ", messages);
            if (ordered.Count > 0)
            {
                first = AutomationRuns.New(ordered[0], mselId, AutomationRunKind.Exercise, AutomationRunSource.GroupStart,
                    at.AddSeconds(Math.Max(0, ordered[0].DelaySeconds)), mselRunId, msel.PlayerViewId, UserId,
                    parentRunId: record.Id, triggerChain: true, followOnTaskIds: ordered.Skip(1).Select(t => t.Id));
                _context.AutomationRuns.Add(first);
            }
            await _context.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            if (first != null)
                _registry.Wake();

            return new MselAdvanceResult
            {
                Execution = await ExecutionAsync(msel, ct),
                Messages = messages,
                Succeeded = succeeded,
                FirstRun = first?.ToAutomationRun(),
            };
        }

        /// <summary>How long a start waits for another start of its MSEL, which is waiting on CITE or Gallery.</summary>
        private const string StartWait = "20s";

        /// <summary>
        /// Waits for any other start of the MSEL to finish, then holds off the next until the transaction ends. It is a
        /// lock of its own, taken before the tasks' and the MSEL's, so while CITE and Gallery answer nothing but another
        /// start waits: the MSEL can still be edited, paused or pulled.
        /// </summary>
        private async Task HoldStartsAsync(Guid mselId, CancellationToken ct)
        {
            await _context.Database.ExecuteSqlRawAsync($"SET LOCAL lock_timeout = '{StartWait}'", ct);
            try
            {
                await _context.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_xact_lock(hashtextextended({"msel-start:" + mselId}, 0))", ct);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
            {
                throw new ConflictException("Another move or group of this MSEL is still being started. Try again once it has.");
            }
            await _context.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout TO DEFAULT", ct);
        }

        /// <summary>The deployed MSEL, tracked, and the MSEL run its automation belongs to now.</summary>
        private async Task<(MselEntity Msel, Guid MselRunId)> RequireFacilitatorOfDeployedAsync(Guid mselId, bool hasEditMsels, CancellationToken ct)
        {
            var msel = await _context.Msels.SingleOrDefaultAsync(m => m.Id == mselId, ct)
                ?? throw new EntityNotFoundException<MselEntity>($"MSEL not found {mselId}.");
            if (!hasEditMsels && !await MselFacilitatorRequirement.IsMet(UserId, mselId, _context))
                throw new ForbiddenException();
            var mselRunId = msel.Status == MselItemStatus.Deployed ? await AutomationRuns.CurrentRunIdAsync(_context, mselId, ct) : null;
            if (mselRunId == null)
                throw new ConflictException("The MSEL is not deployed.");
            return (msel, mselRunId.Value);
        }

        private async Task<MselExecution> ExecutionAsync(MselEntity msel, CancellationToken ct)
        {
            var events = await _context.ScenarioEvents.AsNoTracking().Where(e => e.MselId == msel.Id).ToListAsync(ct);
            var moves = await _context.Moves.AsNoTracking().Where(m => m.MselId == msel.Id).ToListAsync(ct);
            return new MselExecution
            {
                MselId = msel.Id,
                Status = msel.Status,
                MselRunId = await AutomationRuns.CurrentRunIdAsync(_context, msel.Id, ct),
                StartTime = msel.StartTime,
                CurrentMoveNumber = msel.CurrentMoveNumber,
                CurrentGroupNumber = msel.CurrentGroupNumber,
                CurrentGroupStartedAt = msel.CurrentGroupStartedAt,
                AutomationPaused = msel.AutomationPaused,
                MissedScheduleGraceSeconds = Math.Max(0, _options.CurrentValue.MissedScheduleGraceSeconds),
                Positions = MselTimeline.Positions(events, moves)
                    .Select(p => new ScenarioEventPosition { ScenarioEventId = p.Key, MoveNumber = p.Value[0], GroupNumber = p.Value[1] })
                    .ToList(),
            };
        }
    }
}
