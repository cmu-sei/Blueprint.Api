// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using STT = System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Blueprint.Api.Data;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Data.Models;

namespace Blueprint.Api.Infrastructure.Extensions
{
    /// <summary>
    /// The run row a push writes and a pull reads. A MSEL has at most one open run (any status but Removed
    /// or Cancelled): the one its own integration-id columns describe. The push request creates it, the push
    /// writes each id to both, and the pull or cancel reads the run's, clears the MSEL's as before and leaves
    /// the run's in place.
    /// </summary>
    public static class IntegrationRunExtensions
    {
        /// <summary>A run that is not closed: neither Removed nor Cancelled.</summary>
        public static readonly Expression<Func<MselRunEntity, bool>> IsOpen =
            r => r.Status != MselRunStatus.Removed && r.Status != MselRunStatus.Cancelled;

        /// <summary>The MSEL's open run, tracked, or null.</summary>
        public static STT.Task<MselRunEntity> FindOpenRunAsync(BlueprintContext context, Guid mselId, CancellationToken ct) =>
            context.MselRuns
                .Where(r => r.MselId == mselId)
                .Where(IsOpen)
                .OrderByDescending(r => r.DateCreated)
                .FirstOrDefaultAsync(ct);

        // a run's ids, status and times, read without its stored snapshot, statement record and CITE submissions
        private static readonly Expression<Func<MselRunEntity, MselRunEntity>> WithoutDocuments = r => new MselRunEntity
        {
            Id = r.Id,
            MselId = r.MselId,
            Status = r.Status,
            PlayerViewId = r.PlayerViewId,
            CiteEvaluationId = r.CiteEvaluationId,
            CiteScoringModelId = r.CiteScoringModelId,
            GalleryCollectionId = r.GalleryCollectionId,
            GalleryExhibitId = r.GalleryExhibitId,
            SteamfitterScenarioId = r.SteamfitterScenarioId,
            CasterWorkspaceId = r.CasterWorkspaceId,
            CasterRunId = r.CasterRunId,
            ActualStartTime = r.ActualStartTime,
            ActualEndTime = r.ActualEndTime
        };

        /// <summary>The MSEL's latest run of any status, or null. A copy without its stored documents, untracked.</summary>
        public static STT.Task<MselRunEntity> FindLatestRunAsync(BlueprintContext context, Guid mselId, CancellationToken ct) =>
            context.MselRuns
                .AsNoTracking()
                .Where(r => r.MselId == mselId)
                .OrderByDescending(r => r.DateCreated)
                .Select(WithoutDocuments)
                .FirstOrDefaultAsync(ct);

        /// <summary>
        /// The run a push request starts: a new Deploying run with the ids the MSEL holds now, added to the
        /// context without looking for an open one, so the open-run index refuses it when the MSEL has one.
        /// The request saves it with the MSEL's Pushing status, so the run exists before the queue takes the
        /// push.
        /// </summary>
        public static MselRunEntity AddRun(BlueprintContext context, MselEntity msel, Guid createdBy)
        {
            var run = new MselRunEntity
            {
                Id = Guid.NewGuid(),
                MselId = msel.Id,
                CreatedBy = createdBy,
                Status = MselRunStatus.Deploying
            };
            CopyIds(msel, run);
            context.MselRuns.Add(run);
            return run;
        }

        /// <summary>
        /// The run a push is working on: the MSEL's open run (the request made it, or a push that failed is
        /// redone with its ids, so it is the same deployment), or a new one for a push queued before runs were
        /// recorded. Either way it is Deploying and holds the ids the MSEL holds now. The caller saves.
        /// </summary>
        public static async STT.Task<MselRunEntity> StartRunAsync(BlueprintContext context, MselEntity msel, Guid createdBy, CancellationToken ct)
        {
            var run = await FindOpenRunAsync(context, msel.Id, ct) ?? AddRun(context, msel, createdBy);
            run.Status = MselRunStatus.Deploying;
            CopyIds(msel, run);
            return run;
        }

