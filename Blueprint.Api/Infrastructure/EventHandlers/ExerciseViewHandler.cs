// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Blueprint.Api.Data;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Hubs;
using Crucible.Common.EntityEvents.Events;
using MediatR;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace Blueprint.Api.Infrastructure.EventHandlers
{
    /// <summary>
    /// Tells a MSEL's Exercise View page that what it shows may have changed: an event, a value, a column, a move or a
    /// card, or the MSEL itself, such as the move a facilitator started. The page reads what it may show again; the
    /// message carries only the MSEL's id, so nothing reaches a participant that the page would not show.
    /// </summary>
    public class ExerciseViewSignalRHandler(IHubContext<MainHub> hub, BlueprintContext db) :
        INotificationHandler<EntityCreated<ScenarioEventEntity>>,
        INotificationHandler<EntityUpdated<ScenarioEventEntity>>,
        INotificationHandler<EntityDeleted<ScenarioEventEntity>>,
        INotificationHandler<EntityCreated<DataValueEntity>>,
        INotificationHandler<EntityUpdated<DataValueEntity>>,
        INotificationHandler<EntityDeleted<DataValueEntity>>,
        INotificationHandler<EntityCreated<DataFieldEntity>>,
        INotificationHandler<EntityUpdated<DataFieldEntity>>,
        INotificationHandler<EntityDeleted<DataFieldEntity>>,
        INotificationHandler<EntityCreated<MoveEntity>>,
        INotificationHandler<EntityUpdated<MoveEntity>>,
        INotificationHandler<EntityDeleted<MoveEntity>>,
        INotificationHandler<EntityCreated<CardEntity>>,
        INotificationHandler<EntityUpdated<CardEntity>>,
        INotificationHandler<EntityDeleted<CardEntity>>,
        INotificationHandler<EntityUpdated<MselEntity>>
    {
        private Task Changed(Guid? mselId, CancellationToken ct) =>
            mselId is Guid id && id != Guid.Empty
                ? hub.Clients.Group(MainHub.ExerciseViewGroup(id)).SendAsync(MainHubMethods.ExerciseViewChanged, id, ct)
                : Task.CompletedTask;

        // a value names its event, not its MSEL; a value deleted with its event has none left to name it, and the
        // event's own deletion tells the page
        private async Task ValueChanged(DataValueEntity value, CancellationToken ct)
        {
            if (value.ScenarioEventId == null)
                return;
            var mselId = await db.ScenarioEvents.AsNoTracking()
                .Where(e => e.Id == value.ScenarioEventId)
                .Select(e => (Guid?)e.MselId)
                .SingleOrDefaultAsync(ct);
            await Changed(mselId, ct);
        }

        public Task Handle(EntityCreated<ScenarioEventEntity> notification, CancellationToken ct) => Changed(notification.Entity.MselId, ct);
        public Task Handle(EntityUpdated<ScenarioEventEntity> notification, CancellationToken ct) => Changed(notification.Entity.MselId, ct);
        public Task Handle(EntityDeleted<ScenarioEventEntity> notification, CancellationToken ct) => Changed(notification.Entity.MselId, ct);
        public Task Handle(EntityCreated<DataValueEntity> notification, CancellationToken ct) => ValueChanged(notification.Entity, ct);
        public Task Handle(EntityUpdated<DataValueEntity> notification, CancellationToken ct) => ValueChanged(notification.Entity, ct);
        public Task Handle(EntityDeleted<DataValueEntity> notification, CancellationToken ct) => ValueChanged(notification.Entity, ct);
        public Task Handle(EntityCreated<DataFieldEntity> notification, CancellationToken ct) => Changed(notification.Entity.MselId, ct);
        public Task Handle(EntityUpdated<DataFieldEntity> notification, CancellationToken ct) => Changed(notification.Entity.MselId, ct);
        public Task Handle(EntityDeleted<DataFieldEntity> notification, CancellationToken ct) => Changed(notification.Entity.MselId, ct);
        public Task Handle(EntityCreated<MoveEntity> notification, CancellationToken ct) => Changed(notification.Entity.MselId, ct);
        public Task Handle(EntityUpdated<MoveEntity> notification, CancellationToken ct) => Changed(notification.Entity.MselId, ct);
        public Task Handle(EntityDeleted<MoveEntity> notification, CancellationToken ct) => Changed(notification.Entity.MselId, ct);
        public Task Handle(EntityCreated<CardEntity> notification, CancellationToken ct) => Changed(notification.Entity.MselId, ct);
        public Task Handle(EntityUpdated<CardEntity> notification, CancellationToken ct) => Changed(notification.Entity.MselId, ct);
        public Task Handle(EntityDeleted<CardEntity> notification, CancellationToken ct) => Changed(notification.Entity.MselId, ct);
        public Task Handle(EntityUpdated<MselEntity> notification, CancellationToken ct) => Changed(notification.Entity.Id, ct);
    }
}
