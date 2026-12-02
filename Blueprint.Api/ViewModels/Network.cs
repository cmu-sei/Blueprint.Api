// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;

namespace Blueprint.Api.ViewModels
{
    /// <summary>
    /// A network of a MSEL's range, with the teams (which defend it) and organizations (which it belongs
    /// to) linked to it. A save sends the whole lists of links, which replace the stored ones.
    /// </summary>
    public class Network : Base
    {
        public Guid Id { get; set; }
        public Guid MselId { get; set; }
        public string Name { get; set; }
        public string Range { get; set; }
        public string Purpose { get; set; }
        public string CasterId { get; set; }
        public List<Guid> TeamIds { get; set; } = new();
        public List<Guid> OrganizationIds { get; set; } = new();
    }

    /// <summary>
    /// A host on a MSEL's range, with its interfaces on
    /// the MSEL's networks and the teams and organizations linked to it. A save sends the whole lists,
    /// which replace the stored ones.
    /// </summary>
    public class Host : Base
    {
        public Guid Id { get; set; }
        public Guid MselId { get; set; }
        public string Name { get; set; }
        public string Role { get; set; }
        public string OperatingSystem { get; set; }
        public string Description { get; set; }
        public string CasterId { get; set; }
        public List<HostInterface> Interfaces { get; set; } = new();
        public List<Guid> TeamIds { get; set; } = new();
        public List<Guid> OrganizationIds { get; set; } = new();
    }

    /// <summary>A host's interface on one of the MSEL's networks.</summary>
    public class HostInterface
    {
        public Guid NetworkId { get; set; }
        public string Address { get; set; }
    }
}
