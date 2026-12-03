// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Blueprint.Api.ViewModels
{
    /// <summary>
    /// A change to an existing MSEL, asked for in the planner's words. Nothing is saved; the planner reviews the
    /// proposed changes and applies the ones they keep.
    /// </summary>
    public class MselAssistRequest
    {
        public string Prompt { get; set; }

        /// <summary>The conversation so far, oldest first, so a follow-up can refer to earlier answers</summary>
        public List<MselAssistMessage> History { get; set; } = new List<MselAssistMessage>();
    }

    public class MselAssistMessage
    {
        /// <summary>planner or assistant</summary>
        public string Role { get; set; }
        public string Text { get; set; }
    }

    public class MselAssistResult
    {
        /// <summary>What the assistant says back to the planner</summary>
        public string Reply { get; set; }

        /// <summary>A question the assistant needs answered before it can propose changes; empty when it proposed them</summary>
        public string Question { get; set; }

        public List<MselChange> Changes { get; set; } = new List<MselChange>();

        /// <summary>What was dropped from the model's answer, and why</summary>
        public List<string> Warnings { get; set; } = new List<string>();
    }

    /// <summary>
    /// One proposed change. Op says what it does; Target names the existing team, organization or card it changes,
    /// the number of the move, or the inject's reference (E1, E2, ...), or for a competency the team it belongs to
    /// (empty for the MSEL itself).
    /// </summary>
    public class MselChange
    {
        /// <summary>team.add, team.update, organization.add, organization.update, card.add, card.update, competency.add,
        /// competency.remove, move.add, move.update, inject.add, inject.update, column.add, column.update, integration.add, page.add,
        /// page.update, technique.add, network.add, network.update, host.add or host.update</summary>
        public string Op { get; set; }
        public string Target { get; set; }
        public string ShortName { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public string Summary { get; set; }
        public int? Move { get; set; }
        public int? Inject { get; set; }
        public string IdNumber { get; set; }

        /// <summary>A move's start, or an inject's time, in minutes from the start of the exercise</summary>
        public int? Minutes { get; set; }

        /// <summary>A move's situation description</summary>
        public string Situation { get; set; }

        /// <summary>The scenario date and time when a move opens, in ISO 8601 UTC</summary>
        public string SituationTime { get; set; }

        /// <summary>An inject's event type: Inject, Information or Facilitation</summary>
        public string EventType { get; set; }

        /// <summary>An inject's values by column name; for an edit, only the columns that change</summary>
        public Dictionary<string, string> Values { get; set; }

        /// <summary>A column's type: String, Html, Integer, Double, Boolean, DateTime, Url, Organization, Team, TeamsMultiple,
        /// SourceType, IpAddress, Network, AttackTechnique or DefensiveTechnique; a list is a String with options</summary>
        public string DataType { get; set; }

        /// <summary>A column's choices, in order; a column with options is chosen from a list. For an edit, the whole new list.</summary>
        public List<string> Options { get; set; }

        /// <summary>The Gallery article parameter a column fills, such as Summary or FromOrg</summary>
        public string GalleryParameter { get; set; }

        /// <summary>Whether a column shows on the participants' Exercise View</summary>
        public bool? OnExerciseView { get; set; }

        /// <summary>Whether a column shows on the scenario event list</summary>
        public bool? OnEventList { get; set; }

        /// <summary>The integration to turn on: Player, Gallery, Cite, Steamfitter or Caster</summary>
        public string Integration { get; set; }

        /// <summary>For CITE, the scoring model to author: MissionImpact, Likelihood or Nciss; none leaves it to the planner</summary>
        public string Preset { get; set; }

        /// <summary>A page's whole content, in HTML</summary>
        public string Content { get; set; }

        /// <summary>Whether every MSEL user, participants too, may see a page</summary>
        public bool? AllCanView { get; set; }

        /// <summary>A technique's id, as its release lists it</summary>
        public string Technique { get; set; }

        /// <summary>The domain of the release a technique is from</summary>
        public string Domain { get; set; }

        /// <summary>The technique an add puts in the MSEL's techniques, set by the server from Technique and Domain</summary>
        public System.Guid? TechniqueId { get; set; }

        /// <summary>
        /// For a column turned into a technique column: each inject's new value, and the techniques to add so the
        /// values name pooled ones. Worked out by the server when the change is checked; never sent or read.
        /// </summary>
        [JsonIgnore]
        public TechniqueColumnConversion Conversion { get; set; }

        /// <summary>The inject an edit changes, set by the server from Target so a later apply finds the same one</summary>
        public System.Guid? ScenarioEventId { get; set; }

        /// <summary>A network's range in CIDR form, such as 10.20.1.0/24</summary>
        public string Range { get; set; }

        /// <summary>What a host does, such as Workstation, Mail Server or Firewall</summary>
        public string Role { get; set; }

        /// <summary>A host's operating system</summary>
        public string OperatingSystem { get; set; }

        /// <summary>The name of the network a host's interface is on; with Address, the host's interface there</summary>
        public string Network { get; set; }

        /// <summary>The host's address on Network, inside that network's range</summary>
        public string Address { get; set; }

        /// <summary>The short names of the organizations and teams a network or host is linked to; the whole new list for an edit</summary>
        public List<string> LinkedTo { get; set; }

        /// <summary>The change as the planner reads it, written by the server</summary>
        public string Label { get; set; }
    }

    /// <summary>A text column's values as technique ids, by inject, and the techniques they need added to the MSEL</summary>
    public class TechniqueColumnConversion
    {
        public Dictionary<System.Guid, string> Values { get; } = new Dictionary<System.Guid, string>();
        public List<System.Guid> TechniquesToAdd { get; } = new List<System.Guid>();
    }

    public class MselAssistApply
    {
        public List<MselChange> Changes { get; set; } = new List<MselChange>();
    }

    public class MselAssistApplyResult
    {
        public List<MselChangeResult> Results { get; set; } = new List<MselChangeResult>();
    }

    public class MselChangeResult
    {
        public string Label { get; set; }
        public bool Applied { get; set; }
        public string Error { get; set; }
    }
}
