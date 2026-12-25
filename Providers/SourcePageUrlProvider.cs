using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.CustomMetadata.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Providers;

namespace Jellyfin.Plugin.CustomMetadata.Providers
{
    /// <summary>
    /// Link to the page an element has on the site of its source, from the address typed in the source ("https://site.tld/v/{id}").
    /// Built when it is asked for: nothing is stored on the element, so a corrected address shows at once.
    /// </summary>
    public class SourcePageUrlProvider : IExternalUrlProvider
    {
        private readonly SourceResolver _sources;

        public SourcePageUrlProvider(SourceResolver sources)
        {
            _sources = sources;
        }

        /// <inheritdoc />
        public string Name => "Page d'origine";

        /// <inheritdoc />
        public IEnumerable<string> GetExternalUrls(BaseItem item)
        {
            if (item is not (Series or Season or Episode or Movie))
            {
                return Enumerable.Empty<string>();
            }

            // Any connector of the prefix may hold the address (API, dump or local)
            var addresses = (Plugin.Instance?.Configuration?.Sources ?? new List<Configuration.SourceConfiguration>())
                .Where(s => s.Enabled && !s.IsPeople)
                .Select(s => (Prefix: s.Prefix?.Trim(), Address: (item is Series ? s.SeriesPageUrl : item is Season ? s.SeasonPageUrl : s.VideoPageUrl)?.Trim()))
                .Where(s => !string.IsNullOrEmpty(s.Address))
                .ToList();
            return addresses.Count == 0
                ? Enumerable.Empty<string>()
                : SourceRefreshService.TagsOf(item).Select(tag => PageOf(tag, addresses)).Where(url => url != null).Distinct().ToList();
        }

        private string PageOf(string tag, List<(string Prefix, string Address)> addresses)
        {
            var prefix = _sources.ExtractPrefixFromId(tag);
            var address = addresses.FirstOrDefault(a => string.Equals(a.Prefix, prefix, StringComparison.OrdinalIgnoreCase)).Address;
            if (address == null)
            {
                return null;
            }

            var url = address.Replace("{id}", Uri.EscapeDataString(_sources.ExtractIdWithoutPrefix(tag)), StringComparison.OrdinalIgnoreCase);
            return Uri.TryCreate(url, UriKind.Absolute, out var page) && (page.Scheme == Uri.UriSchemeHttps || page.Scheme == Uri.UriSchemeHttp) ? url : null;
        }
    }
}
