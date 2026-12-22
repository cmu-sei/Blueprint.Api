// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Blueprint.Api.Data;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Infrastructure.Authorization;
using Blueprint.Api.Infrastructure.Exceptions;
using Blueprint.Api.Infrastructure.Extensions;
using Blueprint.Api.Infrastructure.Options;
using Blueprint.Api.ViewModels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Blueprint.Api.Services
{
    /// <summary>
    /// What the AI calls of one request are for. A service sets it before calling a model, and every call it makes
    /// is recorded against that MSEL or draft.
    /// </summary>
    public interface IAiUsageContext
    {
        string Operation { get; }
        Guid? MselId { get; }
        Guid? DraftId { get; }
        void Use(string operation, Guid? mselId = null, Guid? draftId = null);
    }

    public class AiUsageContext : IAiUsageContext
    {
        public string Operation { get; private set; }
        public Guid? MselId { get; private set; }
        public Guid? DraftId { get; private set; }

        public void Use(string operation, Guid? mselId = null, Guid? draftId = null)
        {
            Operation = operation;
            MselId = mselId;
            DraftId = draftId;
        }
    }

    /// <summary>Writes one row per model call, on its own context so it never saves anything else the request has in hand</summary>
    public interface IAiUsageRecorder
    {
        Task RecordAsync(string model, JsonElement message, int images, CancellationToken ct);

        /// <summary>One request to a speech model, as an <see cref="AiUsageRecorder.Audio"/> row whose input counts the characters voiced</summary>
        Task RecordSpeechAsync(string model, int characters, CancellationToken ct);
    }

    public class AiUsageRecorder : IAiUsageRecorder
    {
        /// <summary>
        /// The operation of a speech request, whatever the request is for. Its row's InputTokens are the characters voiced, so a
        /// speech model's usage needs no columns of its own.
        /// </summary>
        public const string Audio = "audio";
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IAiUsageContext _context;
        private readonly ClaimsPrincipal _user;
        private readonly AiOptions _aiOptions;
        private readonly ILogger<AiUsageRecorder> _logger;

        public AiUsageRecorder(IServiceScopeFactory scopeFactory, IAiUsageContext context, IPrincipal user, AiOptions aiOptions, ILogger<AiUsageRecorder> logger)
        {
            _scopeFactory = scopeFactory;
            _context = context;
            _user = user as ClaimsPrincipal;
            _aiOptions = aiOptions;
            _logger = logger;
        }

        public async Task RecordAsync(string model, JsonElement message, int images, CancellationToken ct)
        {
            var usage = Read(model, message, images);
            // an image call made for an article is a news photo; the MSEL's own picture keeps its operation
            usage.Operation = images > 0 ? (_context.Operation == "image" ? "image" : "photo") : _context.Operation ?? "other";
            await SaveAsync(usage, model, ct);
        }

        public Task RecordSpeechAsync(string model, int characters, CancellationToken ct) =>
            SaveAsync(new AiUsageEntity
            {
                Id = Guid.NewGuid(),
                Model = model,
                Operation = Audio,
                InputTokens = characters,
                DateCreated = DateTime.UtcNow
            }, model, ct);

        private async Task SaveAsync(AiUsageEntity usage, string model, CancellationToken ct)
        {
            usage.MselId = _context.MselId;
            usage.DraftId = _context.DraftId;
            usage.CreatedBy = UserId();
            usage.EstimatedCostMicros = CostMicros(usage);
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<BlueprintContext>();
                db.AiUsages.Add(usage);
                await db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // the call already happened; losing its record must not lose the planner's draft
                _logger.LogWarning(ex, "Could not record the AI usage of a {Operation} call on {Model}", usage.Operation, model);
            }
        }

        // the call already happened, so a price too large to total leaves it uncosted rather than failing it
        private long? CostMicros(AiUsageEntity usage)
        {
            try
            {
                return AiPricing.CostMicros(_aiOptions.Prices, usage);
            }
            catch (OverflowException ex)
            {
                _logger.LogWarning(ex, "The Ai:Prices of {Model} are too large to cost a {Operation} call", usage.Model, usage.Operation);
                return null;
            }
        }

        // a call made with no signed-in user, such as a background step, is recorded without one
        private Guid UserId()
        {
            try
            {
                return _user?.GetId() ?? Guid.Empty;
            }
            catch (ArgumentException)
            {
                return Guid.Empty;
            }
        }

        /// <summary>The usage a Messages API answer reports; an image call has no answer and counts one image</summary>
        public static AiUsageEntity Read(string model, JsonElement message, int images)
        {
            var usage = new AiUsageEntity { Id = Guid.NewGuid(), Model = model, Images = images, DateCreated = DateTime.UtcNow };
            if (message.ValueKind != JsonValueKind.Object)
                return usage;
            if (message.TryGetProperty("stop_reason", out var stop) && stop.ValueKind == JsonValueKind.String)
                usage.StopReason = stop.GetString();
            if (message.TryGetProperty("usage", out var counts) && counts.ValueKind == JsonValueKind.Object)
            {
                int Count(string name) => counts.TryGetProperty(name, out var value) && value.TryGetInt32(out var n) ? n : 0;
                usage.InputTokens = Count("input_tokens");
                usage.OutputTokens = Count("output_tokens");
                usage.CacheReadTokens = Count("cache_read_input_tokens");
                usage.CacheWriteTokens = Count("cache_creation_input_tokens");
            }
            return usage;
        }
    }

    public interface IAiUsageService
    {
        /// <param name="mselId"> The MSEL </param>
        /// <param name="hasSystemPermission"> Whether the caller has ViewMsels </param>
        /// <param name="includeCosts"> Whether the caller holds ViewAICosts; without it every cost field is null </param>
        /// <param name="ct"></param>
        Task<AiUsageSummary> GetByMselAsync(Guid mselId, bool hasSystemPermission, bool includeCosts, CancellationToken ct);
        Task<IEnumerable<AiUsageSummary>> GetAllAsync(DateTime? since, bool includeCosts, CancellationToken ct);
        /// <summary>Moves the calls made while drafting onto the MSEL the draft became</summary>
        Task LinkDraftAsync(Guid draftId, Guid mselId, CancellationToken ct);
    }

    public class AiUsageService : IAiUsageService
    {
        private readonly BlueprintContext _context;
        private readonly ClaimsPrincipal _user;

        public AiUsageService(BlueprintContext context, IPrincipal user)
        {
            _context = context;
            _user = user as ClaimsPrincipal;
        }

        public async Task<AiUsageSummary> GetByMselAsync(Guid mselId, bool hasSystemPermission, bool includeCosts, CancellationToken ct)
        {
            // what an exercise cost is for the people who own or run MSELs, not for every participant
            if (!hasSystemPermission && !await MselOwnerRequirement.IsMet(_user.GetId(), mselId, _context))
                throw new ForbiddenException();
            var msel = await _context.Msels.AsNoTracking().Where(m => m.Id == mselId).Select(m => new { m.Id, m.Name }).SingleOrDefaultAsync(ct)
                ?? throw new EntityNotFoundException<MselEntity>("MSEL not found with ID=" + mselId);
            var buckets = await Buckets(_context.AiUsages.Where(u => u.MselId == mselId), ct);
            var summary = Summarize(msel.Id, msel.Name, buckets);
            return includeCosts ? summary : WithoutCosts(summary);
        }

        public async Task<IEnumerable<AiUsageSummary>> GetAllAsync(DateTime? since, bool includeCosts, CancellationToken ct)
        {
            var query = _context.AiUsages.AsNoTracking().Where(u => u.MselId != null);
            if (since.HasValue)
            {
                // a date sent with no time zone is taken as UTC, which is all PostgreSQL compares a timestamptz with
                var from = since.Value.Kind == DateTimeKind.Unspecified
                    ? DateTime.SpecifyKind(since.Value, DateTimeKind.Utc)
                    : since.Value.ToUniversalTime();
                query = query.Where(u => u.DateCreated >= from);
            }
            var buckets = await Buckets(query, ct);
            var ids = buckets.Select(b => b.MselId.Value).Distinct().ToList();
            var names = await _context.Msels.AsNoTracking().Where(m => ids.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.Name, ct);
            var summaries = buckets.GroupBy(b => b.MselId.Value)
                .Select(g => Summarize(g.Key, names.GetValueOrDefault(g.Key), g.ToList()))
                .OrderByDescending(s => s.EstimatedCostMicros ?? 0).ThenByDescending(s => s.InputTokens + s.OutputTokens)
                .ToList();
            // ranked by cost above, but a caller without ViewAICosts must not read the cost off the order, so rank by tokens,
            // and equal tokens by ID rather than in the cost order they were left in
            return includeCosts
                ? summaries
                : summaries.OrderByDescending(s => s.InputTokens + s.OutputTokens).ThenBy(s => s.MselId).Select(WithoutCosts).ToList();
        }

        /// <summary>
        /// A summary with no dollar estimates, for a caller without ViewAICosts. Unpriced is cleared too, since the models with
        /// no price are the server's price list showing through.
        /// </summary>
        public static AiUsageSummary WithoutCosts(AiUsageSummary summary)
        {
            summary.EstimatedCostMicros = null;
            summary.Unpriced = new List<string>();
            foreach (var operation in summary.ByOperation)
                operation.EstimatedCostMicros = null;
            return summary;
        }

        public async Task LinkDraftAsync(Guid draftId, Guid mselId, CancellationToken ct)
        {
            // only the drafter's own calls, so a draft ID passed in cannot claim anyone else's
            var userId = _user.GetId();
            await _context.AiUsages
                .Where(u => u.DraftId == draftId && u.MselId == null && u.CreatedBy == userId)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.MselId, mselId), ct);
        }

        /// <summary>
        /// The calls of a query totalled in the database, one bucket per MSEL, operation and model, so a usage read loads one
        /// row per model an operation used instead of every call ever recorded. Each call carries the cost it
        /// was recorded with.
        /// </summary>
        private static Task<List<AiUsageBucket>> Buckets(IQueryable<AiUsageEntity> query, CancellationToken ct) =>
            query.AsNoTracking()
                .GroupBy(u => new { u.MselId, u.Operation, u.Model })
                .Select(g => new AiUsageBucket
                {
                    MselId = g.Key.MselId,
                    Operation = g.Key.Operation,
                    Model = g.Key.Model,
                    Calls = g.Count(),
                    Refused = g.Count(u => u.StopReason == "refusal"),
                    InputTokens = g.Sum(u => (long)u.InputTokens),
                    OutputTokens = g.Sum(u => (long)u.OutputTokens),
                    CacheReadTokens = g.Sum(u => (long)u.CacheReadTokens),
                    CacheWriteTokens = g.Sum(u => (long)u.CacheWriteTokens),
                    Images = g.Sum(u => (long)u.Images),
                    Priced = g.Count(u => u.EstimatedCostMicros != null),
                    EstimatedCostMicros = g.Sum(u => u.EstimatedCostMicros ?? 0),
                    FirstCall = g.Min(u => u.DateCreated),
                    LastCall = g.Max(u => u.DateCreated)
                })
                .ToListAsync(ct);

        /// <summary>Totals for a MSEL's buckets, by operation, with a cost estimate of the calls whose models had a price when they were made</summary>
        private static AiUsageSummary Summarize(Guid mselId, string mselName, List<AiUsageBucket> rows)
        {
            // the priced calls' total; no estimate, rather than zero, when none had a price
            static long? Cost(List<AiUsageBucket> calls) =>
                calls.Any(c => c.Priced > 0) ? calls.Sum(c => c.EstimatedCostMicros) : null;
            AiUsageTotals Totals(string name, List<AiUsageBucket> calls) => new()
            {
                Name = name,
                Calls = calls.Sum(c => c.Calls),
                Refused = calls.Sum(c => c.Refused),
                InputTokens = calls.Where(c => c.Operation != AiUsageRecorder.Audio).Sum(c => c.InputTokens),
                Characters = calls.Where(c => c.Operation == AiUsageRecorder.Audio).Sum(c => c.InputTokens),
                OutputTokens = calls.Sum(c => c.OutputTokens),
                CacheReadTokens = calls.Sum(c => c.CacheReadTokens),
                CacheWriteTokens = calls.Sum(c => c.CacheWriteTokens),
                // checked, so a total past what an int holds fails loudly instead of wrapping
                Images = checked((int)calls.Sum(c => c.Images)),
                EstimatedCostMicros = Cost(calls)
            };
            var all = Totals(mselName, rows);
            return new AiUsageSummary
            {
                MselId = mselId,
                MselName = mselName,
                Calls = all.Calls,
                Refused = all.Refused,
                InputTokens = all.InputTokens,
                OutputTokens = all.OutputTokens,
                CacheReadTokens = all.CacheReadTokens,
                CacheWriteTokens = all.CacheWriteTokens,
                Images = all.Images,
                Characters = all.Characters,
                EstimatedCostMicros = all.EstimatedCostMicros,
                Unpriced = rows.Where(r => r.Model != null && r.Priced < r.Calls).Select(r => r.Model).Distinct().Order().ToList(),
                FirstCall = rows.Count > 0 ? rows.Min(r => r.FirstCall) : null,
                LastCall = rows.Count > 0 ? rows.Max(r => r.LastCall) : null,
                ByOperation = rows.GroupBy(r => r.Operation ?? "other").OrderBy(g => g.Key).Select(g => Totals(g.Key, g.ToList())).ToList()
            };
        }

        /// <summary>The totals of the calls one MSEL made for one operation on one model</summary>
        private class AiUsageBucket
        {
            public Guid? MselId { get; set; }
            public string Operation { get; set; }
            public string Model { get; set; }
            public int Calls { get; set; }
            public int Refused { get; set; }
            public long InputTokens { get; set; }
            public long OutputTokens { get; set; }
            public long CacheReadTokens { get; set; }
            public long CacheWriteTokens { get; set; }
            public long Images { get; set; }
            /// <summary>The calls recorded with a cost; the rest were made while the model had no price</summary>
            public int Priced { get; set; }
            public long EstimatedCostMicros { get; set; }
            public DateTime FirstCall { get; set; }
            public DateTime LastCall { get; set; }
        }
    }
}
