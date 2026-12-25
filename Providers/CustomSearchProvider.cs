using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.CustomMetadata.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;

namespace Jellyfin.Plugin.CustomMetadata.Providers
{
    /// <summary>
    /// The search of every Jellyfin app finds by tag, genre, person, studio, series and synopsis too, as the theme's search page does
    /// (<see cref="LibraryDiscovery.Search"/>): each word anywhere in the element. Setting « Recherche étendue ».
    /// An « internal » provider: Jellyfin ADDS its results to its own, which it finds by title; those of an « external » one would
    /// replace them, music and people included (SearchManager, 12.4).
    /// </summary>
    public class CustomSearchProvider : IInternalSearchProvider
    {
        // Jellyfin's own provider gives 50 points or more to what it finds, and results are listed by points: a title stays first
        private const float MostPoints = 49;

        // Under this, a word of the synopsis that begins so is in half of the library
        private const int ShortestTerm = 3;

        private const int MostResults = 300;

        private static readonly BaseItemKind[] Playable = { BaseItemKind.Episode, BaseItemKind.Movie, BaseItemKind.Video };

        private readonly LibraryIndexService _index;
        private readonly IUserManager _users;
        private readonly ILibraryManager _library;

        public CustomSearchProvider(LibraryIndexService index, IUserManager users, ILibraryManager library)
        {
            _index = index;
            _users = users;
            _library = library;
        }

        /// <inheritdoc />
        public string Name => "Custom Metadata Provider";

        /// <inheritdoc />
        public MetadataPluginType Type => MetadataPluginType.SearchProvider;

        /// <inheritdoc />
        public int Priority => 200;

        /// <inheritdoc />
        public bool CanSearch(SearchProviderQuery query)
            => (Plugin.Instance?.Configuration?.EnableWideSearch ?? false) && query.UserId.HasValue && query.SearchTerm.Trim().Length >= ShortestTerm && Wanted(query).Count > 0;

        // The kinds asked for that the index holds. A season only by its name: its episodes and its series answer the same words.
        // Nothing for videos asked together with photos: a photo library's screen, where only titles are searched and counted.
        private static HashSet<string> Wanted(SearchProviderQuery query)
        {
            if (query.IncludeItemTypes.Contains(BaseItemKind.Photo) || query.MediaTypes.Contains(MediaType.Photo))
            {
                return new HashSet<string>();
            }

            var kinds = query.IncludeItemTypes.Length > 0 ? query.IncludeItemTypes : Playable.Append(BaseItemKind.Series).ToArray();
            return kinds.Except(query.ExcludeItemTypes)
                .Where(k => Playable.Contains(k)
                    ? query.MediaTypes.Length == 0 || query.MediaTypes.Contains(MediaType.Video)
                    : query.MediaTypes.Length == 0 && k is BaseItemKind.Series or BaseItemKind.Season)
                .Select(k => k.ToString()).ToHashSet();
        }

        /// <inheritdoc />
        public Task<IReadOnlyList<SearchResult>> SearchAsync(SearchProviderQuery query, CancellationToken cancellationToken)
            => Task.Run(() => Search(query), cancellationToken);   // beside Jellyfin's own search

        private IReadOnlyList<SearchResult> Search(SearchProviderQuery query)
        {
            var user = _users.GetUserById(query.UserId.Value);
            var snapshot = user == null ? null : _index.Snapshot();
            var visible = snapshot == null ? null : _index.Visible(user, query.ParentId ?? Guid.Empty, snapshot);
            if (visible == null)
            {
                return Array.Empty<SearchResult>();
            }

            var kinds = Wanted(query);
            var limit = Math.Clamp(query.Limit ?? 100, 1, MostResults);
            var found = new LibraryDiscovery(snapshot.Entries.Where(e => kinds.Contains(e.Type) && visible.Contains(e.Id)), snapshot.ById)
                .Search(LibraryDiscovery.Words(query.SearchTerm), string.Empty, limit);

            // One list per kind, the best first: the first of each kind, then the second of each…
            return found.Values.SelectMany(kind => kind.Rows.Select((row, rank) => (row.Id, Rank: rank)))
                .OrderBy(r => r.Rank).Take(limit)
                // What the user may see is known for a minute, and Jellyfin leaves an internal provider the care of it: asked again here
                .Where(r => _library.GetItemById<BaseItem>(r.Id, user) != null)
                .Select(r => new SearchResult(r.Id, MostPoints * (limit - r.Rank) / limit))
                .ToList();
        }
    }
}
