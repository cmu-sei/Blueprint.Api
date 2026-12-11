// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Blueprint.Api.Data;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Data.Models;
using Blueprint.Api.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace Blueprint.Api.Services
{
    /// <summary>
    /// Takes the ATT&amp;CK techniques a draft's injects show out of their text: each one a technique release an administrator has
    /// loaded has goes into the MSEL's technique pool, and into its inject's attack technique column. A technique no loaded
    /// release has is left out and reported, never made up, and a template with no attack technique column keeps the techniques
    /// in the inject's text only.
    /// </summary>
    public static class MselDraftTechniques
    {
        /// <summary>
        /// Puts the draft's techniques in the pool and in each inject's technique column value, before the injects are written.
        /// </summary>
        /// <param name="db"> Where the loaded technique releases are </param>
        /// <param name="msel"> The MSEL the draft is built into; only its columns are read </param>
        /// <param name="draft"> The draft; its injects' values are set </param>
        /// <param name="pooled"> The ids of the techniques the MSEL's pool already holds </param>
        /// <param name="addToPool"> Adds a technique to the MSEL's pool </param>
        /// <param name="note"> Reports what was left out, or why nothing was added </param>
        /// <param name="ct"></param>
        public static async Task ApplyAsync(BlueprintContext db, MselEntity msel, MselDraft draft, IReadOnlyCollection<Guid> pooled,
            Action<Guid> addToPool, Action<string> note, CancellationToken ct)
        {
            var named = draft.Injects
                .Select(inject => (inject, ids: IdsOf(inject.Techniques)))
                .Where(x => x.ids.Count > 0)
                .ToList();
            if (named.Count == 0)
                return;
            // the pool is the MSEL's own, so it is filled whether or not the template has a column to show them per inject
            var field = msel.DataFields.FirstOrDefault(f => f.DataType == DataFieldType.AttackTechnique);

            var wanted = named.SelectMany(x => x.ids).Select(id => id.ToUpperInvariant()).Distinct().ToList();
            var candidates = await db.Techniques.AsNoTracking()
                .Include(t => t.TechniqueRelease)
                .Where(t => !t.TechniqueRelease.IsDefensive && wanted.Contains(t.ExternalId.ToUpper()))
                .ToListAsync(ct);
            if (candidates.Count == 0)
            {
                var loaded = await db.TechniqueReleases.AnyAsync(r => !r.IsDefensive, ct);
                note(loaded
                    ? $"None of the ATT&CK techniques the injects name ({string.Join(", ", wanted)}) are in a loaded technique release, so they stay in the injects' text."
                    : "No technique release is loaded, so the ATT&CK techniques the injects name stay in their text. An administrator can load one under Technique Frameworks.");
                return;
            }

            // the pool takes each domain's techniques from one release: the one it already uses, else the newest that has them
            var pins = (await db.Techniques.AsNoTracking()
                    .Where(t => pooled.Contains(t.Id))
                    .Select(t => new { t.TechniqueRelease.Domain, t.TechniqueReleaseId })
                    .ToListAsync(ct))
                .GroupBy(t => t.Domain, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().TechniqueReleaseId, StringComparer.OrdinalIgnoreCase);
            var chosen = new Dictionary<string, TechniqueEntity>(StringComparer.OrdinalIgnoreCase);
            var left = new List<string>();
            foreach (var id in wanted)
            {
                var found = candidates.Where(t => t.ExternalId.Equals(id, StringComparison.OrdinalIgnoreCase)).ToList();
                TechniqueEntity pick = null;
                foreach (var domain in found.GroupBy(t => t.TechniqueRelease.Domain, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => pins.ContainsKey(g.Key)))
                {
                    if (pins.TryGetValue(domain.Key, out var pinned))
                        pick = domain.FirstOrDefault(t => t.TechniqueReleaseId == pinned);
                    else
                    {
                        pick = domain.OrderByDescending(t => t.TechniqueRelease.ReleaseDate ?? DateTime.MinValue)
                            .ThenByDescending(t => t.TechniqueRelease.DateCreated).First();
                        pins[domain.Key] = pick.TechniqueReleaseId;
                    }
                    if (pick != null)
                        break;
                }
                if (pick == null)
                    left.Add(id);
                else
                    chosen[id] = pick;
            }
            foreach (var technique in chosen.Values.DistinctBy(t => t.Id).Where(t => !pooled.Contains(t.Id)))
                addToPool(technique.Id);
            if (left.Count > 0)
                note($"Left out {string.Join(", ", left)} from the techniques: no loaded technique release the MSEL can use has {(left.Count == 1 ? "it" : "them")}. They stay in the injects' text.");

            if (field == null)
            {
                if (chosen.Count > 0)
                    note("The techniques the injects name are in the MSEL's pool. The template has no attack technique column, so they stay in each inject's text.");
                return;
            }
            foreach (var (inject, ids) in named)
            {
                var kept = ids.Where(chosen.ContainsKey).Select(id => chosen[id].ExternalId).Distinct().ToList();
                if (kept.Count == 0)
                    continue;
                // ids the draft already put in the column stay, when the MSEL can use them
                if (inject.Values.TryGetValue(field.Name, out var existing) && !string.IsNullOrWhiteSpace(existing))
                    kept = MselAssistRules.TechniqueIds(existing)
                        .Select(id => chosen.TryGetValue(id.ToUpperInvariant(), out var found) ? found.ExternalId : null)
                        .Where(id => id != null)
                        .Concat(kept)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                inject.Values[field.Name] = string.Join(", ", kept);
            }
        }

        // the id each item starts with: "T1566.001 Spearphishing Attachment" names T1566.001
        private static List<string> IdsOf(IEnumerable<string> items) =>
            (items ?? Enumerable.Empty<string>())
                .Select(item => item?.Split((char[])null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim('(', ')', ':', ',', '.', ' '))
                .Where(id => !string.IsNullOrEmpty(id))
                .Select(id => id.ToUpperInvariant())
                .Distinct()
                .ToList();
    }
}
