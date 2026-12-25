using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.CustomMetadata.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;

namespace Jellyfin.Plugin.CustomMetadata.Providers
{
    /// <summary>
    /// « Similar » series and films in every Jellyfin app: what LibraryDiscovery finds for the theme's « Dans le même esprit » row
    /// (shared tags, people and genres, the rare ones first). Jellyfin's own provider takes, at random, whatever shares a genre
    /// and a tag; the first of the two in the library's settings leads, the other completes the list.
    /// </summary>
    public class CustomSimilarItemsProvider : ILocalSimilarItemsProvider
    {
        private readonly LibraryIndexService _index;
        private readonly ILibraryManager _library;

        public CustomSimilarItemsProvider(LibraryIndexService index, ILibraryManager library)
        {
            _index = index;
            _library = library;
        }

        /// <inheritdoc />
        public string Name => "Custom Metadata Provider";

        /// <inheritdoc />
        public MetadataPluginType Type => MetadataPluginType.LocalSimilarityProvider;

        /// <inheritdoc />
        public bool Supports(Type itemType) => itemType == typeof(Series) || itemType == typeof(Movie);

        /// <inheritdoc />
        public Task<IReadOnlyList<BaseItem>> GetSimilarItemsAsync(BaseItem item, SimilarItemsQuery query, CancellationToken cancellationToken)
        {
            var snapshot = query.User == null ? null : _index.Snapshot();
            if (snapshot == null || !snapshot.ById.TryGetValue(item.Id, out var entry))
            {
                return Task.FromResult<IReadOnlyList<BaseItem>>(Array.Empty<BaseItem>());
            }

            var visible = _index.Visible(query.User, Guid.Empty, snapshot);
            var excluded = query.ExcludeItemIds.ToHashSet();
            var limit = Math.Clamp(query.Limit ?? 24, 1, 50);
            var found = new LibraryDiscovery(snapshot.Entries.Where(e => visible.Contains(e.Id)), snapshot.ById)
                .Similar(entry, _index.Plays(query.User.Id), limit + excluded.Count);
            return Task.FromResult<IReadOnlyList<BaseItem>>(found.Rows.Where(r => !excluded.Contains(r.Id)).Take(limit)
                .Select(r => _library.GetItemById(r.Id)).Where(i => i != null).ToList());
        }
    }
}
