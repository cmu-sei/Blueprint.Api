// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Http;

namespace Blueprint.Api.ViewModels
{
    /// <summary>A file a MSEL gives the teams of its Player view. The file's bytes are downloaded separately.</summary>
    public class PlayerFile : Base
    {
        public Guid Id { get; set; }
        public Guid MselId { get; set; }
        public string Name { get; set; }
        public string ContentType { get; set; }
        public long Size { get; set; }
        /// <summary>The MSEL teams that get the file in Player</summary>
        public List<Guid> TeamIds { get; set; } = new();
    }

    /// <summary>Files to add to a MSEL, each given to the same teams.</summary>
    public class PlayerFileUploadForm
    {
        [Required]
        public List<IFormFile> ToUpload { get; set; } = new();
        /// <summary>The MSEL teams that get the files; at least one, as Player requires.</summary>
        public List<Guid> TeamIds { get; set; } = new();
    }

    /// <summary>A file's new name, which keeps its extension, and the teams that get it.</summary>
    public class PlayerFileEdit
    {
        [Required]
        public string Name { get; set; }
        public List<Guid> TeamIds { get; set; } = new();
    }

    /// <summary>The Player team role, by name, a team member gets on top of the team's; null or empty for none.</summary>
    public class TeamUserPlayerRole
    {
        public string PlayerTeamRoleName { get; set; }
    }
}
