using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Api
{
    /// <summary>
    /// Follows the redirects of the calls that carry a source's API key (HTTP client <see cref="ClientName"/>). .NET would send
    /// X-API-Key and the custom headers along to wherever the source redirects: another host only gets the public ones here.
    /// </summary>
    public class SourceRedirectHandler : DelegatingHandler
    {
        public const string ClientName = "CustomMetadata.Source";

        private const int MaxRedirects = 10;

        private readonly ILogger _logger;

        public SourceRedirectHandler(ILogger<SourceRedirectHandler> logger)
        {
            _logger = logger;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var url = request.RequestUri;
            for (var hop = 0; hop < MaxRedirects && request.Method == HttpMethod.Get; hop++)
            {
                var next = Target(url, response);
                if (next == null)
                {
                    break;
                }

                response.Dispose();
                var own = SourceHeaders.IsSameOwner(request.RequestUri, next);
                var follow = new HttpRequestMessage(HttpMethod.Get, next) { Version = request.Version, VersionPolicy = request.VersionPolicy };
                foreach (var header in request.Headers.NonValidated)
                {
                    if (own || SourceHeaders.IsPublicHeader(header.Key))
                    {
                        // The base address may hold a key in its query: not for others to read
                        var values = own || !header.Key.Equals("Referer", StringComparison.OrdinalIgnoreCase) ? header.Value.ToString() : header.Value.ToString().Split('?')[0];
                        follow.Headers.TryAddWithoutValidation(header.Key, values);
                    }
                }

                if (!own)
                {
                    _logger.LogInformation("📡 [API CLIENT] 🔐 {Host} redirects to {Other}: neither the API key nor the private headers are sent there", request.RequestUri.Authority, next.Authority);
                }

                url = next;
                response = await base.SendAsync(follow, cancellationToken).ConfigureAwait(false);
            }

            return response;
        }

        /// <summary>Where the answer redirects to; null when it does not, or to an address that is not to be followed (as .NET: never from https to http)</summary>
        private static Uri Target(Uri from, HttpResponseMessage response)
        {
            if ((int)response.StatusCode is not (300 or 301 or 302 or 303 or 307 or 308) || response.Headers.Location == null)
            {
                return null;
            }

            var next = new Uri(from, response.Headers.Location);
            return next.Scheme == Uri.UriSchemeHttps || (next.Scheme == Uri.UriSchemeHttp && from.Scheme == Uri.UriSchemeHttp) ? next : null;
        }
    }
}
