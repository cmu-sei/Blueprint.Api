// Copyright 2022 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using Blueprint.Api.Data.Attributes;

namespace Blueprint.Api.Data.Models
{
    public class TeamEntity : BaseEntity
    {
        [Key]
        public Guid Id { get; set; }
        public string Name { get; set; }
        public string ShortName { get; set; }

        [SanitizeHtml]
        public string Description { get; set; }
        public Guid MselId { get; set; }
        public virtual MselEntity Msel { get; set; }
        public Guid? CiteTeamTypeId { get; set; }
        public string CiteTeamTypeName { get; set; }
        public string Email { get; set; }
        public bool canTeamLeaderInvite { get; set; }
        public bool canTeamMemberInvite { get; set; }
        // the template variable this team's Player team ID is written to; null writes it under the team's own name
        public string CasterTeamVariable { get; set; }
        // the Player team role, by name, the team gets in the view; null gives it Player's default
        // team role, or View Admin for a team named Admin
        public string PlayerTeamRoleName { get; set; }
        // its domain on the range, e.g. example-bank.com; a team and an organization carry the same range
        // fields, so one can become the other
        public string Domain { get; set; }
        public ICollection<TeamUserEntity> TeamUsers { get; set; } = new List<TeamUserEntity>();
        public virtual ICollection<CardTeamEntity> CardTeams { get; set; } = new HashSet<CardTeamEntity>();
        public virtual ICollection<PlayerApplicationTeamEntity> PlayerApplicationTeams { get; set; } = new HashSet<PlayerApplicationTeamEntity>();
        public virtual ICollection<PlayerFileTeamEntity> PlayerFileTeams { get; set; } = new HashSet<PlayerFileTeamEntity>();
        public virtual ICollection<InvitationEntity> Invitations { get; set; } = new HashSet<InvitationEntity>();
        public virtual ICollection<UserTeamRoleEntity> UserTeamRoles { get; set; } = new HashSet<UserTeamRoleEntity>();
        public virtual ICollection<CiteActionEntity> CiteActions { get; set; } = new HashSet<CiteActionEntity>();
        public virtual ICollection<CiteDutyEntity> CiteDuties { get; set; } = new HashSet<CiteDutyEntity>();
        public virtual ICollection<TeamCompetencyEntity> TeamCompetencies { get; set; } = new HashSet<TeamCompetencyEntity>();
    }

    public class TeamConfiguration : IEntityTypeConfiguration<TeamEntity>
    {
        public void Configure(EntityTypeBuilder<TeamEntity> builder)
        {
            builder.HasIndex(e => e.Id).IsUnique();
            builder
                .HasOne(d => d.Msel)
                .WithMany(d => d.Teams)
                .OnDelete(DeleteBehavior.Cascade);
        }
    }
}
