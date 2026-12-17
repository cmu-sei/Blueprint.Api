// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Blueprint.Api.Data.Models
{
    // A file the MSEL gives its Player view's teams, pushed with the view when the MSEL links no
    // view template. Every read that lists files projects Data out: it can be tens of megabytes.
    public class PlayerFileEntity : BaseEntity
    {
        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
        public Guid Id { get; set; }
        public Guid MselId { get; set; }
        public virtual MselEntity Msel { get; set; }
        public string Name { get; set; }
        public string ContentType { get; set; }
        public long Size { get; set; }
        public byte[] Data { get; set; }
        public virtual ICollection<PlayerFileTeamEntity> PlayerFileTeams { get; set; } = new HashSet<PlayerFileTeamEntity>();
    }

    // A team that gets the file in Player
    public class PlayerFileTeamEntity
    {
        public PlayerFileTeamEntity() { }
        public PlayerFileTeamEntity(Guid playerFileId, Guid teamId)
        {
            PlayerFileId = playerFileId;
            TeamId = teamId;
        }

        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
        public Guid Id { get; set; }
        public Guid PlayerFileId { get; set; }
        public PlayerFileEntity PlayerFile { get; set; }
        public Guid TeamId { get; set; }
        public TeamEntity Team { get; set; }
    }

    public class PlayerFileConfiguration : IEntityTypeConfiguration<PlayerFileEntity>
    {
        public void Configure(EntityTypeBuilder<PlayerFileEntity> builder)
        {
            builder
                .HasOne(f => f.Msel)
                .WithMany(m => m.PlayerFiles)
                .HasForeignKey(f => f.MselId)
                .OnDelete(DeleteBehavior.Cascade);
        }
    }

    public class PlayerFileTeamConfiguration : IEntityTypeConfiguration<PlayerFileTeamEntity>
    {
        public void Configure(EntityTypeBuilder<PlayerFileTeamEntity> builder)
        {
            builder.HasIndex(x => new { x.PlayerFileId, x.TeamId }).IsUnique();
            builder
                .HasOne(x => x.PlayerFile)
                .WithMany(f => f.PlayerFileTeams)
                .HasForeignKey(x => x.PlayerFileId)
                .OnDelete(DeleteBehavior.Cascade);
            builder
                .HasOne(x => x.Team)
                .WithMany(t => t.PlayerFileTeams)
                .HasForeignKey(x => x.TeamId)
                .OnDelete(DeleteBehavior.Cascade);
        }
    }
}
