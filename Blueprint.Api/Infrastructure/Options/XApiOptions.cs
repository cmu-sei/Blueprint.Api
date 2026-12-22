// Copyright 2022 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using System;

namespace Blueprint.Api.Infrastructure.Options
{
    public class XApiOptions
    {
        public bool Enabled { get; set; }
        public string Endpoint { get; set; }
        public string Username { get; set; }
        public string Password { get; set; }
        public string IssuerUrl { get; set; }

        /// <summary>
        /// This API's base url, <c>api</c> path included (<c>https://host/api</c>), which every activity id starts
        /// with. A trailing slash is optional.
        /// </summary>
        public string ApiUrl { get; set; }

        /// <summary>The Blueprint UI's base url, which every <c>moreInfo</c> link starts with. A trailing slash is optional.</summary>
        public string UiUrl { get; set; }
        public string Platform { get; set; }
        public string EmailDomain { get; set; }
        public int RetentionDays { get; set; } = 7;
        public int ProcessingTimeoutMinutes { get; set; } = 10;
        public int ProcessingDelaySeconds { get; set; } = 30;

        public const int DefaultMaxStatementsPerRegistration = 5000;

        /// <summary>
        /// The most statements the Assessor View reads from the LRS for each registration (the MSEL and each
        /// integration it is pushed to) before it stops following the LRS's <c>more</c> links. Zero or less
        /// means the default.
        /// </summary>
        public int MaxStatementsPerRegistration { get; set; } = DefaultMaxStatementsPerRegistration;

        /// <summary>Whether xAPI is on and has an LRS account, which is what reading and sending statements need.</summary>
        public bool IsConfigured => Enabled && !string.IsNullOrWhiteSpace(Username);

        /// <summary>
        /// Whether statements can be recorded: xAPI is configured, and <see cref="ApiUrl"/> and <see cref="UiUrl"/>
        /// are both absolute http(s) urls. Without them a statement's ids and links are not valid.
        /// </summary>
        public bool CanRecord => IsConfigured && IsHttpUrl(ApiUrl) && IsHttpUrl(UiUrl);

        private static bool IsHttpUrl(string url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }
}
