// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Blueprint.Api.Data.Models
{
    /// <summary>
    /// A network of a MSEL's range: what a Caster template builds, or what a tabletop describes. Hosts sit
    /// on it through their interfaces, and any number of the MSEL's teams and organizations are linked
    /// to it. A network linked to none is shared.
    /// </summary>
    public class NetworkEntity : BaseEntity
    {
        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
        public Guid Id { get; set; }

        public Guid MselId { get; set; }
        public virtual MselEntity Msel { get; set; }

        // e.g. bank-lan; with Caster, the name of a network in the template
        public string Name { get; set; }
        // the address range in CIDR notation, e.g. 10.20.0.0/24; null when not planned
        public string Range { get; set; }
        // what the network is for, e.g. Office LAN or DMZ
        public string Purpose { get; set; }
        // the node of the MSEL's Caster topology this network came from, so an import updates it; null when
        // it was made in Blueprint
        public string CasterId { get; set; }

        public virtual ICollection<NetworkLinkEntity> Links { get; set; } = new HashSet<NetworkLinkEntity>();
        public virtual ICollection<HostInterfaceEntity> Interfaces { get; set; } = new HashSet<HostInterfaceEntity>();
    }

    /// <summary>A network's link to one team or one organization of its MSEL.</summary>
    public class NetworkLinkEntity
    {
        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
        public Guid Id { get; set; }

        public Guid NetworkId { get; set; }
        public virtual NetworkEntity Network { get; set; }

        public Guid? TeamId { get; set; }
        public virtual TeamEntity Team { get; set; }

        public Guid? OrganizationId { get; set; }
        public virtual OrganizationEntity Organization { get; set; }
    }

    public class NetworkConfiguration : IEntityTypeConfiguration<NetworkEntity>
    {
        public void Configure(EntityTypeBuilder<NetworkEntity> builder)
        {
            builder
                .HasOne(n => n.Msel)
                .WithMany(m => m.Networks)
                .HasForeignKey(n => n.MselId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(n => new { n.MselId, n.Name }).IsUnique();
        }
    }

    public class NetworkLinkConfiguration : IEntityTypeConfiguration<NetworkLinkEntity>
    {
        public void Configure(EntityTypeBuilder<NetworkLinkEntity> builder)
        {
            builder.ToTable(t => t.HasCheckConstraint(
                "CK_network_links_one_owner",
                "(team_id IS NULL) <> (organization_id IS NULL)"));
            builder
                .HasOne(l => l.Network)
                .WithMany(n => n.Links)
                .HasForeignKey(l => l.NetworkId)
                .OnDelete(DeleteBehavior.Cascade);
            builder
                .HasOne(l => l.Team)
                .WithMany()
                .HasForeignKey(l => l.TeamId)
                .OnDelete(DeleteBehavior.Cascade);
            builder
                .HasOne(l => l.Organization)
                .WithMany()
                .HasForeignKey(l => l.OrganizationId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(l => new { l.NetworkId, l.TeamId }).IsUnique();
            builder.HasIndex(l => new { l.NetworkId, l.OrganizationId }).IsUnique();
        }
    }
}
