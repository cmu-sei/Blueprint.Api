// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;

namespace Blueprint.Api.ViewModels
{
    /// <summary>A Player view marked as a template, which a MSEL can link for its push to clone.</summary>
    public class PlayerViewTemplate
    {
        public Guid Id { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
    }

    /// <summary>A Player team role, which a MSEL team or team member can be given by name.</summary>
    public class PlayerTeamRole
    {
        public Guid Id { get; set; }
        public string Name { get; set; }
    }

    /// <summary>
    /// What a MSEL's linked Player view template holds, read from Player as the caller: what a push clones.
    /// </summary>
    public class PlayerViewTemplateContents
    {
        public Guid TemplateId { get; set; }
        public string TemplateName { get; set; }
        public List<PlayerViewTemplateTeam> Teams { get; set; } = new();
        public List<PlayerViewTemplateApplication> Applications { get; set; } = new();
        public List<PlayerViewTemplateFile> Files { get; set; } = new();
    }

    public class PlayerViewTemplateTeam
    {
        public Guid Id { get; set; }
        public string Name { get; set; }
        public string RoleName { get; set; }
        /// <summary>The MSEL team of the same name, whose members a push adds to this team's clone; null when there is none.</summary>
        public Guid? MselTeamId { get; set; }
    }

    /// <summary>A template application, with what it takes from its Player application template filled in.</summary>
    public class PlayerViewTemplateApplication
    {
        public Guid Id { get; set; }
        public string Name { get; set; }
        public string Url { get; set; }
        public string Icon { get; set; }
        public bool? Embeddable { get; set; }
        public bool? LoadInBackground { get; set; }
        public List<PlayerViewTemplateApplicationTeam> Teams { get; set; } = new();
    }

    public class PlayerViewTemplateApplicationTeam
    {
        public Guid TeamId { get; set; }
        public string TeamName { get; set; }
        public int DisplayOrder { get; set; }
    }

    public class PlayerViewTemplateFile
    {
        public Guid Id { get; set; }
        public string Name { get; set; }
        public List<Guid> TeamIds { get; set; } = new();
    }
}