        /// <summary>
        /// Writes the ids the MSEL holds now to its open run, through ExecuteUpdateAsync like the push's other
        /// progress writes. An id the MSEL does not hold is left as the run has it. Not cancelled, for the
        /// same reason the MSEL's own Caster ids are not: an id Blueprint never recorded is an orphan.
        /// </summary>
        public static STT.Task<int> RecordIdsAsync(BlueprintContext context, MselEntity msel)
        {
            Guid? playerViewId = msel.PlayerViewId, citeEvaluationId = msel.CiteEvaluationId,
                citeScoringModelId = msel.CiteScoringModelId, galleryCollectionId = msel.GalleryCollectionId,
                galleryExhibitId = msel.GalleryExhibitId, steamfitterScenarioId = msel.SteamfitterScenarioId,
                casterWorkspaceId = msel.CasterWorkspaceId, casterRunId = msel.CasterRunId;
            return context.MselRuns
                .Where(r => r.MselId == msel.Id)
                .Where(IsOpen)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.DateModified, DateTime.UtcNow)
                    .SetProperty(r => r.PlayerViewId, r => playerViewId ?? r.PlayerViewId)
                    .SetProperty(r => r.CiteEvaluationId, r => citeEvaluationId ?? r.CiteEvaluationId)
                    .SetProperty(r => r.CiteScoringModelId, r => citeScoringModelId ?? r.CiteScoringModelId)
                    .SetProperty(r => r.GalleryCollectionId, r => galleryCollectionId ?? r.GalleryCollectionId)
                    .SetProperty(r => r.GalleryExhibitId, r => galleryExhibitId ?? r.GalleryExhibitId)
                    .SetProperty(r => r.SteamfitterScenarioId, r => steamfitterScenarioId ?? r.SteamfitterScenarioId)
                    .SetProperty(r => r.CasterWorkspaceId, r => casterWorkspaceId ?? r.CasterWorkspaceId)
                    .SetProperty(r => r.CasterRunId, r => casterRunId ?? r.CasterRunId),
                    CancellationToken.None);
        }

        /// <summary>
        /// Marks the push complete on the MSEL's open run: Active, and started now unless it already had a
        /// start. A MSEL with no open run (a Caster retry of a push from before runs were recorded) gets one.
        /// The caller saves, with the MSEL's own Deployed status.
        /// </summary>
        public static async STT.Task CompleteRunAsync(BlueprintContext context, MselEntity msel, Guid createdBy, CancellationToken ct)
        {
            var run = await StartRunAsync(context, msel, createdBy, ct);
            run.Status = MselRunStatus.Active;
            run.ActualStartTime ??= DateTime.UtcNow;
        }

        /// <summary>
        /// The ids a pull removes: the open run's, with any the run lacks taken from the MSEL, or the MSEL's
        /// alone when it has no open run. Untracked; nothing written to it is saved.
        /// </summary>
        public static async STT.Task<MselRunEntity> GetIdsToPullAsync(BlueprintContext context, MselEntity msel, CancellationToken ct)
        {
            var run = await context.MselRuns
                .AsNoTracking()
                .Where(r => r.MselId == msel.Id)
                .Where(IsOpen)
                .OrderByDescending(r => r.DateCreated)
                .Select(WithoutDocuments)
                .FirstOrDefaultAsync(ct);
            return WithMselIds(run, msel);
        }

        /// <summary>
        /// <paramref name="run"/>'s ids, with any it lacks taken from <paramref name="msel"/>; the MSEL's alone
        /// when there is no run. A new object either way, so the run row is not changed.
        /// </summary>
        public static MselRunEntity WithMselIds(MselRunEntity run, MselEntity msel) => new()
        {
            Id = run?.Id ?? Guid.Empty,
            MselId = msel.Id,
            Status = run?.Status ?? MselRunStatus.Active,
            PlayerViewId = run?.PlayerViewId ?? msel.PlayerViewId,
            CiteEvaluationId = run?.CiteEvaluationId ?? msel.CiteEvaluationId,
            CiteScoringModelId = run?.CiteScoringModelId ?? msel.CiteScoringModelId,
            GalleryCollectionId = run?.GalleryCollectionId ?? msel.GalleryCollectionId,
            GalleryExhibitId = run?.GalleryExhibitId ?? msel.GalleryExhibitId,
            SteamfitterScenarioId = run?.SteamfitterScenarioId ?? msel.SteamfitterScenarioId,
            CasterWorkspaceId = run?.CasterWorkspaceId ?? msel.CasterWorkspaceId,
            CasterRunId = run?.CasterRunId ?? msel.CasterRunId,
            ActualStartTime = run?.ActualStartTime,
            ActualEndTime = run?.ActualEndTime
        };

        /// <summary>
        /// Marks the MSEL's open run Removed once its integrations are deleted, and ended now unless End Event
        /// already ended it. Its ids stay, and any id in <paramref name="pulled"/> (what GetIdsToPullAsync
        /// gave the pull) that only the MSEL held is written to it, since the MSEL's are cleared in the same
        /// save. False when another cleanup already closed that run: it cleared the MSEL too, and a push since
        /// may have deployed it again, so the caller must leave the MSEL as it is. Written at once; the caller
        /// wraps it and its own save of the MSEL in one transaction, so a push cannot start between the two.
        /// </summary>
        public static STT.Task<bool> RemoveRunAsync(BlueprintContext context, MselRunEntity pulled, CancellationToken ct) =>
            CloseRunAsync(context, pulled, MselRunStatus.Removed, ct);

        /// <summary>
        /// Marks the MSEL's open run Cancelled once a cancel has deleted what its push made, and ended now
        /// unless it already had an end. Its ids stay, completed from <paramref name="pulled"/> as a removal's
        /// are, and false as a removal's is. Written at once, inside the caller's transaction.
        /// </summary>
        public static STT.Task<bool> CancelRunAsync(BlueprintContext context, MselRunEntity pulled, CancellationToken ct) =>
            CloseRunAsync(context, pulled, MselRunStatus.Cancelled, ct);

        private static async STT.Task<bool> CloseRunAsync(BlueprintContext context, MselRunEntity pulled, MselRunStatus status, CancellationToken ct)
        {
            // a MSEL pushed before runs were recorded has none to close
            if (pulled.Id == Guid.Empty)
                return true;
            // The run whose ids were pulled, not whichever is open now: a push since may have started another.
            // One conditional update, so of two cleanups that pulled the same run only one closes it.
            var now = DateTime.UtcNow;
            return await context.MselRuns
                .Where(r => r.Id == pulled.Id)
                .Where(IsOpen)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Status, status)
                    .SetProperty(r => r.ActualEndTime, r => r.ActualEndTime ?? now)
                    .SetProperty(r => r.DateModified, now)
                    .SetProperty(r => r.PlayerViewId, r => r.PlayerViewId ?? pulled.PlayerViewId)
                    .SetProperty(r => r.CiteEvaluationId, r => r.CiteEvaluationId ?? pulled.CiteEvaluationId)
                    .SetProperty(r => r.CiteScoringModelId, r => r.CiteScoringModelId ?? pulled.CiteScoringModelId)
                    .SetProperty(r => r.GalleryCollectionId, r => r.GalleryCollectionId ?? pulled.GalleryCollectionId)
                    .SetProperty(r => r.GalleryExhibitId, r => r.GalleryExhibitId ?? pulled.GalleryExhibitId)
                    .SetProperty(r => r.SteamfitterScenarioId, r => r.SteamfitterScenarioId ?? pulled.SteamfitterScenarioId)
                    .SetProperty(r => r.CasterWorkspaceId, r => r.CasterWorkspaceId ?? pulled.CasterWorkspaceId)
                    .SetProperty(r => r.CasterRunId, r => r.CasterRunId ?? pulled.CasterRunId),
                    ct) > 0;
        }

        /// <summary>
        /// Marks the MSEL's Deploying run Failed when its push stops on an error, through ExecuteUpdateAsync
        /// like the push's other error writes. A run in any other status is left alone, so a failed pull
        /// leaves an Active run Active. Not cancelled: the error has to be recorded.
        /// </summary>
        public static STT.Task<int> FailRunAsync(BlueprintContext context, Guid mselId) =>
            MoveRunStatusAsync(context, mselId, MselRunStatus.Deploying, MselRunStatus.Failed);

        /// <summary>
        /// Marks the MSEL's Failed run Deploying again when a Caster retry or another push of it is requested,
        /// and returns how many rows it changed: none means another request took the run first.
        /// </summary>
        public static STT.Task<int> RetryRunAsync(BlueprintContext context, Guid mselId, CancellationToken ct) =>
            MoveRunStatusAsync(context, mselId, MselRunStatus.Failed, MselRunStatus.Deploying, ct);

        private static STT.Task<int> MoveRunStatusAsync(BlueprintContext context, Guid mselId,
            MselRunStatus from, MselRunStatus to, CancellationToken ct = default) =>
            context.MselRuns
                .Where(r => r.MselId == mselId && r.Status == from)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Status, to)
                    .SetProperty(r => r.DateModified, DateTime.UtcNow), ct);

        private static void CopyIds(MselEntity msel, MselRunEntity run)
        {
            run.PlayerViewId = msel.PlayerViewId ?? run.PlayerViewId;
            run.CiteEvaluationId = msel.CiteEvaluationId ?? run.CiteEvaluationId;
            run.CiteScoringModelId = msel.CiteScoringModelId ?? run.CiteScoringModelId;
            run.GalleryCollectionId = msel.GalleryCollectionId ?? run.GalleryCollectionId;
            run.GalleryExhibitId = msel.GalleryExhibitId ?? run.GalleryExhibitId;
            run.SteamfitterScenarioId = msel.SteamfitterScenarioId ?? run.SteamfitterScenarioId;
            run.CasterWorkspaceId = msel.CasterWorkspaceId ?? run.CasterWorkspaceId;
            run.CasterRunId = msel.CasterRunId ?? run.CasterRunId;
        }
    }
}
