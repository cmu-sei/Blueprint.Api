// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using System;
using System.Collections.Generic;
using System.Linq;

namespace Blueprint.Api.Services
{
    /// <summary>
    /// What a Player application shows, so an AI draft adds one application for each view, whatever the
    /// applications are called: CITE without a section opens on the dashboard, as CITE Dashboard does.
    /// </summary>
    public static class PlayerApplicationViews
    {
        // the sections CITE and Gallery open on when the URL names none
        private static readonly Dictionary<string, string> _defaultSections = new(StringComparer.OrdinalIgnoreCase)
        {
            ["{citeUrl}"] = "dashboard",
            ["{galleryUrl}"] = "archive"
        };

        /// <summary>
        /// The URL without its trailing slash before the query; for CITE and Gallery only the section it opens on, their
        /// default when it names none, since every other parameter is the MSEL's own evaluation, exhibit or theme
        /// </summary>
        public static string View(string url)
        {
            url = (url ?? "").Trim();
            var query = url.IndexOf('?');
            var path = (query < 0 ? url : url[..query]).TrimEnd('/');
            var parameters = query < 0 ? "" : url[(query + 1)..];
            var app = _defaultSections.Keys.FirstOrDefault(k => path.Equals(k, StringComparison.OrdinalIgnoreCase));
            if (app == null)
                return path + (query < 0 ? "" : "?" + parameters);
            var section = parameters.Split('&').Select(p => p.Split('=', 2))
                .Where(p => p.Length == 2 && p[0].Equals("section", StringComparison.OrdinalIgnoreCase)).Select(p => p[1]).FirstOrDefault();
            return path + "?section=" + (section ?? _defaultSections[app]).ToLowerInvariant();
        }

        public static bool Same(string url, string other) =>
            string.Equals(View(url), View(other), StringComparison.OrdinalIgnoreCase);
    }
}
