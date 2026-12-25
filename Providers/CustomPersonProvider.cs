using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.CustomMetadata.Services;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Providers;
using JellyfinPerson = MediaBrowser.Controller.Entities.Person;

namespace Jellyfin.Plugin.CustomMetadata.Providers
{
    /// <summary>
    /// Biography, dates and birth place of a person of the plugin's directory. Jellyfin creates a person when an element first names
    /// them, and asks its providers once: at the end of a scan, or when their page is first opened. CastApplyService writes the same
    /// details (and the backgrounds) for the people it already knows.
    /// </summary>
    public class CustomPersonProvider : IRemoteMetadataProvider<JellyfinPerson, PersonLookupInfo>
    {
        private readonly PeopleStore _people;
        private readonly IHttpClientFactory _httpClientFactory;

        public CustomPersonProvider(PeopleStore people, IHttpClientFactory httpClientFactory)
        {
            _people = people;
            _httpClientFactory = httpClientFactory;
        }

        /// <inheritdoc />
        public string Name => "Custom Metadata Provider";

        /// <inheritdoc />
        public Task<MetadataResult<JellyfinPerson>> GetMetadata(PersonLookupInfo info, CancellationToken cancellationToken)
        {
            var result = new MetadataResult<JellyfinPerson>();
            var known = Plugin.Instance?.Configuration.EnableMetadata == false ? null : _people.FindByName(info.Name);
            if (known != null)
            {
                // The name stays the one of the casts: Jellyfin finds a person by it
                var person = new JellyfinPerson { Name = info.Name };
                result.HasMetadata = CastApplyService.WriteDetails(known, person);
                result.Item = person;
            }

            return Task.FromResult(result);
        }

        /// <inheritdoc />
        public Task<IEnumerable<RemoteSearchResult>> GetSearchResults(PersonLookupInfo searchInfo, CancellationToken cancellationToken)
            => Task.FromResult(Enumerable.Empty<RemoteSearchResult>());

        /// <inheritdoc />
        public Task<HttpResponseMessage> GetImageResponse(string url, CancellationToken cancellationToken)
            => _httpClientFactory.CreateClient().GetAsync(url, cancellationToken);
    }
}
