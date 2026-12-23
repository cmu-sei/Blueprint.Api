// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Blueprint.Api.Automation;
using Blueprint.Api.Data;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Blueprint.Api.Tests.Automation;

/// <summary>
/// The automation engine over a real database: the scheduler's passes and one iteration of a run at a time, with the
/// actions and the VM listing substituted. The dispatcher only loops over these.
/// </summary>
public class AutomationEngineTests(DatabaseFixture fixture) : DatabaseTestBase(fixture)
{
    private readonly TestClock _clock = new();
    private readonly AutomationRunRegistry _registry = new();
    private readonly IAutomationActionRunner _runner = Substitute.For<IAutomationActionRunner>();
    private readonly IAutomationVmResolver _vms = Substitute.For<IAutomationVmResolver>();
    private AutomationOptions Options { get; } = new() { LeaseSeconds = 60, MissedScheduleGraceSeconds = 300, TestRunsKeptPerTask = 2 };

    private AutomationScheduler Scheduler(BlueprintContext db = null, AutomationRunRegistry registry = null) =>
        new(db ?? Db, registry ?? _registry, AutomationTestOptions.Monitor(Options), _clock, NullLogger<AutomationScheduler>.Instance);

    private AutomationRunExecutor Executor(IAutomationSecretProtector secrets = null)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => NewContext());
        return new AutomationRunExecutor(Db, new AutomationActionCatalog(), _runner, _vms,
            secrets ?? new AutomationSecretProtector(AutomationTestOptions.Automation()), _registry,
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            AutomationTestOptions.Monitor(Options), _clock, NullLogger<AutomationRunExecutor>.Instance);
    }

    // each deployed MSEL's Active run, the MSEL run its automation belongs to
    private readonly Dictionary<Guid, Guid> _runOf = new();

    /// <summary>The MSEL run a deployed MSEL's automation belongs to now.</summary>
    private Guid? RunOf(MselEntity msel) => _runOf.TryGetValue(msel.Id, out var id) ? id : null;

    /// <summary>Ends the MSEL's run, as Remove Integrations does, and deploys it again in a new one.</summary>
    private async Task NewDeployment(MselEntity msel)
    {
        await EndDeployment(msel);
        var run = TestData.MselRun(msel.Id);
        await Seed(run);
        _runOf[msel.Id] = run.Id;
    }

    /// <summary>Ends the MSEL's run, leaving it with none Active.</summary>
    private async Task EndDeployment(MselEntity msel)
    {
        await Db.MselRuns.Where(r => r.MselId == msel.Id && r.Status == MselRunStatus.Active)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, MselRunStatus.Removed), Ct);
        _runOf.Remove(msel.Id);
    }

    /// <summary>A deployed MSEL that started ten minutes ago, in an Active run, with one scenario event at its start.</summary>
    private async Task<(MselEntity Msel, ScenarioEventEntity Event)> Deployed(int deltaSeconds = 0)
    {
        var msel = TestData.Msel(status: MselItemStatus.Deployed);
        msel.PlayerViewId = Guid.NewGuid();
        msel.StartTime = _clock.UtcNow.AddMinutes(-10);
        await Seed(msel);
        await NewDeployment(msel);
        var scenarioEvent = TestData.ScenarioEvent(msel.Id, deltaSeconds);
        await Seed(scenarioEvent);
        return (msel, scenarioEvent);
    }

    private async Task<AutomationRunEntity> Run(AutomationTaskEntity task, MselEntity msel,
        AutomationRunKind kind = AutomationRunKind.Exercise, AutomationRunSource source = AutomationRunSource.Manual, bool triggerChain = true,
        IEnumerable<Guid> followOn = null)
    {
        var run = AutomationRuns.New(task, msel.Id, kind, source, _clock.UtcNow, RunOf(msel), msel.PlayerViewId, Guid.NewGuid(),
            triggerChain: triggerChain, followOnTaskIds: followOn);
        await Seed(run);
        return run;
    }

    /// <summary>Claims what is due and runs one iteration of each claimed run, until nothing is due.</summary>
    private async Task Drain(int passes = 10)
    {
        for (var i = 0; i < passes; i++)
        {
            var claimed = await Scheduler().ClaimAsync(10, Ct);
            if (claimed.Count == 0)
                return;
            foreach (var id in claimed)
                await Execute(id);
        }
    }

    /// <summary>
    /// Runs one iteration over a cold change tracker, as production's fresh scope does: a run seeded through
    /// <c>Db</c> stays tracked with the values it was seeded with.
    /// </summary>
    private async Task Execute(Guid runId, IAutomationSecretProtector secrets = null)
    {
        Db.ChangeTracker.Clear();
        await Executor(secrets).ExecuteIterationAsync(runId, Ct);
        Db.ChangeTracker.Clear();
    }

    private Task<AutomationRunEntity> Stored(Guid runId) =>
        ReadBack(db => db.AutomationRuns.Include(r => r.Results).SingleAsync(r => r.Id == runId, Ct));

    private void Answers(string output, bool? succeeded = null) =>
        _runner.ExecuteAsync(Arg.Any<AutomationActionContext>(), Arg.Any<CancellationToken>()).Returns(new ActionOutcome(output, succeeded));

    // ---------------------------------------------------------------------------------------------
    // scheduling
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Schedule_MakesARun_ForAnAtEventTimeTaskWhoseTimeHasCome()
    {
        var (msel, scenarioEvent) = await Deployed(deltaSeconds: 595);
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id, trigger: AutomationTrigger.AtEventTime);
        task.DelaySeconds = 5;
        await Seed(task);

        Assert.Equal(1, await Scheduler().ScheduleAsync(Ct));

        var run = await ReadBack(db => db.AutomationRuns.SingleAsync(r => r.AutomationTaskId == task.Id, Ct));
        Assert.Equal(AutomationStatus.Pending, run.Status);
        Assert.Equal(AutomationRunSource.Schedule, run.Source);
        Assert.Equal(RunOf(msel), run.MselRunId);
        Assert.Equal(msel.PlayerViewId, run.PlayerViewId);
        Assert.Equal(msel.StartTime.AddSeconds(600), run.DueAt);
    }

    [Fact]
    public async Task Schedule_MakesNothing_BeforeTheTasksTime()
    {
        var (msel, scenarioEvent) = await Deployed(deltaSeconds: 3600);
        await Seed(TestData.AutomationTask(msel.Id, scenarioEvent.Id, trigger: AutomationTrigger.AtEventTime));

        Assert.Equal(0, await Scheduler().ScheduleAsync(Ct));
    }

    [Theory]
    [InlineData("paused")]
    [InlineData("not deployed")]
    [InlineData("no deployment")]
    [InlineData("disabled")]
    [InlineData("manual")]
    public async Task Schedule_MakesNothing_ForATaskItDoesNotRun(string why)
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id, trigger: why == "manual" ? AutomationTrigger.Manual : AutomationTrigger.AtEventTime);
        task.Enabled = why != "disabled";
        await Seed(task);
        await Db.Msels.Where(m => m.Id == msel.Id).ExecuteUpdateAsync(s => s
            .SetProperty(m => m.AutomationPaused, why == "paused")
            .SetProperty(m => m.Status, why == "not deployed" ? MselItemStatus.Approved : MselItemStatus.Deployed), Ct);
        if (why == "no deployment")
            await EndDeployment(msel);

        Assert.Equal(0, await Scheduler().ScheduleAsync(Ct));
    }

    /// <summary>A task runs at its time once per deployment, however many passes or instances schedule it.</summary>
    [Fact]
    public async Task Schedule_FromTwoInstances_MakesOneRun()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id, trigger: AutomationTrigger.AtEventTime);
        await Seed(task);
        await using var other = NewContext();

        var made = await Task.WhenAll(Scheduler().ScheduleAsync(Ct), Scheduler(other, new AutomationRunRegistry()).ScheduleAsync(Ct));
        made = made.Append(await Scheduler().ScheduleAsync(Ct)).ToArray();

        Assert.Equal(1, made.Sum());
        Assert.Equal(1, await ReadBack(db => db.AutomationRuns.CountAsync(r => r.AutomationTaskId == task.Id, Ct)));
    }

    /// <summary>A new deployment runs the task again.</summary>
    [Fact]
    public async Task Schedule_InANewDeployment_MakesAnotherRun()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id, trigger: AutomationTrigger.AtEventTime);
        await Seed(task);
        await Scheduler().ScheduleAsync(Ct);
        await NewDeployment(msel);

        Assert.Equal(1, await Scheduler().ScheduleAsync(Ct));
    }

    /// <summary>
    /// A task a facilitator ran by hand since its time, as they may for one past its time while automation is paused,
    /// has had its run: resuming neither runs it again nor records it skipped, which would hide how it went.
    /// </summary>
    [Theory]
    [InlineData(AutomationStatus.Succeeded)]
    [InlineData(AutomationStatus.Failed)]
    public async Task Schedule_MakesNothing_ForATaskRunByHandSinceItsTime(AutomationStatus status)
    {
        var (msel, scenarioEvent) = await Deployed(deltaSeconds: 0);
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id, trigger: AutomationTrigger.AtEventTime);
        task.Repeatable = true;
        await Seed(task);
        var byHand = await Run(task, msel);
        await Db.AutomationRuns.Where(r => r.Id == byHand.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, status), Ct);

        Assert.Equal(0, await Scheduler().ScheduleAsync(Ct));

        Assert.Equal(1, await ReadBack(db => db.AutomationRuns.CountAsync(r => r.AutomationTaskId == task.Id, Ct)));
    }

    /// <summary>A run by hand before the task's time, or in an earlier deployment, leaves its run at its time.</summary>
    [Theory]
    [InlineData("before its time")]
    [InlineData("earlier deployment")]
    public async Task Schedule_StillRuns_ATaskRunByHandOnlyBeforeItsTime(string when)
    {
        var (msel, scenarioEvent) = await Deployed(deltaSeconds: 300);
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id, trigger: AutomationTrigger.AtEventTime);
        task.Repeatable = true;
        await Seed(task);
        var byHand = await Run(task, msel);
        await Db.AutomationRuns.Where(r => r.Id == byHand.Id).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.Status, AutomationStatus.Succeeded)
            .SetProperty(r => r.DueAt, when == "before its time" ? msel.StartTime.AddSeconds(200) : _clock.UtcNow), Ct);
        if (when == "earlier deployment")
            await NewDeployment(msel);

        Assert.Equal(1, await Scheduler().ScheduleAsync(Ct));
    }

    [Fact]
    public async Task Schedule_ForATaskPastTheGracePeriod_RecordsItSkipped()
    {
        var (msel, scenarioEvent) = await Deployed();
        Options.MissedScheduleGraceSeconds = 60;
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id, trigger: AutomationTrigger.AtEventTime);
        await Seed(task);

        await Scheduler().ScheduleAsync(Ct);

        var run = await ReadBack(db => db.AutomationRuns.SingleAsync(r => r.AutomationTaskId == task.Id, Ct));
        Assert.Equal(AutomationStatus.Skipped, run.Status);
        Assert.NotNull(run.EndedAt);
        Assert.Empty(await Scheduler().ClaimAsync(10, Ct));
    }

    // ---------------------------------------------------------------------------------------------
    // moving on to the groups that run on their own
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// A MSEL deployed ten minutes ago at move 1, group 0, as a push leaves it, with move 1 at its start, an event at
    /// each of <paramref name="eventSeconds"/>, and an At Event Time task on each event whose trigger <paramref
    /// name="triggers"/> does not say otherwise ("manual", or "none" for no task). Two moves when <paramref
    /// name="moveTwoSeconds"/> is given.
    /// </summary>
    private async Task<(MselEntity Msel, ScenarioEventEntity[] Events)> DeployedInGroups(int[] eventSeconds, string[] triggers = null,
        int? moveTwoSeconds = null)
    {
        var (msel, first) = await Deployed(eventSeconds[0]);
        await Db.Msels.Where(m => m.Id == msel.Id).ExecuteUpdateAsync(s => s
            .SetProperty(m => m.CurrentMoveNumber, 1)
            .SetProperty(m => m.CurrentGroupNumber, 0)
            .SetProperty(m => m.CurrentGroupStartedAt, msel.StartTime), Ct);
        await Seed(TestData.Move(msel.Id, moveNumber: 1, deltaSeconds: 0));
        if (moveTwoSeconds is int two)
            await Seed(TestData.Move(msel.Id, moveNumber: 2, deltaSeconds: two));
        var events = new List<ScenarioEventEntity> { first };
        foreach (var seconds in eventSeconds.Skip(1))
        {
            var scenarioEvent = TestData.ScenarioEvent(msel.Id, seconds);
            await Seed(scenarioEvent);
            events.Add(scenarioEvent);
        }
        for (var i = 0; i < events.Count; i++)
        {
            var trigger = triggers?[i] ?? "timed";
            if (trigger != "none")
                await Seed(TestData.AutomationTask(msel.Id, events[i].Id,
                    trigger: trigger == "manual" ? AutomationTrigger.Manual : AutomationTrigger.AtEventTime));
        }
        // the scheduler reads the MSEL as it is now, as production's fresh scope does
        Db.ChangeTracker.Clear();
        return (msel, events.ToArray());
    }

    private Task<MselEntity> StoredMsel(MselEntity msel) => ReadBack(db => db.Msels.SingleAsync(m => m.Id == msel.Id, Ct));

    private async Task AssertAt(MselEntity msel, int move, int group)
    {
        var stored = await StoredMsel(msel);
        Assert.Equal(move, stored.CurrentMoveNumber);
        Assert.Equal(group, stored.CurrentGroupNumber);
    }

    /// <summary>Its timed tasks start the group, so the MSEL is at the latest group whose time has come; not one still to come.</summary>
    [Fact]
    public async Task Schedule_MovesTheMselOn_ToTheLatestGroupThatRunsOnItsOwn()
    {
        var (msel, _) = await DeployedInGroups([0, 120, 300, 900]);

        await Scheduler().ScheduleAsync(Ct);

        await AssertAt(msel, 1, 2);
        Assert.Equal(_clock.UtcNow, (await StoredMsel(msel)).CurrentGroupStartedAt);
    }

    /// <summary>A group with no tasks has nothing to start, so it is passed over.</summary>
    [Fact]
    public async Task Schedule_PassesOverAGroupWithNoTasks()
    {
        var (msel, _) = await DeployedInGroups([0, 120, 300], ["timed", "none", "timed"]);

        await Scheduler().ScheduleAsync(Ct);

        await AssertAt(msel, 1, 2);
    }

    /// <summary>A group with a manual task waits for its start, which runs it, and so does every group after it.</summary>
    [Fact]
    public async Task Schedule_StopsAtAGroupAFacilitatorStarts()
    {
        var (msel, _) = await DeployedInGroups([0, 120, 300, 400], ["timed", "timed", "manual", "timed"]);

        await Scheduler().ScheduleAsync(Ct);

        await AssertAt(msel, 1, 1);
    }

    /// <summary>A start moves the Gallery exhibit to its group, which a group running on its own would not.</summary>
    [Fact]
    public async Task Schedule_DoesNotMoveAMselWhoseGalleryFollowsItsGroups()
    {
        var (msel, _) = await DeployedInGroups([0, 120]);
        await Db.Msels.Where(m => m.Id == msel.Id).ExecuteUpdateAsync(s => s
            .SetProperty(m => m.UseGallery, true)
            .SetProperty(m => m.GalleryExhibitId, Guid.NewGuid()), Ct);

        await Scheduler().ScheduleAsync(Ct);

        await AssertAt(msel, 1, 0);
    }

    /// <summary>Starting a move moves the CITE evaluation, so with CITE a new move waits for its start; without, it runs on its own.</summary>
    [Theory]
    [InlineData(false, 2, 0)]
    [InlineData(true, 1, 1)]
    public async Task Schedule_MovesOnToANewMove_OnlyWhenCiteDoesNotFollowTheMoves(bool cite, int move, int group)
    {
        var (msel, _) = await DeployedInGroups([0, 120, 300], moveTwoSeconds: 300);
        if (cite)
            await Db.Msels.Where(m => m.Id == msel.Id).ExecuteUpdateAsync(s => s
                .SetProperty(m => m.UseCite, true)
                .SetProperty(m => m.CiteEvaluationId, Guid.NewGuid()), Ct);

        await Scheduler().ScheduleAsync(Ct);

        await AssertAt(msel, move, group);
    }

    /// <summary>
    /// A push leaves a MSEL whose first move is move 1 at move 0, before it. The MSEL moves on to move 1 by itself only
    /// when move 1 runs on its own: with a manual task, or CITE following the moves, it waits for Start Move 1.
    /// </summary>
    [Theory]
    [InlineData("timed", false, 1)]
    [InlineData("manual", false, 0)]
    [InlineData("timed", true, 0)]
    public async Task Schedule_FromMoveZero_StartsAFirstMoveNumberedOne_OnlyWhenItRunsOnItsOwn(string trigger, bool cite, int move)
    {
        var (msel, _) = await DeployedInGroups([0, 120], [trigger, "timed"]);
        await Db.Msels.Where(m => m.Id == msel.Id).ExecuteUpdateAsync(s => s
            .SetProperty(m => m.CurrentMoveNumber, 0)
            .SetProperty(m => m.UseCite, cite)
            .SetProperty(m => m.CiteEvaluationId, cite ? Guid.NewGuid() : null), Ct);

        await Scheduler().ScheduleAsync(Ct);

        await AssertAt(msel, move, move == 1 ? 1 : 0);
    }

    /// <summary>A facilitator who started a later group keeps the MSEL there when an earlier group's tasks come due.</summary>
    [Fact]
    public async Task Schedule_NeverMovesTheMselBack()
    {
        var (msel, _) = await DeployedInGroups([0, 120, 300]);
        await Db.Msels.Where(m => m.Id == msel.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.CurrentGroupNumber, 2), Ct);

        await Scheduler().ScheduleAsync(Ct);

        await AssertAt(msel, 1, 2);
    }

    /// <summary>A tick that made the runs but stopped before moving the MSEL, as at a restart, is made good by a later one.</summary>
    [Fact]
    public async Task Schedule_MovesTheMselOn_ForRunsAnEarlierTickMade()
    {
        var (msel, _) = await DeployedInGroups([0, 120, 300]);
        foreach (var task in await ReadBack(db => db.AutomationTasks.Where(t => t.MselId == msel.Id).ToListAsync(Ct)))
            await Run(task, msel, source: AutomationRunSource.Schedule);
        Db.ChangeTracker.Clear();

        Assert.Equal(0, await Scheduler().ScheduleAsync(Ct));

        await AssertAt(msel, 1, 2);
    }

    /// <summary>
    /// A MSEL given no runs on a tick is looked at again only every sweep, so the scheduler doesn't read every deployed
    /// MSEL's timeline on each tick; the sweep still moves it on.
    /// </summary>
    [Fact]
    public async Task Schedule_MovesOnAMselItGaveNoRuns_OnlyAtTheNextSweep()
    {
        var (msel, _) = await DeployedInGroups([0, 120, 300]);
        foreach (var task in await ReadBack(db => db.AutomationTasks.Where(t => t.MselId == msel.Id).ToListAsync(Ct)))
            await Run(task, msel, source: AutomationRunSource.Schedule);
        Db.ChangeTracker.Clear();
        // an earlier tick swept
        Assert.True(_registry.SweepDue(_clock.UtcNow, AutomationScheduler.AdvanceSweepInterval));

        await Scheduler().ScheduleAsync(Ct);
        await AssertAt(msel, 1, 0);

        _clock.Advance(AutomationScheduler.AdvanceSweepInterval);
        await Scheduler().ScheduleAsync(Ct);
        await AssertAt(msel, 1, 2);
    }

    /// <summary>
    /// A start the integrations refused holds the MSEL at its group until it is retried, so its Retry stays on that
    /// group. One refused before the MSEL's position began is not that group's, and holds nothing.
    /// </summary>
    [Theory]
    [InlineData(0, 0)]
    [InlineData(-60, 1)]
    public async Task Schedule_HoldsTheMsel_AtAStartTheIntegrationsRefused(int secondsFromThePositionsStart, int group)
    {
        var (msel, _) = await DeployedInGroups([0, 120]);
        var at = msel.StartTime.AddSeconds(secondsFromThePositionsStart);
        await Seed(new AutomationRunEntity
        {
            Id = Guid.NewGuid(),
            MselId = msel.Id,
            TaskName = "Start Move 1",
            Action = AutomationAction.cite_move_set,
            Kind = AutomationRunKind.Exercise,
            Source = AutomationRunSource.GroupStart,
            MselRunId = RunOf(msel),
            Status = AutomationStatus.Failed,
            CurrentIteration = 1,
            DueAt = at,
            StartedAt = at,
            EndedAt = at,
        });
        Db.ChangeTracker.Clear();

        await Scheduler().ScheduleAsync(Ct);

        await AssertAt(msel, 1, group);
    }

    /// <summary>The position moves when tasks are scheduled: with none due, as before the first group's time, it stays.</summary>
    [Fact]
    public async Task Schedule_LeavesTheMsel_WhenNoTaskIsDue()
    {
        var (msel, _) = await DeployedInGroups([0, 900], ["none", "timed"]);

        Assert.Equal(0, await Scheduler().ScheduleAsync(Ct));

        await AssertAt(msel, 1, 0);
    }

    // ---------------------------------------------------------------------------------------------
    // claiming and recovering
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Claim_TakesADueRunOnce_AcrossInstances()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        await Seed(task);
        var run = await Run(task, msel);
        await using var other = NewContext();

        var claims = await Task.WhenAll(Scheduler().ClaimAsync(10, Ct), Scheduler(other, new AutomationRunRegistry()).ClaimAsync(10, Ct));

        Assert.Equal([run.Id], claims.SelectMany(c => c));
        var stored = await Stored(run.Id);
        Assert.Equal(AutomationStatus.Queued, stored.Status);
        Assert.NotNull(stored.LeaseOwner);
    }

    [Fact]
    public async Task Claim_LeavesARunThatIsNotDueYet()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        await Seed(task);
        var run = await Run(task, msel);
        await Db.AutomationRuns.Where(r => r.Id == run.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.DueAt, _clock.UtcNow.AddMinutes(1)), Ct);

        Assert.Empty(await Scheduler().ClaimAsync(10, Ct));
    }

    [Fact]
    public async Task Recover_QueuesAgain_ARunAStoppedInstanceHadOnlyQueued()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        await Seed(task);
        var run = await Run(task, msel);
        await Scheduler(registry: new AutomationRunRegistry()).ClaimAsync(10, Ct);
        _clock.Advance(TimeSpan.FromMinutes(5));

        await Scheduler().RecoverAsync(Ct);

        Assert.Equal(AutomationStatus.Pending, (await Stored(run.Id)).Status);
        Assert.Equal([run.Id], await Scheduler().ClaimAsync(10, Ct));
    }

    /// <summary>A run that was running when its instance stopped may have taken effect, so it is not run again.</summary>
    [Fact]
    public async Task Recover_RecordsAnError_ForARunAStoppedInstanceWasRunning_AndTriggersNothing()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        await Seed(task);
        await Seed(TestData.AutomationTask(msel.Id, scenarioEvent.Id, trigger: AutomationTrigger.OnCompletion, triggerTaskId: task.Id));
        var run = await Run(task, msel);
        await Db.AutomationRuns.Where(r => r.Id == run.Id).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.Status, AutomationStatus.Running)
            .SetProperty(r => r.LeaseOwner, "gone")
            .SetProperty(r => r.LeaseUntil, _clock.UtcNow.AddSeconds(-1)), Ct);
        await Seed(new AutomationResultEntity { Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, Status = AutomationStatus.Running });

        await Scheduler().RecoverAsync(Ct);

        var stored = await Stored(run.Id);
        Assert.Equal(AutomationStatus.Error, stored.Status);
        Assert.Equal(AutomationStatus.Error, Assert.Single(stored.Results).Status);
        Assert.Equal(1, await ReadBack(db => db.AutomationRuns.CountAsync(r => r.MselId == msel.Id, Ct)));
    }

    [Fact]
    public async Task Retain_KeepsEachTasksNewestTestRuns()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        await Seed(task);
        var runs = new List<AutomationRunEntity>();
        for (var i = 0; i < 4; i++)
        {
            var run = await Run(task, msel, AutomationRunKind.Test);
            await Db.AutomationRuns.Where(r => r.Id == run.Id).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, AutomationStatus.Succeeded)
                .SetProperty(r => r.DateCreated, _clock.UtcNow.AddMinutes(i)), Ct);
            runs.Add(run);
        }
        var exercise = await Run(task, msel);

        Assert.Equal(2, await Scheduler().RetainAsync(Ct));

        var left = await ReadBack(db => db.AutomationRuns.Where(r => r.AutomationTaskId == task.Id).Select(r => r.Id).ToListAsync(Ct));
        Assert.Equal(new[] { runs[2].Id, runs[3].Id, exercise.Id }.OrderBy(x => x), left.OrderBy(x => x));
    }

    /// <summary>A test of a task that was not saved has no task, so its event's newest are kept.</summary>
    [Fact]
    public async Task Retain_KeepsEachEventsNewestTestsOfDrafts()
    {
        var (msel, scenarioEvent) = await Deployed();
        var draft = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        for (var i = 0; i < 3; i++)
        {
            var run = AutomationRuns.New(draft, msel.Id, AutomationRunKind.Test, AutomationRunSource.Manual, _clock.UtcNow, null, null, null);
            run.AutomationTaskId = null;
            run.Status = AutomationStatus.Succeeded;
            run.DateCreated = _clock.UtcNow.AddMinutes(i);
            await Seed(run);
        }

        Assert.Equal(1, await Scheduler().RetainAsync(Ct));
        Assert.Equal(2, await ReadBack(db => db.AutomationRuns.CountAsync(r => r.ScenarioEventId == scenarioEvent.Id, Ct)));
    }

    // ---------------------------------------------------------------------------------------------
    // running
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task ARun_ThatMatchesItsExpectedOutput_Succeeds()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id, AutomationAction.http_get);
        task.ActionParameters = new() { ["Url"] = "http://cite.example/api" };
        task.ExpectedOutput = "OK";
        await Seed(task);
        var run = await Run(task, msel);
        Answers("all ok");

        await Drain();

        var stored = await Stored(run.Id);
        Assert.Equal(AutomationStatus.Succeeded, stored.Status);
        Assert.NotNull(stored.EndedAt);
        Assert.Null(stored.LeaseOwner);
        var result = Assert.Single(stored.Results);
        Assert.Equal(AutomationStatus.Succeeded, result.Status);
        Assert.Equal("all ok", result.ActualOutput);
        Assert.Null(result.VmId);
    }

    [Fact]
    public async Task ARun_WhoseOutputLacksTheExpectedOutput_Fails()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        task.ExpectedOutput = "beacon started";
        await Seed(task);
        var run = await Run(task, msel);
        Answers("nothing happened");

        await Drain();

        Assert.Equal(AutomationStatus.Failed, (await Stored(run.Id)).Status);
    }

    /// <summary>An action's own verdict wins over the expected output.</summary>
    [Fact]
    public async Task ARun_TheActionSaysFailed_FailsWhateverItsOutput()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        await Seed(task);
        var run = await Run(task, msel);
        Answers("404 Not Found", succeeded: false);

        await Drain();

        Assert.Equal(AutomationStatus.Failed, (await Stored(run.Id)).Status);
    }

    [Fact]
    public async Task ARun_HandsTheActionItsBoundParameters_AndRecordsThemWithSecretsRedacted()
    {
        var (msel, scenarioEvent) = await Deployed();
        var protector = new AutomationSecretProtector(AutomationTestOptions.Automation(o => o.SecretKeys = new() { ["k"] = AutomationTestOptions.NewKey() }));
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id, AutomationAction.http_post);
        task.ActionParameters = new() { ["Url"] = "http://cite.example/api/msels/{mselId}" };
        task.SecretParameters = protector.Protect(new Dictionary<string, string> { ["Headers"] = "{\"X-Key\":\"s3cret\"}" });
        await Seed(task);
        var run = await Run(task, msel);
        AutomationActionContext seen = null;
        _runner.ExecuteAsync(Arg.Do<AutomationActionContext>(c => seen = c), Arg.Any<CancellationToken>()).Returns(new ActionOutcome("ok"));

        var claimed = await Scheduler().ClaimAsync(10, Ct);
        await Execute(Assert.Single(claimed), protector);

        Assert.Equal($"http://cite.example/api/msels/{msel.Id}", seen.Get("Url"));
        Assert.Equal("{\"X-Key\":\"s3cret\"}", seen.Get("Headers"));
        var input = JsonSerializer.Deserialize<Dictionary<string, string>>(Assert.Single((await Stored(run.Id)).Results).InputString);
        Assert.Equal(AutomationParameterBinder.Redacted, input["Headers"]);
        Assert.DoesNotContain("s3cret", Assert.Single((await Stored(run.Id)).Results).InputString);
    }

    [Fact]
    public async Task ARun_ThatOutlastsItsExpiration_Expires_AndTriggersTheExpirationTasks()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        task.ExpirationSeconds = 1;
        await Seed(task);
        var onExpiration = TestData.AutomationTask(msel.Id, scenarioEvent.Id, trigger: AutomationTrigger.OnExpiration, triggerTaskId: task.Id);
        var onCompletion = TestData.AutomationTask(msel.Id, scenarioEvent.Id, trigger: AutomationTrigger.OnCompletion, triggerTaskId: task.Id);
        await Seed(onExpiration, onCompletion);
        var run = await Run(task, msel);
        _runner.ExecuteAsync(Arg.Any<AutomationActionContext>(), Arg.Any<CancellationToken>())
            .Returns(async call => { await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>()); return new ActionOutcome("never"); });

        var claimed = await Scheduler().ClaimAsync(10, Ct);
        await Execute(Assert.Single(claimed));

        var stored = await Stored(run.Id);
        Assert.Equal(AutomationStatus.Expired, stored.Status);
        Assert.Equal("No answer within 1 s.", Assert.Single(stored.Results).ActualOutput);
        var chained = await ReadBack(db => db.AutomationRuns.Where(r => r.ParentRunId == run.Id).Select(r => r.AutomationTaskId).ToListAsync(Ct));
        Assert.Equal([onExpiration.Id], chained);
    }

    [Fact]
    public async Task ARun_CancelledWhileItRuns_IsCancelled_AndTriggersNothing()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        await Seed(task);
        await Seed(TestData.AutomationTask(msel.Id, scenarioEvent.Id, trigger: AutomationTrigger.OnCompletion, triggerTaskId: task.Id));
        var run = await Run(task, msel);
        var started = new TaskCompletionSource();
        _runner.ExecuteAsync(Arg.Any<AutomationActionContext>(), Arg.Any<CancellationToken>())
            .Returns(async call => { started.SetResult(); await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>()); return new ActionOutcome("never"); });

        var claimed = await Scheduler().ClaimAsync(10, Ct);
        Db.ChangeTracker.Clear();
        var executing = Executor().ExecuteIterationAsync(Assert.Single(claimed), Ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await using (var other = NewContext())
            Assert.True(await new AutomationRunControl(other, _registry, _clock).CancelAsync(run.Id, Ct));
        await executing;

        var stored = await Stored(run.Id);
        Assert.Equal(AutomationStatus.Cancelled, stored.Status);
        Assert.Equal(AutomationStatus.Cancelled, Assert.Single(stored.Results).Status);
        Assert.Equal(1, await ReadBack(db => db.AutomationRuns.CountAsync(r => r.MselId == msel.Id, Ct)));
    }

    [Fact]
    public async Task ARun_CancelledBeforeItStarts_EndsAtTheNextClaim()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        await Seed(task);
        var run = await Run(task, msel);

        await using (var other = NewContext())
            Assert.True(await new AutomationRunControl(other, _registry, _clock).CancelAsync(run.Id, Ct));

        Assert.Equal(AutomationStatus.Cancelled, (await Stored(run.Id)).Status);
        Assert.Empty(await Scheduler().ClaimAsync(10, Ct));
        await using (var again = NewContext())
            Assert.False(await new AutomationRunControl(again, _registry, _clock).CancelAsync(run.Id, Ct));
    }

    [Theory]
    [InlineData(AutomationIterationTermination.IterationCount, 3)]
    [InlineData(AutomationIterationTermination.UntilSuccess, 2)]
    [InlineData(AutomationIterationTermination.UntilFailure, 1)]
    public async Task ARun_Iterates_UntilItsTerminationSaysStop(AutomationIterationTermination termination, int iterations)
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        task.Iterations = 3;
        task.IterationTermination = termination;
        task.IntervalSeconds = 30;
        task.ExpectedOutput = "up";
        await Seed(task);
        var run = await Run(task, msel);
        _runner.ExecuteAsync(Arg.Any<AutomationActionContext>(), Arg.Any<CancellationToken>())
            .Returns(new ActionOutcome("down"), new ActionOutcome("up"), new ActionOutcome("up"));

        for (var i = 0; i < 4; i++)
        {
            await Drain();
            _clock.Advance(TimeSpan.FromSeconds(30));
        }

        var stored = await Stored(run.Id);
        Assert.Equal(iterations, stored.CurrentIteration);
        Assert.Equal(Enumerable.Range(1, iterations), stored.Results.Select(r => r.Iteration).OrderBy(x => x));
        Assert.True(AutomationRuns.IsFinal(stored.Status));
    }

    /// <summary>The next iteration waits for the interval, without a worker waiting through it.</summary>
    [Fact]
    public async Task BetweenIterations_TheRunIsPending_UntilItsIntervalPasses()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        task.Iterations = 2;
        task.IntervalSeconds = 30;
        await Seed(task);
        var run = await Run(task, msel);
        Answers("ok");

        await Drain();

        var stored = await Stored(run.Id);
        Assert.Equal(AutomationStatus.Pending, stored.Status);
        Assert.Equal(_clock.UtcNow.AddSeconds(30), stored.DueAt);
        Assert.Null(stored.LeaseOwner);
    }

    [Theory]
    [InlineData(true, new[] { AutomationTrigger.OnSuccess, AutomationTrigger.OnCompletion })]
    [InlineData(false, new[] { AutomationTrigger.OnFailure, AutomationTrigger.OnCompletion })]
    public async Task AFinishedRun_StartsTheTasksItsOutcomeTriggers(bool succeeds, AutomationTrigger[] started)
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        await Seed(task);
        var children = Enum.GetValues<AutomationTrigger>()
            .Where(t => t is not (AutomationTrigger.Manual or AutomationTrigger.AtEventTime))
            .Select(t => TestData.AutomationTask(msel.Id, scenarioEvent.Id, trigger: t, triggerTaskId: task.Id))
            .ToList();
        children[0].DelaySeconds = 20;
        await Seed(children.Cast<object>().ToArray());
        var run = await Run(task, msel);
        Answers("done", succeeds);

        await Drain(passes: 1);

        var chained = await ReadBack(db => db.AutomationRuns.Where(r => r.ParentRunId == run.Id).ToListAsync(Ct));
        Assert.Equal(started.OrderBy(t => t), chained.Select(r => children.Single(c => c.Id == r.AutomationTaskId).TriggerCondition).OrderBy(t => t));
        Assert.All(chained, r =>
        {
            Assert.Equal(AutomationRunSource.Chain, r.Source);
            Assert.Equal(RunOf(msel), r.MselRunId);
        });
    }

    [Fact]
    public async Task AChainedTask_WaitsForItsDelay()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        await Seed(task);
        var child = TestData.AutomationTask(msel.Id, scenarioEvent.Id, trigger: AutomationTrigger.OnSuccess, triggerTaskId: task.Id);
        child.DelaySeconds = 20;
        await Seed(child);
        var run = await Run(task, msel);
        Answers("ok");

        await Drain(passes: 1);

        Assert.Equal(_clock.UtcNow.AddSeconds(20), (await ReadBack(db => db.AutomationRuns.SingleAsync(r => r.ParentRunId == run.Id, Ct))).DueAt);
    }

    [Fact]
    public async Task ADisabledTask_IsNotTriggered()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        await Seed(task);
        var child = TestData.AutomationTask(msel.Id, scenarioEvent.Id, trigger: AutomationTrigger.OnSuccess, triggerTaskId: task.Id);
        child.Enabled = false;
        await Seed(child);
        await Run(task, msel);
        Answers("ok");

        await Drain();

        Assert.Equal(1, await ReadBack(db => db.AutomationRuns.CountAsync(r => r.MselId == msel.Id, Ct)));
    }

    /// <summary>A chain stops when its deployment does: a task finishing after the integrations were removed triggers nothing.</summary>
    [Fact]
    public async Task AnExerciseRunFinishingAfterItsDeploymentEnded_TriggersNothing()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        await Seed(task);
        await Seed(TestData.AutomationTask(msel.Id, scenarioEvent.Id, trigger: AutomationTrigger.OnCompletion, triggerTaskId: task.Id));
        await Run(task, msel);
        await NewDeployment(msel);
        Answers("ok");

        await Drain();

        Assert.Equal(1, await ReadBack(db => db.AutomationRuns.CountAsync(r => r.MselId == msel.Id, Ct)));
    }

    /// <summary>A test chains only when asked to, and its chained runs are tests too.</summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task ATestRun_ChainsOnlyWhenAsked(bool triggerChain, int chained)
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        await Seed(task);
        await Seed(TestData.AutomationTask(msel.Id, scenarioEvent.Id, trigger: AutomationTrigger.OnSuccess, triggerTaskId: task.Id));
        var run = await Run(task, msel, AutomationRunKind.Test, triggerChain: triggerChain);
        Answers("ok");

        await Drain(passes: 1);

        var children = await ReadBack(db => db.AutomationRuns.Where(r => r.ParentRunId == run.Id).ToListAsync(Ct));
        Assert.Equal(chained, children.Count);
        Assert.All(children, c => Assert.Equal(AutomationRunKind.Test, c.Kind));
    }

    /// <summary>A group start runs the manual tasks it was given one after another, whatever each one's outcome.</summary>
    [Fact]
    public async Task AGroupStartsManualTasks_RunOneAfterAnother()
    {
        var (msel, scenarioEvent) = await Deployed();
        var tasks = Enumerable.Range(0, 3).Select(i => TestData.AutomationTask(msel.Id, scenarioEvent.Id, displayOrder: i)).ToList();
        await Seed(tasks.Cast<object>().ToArray());
        var first = await Run(tasks[0], msel, source: AutomationRunSource.GroupStart, followOn: [tasks[1].Id, tasks[2].Id]);
        _runner.ExecuteAsync(Arg.Any<AutomationActionContext>(), Arg.Any<CancellationToken>())
            .Returns(new ActionOutcome("no", false), new ActionOutcome("yes", true), new ActionOutcome("yes", true));

        var order = new List<Guid?>();
        for (var i = 0; i < 3; i++)
        {
            var claimed = await Scheduler().ClaimAsync(10, Ct);
            var id = Assert.Single(claimed);
            order.Add((await Stored(id)).AutomationTaskId);
            await Execute(id);
        }

        Assert.Equal(tasks.Select(t => (Guid?)t.Id), order);
        Assert.Empty(await Scheduler().ClaimAsync(10, Ct));
        Assert.Equal(AutomationStatus.Failed, (await Stored(first.Id)).Status);
    }

    /// <summary>
    /// A task a run triggers is run as a run by hand is: one that runs only once and has succeeded in the deployment, or
    /// one that is already running, is recorded as skipped instead, so the facilitator sees why.
    /// </summary>
    [Theory]
    [InlineData(AutomationStatus.Succeeded, "has succeeded and runs only once")]
    [InlineData(AutomationStatus.Running, "is already running")]
    public async Task ATriggeredTask_ThatMayNotRunAgain_IsRecordedSkipped(AutomationStatus childsRun, string why)
    {
        var (msel, scenarioEvent) = await Deployed();
        var parent = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        parent.Repeatable = true;
        var child = TestData.AutomationTask(msel.Id, scenarioEvent.Id, displayOrder: 1, trigger: AutomationTrigger.OnSuccess, triggerTaskId: parent.Id);
        child.Name = "child";
        await Seed(parent, child);
        var earlier = await Run(child, msel);
        await Db.AutomationRuns.Where(r => r.Id == earlier.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, childsRun), Ct);
        var run = await Run(parent, msel);
        Answers("ok", true);

        await Execute(Assert.Single(await Scheduler().ClaimAsync(10, Ct)));

        var skipped = Assert.Single(await ReadBack(db => db.AutomationRuns.Where(r => r.ParentRunId == run.Id).ToListAsync(Ct)));
        Assert.Equal(AutomationStatus.Skipped, skipped.Status);
        Assert.Equal($"child {why}, so it was not run again.", skipped.StatusDetail);
        Assert.Empty(await Scheduler().ClaimAsync(10, Ct));
    }

    /// <summary>A group start leaves out a task that may not run again, recording it skipped, and goes on to the next one.</summary>
    [Fact]
    public async Task AGroupStart_SkipsATaskThatRanOnce_AndRunsTheNext()
    {
        var (msel, scenarioEvent) = await Deployed();
        var tasks = Enumerable.Range(0, 3).Select(i => TestData.AutomationTask(msel.Id, scenarioEvent.Id, displayOrder: i)).ToList();
        await Seed(tasks.Cast<object>().ToArray());
        var once = await Run(tasks[1], msel);
        await Db.AutomationRuns.Where(r => r.Id == once.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, AutomationStatus.Succeeded), Ct);
        var first = await Run(tasks[0], msel, source: AutomationRunSource.GroupStart, followOn: [tasks[1].Id, tasks[2].Id]);
        Answers("ok", true);

        await Execute(Assert.Single(await Scheduler().ClaimAsync(10, Ct)));

        var next = await ReadBack(db => db.AutomationRuns.Where(r => r.ParentRunId == first.Id).ToListAsync(Ct));
        Assert.Equal(AutomationStatus.Skipped, Assert.Single(next, r => r.AutomationTaskId == tasks[1].Id).Status);
        Assert.Equal(AutomationStatus.Pending, Assert.Single(next, r => r.AutomationTaskId == tasks[2].Id).Status);
    }

    /// <summary>A pause holds a scheduled run that is due, as it holds the scheduling; a run by hand goes ahead.</summary>
    [Fact]
    public async Task APausedMsel_HoldsItsScheduledRuns_ButNotARunByHand()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        await Seed(task);
        var scheduled = await Run(task, msel, source: AutomationRunSource.Schedule);
        var byHand = await Run(task, msel);
        await Db.Msels.Where(m => m.Id == msel.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.AutomationPaused, true), Ct);

        Assert.Equal([byHand.Id], await Scheduler().ClaimAsync(10, Ct));

        await Db.Msels.Where(m => m.Id == msel.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.AutomationPaused, false), Ct);
        Assert.Equal([scheduled.Id], await Scheduler().ClaimAsync(10, Ct));
    }

    /// <summary>
    /// A group start's run that was interrupted by a restart is an error, which triggers nothing, but the group goes on
    /// to its next task, as it does after any outcome.
    /// </summary>
    [Fact]
    public async Task Recover_OfAGroupStartsRun_GoesOnToTheNextTask()
    {
        var (msel, scenarioEvent) = await Deployed();
        var tasks = Enumerable.Range(0, 2).Select(i => TestData.AutomationTask(msel.Id, scenarioEvent.Id, displayOrder: i)).ToList();
        await Seed(tasks.Cast<object>().ToArray());
        var first = await Run(tasks[0], msel, source: AutomationRunSource.GroupStart, followOn: [tasks[1].Id]);
        await Db.AutomationRuns.Where(r => r.Id == first.Id).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.Status, AutomationStatus.Running)
            .SetProperty(r => r.LeaseOwner, "gone")
            .SetProperty(r => r.LeaseUntil, _clock.UtcNow.AddSeconds(-1)), Ct);

        await Scheduler().RecoverAsync(Ct);

        Assert.Equal(AutomationStatus.Error, (await Stored(first.Id)).Status);
        var next = Assert.Single(await ReadBack(db => db.AutomationRuns.Where(r => r.ParentRunId == first.Id).ToListAsync(Ct)));
        Assert.Equal((tasks[1].Id, AutomationStatus.Pending), (next.AutomationTaskId.Value, next.Status));
    }

    /// <summary>A run another instance holds is not started here, though it is still queued.</summary>
    [Fact]
    public async Task ARunAnotherInstanceHolds_IsNotStartedHere()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        await Seed(task);
        var run = await Run(task, msel);
        var claimed = await Scheduler(registry: new AutomationRunRegistry()).ClaimAsync(10, Ct);

        await Execute(Assert.Single(claimed));

        Assert.Equal(AutomationStatus.Queued, (await Stored(run.Id)).Status);
        await _runner.DidNotReceive().ExecuteAsync(Arg.Any<AutomationActionContext>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// A run taken back while this instance worked it, here by a recovery that recorded it interrupted, keeps what the
    /// recovery wrote: the worker's outcome is dropped, and it triggers nothing.
    /// </summary>
    [Fact]
    public async Task ARunTakenBackWhileItRan_KeepsWhatTheRecoveryWrote()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        await Seed(task);
        await Seed(TestData.AutomationTask(msel.Id, scenarioEvent.Id, trigger: AutomationTrigger.OnSuccess, triggerTaskId: task.Id));
        var run = await Run(task, msel);
        _runner.ExecuteAsync(Arg.Any<AutomationActionContext>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            // as RecoverAsync records it: the run and its unfinished results interrupted
            await using var other = NewContext();
            await other.AutomationRuns.Where(r => r.Id == run.Id).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, AutomationStatus.Error)
                .SetProperty(r => r.LeaseOwner, (string)null), Ct);
            await other.AutomationResults.Where(r => r.RunId == run.Id).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, AutomationStatus.Error)
                .SetProperty(r => r.ActualOutput, "interrupted"), Ct);
            return new ActionOutcome("ok", true);
        });

        await Execute(Assert.Single(await Scheduler().ClaimAsync(10, Ct)));

        var stored = await Stored(run.Id);
        Assert.Equal(AutomationStatus.Error, stored.Status);
        Assert.Equal((AutomationStatus.Error, "interrupted"), (Assert.Single(stored.Results).Status, stored.Results.Single().ActualOutput));
        Assert.Equal(1, await ReadBack(db => db.AutomationRuns.CountAsync(r => r.MselId == msel.Id, Ct)));
    }

    /// <summary>
    /// A run taken back while its VMs were listed starts no action: this instance learns it no longer has the run when
    /// it writes the results, before acting on any VM.
    /// </summary>
    [Fact]
    public async Task ARunTakenBackWhileItsVmsAreListed_ActsOnNoVm()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id, AutomationAction.vm_hw_power_off);
        task.VmMask = "web";
        await Seed(task);
        var run = await Run(task, msel);
        _vms.ResolveAsync(msel.PlayerViewId.Value, "web", Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            await TakeBack(run.Id);
            return (IReadOnlyList<AutomationVm>)[new AutomationVm(Guid.NewGuid(), "web-01")];
        });

        await Execute(Assert.Single(await Scheduler().ClaimAsync(10, Ct)));

        await _runner.DidNotReceive().ExecuteAsync(Arg.Any<AutomationActionContext>(), Arg.Any<CancellationToken>());
        var stored = await Stored(run.Id);
        Assert.Equal(AutomationStatus.Error, stored.Status);
        Assert.Empty(stored.Results);
    }

    /// <summary>A run taken back while it acted on one VM acts on no further VM.</summary>
    [Fact]
    public async Task ARunTakenBackWhileItActsOnAVm_ActsOnNoOtherVm()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id, AutomationAction.vm_hw_power_off);
        task.VmMask = "web";
        await Seed(task);
        var run = await Run(task, msel);
        _vms.ResolveAsync(msel.PlayerViewId.Value, "web", Arg.Any<CancellationToken>())
            .Returns([new AutomationVm(Guid.NewGuid(), "web-01"), new AutomationVm(Guid.NewGuid(), "web-02")]);
        var acted = 0;
        _runner.ExecuteAsync(Arg.Any<AutomationActionContext>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            if (Interlocked.Increment(ref acted) == 1)
                await TakeBack(run.Id);
            return new ActionOutcome("off", true);
        });

        Options.MaxConcurrentVmOperationsPerRun = 1;
        await Execute(Assert.Single(await Scheduler().ClaimAsync(10, Ct)));

        Assert.Equal(1, acted);
        Assert.Equal(AutomationStatus.Error, (await Stored(run.Id)).Status);
    }

    /// <summary>
    /// While a run works, its heartbeat renews its lease, and picks up a cancel asked for on another instance, which
    /// this instance's registry never hears of: the action is stopped and the run recorded cancelled. Real time, as the
    /// heartbeat waits on timers: with a 5 s lease it beats every second.
    /// </summary>
    [Fact]
    public async Task TheHeartbeat_RenewsTheLease_AndStopsTheRunOnACancelFromAnotherInstance()
    {
        Options.LeaseSeconds = 5;
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        await Seed(task);
        var run = await Run(task, msel);
        _runner.ExecuteAsync(Arg.Any<AutomationActionContext>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), call.Arg<CancellationToken>());
            return new ActionOutcome("never stopped", true);
        });
        async Task<AutomationRunEntity> Until(Func<AutomationRunEntity, bool> condition)
        {
            for (var tries = 0; tries < 100; tries++)
            {
                await using var other = NewContext();
                var current = await other.AutomationRuns.AsNoTracking().SingleAsync(r => r.Id == run.Id, Ct);
                if (condition(current))
                    return current;
                await Task.Delay(100, Ct);
            }
            throw new TimeoutException("The run never got there.");
        }

        var executing = Execute(Assert.Single(await Scheduler().ClaimAsync(10, Ct)));
        var started = await Until(r => r.Status == AutomationStatus.Running);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await Until(r => r.LeaseUntil > started.LeaseUntil);
        await using (var other = NewContext())
            await other.AutomationRuns.Where(r => r.Id == run.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.CancelRequested, true), Ct);
        await executing.WaitAsync(TimeSpan.FromSeconds(15), Ct);

        var stored = await Stored(run.Id);
        Assert.Equal(AutomationStatus.Cancelled, stored.Status);
        Assert.Equal(AutomationStatus.Cancelled, Assert.Single(stored.Results).Status);
    }

    /// <summary>As RecoverAsync records a run whose instance stopped: interrupted, and no instance's.</summary>
    private async Task TakeBack(Guid runId)
    {
        await using var other = NewContext();
        await other.AutomationRuns.Where(r => r.Id == runId).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.Status, AutomationStatus.Error)
            .SetProperty(r => r.LeaseOwner, (string)null), Ct);
    }

    /// <summary>
    /// A task due at its event time is scheduled as a run by hand is admitted: one run by hand before then that is still going, or
    /// that runs only once and has succeeded, is recorded as skipped, once, rather than run again.
    /// </summary>
    [Theory]
    [InlineData(AutomationStatus.Running, "is already running")]
    [InlineData(AutomationStatus.Succeeded, "has succeeded and runs only once")]
    public async Task Schedule_OfATaskThatMayNotRunNow_RecordsItSkipped(AutomationStatus earlier, string why)
    {
        // its time came a minute ago, within the grace period
        var (msel, scenarioEvent) = await Deployed(deltaSeconds: 9 * 60);
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id, trigger: AutomationTrigger.AtEventTime);
        task.Name = "at its time";
        await Seed(task);
        // run by hand before its time: one since its time would be its run (Schedule_MakesNothing_ForATaskRunByHandSinceItsTime)
        var byHand = await Run(task, msel);
        await Db.AutomationRuns.Where(r => r.Id == byHand.Id).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.Status, earlier)
            .SetProperty(r => r.DueAt, msel.StartTime.AddSeconds(8 * 60)), Ct);

        Assert.Equal(1, await Scheduler().ScheduleAsync(Ct));

        var scheduled = await ReadBack(db => db.AutomationRuns.SingleAsync(r => r.AutomationTaskId == task.Id && r.Source == AutomationRunSource.Schedule, Ct));
        Assert.Equal(AutomationStatus.Skipped, scheduled.Status);
        Assert.Equal($"at its time {why} at its event time, so it was not run again.", scheduled.StatusDetail);
        Assert.Equal(0, await Scheduler().ScheduleAsync(Ct));
    }

    /// <summary>A run whose deployment ended before it started does not act: it is cancelled, and triggers nothing.</summary>
    [Fact]
    public async Task ARunOfADeploymentThatEnded_IsCancelled_WithoutActing()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        await Seed(task);
        var run = await Run(task, msel);
        var claimed = Assert.Single(await Scheduler().ClaimAsync(10, Ct));
        await Db.Msels.Where(m => m.Id == msel.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, MselItemStatus.Pulling), Ct);

        await Execute(claimed);

        var stored = await Stored(run.Id);
        Assert.Equal(AutomationStatus.Cancelled, stored.Status);
        Assert.Equal("The exercise's deployment ended before it started.", stored.StatusDetail);
        await _runner.DidNotReceive().ExecuteAsync(Arg.Any<AutomationActionContext>(), Arg.Any<CancellationToken>());
    }

    /// <summary>A run a restart interrupted is recorded in the exercise's xAPI as one the executor ends would be.</summary>
    [Fact]
    public async Task Recover_RecordsTheInterruptedRunInXApi()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        await Seed(task);
        var run = await Run(task, msel);
        await Db.AutomationRuns.Where(r => r.Id == run.Id).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.Status, AutomationStatus.Running)
            .SetProperty(r => r.LeaseOwner, "gone")
            .SetProperty(r => r.LeaseUntil, _clock.UtcNow.AddSeconds(-1)), Ct);
        var xApi = Substitute.For<Blueprint.Api.Services.IXApiService>();
        var services = new ServiceCollection();
        services.AddSingleton(xApi);
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var scheduler = new AutomationScheduler(Db, _registry, AutomationTestOptions.Monitor(Options), _clock,
            NullLogger<AutomationScheduler>.Instance, scopes);

        await scheduler.RecoverAsync(Ct);

        await xApi.Received(1).AutomationRunEndedAsync(run.Id, Arg.Any<CancellationToken>());
    }

    /// <summary>A cancel of a run a worker has claimed only asks it to stop: the worker ends it.</summary>
    [Fact]
    public async Task ACancel_OfAClaimedRun_OnlyAsksItToStop()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        await Seed(task);
        var run = await Run(task, msel);
        var claimed = Assert.Single(await Scheduler().ClaimAsync(10, Ct));

        await using (var other = NewContext())
            Assert.True(await new AutomationRunControl(other, _registry, _clock).CancelAsync(run.Id, Ct));
        var asked = await Stored(run.Id);
        Assert.Equal((AutomationStatus.Queued, true), (asked.Status, asked.CancelRequested));

        await Execute(claimed);
        Assert.Equal(AutomationStatus.Cancelled, (await Stored(run.Id)).Status);
    }

    // ---------------------------------------------------------------------------------------------
    // VMs
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task AVmTask_RunsOncePerMatchedVm()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id, AutomationAction.vm_hw_power_on);
        task.VmMask = "web";
        await Seed(task);
        var run = await Run(task, msel);
        var web1 = new AutomationVm(Guid.NewGuid(), "web-01");
        var web2 = new AutomationVm(Guid.NewGuid(), "web-02");
        _vms.ResolveAsync(msel.PlayerViewId.Value, "web", Arg.Any<CancellationToken>()).Returns([web1, web2]);
        _runner.ExecuteAsync(Arg.Any<AutomationActionContext>(), Arg.Any<CancellationToken>())
            .Returns(call => new ActionOutcome("on " + call.Arg<AutomationActionContext>().VmName));

        await Drain();

        var results = (await Stored(run.Id)).Results.OrderBy(r => r.VmName).ToList();
        Assert.Equal(new[] { (Guid?)web1.Id, web2.Id }, results.Select(r => r.VmId));
        Assert.Equal(["on web-01", "on web-02"], results.Select(r => r.ActualOutput));
    }

    /// <summary>One VM's failure fails the run.</summary>
    [Fact]
    public async Task AVmTask_ThatFailsOnOneVm_Fails()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id, AutomationAction.guest_process_run);
        task.VmMask = "web";
        await Seed(task);
        var run = await Run(task, msel);
        _vms.ResolveAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns([new AutomationVm(Guid.NewGuid(), "web-01"), new AutomationVm(Guid.NewGuid(), "web-02")]);
        _runner.ExecuteAsync(Arg.Is<AutomationActionContext>(c => c.VmName == "web-01"), Arg.Any<CancellationToken>()).Returns(new ActionOutcome("ok"));
        _runner.ExecuteAsync(Arg.Is<AutomationActionContext>(c => c.VmName == "web-02"), Arg.Any<CancellationToken>())
            .Throws(new AutomationActionFailedException("exit code 1"));

        await Drain();

        Assert.Equal(AutomationStatus.Failed, (await Stored(run.Id)).Status);
    }

    /// <summary>
    /// vm.api refuses an action with problem details, whose reason the client leaves out of its message ("Problem
    /// response / Status: 400 / Response:"); the result records the reason.
    /// </summary>
    [Fact]
    public async Task AVmTask_ThatVmApiRefuses_RecordsVmApisReason()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id, AutomationAction.vm_snapshot_create);
        task.VmMask = "web";
        await Seed(task);
        var run = await Run(task, msel);
        _vms.ResolveAsync(msel.PlayerViewId.Value, "web", Arg.Any<CancellationToken>()).Returns([new AutomationVm(Guid.NewGuid(), "web-01")]);
        _runner.ExecuteAsync(Arg.Any<AutomationActionContext>(), Arg.Any<CancellationToken>())
            .Throws(VmApiProblem("The VM is locked by another operation"));

        await Drain();

        var stored = await Stored(run.Id);
        Assert.Equal(AutomationStatus.Failed, stored.Status);
        Assert.Equal("The VM is locked by another operation (status 400)", Assert.Single(stored.Results).ActualOutput);
    }

    /// <summary>The same holds when vm.api refuses to list the view's VMs.</summary>
    [Fact]
    public async Task AVmTask_WhoseVmsVmApiWontList_RecordsVmApisReason()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id, AutomationAction.vm_hw_power_on);
        task.VmMask = "web";
        await Seed(task);
        var run = await Run(task, msel);
        _vms.ResolveAsync(msel.PlayerViewId.Value, "web", Arg.Any<CancellationToken>()).Throws(VmApiProblem("The view is not found"));

        await Drain();

        Assert.Equal(
            $"Blueprint could not list the VMs of Player view {msel.PlayerViewId}: The view is not found (status 400)",
            Assert.Single((await Stored(run.Id)).Results).ActualOutput);
        await _runner.DidNotReceive().ExecuteAsync(Arg.Any<AutomationActionContext>(), Arg.Any<CancellationToken>());
    }

    private static Player.Vm.Api.ApiException<Player.Vm.Api.ProblemDetails> VmApiProblem(string title) =>
        new("Problem response", 400, null, new Dictionary<string, IEnumerable<string>>(),
            new Player.Vm.Api.ProblemDetails { Status = 400, Title = title }, null);

    [Theory]
    [InlineData("nomatch")]
    [InlineData("")]
    [InlineData("toomany")]
    public async Task AVmTask_ThatMatchesNoUsableVms_IsAnError_AndRunsNoAction(string mask)
    {
        var (msel, scenarioEvent) = await Deployed();
        Options.MaxVmsPerTask = 1;
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id, AutomationAction.vm_hw_power_off);
        task.VmMask = mask;
        await Seed(task);
        var run = await Run(task, msel);
        _vms.ResolveAsync(Arg.Any<Guid>(), "nomatch", Arg.Any<CancellationToken>()).Returns([]);
        _vms.ResolveAsync(Arg.Any<Guid>(), "toomany", Arg.Any<CancellationToken>())
            .Returns([new AutomationVm(Guid.NewGuid(), "a"), new AutomationVm(Guid.NewGuid(), "b")]);

        await Drain();

        var stored = await Stored(run.Id);
        Assert.Equal(AutomationStatus.Error, stored.Status);
        Assert.Equal(AutomationStatus.Error, Assert.Single(stored.Results).Status);
        await _runner.DidNotReceive().ExecuteAsync(Arg.Any<AutomationActionContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AVmTask_WithNoPlayerView_IsAnError()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id, AutomationAction.vm_hw_power_off);
        task.VmMask = "web";
        await Seed(task);
        var run = AutomationRuns.New(task, msel.Id, AutomationRunKind.Exercise, AutomationRunSource.Manual, _clock.UtcNow, RunOf(msel), null, null);
        await Seed(run);

        await Drain();

        Assert.Equal("The MSEL has no Player view; push it to Player first.", Assert.Single((await Stored(run.Id)).Results).ActualOutput);
    }

    /// <summary>A test of an action that only reports what it would do is a dry run.</summary>
    [Theory]
    [InlineData(AutomationAction.cite_move_set, true)]
    [InlineData(AutomationAction.player_notification, false)]
    public async Task ATestRun_IsADryRun_ForTheActionsThatSaySo(AutomationAction action, bool dryRun)
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id, action);
        await Seed(task);
        await Run(task, msel, AutomationRunKind.Test);
        AutomationActionContext seen = null;
        _runner.ExecuteAsync(Arg.Do<AutomationActionContext>(c => seen = c), Arg.Any<CancellationToken>()).Returns(new ActionOutcome("ok"));

        await Drain();

        Assert.True(seen.IsTest);
        Assert.Equal(dryRun, seen.DryRun);
    }

    /// <summary>The run uses the task as it was when the run was made.</summary>
    [Fact]
    public async Task ARun_UsesTheTaskAsItWasWhenTheRunWasMade()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        task.ActionParameters = new() { ["Text"] = "before" };
        await Seed(task);
        await Run(task, msel);
        await Db.AutomationTasks.Where(t => t.Id == task.Id).ExecuteDeleteAsync(Ct);
        AutomationActionContext seen = null;
        _runner.ExecuteAsync(Arg.Do<AutomationActionContext>(c => seen = c), Arg.Any<CancellationToken>()).Returns(new ActionOutcome("ok"));

        await Drain();

        Assert.Equal("before", seen.Get("Text"));
    }

    // ---------------------------------------------------------------------------------------------
    // deployments
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Given a MSEL run, only its runs are cancelled: a cleanup of one push, late, leaves the runs of a push made since.
    /// </summary>
    [Fact]
    public async Task CancelAll_OfOneMselRun_LeavesTheRunsOfAnother()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        await Seed(task);
        var earlier = RunOf(msel).Value;
        var ofEarlier = await Run(task, msel);
        await NewDeployment(msel);
        var ofLater = await Run(task, msel);

        await using (var other = NewContext())
            Assert.Equal(1, await AutomationRunControl.CancelAllAsync(other, null, msel.Id, "pulled", _clock.UtcNow, Ct, earlier));

        Assert.Equal(AutomationStatus.Cancelled, (await Stored(ofEarlier.Id)).Status);
        Assert.Equal(AutomationStatus.Pending, (await Stored(ofLater.Id)).Status);
    }

    [Fact]
    public async Task CancelAll_EndsAMselsPendingRuns_AndFlagsItsRunningOnes_LeavingTests()
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id);
        await Seed(task);
        var pending = await Run(task, msel);
        var running = await Run(task, msel);
        var test = await Run(task, msel, AutomationRunKind.Test);
        await Db.AutomationRuns.Where(r => r.Id == running.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, AutomationStatus.Running), Ct);

        await using (var other = NewContext())
            Assert.Equal(2, await AutomationRunControl.CancelAllAsync(other, null, msel.Id, "pulled", _clock.UtcNow, Ct));

        Assert.Equal(AutomationStatus.Cancelled, (await Stored(pending.Id)).Status);
        var flagged = await Stored(running.Id);
        Assert.Equal(AutomationStatus.Running, flagged.Status);
        Assert.True(flagged.CancelRequested);
        Assert.Equal(AutomationStatus.Pending, (await Stored(test.Id)).Status);
    }

    /// <summary>A push leaves CITE and Gallery at move 0, and the MSEL with them, whatever its first move's number.</summary>
    [Fact]
    public void StartingADeployment_PutsTheMselAtMoveZero_AndARetryKeepsWhereItIs()
    {
        var msel = TestData.Msel(status: MselItemStatus.Deployed);

        AutomationDeployment.Start(msel, _clock.UtcNow);
        Assert.Equal((0, 0), (msel.CurrentMoveNumber, msel.CurrentGroupNumber));

        msel.CurrentMoveNumber = 2;
        AutomationDeployment.Start(msel, _clock.UtcNow);
        Assert.Equal(2, msel.CurrentMoveNumber);

        AutomationDeployment.End(msel);
        Assert.Null(msel.CurrentMoveNumber);
    }

    // ---------------------------------------------------------------------------------------------
    // the secrets a run holds
    // ---------------------------------------------------------------------------------------------

    private static readonly AutomationSecretProtector WithKey =
        new(AutomationTestOptions.Automation(o => o.SecretKeys = new() { ["k"] = AutomationTestOptions.NewKey() }));

    /// <summary>A run of a task with an encrypted password, in a deployed MSEL.</summary>
    private async Task<(AutomationRunEntity Run, MselEntity Msel)> RunWithASecret(Action<AutomationTaskEntity> change = null,
        AutomationRunSource source = AutomationRunSource.Manual)
    {
        var (msel, scenarioEvent) = await Deployed();
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id, AutomationAction.http_post);
        task.ActionParameters = new() { ["Url"] = "http://cite.example/api" };
        task.SecretParameters = WithKey.Protect(new Dictionary<string, string> { ["Headers"] = "{\"X-Key\":\"s3cret\"}" });
        change?.Invoke(task);
        await Seed(task);
        return (await Run(task, msel, source: source), msel);
    }

    /// <summary>The run's snapshot has no secret, and still says what ran; the task keeps its own, for a rerun.</summary>
    private async Task AssertSecretsCleared(Guid runId, AutomationStatus status)
    {
        var stored = await Stored(runId);
        Assert.Equal(status, stored.Status);
        Assert.DoesNotContain("enc:v1:", stored.ConfigSnapshot);
        var snapshot = AutomationRuns.Snapshot(stored);
        Assert.Null(snapshot.SecretParameters);
        Assert.Equal("http://cite.example/api", snapshot.ActionParameters["Url"]);
        Assert.NotNull(await ReadBack(db => db.AutomationTasks.Where(t => t.Id == stored.AutomationTaskId).Select(t => t.SecretParameters).SingleAsync(Ct)));
    }

    [Theory]
    [InlineData(true, AutomationStatus.Succeeded)]
    [InlineData(false, AutomationStatus.Failed)]
    public async Task ARunThatEnds_KeepsNoSecrets(bool succeeded, AutomationStatus status)
    {
        var (run, _) = await RunWithASecret();
        Answers("done", succeeded);

        await Execute(Assert.Single(await Scheduler().ClaimAsync(10, Ct)), WithKey);

        await AssertSecretsCleared(run.Id, status);
    }

    /// <summary>A run with another iteration to go still needs its secrets, and has them.</summary>
    [Fact]
    public async Task ARunBetweenIterations_KeepsItsSecrets_UntilItEnds()
    {
        var (run, _) = await RunWithASecret(t => t.Iterations = 2);
        var seen = new List<string>();
        _runner.ExecuteAsync(Arg.Do<AutomationActionContext>(c => seen.Add(c.Get("Headers"))), Arg.Any<CancellationToken>()).Returns(new ActionOutcome("ok"));

        await Execute(Assert.Single(await Scheduler().ClaimAsync(10, Ct)), WithKey);
        Assert.Contains("enc:v1:", (await Stored(run.Id)).ConfigSnapshot);
        await Execute(Assert.Single(await Scheduler().ClaimAsync(10, Ct)), WithKey);

        Assert.Equal(["{\"X-Key\":\"s3cret\"}", "{\"X-Key\":\"s3cret\"}"], seen);
        await AssertSecretsCleared(run.Id, AutomationStatus.Succeeded);
    }

    [Fact]
    public async Task ARunCancelledBeforeItStarts_KeepsNoSecrets()
    {
        var (run, _) = await RunWithASecret();
        Db.ChangeTracker.Clear();

        Assert.True(await new AutomationRunControl(Db, _registry, _clock).CancelAsync(run.Id, Ct));

        await AssertSecretsCleared(run.Id, AutomationStatus.Cancelled);
    }

    /// <summary>A pending run whose cancel was asked for elsewhere, as between two iterations, is ended by the next claim.</summary>
    [Fact]
    public async Task ARunAClaimCancels_KeepsNoSecrets()
    {
        var (run, _) = await RunWithASecret();
        await Db.AutomationRuns.Where(r => r.Id == run.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.CancelRequested, true), Ct);
        Db.ChangeTracker.Clear();

        Assert.Empty(await Scheduler().ClaimAsync(10, Ct));

        await AssertSecretsCleared(run.Id, AutomationStatus.Cancelled);
    }

    [Fact]
    public async Task ARunRecoveredAfterARestart_KeepsNoSecrets()
    {
        var (run, _) = await RunWithASecret();
        await Db.AutomationRuns.Where(r => r.Id == run.Id).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.Status, AutomationStatus.Running)
            .SetProperty(r => r.LeaseUntil, _clock.UtcNow.AddMinutes(-1)), Ct);
        Db.ChangeTracker.Clear();

        await Scheduler().RecoverAsync(Ct);

        await AssertSecretsCleared(run.Id, AutomationStatus.Error);
    }

    /// <summary>A run recorded as skipped never runs, so it is stored without the task's secrets.</summary>
    [Fact]
    public async Task ASkippedRun_IsMadeWithoutSecrets()
    {
        var (msel, scenarioEvent) = await Deployed();
        Options.MissedScheduleGraceSeconds = 60;
        var task = TestData.AutomationTask(msel.Id, scenarioEvent.Id, AutomationAction.http_post, trigger: AutomationTrigger.AtEventTime);
        task.ActionParameters = new() { ["Url"] = "http://cite.example/api" };
        task.SecretParameters = WithKey.Protect(new Dictionary<string, string> { ["Headers"] = "{}" });
        await Seed(task);
        await Scheduler().ScheduleAsync(Ct);
        var late = await ReadBack(db => db.AutomationRuns.SingleAsync(r => r.AutomationTaskId == task.Id, Ct));

        await AssertSecretsCleared(late.Id, AutomationStatus.Skipped);
        Assert.Null(AutomationRuns.Snapshot(AutomationRuns.Skipped(task, late, AutomationRunSource.Chain, "is already running", _clock.UtcNow)).SecretParameters);
    }

    /// <summary>
    /// A converted task whose headers wait to be encrypted does not run until a key is set: the action never sees them,
    /// and the run says what to do. With a key they are used, as the next start encrypts them.
    /// </summary>
    [Theory]
    [InlineData(false, AutomationStatus.Error)]
    [InlineData(true, AutomationStatus.Succeeded)]
    public async Task ARunWithAnUnencryptedSecret_NeedsAKey(bool key, AutomationStatus status)
    {
        var (run, _) = await RunWithASecret(t => t.SecretParameters = "{\"Headers\":\"{}\"}");
        Answers("done", true);

        await Execute(Assert.Single(await Scheduler().ClaimAsync(10, Ct)), key ? WithKey : null);

        var stored = await Stored(run.Id);
        Assert.Equal(status, stored.Status);
        Assert.Null(AutomationRuns.Snapshot(stored).SecretParameters);
        await _runner.Received(key ? 1 : 0).ExecuteAsync(Arg.Any<AutomationActionContext>(), Arg.Any<CancellationToken>());
        if (!key)
            Assert.Contains("Automation:SecretKeys", Assert.Single(stored.Results).ActualOutput);
    }
}
