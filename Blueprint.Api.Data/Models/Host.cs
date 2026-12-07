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
    /// A host on a MSEL's range: a workstation, server, router or other machine an exercise uses. It sits on
    /// any number of the MSEL's networks through its interfaces, one address on each, and any number of the
    /// MSEL's teams and organizations are linked to it.
    /// </summary>
    public class HostEntity : BaseEntity
    {
        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
        public Guid Id { get; set; }

        public Guid MselId { get; set; }
        public virtual MselEntity Msel { get; set; }

        // e.g. ws or mail01; with Caster, the name of a machine in the template
        public string Name { get; set; }
        // what it does, e.g. Workstation, Mail Server, Firewall
        public string Role { get; set; }
        public string OperatingSystem { get; set; }
        public string Description { get; set; }
        // the node of the MSEL's Caster topology this host came from, so an import updates it; null when it
        // was made in Blueprint
        public string CasterId { get; set; }

        public virtual ICollection<HostInterfaceEntity> Interfaces { get; set; } = new HashSet<HostInterfaceEntity>();
        public virtual ICollection<HostLinkEntity> Links { get; set; } = new HashSet<HostLinkEntity>();
    }

    /// <summary>A host's interface on one network of its MSEL, with the address it has there.</summary>
    public class HostInterfaceEntity
    {
        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
        public Guid Id { get; set; }

        public Guid HostId { get; set; }
        public virtual HostEntity Host { get; set; }

        public Guid NetworkId { get; set; }
        public virtual NetworkEntity Network { get; set; }

        // the host's address on the network, e.g. 10.20.0.10; null when not planned
        public string Address { get; set; }
    }

    /// <summary>A host's link to one team or one organization of its MSEL.</summary>
    public class HostLinkEntity
    {
        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
        public Guid Id { get; set; }

        public Guid HostId { get; set; }
        public virtual HostEntity Host { get; set; }

        public Guid? TeamId { get; set; }
        public virtual TeamEntity Team { get; set; }

        public Guid? OrganizationId { get; set; }
        public virtual OrganizationEntity Organization { get; set; }
    }

    public class HostConfiguration : IEntityTypeConfiguration<HostEntity>
    {
        public void Configure(EntityTypeBuilder<HostEntity> builder)
        {
            builder
                .HasOne(h => h.Msel)
                .WithMany(m => m.Hosts)
                .HasForeignKey(h => h.MselId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(h => new { h.MselId, h.Name }).IsUnique();
        }
    }

    public class HostInterfaceConfiguration : IEntityTypeConfiguration<HostInterfaceEntity>
    {
        public void Configure(EntityTypeBuilder<HostInterfaceEntity> builder)
        {
            builder
                .HasOne(i => i.Host)
                .WithMany(h => h.Interfaces)
                .HasForeignKey(i => i.HostId)
                .OnDelete(DeleteBehavior.Cascade);
            builder
                .HasOne(i => i.Network)
                .WithMany(n => n.Interfaces)
                .HasForeignKey(i => i.NetworkId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(i => new { i.HostId, i.NetworkId }).IsUnique();
        }
    }

    public class HostLinkConfiguration : IEntityTypeConfiguration<HostLinkEntity>
    {
        public void Configure(EntityTypeBuilder<HostLinkEntity> builder)
        {
            builder.ToTable(t => t.HasCheckConstraint(
                "CK_host_links_one_owner",
                "(team_id IS NULL) <> (organization_id IS NULL)"));
            builder
                .HasOne(l => l.Host)
                .WithMany(h => h.Links)
                .HasForeignKey(l => l.HostId)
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
            builder.HasIndex(l => new { l.HostId, l.TeamId }).IsUnique();
            builder.HasIndex(l => new { l.HostId, l.OrganizationId }).IsUnique();
        }
    }
}
