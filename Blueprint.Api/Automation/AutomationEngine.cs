// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Blueprint.Api.Data;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Blueprint.Api.Automation
{
    /// <summary>
    /// What this API instance is working on: the runs it holds, by id, with the token that cancels each, and a signal
    /// that wakes the dispatcher early when there is new work.
    /// </summary>
    public class AutomationRunRegistry
    {
        private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _running = new();
        private readonly SemaphoreSlim _wake = new(0, int.MaxValue);

        /// <summary>This instance's name on the runs it holds.</summary>
        public string InstanceId { get; } = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";

        public CancellationTokenSource Register(Guid runId, CancellationToken stopping)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            _running[runId] = cts;
            return cts;
        }

        public void Unregister(Guid runId) => _running.TryRemove(runId, out _);

        private readonly object _sweepLock = new();
        private DateTime _nextSweep = DateTime.MinValue;

        /// <summary>
        /// True on the first ask, then once each <paramref name="every"/>: when the scheduler looks at every deployed MSEL
        /// to move on, not only those it gave runs on that tick.
        /// </summary>
        public bool SweepDue(DateTime now, TimeSpan every)
        {
            lock (_sweepLock)
            {
                if (now < _nextSweep)
                    return false;
                _nextSweep = now + every;
                return true;
            }
        }

        /// <summary>Cancels a run this instance is working; false when it is not working it.</summary>
        public bool TryCancel(Guid runId)
        {
            if (!_running.TryGetValue(runId, out var cts))
                return false;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            return true;
        }

        public void Wake() => _wake.Release();

        /// <summary>Waits for <paramref name="interval"/> or a <see cref="Wake"/>, whichever is first.</summary>
        public async Task WaitAsync(TimeSpan interval, TimeProvider time, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(interval);
            try
            {
                await _wake.WaitAsync(timeout.Token);
                // a burst of wakes needs one tick
                while (_wake.CurrentCount > 0 && _wake.Wait(0)) { }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
        }
    }

    /// <summary>
    /// The scheduling half of the engine, one database pass at a time: makes the runs tasks at their event time are due,
    /// takes over runs an instance that stopped was holding, claims runs that are due for this instance, and keeps the
    /// test history short. Every change of a run's status that a client should see is a tracked save, so it is broadcast.
    /// </summary>
    public class AutomationScheduler
    {
        private readonly BlueprintContext _db;
        private readonly AutomationRunRegistry _registry;
        private readonly IOptionsMonitor<AutomationOptions> _options;
        private readonly TimeProvider _time;
        private readonly ILogger<AutomationScheduler> _logger;

        private readonly IServiceScopeFactory _scopeFactory;

        public AutomationScheduler(BlueprintContext db, AutomationRunRegistry registry, IOptionsMonitor<AutomationOptions> options,
            TimeProvider time, ILogger<AutomationScheduler> logger, IServiceScopeFactory scopeFactory = null)
        {
            _db = db;
            _registry = registry;
            _options = options;
            _time = time;
            _logger = logger;
            _scopeFactory = scopeFactory;
        }

        private DateTime Now => _time.GetUtcNow().UtcDateTime;

        /// <summary>How often the scheduler looks at every deployed MSEL to move on.</summary>
        public static readonly TimeSpan AdvanceSweepInterval = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Makes a run for each enabled At Event Time task of a deployed, unpaused MSEL whose time has come and that has no
        /// scheduled run in its current MSEL run. One that is later than the grace period is recorded as skipped instead.
        /// One run by hand since its time (a run due then), as a facilitator may while automation is paused, has had its run,
        /// and gets none.
        /// A MSEL with scheduled runs moves on to the groups they are in, when its groups run on their own
        /// (AutomationDeployment.AdvanceAsync). Those given runs on a tick are looked at on that tick, and every such MSEL
        /// on the first tick and every <see cref="AdvanceSweepInterval"/> after, so a move a failure, a restart, a hand
        /// start or a resume left to make is made then, without reading every deployed MSEL's timeline on each tick.
        /// </summary>
        public async Task<int> ScheduleAsync(CancellationToken ct)
        {
            var now = Now;
            var scheduled = new HashSet<Guid>();
            var due = await _db.AutomationTasks
                .AsNoTracking()
                .Where(t => t.Enabled && t.TriggerCondition == AutomationTrigger.AtEventTime)
                .Where(t => t.Msel.Status == MselItemStatus.Deployed && !t.Msel.AutomationPaused)
                // only the tasks whose time has come: the rest are read again on a later tick
                .Where(t => t.Msel.StartTime.AddSeconds(t.ScenarioEvent.DeltaSeconds) <= now)
                // the MSEL run the automation belongs to: the MSEL's Active run
                .Select(t => new
                {
                    Task = t,
                    t.Msel.StartTime,
                    MselRunId = _db.MselRuns
                        .Where(r => r.MselId == t.MselId && r.Status == MselRunStatus.Active)
                        .OrderByDescending(r => r.DateCreated)
                        .Select(r => (Guid?)r.Id)
                        .FirstOrDefault(),
                    t.Msel.PlayerViewId,
                    t.ScenarioEvent.DeltaSeconds,
                })
                .Where(x => x.MselRunId != null)
                .Where(x => !_db.AutomationRuns.Any(r => r.AutomationTaskId == x.Task.Id && r.MselRunId == x.MselRunId &&
                    (r.Source == AutomationRunSource.Schedule ||
                     (r.Kind == AutomationRunKind.Exercise && r.DueAt >= x.StartTime.AddSeconds(x.DeltaSeconds)))))
                .ToListAsync(ct);
            var grace = TimeSpan.FromSeconds(Math.Max(0, _options.CurrentValue.MissedScheduleGraceSeconds));
            var made = 0;
            foreach (var item in due)
            {
                var at = DateTime.SpecifyKind(item.StartTime, DateTimeKind.Utc).AddSeconds(item.DeltaSeconds);
                if (at > now)
                    continue;
                var run = AutomationRuns.New(item.Task, item.Task.MselId, AutomationRunKind.Exercise, AutomationRunSource.Schedule,
                    at.AddSeconds(Math.Max(0, item.Task.DelaySeconds)), item.MselRunId, item.PlayerViewId, null);
                await using var transaction = await _db.Database.BeginTransactionAsync(ct);
                // as every path that runs a task: not while it is already going, nor again once a run-once task succeeded
                await AutomationRuns.LockTasksAsync(_db, new[] { item.Task.Id }, ct);
                // a run by hand since its time is its run, even one made after the list was read: the task's lock orders them
                if (await _db.AutomationRuns.AnyAsync(r => r.AutomationTaskId == item.Task.Id && r.MselRunId == item.MselRunId &&
                        r.Kind == AutomationRunKind.Exercise && r.DueAt >= at, ct))
                    continue;
                var why = await AutomationRuns.WhyNotRunAsync(_db, item.Task, item.MselRunId, ct);
                if (now - at > grace)
                {
                    run.Status = AutomationStatus.Skipped;
                    run.EndedAt = now;
                    run.StatusDetail = $"Its time, {at:u}, had passed by {Math.Floor((now - at).TotalSeconds)} s when Blueprint could run it.";
                }
                else if (why != null)
                {
                    run.Status = AutomationStatus.Skipped;
                    run.EndedAt = now;
                    run.StatusDetail = $"{item.Task.Name} {why} at its event time, so it was not run again.";
                }
                if (AutomationRuns.IsFinal(run.Status))
                    AutomationRuns.ClearSecrets(run);
                _db.AutomationRuns.Add(run);
                try
                {
                    await _db.SaveChangesAsync(ct);
                    await transaction.CommitAsync(ct);
                    made++;
                    scheduled.Add(item.Task.MselId);
                }
                catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
                {
                    // another instance scheduled it first
                    _db.Entry(run).State = EntityState.Detached;
                    scheduled.Add(item.Task.MselId);
                }
            }
            // the groups whose tasks are scheduled have begun: a MSEL whose groups run on their own moves on to them
            var sweep = _registry.SweepDue(now, AdvanceSweepInterval);
            if (!sweep && scheduled.Count == 0)
                return made;
            var advancing = await _db.Msels
                .AsNoTracking()
                .Where(m => m.Status == MselItemStatus.Deployed && !m.AutomationPaused)
                .Where(m => sweep || scheduled.Contains(m.Id))
                .Select(m => new
                {
                    m.Id,
                    MselRunId = _db.MselRuns
                        .Where(r => r.MselId == m.Id && r.Status == MselRunStatus.Active)
                        .OrderByDescending(r => r.DateCreated)
                        .Select(r => (Guid?)r.Id)
                        .FirstOrDefault(),
                })
                .Where(x => x.MselRunId != null &&
                    _db.AutomationRuns.Any(r => r.MselRunId == x.MselRunId && r.Source == AutomationRunSource.Schedule))
                .ToListAsync(ct);
            foreach (var x in advancing)
            {
                var mselId = x.Id;
                try
                {
                    await AutomationDeployment.AdvanceAsync(_db, mselId, x.MselRunId.Value, now, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Moving MSEL {MselId} on to the group its scheduled tasks are in failed", mselId);
                }
            }
            return made;
        }

        /// <summary>
        /// Takes back runs an instance held past its lease. A run that was only queued is due again. A run that was
        /// running is an error, and is not run again: its action may have taken effect, and powering a VM off or
        /// sending an email twice is not safe.
        /// </summary>
        public async Task<int> RecoverAsync(CancellationToken ct)
        {
            var now = Now;
            var requeued = await _db.AutomationRuns
                .Where(r => r.Status == AutomationStatus.Queued && r.LeaseUntil < now)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Status, AutomationStatus.Pending)
                    .SetProperty(r => r.LeaseOwner, (string)null)
                    .SetProperty(r => r.LeaseUntil, (DateTime?)null), ct);
            // the stale runs' rows are held while they are written, so a worker that ends one meanwhile is not written over
            await using var transaction = await _db.Database.BeginTransactionAsync(ct);
            var staleIds = await _db.AutomationRuns
                .Where(r => r.Status == AutomationStatus.Running && r.LeaseUntil < now)
                .Select(r => r.Id)
                .ToListAsync(ct);
            await AutomationRuns.LockRunsAsync(_db, staleIds, ct);
            var stale = await _db.AutomationRuns
                .Include(r => r.Results)
                .Where(r => staleIds.Contains(r.Id) && r.Status == AutomationStatus.Running && r.LeaseUntil < now)
                .ToListAsync(ct);
            foreach (var run in stale)
            {
                const string detail = "Blueprint stopped while this task ran, so whether it took effect is not known.";
                foreach (var result in run.Results.Where(r => !AutomationRuns.IsFinal(r.Status)))
                {
                    result.Status = AutomationStatus.Error;
                    result.ActualOutput = detail;
                    result.StatusAt = now;
                }
                run.Status = AutomationStatus.Error;
                run.StatusDetail = detail;
                run.EndedAt = now;
                AutomationRuns.ClearSecrets(run);
                run.LeaseOwner = null;
                run.LeaseUntil = null;
                // an Error triggers no task, but a group start goes on to its next task, as it does after any outcome
                _db.AutomationRuns.AddRange(await AutomationChainer.NextRunsAsync(_db, run, AutomationStatus.Error, now, ct));
            }
            if (stale.Count > 0)
                await _db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            if (stale.Count > 0)
                _registry.Wake();
            // the exercise's record of each run that ended this way, as the executor makes for the runs it ends
            foreach (var run in stale.Where(r => r.Kind == AutomationRunKind.Exercise && r.AutomationTaskId != null))
                await RecordEndedAsync(run.Id, ct);
            return requeued + stale.Count;
        }

        private async Task RecordEndedAsync(Guid runId, CancellationToken ct)
        {
            if (_scopeFactory == null)
                return;
            try
            {
                using var scope = _scopeFactory.CreateScope();
                await scope.ServiceProvider.GetRequiredService<Services.IXApiService>().AutomationRunEndedAsync(runId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "The xAPI statement of recovered automation run {RunId} could not be made", runId);
            }
        }

        /// <summary>Ends the pending runs a cancel was asked for, and claims up to <paramref name="capacity"/> due runs for this instance.</summary>
        public async Task<IReadOnlyList<Guid>> ClaimAsync(int capacity, CancellationToken ct)
        {
            var now = Now;
            var cancelIds = await _db.AutomationRuns
                .Where(r => r.Status == AutomationStatus.Pending && r.CancelRequested)
                .Select(r => r.Id)
                .ToListAsync(ct);
            if (cancelIds.Count > 0)
            {
                await using var transaction = await _db.Database.BeginTransactionAsync(ct);
                await AutomationRuns.LockRunsAsync(_db, cancelIds, ct);
                var cancelled = await _db.AutomationRuns
                    .Where(r => cancelIds.Contains(r.Id) && r.Status == AutomationStatus.Pending && r.CancelRequested)
                    .ToListAsync(ct);
                foreach (var run in cancelled)
                {
                    run.Status = AutomationStatus.Cancelled;
                    run.EndedAt = now;
                    run.StatusDetail ??= "Cancelled before it started.";
                    AutomationRuns.ClearSecrets(run);
                }
                await _db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
            }
            if (capacity <= 0)
                return Array.Empty<Guid>();

            // a paused MSEL's scheduled runs wait, whether due at their time or between iterations; what a facilitator
            // runs, and the tasks it triggers, go ahead
            var candidates = await _db.AutomationRuns
                .Where(r => r.Status == AutomationStatus.Pending && r.DueAt <= now && !r.CancelRequested)
                .Where(r => r.Source != AutomationRunSource.Schedule || !_db.Msels.Any(m => m.Id == r.MselId && m.AutomationPaused))
                .OrderBy(r => r.DueAt)
                .Select(r => r.Id)
                .Take(capacity)
                .ToListAsync(ct);
            var leaseUntil = now.AddSeconds(Math.Max(5, _options.CurrentValue.LeaseSeconds));
            var claimed = new List<Guid>();
            foreach (var id in candidates)
            {
                var owner = _registry.InstanceId;
                var won = await _db.AutomationRuns
                    .Where(r => r.Id == id && r.Status == AutomationStatus.Pending && !r.CancelRequested)
                    // a pause committed since the candidates were read holds a scheduled run still
                    .Where(r => r.Source != AutomationRunSource.Schedule || !_db.Msels.Any(m => m.Id == r.MselId && m.AutomationPaused))
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(r => r.Status, AutomationStatus.Queued)
                        .SetProperty(r => r.LeaseOwner, owner)
                        .SetProperty(r => r.LeaseUntil, leaseUntil), ct);
                if (won == 1)
                    claimed.Add(id);
            }
            return claimed;
        }

        /// <summary>
        /// Keeps each task's newest test runs, as many as Automation:TestRunsKeptPerTask says, and as many tests of drafts
        /// per scenario event.
        /// </summary>
        public async Task<int> RetainAsync(CancellationToken ct)
        {
            var keep = Math.Max(1, _options.CurrentValue.TestRunsKeptPerTask);
            var tasks = await _db.AutomationRuns
                .Where(r => r.Kind == AutomationRunKind.Test && r.AutomationTaskId != null)
                .GroupBy(r => r.AutomationTaskId)
                .Where(g => g.Count() > keep)
                .Select(g => g.Key)
                .ToListAsync(ct);
            var removed = 0;
            foreach (var taskId in tasks)
            {
                var old = await _db.AutomationRuns
                    .Where(r => r.Kind == AutomationRunKind.Test && r.AutomationTaskId == taskId)
                    .OrderByDescending(r => r.DateCreated)
                    .Skip(keep)
                    .Where(r => r.Status != AutomationStatus.Running && r.Status != AutomationStatus.Queued)
                    .ToListAsync(ct);
                _db.AutomationRuns.RemoveRange(old);
                removed += old.Count;
            }
            // tests of a task that was not saved yet are kept per scenario event
            var events = await _db.AutomationRuns
                .Where(r => r.Kind == AutomationRunKind.Test && r.AutomationTaskId == null && r.ScenarioEventId != null)
                .GroupBy(r => r.ScenarioEventId)
                .Where(g => g.Count() > keep)
                .Select(g => g.Key)
                .ToListAsync(ct);
            foreach (var eventId in events)
            {
                var old = await _db.AutomationRuns
                    .Where(r => r.Kind == AutomationRunKind.Test && r.AutomationTaskId == null && r.ScenarioEventId == eventId)
                    .OrderByDescending(r => r.DateCreated)
                    .Skip(keep)
                    .Where(r => r.Status != AutomationStatus.Running && r.Status != AutomationStatus.Queued)
                    .ToListAsync(ct);
                _db.AutomationRuns.RemoveRange(old);
                removed += old.Count;
            }
            if (removed > 0)
                await _db.SaveChangesAsync(ct);
            return removed;
        }
    }

    /// <summary>
    /// Runs automation tasks: one tick every Automation:SchedulerIntervalSeconds, or as soon as a run is made, with up to
    /// Automation:MaxConcurrentRuns runs at once on this instance. The database is the source of truth: a run is claimed
    /// with a conditional update and a lease, so several instances can share the work, and a run whose instance stopped
    /// is taken over when its lease runs out.
    /// </summary>
    public class AutomationDispatcher : BackgroundService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly AutomationRunRegistry _registry;
        private readonly IOptionsMonitor<AutomationOptions> _options;
        private readonly TimeProvider _time;
        private readonly ILogger<AutomationDispatcher> _logger;
        private readonly Channel<Guid> _work = Channel.CreateUnbounded<Guid>();
        private int _inFlight;
        private DateTime _nextRetention;

        public AutomationDispatcher(IServiceScopeFactory scopeFactory, AutomationRunRegistry registry, IOptionsMonitor<AutomationOptions> options,
            TimeProvider time, ILogger<AutomationDispatcher> logger)
        {
            _scopeFactory = scopeFactory;
            _registry = registry;
            _options = options;
            _time = time;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (!_options.CurrentValue.WorkerEnabled)
            {
                _logger.LogInformation("Automation:WorkerEnabled is false, so this instance runs no automation tasks.");
                return;
            }
            var workers = Enumerable.Range(0, Math.Max(1, _options.CurrentValue.MaxConcurrentRuns))
                .Select(_ => Task.Run(() => WorkAsync(stoppingToken), stoppingToken))
                .ToList();
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await TickAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "An automation tick failed");
                }
                await _registry.WaitAsync(TimeSpan.FromSeconds(Math.Max(1, _options.CurrentValue.SchedulerIntervalSeconds)), _time, stoppingToken);
            }
            _work.Writer.TryComplete();
            await Task.WhenAll(workers.Select(w => w.ContinueWith(_ => { }, TaskScheduler.Default)));
        }

        private async Task TickAsync(CancellationToken ct)
        {
            using var scope = _scopeFactory.CreateScope();
            var scheduler = scope.ServiceProvider.GetRequiredService<AutomationScheduler>();
            await scheduler.ScheduleAsync(ct);
            await scheduler.RecoverAsync(ct);
            var capacity = Math.Max(1, _options.CurrentValue.MaxConcurrentRuns) - Volatile.Read(ref _inFlight) - _work.Reader.Count;
            foreach (var id in await scheduler.ClaimAsync(capacity, ct))
                await _work.Writer.WriteAsync(id, ct);
            if (_time.GetUtcNow().UtcDateTime >= _nextRetention)
            {
                _nextRetention = _time.GetUtcNow().UtcDateTime.AddMinutes(1);
                await scheduler.RetainAsync(ct);
            }
        }

        private async Task WorkAsync(CancellationToken ct)
        {
            await foreach (var runId in _work.Reader.ReadAllAsync(ct))
            {
                Interlocked.Increment(ref _inFlight);
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<IAutomationRunExecutor>().ExecuteIterationAsync(runId, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Automation run {RunId} failed to run", runId);
                }
                finally
                {
                    Interlocked.Decrement(ref _inFlight);
                    _registry.Wake();
                }
            }
        }
    }
}
