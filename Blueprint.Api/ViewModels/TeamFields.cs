// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;

namespace Blueprint.Api.ViewModels
{
    /// <summary>
    /// The fields a Team's create and edit requests share. The owning MSEL is not one of them: only
    /// <see cref="TeamCreate"/> names it, so an edit cannot move a Team to another MSEL. Nor are the
    /// Team's users, roles, invitations or card and application assignments, which have their own
    /// endpoints.
    /// </summary>
    public abstract class TeamFields
    {
        public string Name { get; set; }
        public string ShortName { get; set; }
        public string Description { get; set; }
        public Guid? CiteTeamTypeId { get; set; }
        public string Email { get; set; }
        public bool canTeamLeaderInvite { get; set; }
        public bool canTeamMemberInvite { get; set; }
        // the template variable this team's Player team ID is written to; null writes it under the team's own name
        public string CasterTeamVariable { get; set; }
        // the Player team role, by name, the team gets in the view; null gives it Player's default
        public string PlayerTeamRoleName { get; set; }
        // its domain on the range, the same field as an organization's
        public string Domain { get; set; }
    }

    public class TeamCreate : TeamFields
    {
        public Guid Id { get; set; }
        public Guid? MselId { get; set; }
    }

    public class TeamEdit : TeamFields
    {
    }
}
