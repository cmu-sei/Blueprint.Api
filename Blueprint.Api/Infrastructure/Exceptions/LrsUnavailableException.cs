// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Net;

namespace Blueprint.Api.Infrastructure.Exceptions
{
    /// <summary>
    /// Thrown when the Learning Record Store cannot be reached or refuses a query, so its statements are
    /// unknown rather than none.
    /// </summary>
    public class LrsUnavailableException : Exception, IApiException
    {
        public LrsUnavailableException(string message, Exception innerException = null)
            : base(message, innerException)
        {
        }

        public HttpStatusCode GetStatusCode()
        {
            return HttpStatusCode.BadGateway;
        }
    }
}
