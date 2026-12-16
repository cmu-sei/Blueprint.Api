// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System.Collections.Generic;
using System.Linq;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Services;
using Blueprint.Api.ViewModels;
using Xunit;

namespace Blueprint.Api.Tests.Services;

/// <summary>The move at minute 0 the draft adds when the model's first move starts later.</summary>
public class MselDraftMoveZeroTests
{
    /// <summary>
    /// A model that numbers its first move 0 but starts it after minute 0 keeps that move: the added start move takes 0
    /// and the model's moves, with the CITE actions that name them, step up one.
    /// </summary>
    [Fact]
    public void Normalize_KeepsTheModelsMoveZero_WhenItAddsAStartMove()
    {
        var template = new MselEntity { Id = System.Guid.NewGuid(), Teams = [], Organizations = [], DataFields = [], Cards = [], UseCite = true };
        var draft = new MselDraft
        {
            Name = "Deep Bite",
            Moves =
            [
                new() { MoveNumber = 0, Description = "Outage", StartMinutes = 30 },
                new() { MoveNumber = 1, Description = "Press", StartMinutes = 60 }
            ],
            Teams = [new() { ShortName = "SOC", Name = "Security operations" }],
            CiteActions = [new() { MoveNumber = 0, Team = "SOC", Description = "Choose a lead" }]
        };

        MselDraftRules.Normalize(draft, template, 60, new Dictionary<string, CompetencyEntity>(), new List<string>(), designOnly: true);

        Assert.Equal([(0, "Start of exercise"), (1, "Outage"), (2, "Press")], draft.Moves.Select(m => (m.MoveNumber, m.Description)));
        Assert.Equal(1, Assert.Single(draft.CiteActions).MoveNumber);
    }
}
