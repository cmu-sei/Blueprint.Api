// Copyright 2022 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Blueprint.Api.Infrastructure.Options
{
    public class ClientOptions
    {
        public string CiteApiUrl { get; set; }
        public string GalleryApiUrl { get; set; }
        public string PlayerApiUrl { get; set; }
        public string SteamfitterApiUrl { get; set; }
        public string CasterApiUrl { get; set; }

        public string CiteUiUrl { get; set; }
        public string GalleryUiUrl { get; set; }
        public string PlayerUiUrl { get; set; }
        public string SteamfitterUiUrl { get; set; }
        public string CasterUiUrl { get; set; }
        public string VmUiUrl { get; set; }
        public string BlueprintApiUrl { get; set; }
        public string BlueprintUiUrl { get; set; }

        // Maximum concurrent requests for MSEL push operations
        // Higher values = faster but more database connections
        // Lower values = slower but safer for limited connection pools
        public int CiteMaxConcurrentRequests { get; set; } = 5;
        public int GalleryMaxConcurrentRequests { get; set; } = 5;
        public int PlayerMaxConcurrentRequests { get; set; } = 3;

        // Caster run polling. A terraform apply can take far longer than any other push step.
        public int CasterCheckIntervalSeconds { get; set; } = 10;
        public int CasterPlanMaxWaitMinutes { get; set; } = 15;
        public int CasterApplyMaxWaitMinutes { get; set; } = 120;
        public int CasterDestroyMaxWaitMinutes { get; set; } = 60;

        // Player users, such as the account Caster's Terraform provider signs in as, put on the admin team of
        // every Player view pushed for a MSEL that uses Caster, so a run can manage that view's VMs.
        public List<Guid> CasterServiceUserIds { get; set; } = [];

        // How often to look for Steamfitter scenarios that are to start at their MSEL start time
        public int SteamfitterStartCheckSeconds { get; set; } = 30;
    }
}

