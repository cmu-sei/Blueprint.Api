// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Blueprint.Api.Data;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace Blueprint.Api.Automation
{
    /// <summary>
    /// A MSEL's deployment, as its automation sees it. The push that deploys the MSEL completes its MSEL run, which the
    /// automation's runs are kept under (<see cref="AutomationRuns.CurrentRunIdAsync"/>), and starts the exercise at the
    /// first move, where the push leaves CITE and Gallery. Removing the integrations ends it, and cancels its runs.
    /// </summary>
    public static class AutomationDeployment
    {
        public static async Task StartAsync(BlueprintContext db, MselEntity msel, DateTime now, CancellationToken ct)
        {
            // a Caster retry finishes the same push: it stays where the exercise has got to
            if (msel.CurrentMoveNumber != null)
                return;
            msel.CurrentMoveNumber = await db.Moves
                .Where(m => m.MselId == msel.Id)
                .OrderBy(m => m.DeltaSeconds).ThenBy(m => m.MoveNumber)
                .Select(m => (int?)m.MoveNumber)
                .FirstOrDefaultAsync(ct) ?? 0;
            msel.CurrentGroupNumber = 0;
            msel.CurrentGroupStartedAt = now;
            msel.AutomationPaused = false;
        }

        public static void End(MselEntity msel)
        {
            msel.CurrentMoveNumber = null;
            msel.CurrentGroupNumber = null;
            msel.CurrentGroupStartedAt = null;
            msel.AutomationPaused = false;
        }

        /// <summary>
        /// Moves a deployed MSEL on to the latest group whose time has come and that runs on its own, once its At Event
        /// Time tasks are scheduled, as a facilitator's Start Group would have: so the exercise's position, which every
        /// view shows, follows a run with no one starting its groups. A group runs on its own when it has an enabled At
        /// Event Time task and no enabled manual task, which only a start runs, and its start would move nothing: no
        /// Gallery exhibit follows the groups, and no CITE evaluation the moves, if it starts a move. The MSEL never
        /// moves back, nor past a group a facilitator has to start; a group with no tasks is passed over. Nor does it move
        /// on from a start the integrations refused, so that start's Retry stays where the facilitator sees it.
        /// </summary>
        public static async Task AdvanceAsync(BlueprintContext db, Guid mselId, Guid mselRunId, DateTime now, CancellationToken ct)
        {
            // read first without holding the MSEL, as the scheduler asks on every tick; held only to move it
            if (await TargetAsync(db, mselId, mselRunId, now, ct) == null)
                return;
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            // as a start: the position changes only while this run is the MSEL's, and not while a start changes it
            if (!await AutomationRuns.HoldMselRunAsync(db, mselId, mselRunId, ct, forChange: true))
                return;
            if (await TargetAsync(db, mselId, mselRunId, now, ct) is not { } target)
                return;
            var msel = await db.Msels.SingleAsync(m => m.Id == mselId, ct);
            msel.CurrentMoveNumber = target.Move;
            msel.CurrentGroupNumber = target.Group;
            msel.CurrentGroupStartedAt = now;
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        /// <summary>The group <see cref="AdvanceAsync"/> moves the MSEL on to, if any, as the MSEL is now.</summary>
        private static async Task<(int Move, int Group)?> TargetAsync(BlueprintContext db, Guid mselId, Guid mselRunId, DateTime now,
            CancellationToken ct)
        {
            var msel = await db.Msels.AsNoTracking().SingleAsync(m => m.Id == mselId, ct);
            if (msel.AutomationPaused || (msel.UseGallery && msel.GalleryExhibitId != null))
                return null;
            if (await AutomationRuns.CurrentStartFailedAsync(db, mselId, mselRunId, ct))
                return null;
            var movesCite = msel.UseCite && msel.CiteEvaluationId != null;
            var events = await db.ScenarioEvents.AsNoTracking().Where(e => e.MselId == mselId).ToListAsync(ct);
            var moves = await db.Moves.AsNoTracking().Where(m => m.MselId == mselId).ToListAsync(ct);
            var tasks = await db.AutomationTasks.AsNoTracking()
                .Where(t => t.MselId == mselId && t.Enabled)
                .Select(t => new { t.ScenarioEventId, t.TriggerCondition })
                .ToListAsync(ct);

            // the groups in the order they run: by move, in the timeline's order, then group
            var moveOrder = moves.OrderBy(m => m.DeltaSeconds).ThenBy(m => m.MoveNumber)
                .Select((m, i) => (m.MoveNumber, i))
                .GroupBy(x => x.MoveNumber)
                .ToDictionary(g => g.Key, g => g.Last().i);
            int MoveIndex(int moveNumber) => moveOrder.TryGetValue(moveNumber, out var i) ? i : (moves.Count == 0 && moveNumber == 0 ? 0 : -2);
            var positions = MselTimeline.Positions(events, moves);
            var groups = events
                .GroupBy(e => (Move: positions[e.Id][0], Group: positions[e.Id][1]))
                .Select(g => new
                {
                    g.Key.Move,
                    g.Key.Group,
                    Due = DateTime.SpecifyKind(msel.StartTime, DateTimeKind.Utc).AddSeconds(g.Min(e => e.DeltaSeconds)),
                    Tasks = tasks.Where(t => g.Any(e => e.Id == t.ScenarioEventId)).Select(t => t.TriggerCondition).ToList(),
                })
                .OrderBy(g => MoveIndex(g.Move)).ThenBy(g => g.Group)
                .ToList();

            // where the MSEL is; one at a move it no longer has is left there
            var at = (Move: -1, Group: 0);
            if (msel.CurrentMoveNumber is int currentMove)
            {
                if (MoveIndex(currentMove) < 0)
                    return null;
                at = (MoveIndex(currentMove), msel.CurrentGroupNumber ?? 0);
            }
            var move = msel.CurrentMoveNumber;
            int? toMove = null, toGroup = null;
            foreach (var g in groups.Where(g => MoveIndex(g.Move) > at.Move || (MoveIndex(g.Move) == at.Move && g.Group > at.Group)))
            {
                if (g.Due > now)
                    break;
                if ((g.Move != move && movesCite) || g.Tasks.Contains(AutomationTrigger.Manual))
                    break;
                move = g.Move;
                if (g.Tasks.Contains(AutomationTrigger.AtEventTime))
                    (toMove, toGroup) = (g.Move, g.Group);
            }
            return toMove is int toMoveNumber && toGroup is int toGroupNumber ? (toMoveNumber, toGroupNumber) : null;
        }
    }
}
