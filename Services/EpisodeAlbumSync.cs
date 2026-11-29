using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>
    /// Gives an album linked to an episode (same identifier, SourceConfiguration.SyncEpisodeAlbums) the episode's title and
    /// release date, a sort title "date number title" (albums then list in release order whatever their season) and its
    /// people (kept by <see cref="AlbumCastService"/>), and the release date to the album's photos and videos. Applied each
    /// time such an episode, album, photo or video is saved, and to all of them when the plugin's settings are saved. Only a
    /// differing value is written, which also ends the event this very write raises. A locked item or name is left alone.
    /// </summary>
    public class EpisodeAlbumSync : IHostedService
    {
        // a library scan saves items one after the other: they are gathered, then handled together
        private static readonly TimeSpan Gathering = TimeSpan.FromSeconds(3);

        private readonly ILibraryManager _library;
        private readonly AlbumCastService _cast;
        private readonly ILogger<EpisodeAlbumSync> _logger;
        private readonly CancellationTokenSource _stopping = new CancellationTokenSource();
        private readonly object _lock = new object();
        private HashSet<string> _pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool _everything;
        private bool _working;

        public EpisodeAlbumSync(ILibraryManager library, AlbumCastService cast, ILogger<EpisodeAlbumSync> logger)
        {
            _library = library;
            _cast = cast;
            _logger = logger;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _library.ItemUpdated += OnItemChanged;
            _library.ItemAdded += OnItemChanged;
            if (Plugin.Instance != null)
            {
                Plugin.Instance.ConfigurationChanged += OnConfigurationChanged;
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _library.ItemUpdated -= OnItemChanged;
            _library.ItemAdded -= OnItemChanged;
            if (Plugin.Instance != null)
            {
                Plugin.Instance.ConfigurationChanged -= OnConfigurationChanged;
            }

            _stopping.Cancel();
            return Task.CompletedTask;
        }

        private void OnItemChanged(object sender, ItemChangeEventArgs e)
        {
            // Cheap checks first: this event fires for every item of the library
            var item = e.Item;
            var media = SourceRefreshService.IsAlbumMedia(item);
            if (!(media || item is Episode || SourceRefreshService.IsAlbum(item)))
            {
                return;
            }

            var sources = SyncingSources();
            if (sources.Count == 0)
            {
                return;
            }

            // a photo or a video counts through its album (a scan reads the embedded date back into the file's item)
            var holder = media ? _library.GetItemById(item.ParentId) : item;
            if (holder == null || (media && !SourceRefreshService.IsAlbum(holder)))
            {
                return;
            }

            var ids = holder is Episode episode
                ? EpisodePhotoService.IdentifiersOf(episode)
                : new List<string> { EpisodeAlbumPhotos.IdentifierOf(holder) };
            Queue(ids.Where(id => EpisodeAlbumPhotos.BelongsTo(id, sources)).ToList(), false);
        }

        /// <summary>For a change that saves no item (the people written on episodes by the People screen)</summary>
        public void ApplyAll() => OnConfigurationChanged(this, null);

        private void OnConfigurationChanged(object sender, BasePluginConfiguration configuration)
        {
            if (SyncingSources().Count > 0)
            {
                Queue(new List<string>(), true);
            }
        }

        private void Queue(List<string> ids, bool everything)
        {
            if (ids.Count == 0 && !everything)
            {
                return;
            }

            lock (_lock)
            {
                _pending.UnionWith(ids);
                _everything |= everything;
                if (_working)
                {
                    return;
                }

                _working = true;
            }

            _ = Task.Run(WorkAsync);
        }

        private async Task WorkAsync()
        {
            while (true)
            {
                HashSet<string> ids;
                try
                {
                    await Task.Delay(Gathering, _stopping.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                lock (_lock)
                {
                    if (_pending.Count == 0 && !_everything)
                    {
                        _working = false;
                        return;
                    }

                    ids = _everything ? null : _pending;
                    _pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    _everything = false;
                }

                try
                {
                    await ApplyAsync(ids, _stopping.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "📷 [ALBUM SYNC] ⚠️ Could not copy the episodes' titles and dates to their albums");
                }
            }
        }

        /// <param name="ids">The identifiers to handle; null: all of them</param>
        private async Task ApplyAsync(HashSet<string> ids, CancellationToken cancellationToken)
        {
            var sources = SyncingSources();
            if (sources.Count == 0 || !(Plugin.Instance?.Configuration.EnableMetadata ?? false))
            {
                return;
            }

            var albums = _library.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.PhotoAlbum, BaseItemKind.Folder },
                Recursive = true
            })
                .Where(a => SourceRefreshService.IsAlbum(a) && !a.IsVirtualItem)
                .Select(a => (Album: a, Id: EpisodeAlbumPhotos.IdentifierOf(a)))
                .Where(a => EpisodeAlbumPhotos.BelongsTo(a.Id, sources) && (ids == null || ids.Contains(a.Id)))
                .ToList();
            if (albums.Count == 0)
            {
                return;
            }

            var episodes = EpisodesById(_library);
            foreach (var (album, id) in albums)
            {
                if (!episodes.TryGetValue(id, out var episode))
                {
                    continue;
                }

                try
                {
                    if (!album.IsLocked)
                    {
                        if (Copy(episode, album))
                        {
                            await album.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
                            _logger.LogInformation("📷 [ALBUM SYNC] ✅ {Id}: album '{Album}' follows its episode (sort title '{SortTitle}')", id, album.Name, album.ForcedSortName);
                        }

                        await _cast.ApplyAsync(album, cancellationToken, episode).ConfigureAwait(false);
                    }

                    await DateMediaAsync(episode, album, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "📷 [ALBUM SYNC] ⚠️ {Id}: the album '{Album}' could not follow its episode", id, album.Name);
                }
            }
        }

        // The photos and videos directly in the album take the episode's release date
        private async Task DateMediaAsync(Episode episode, BaseItem album, CancellationToken cancellationToken)
        {
            if (episode.PremiereDate is not DateTime date)
            {
                return;
            }

            var media = _library.GetItemList(new InternalItemsQuery { ParentId = album.Id, IncludeItemTypes = new[] { BaseItemKind.Photo, BaseItemKind.Video } })
                .Where(i => SourceRefreshService.IsAlbumMedia(i) && !i.IsVirtualItem && !i.IsLocked && i.PremiereDate?.Ticks != date.Ticks)
                .ToList();
            foreach (var item in media)
            {
                item.PremiereDate = date;
                item.ProductionYear = date.Year;
                await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
            }

            if (media.Count > 0)
            {
                _logger.LogInformation("📷 [ALBUM SYNC] ✅ Album '{Album}': {Count} photo(s) and video(s) dated {Date:yyyy-MM-dd}", album.Name, media.Count, date);
            }
        }

        /// <summary>The episode a linked album follows (its identifier belongs to a source with the option on), else null</summary>
        internal static Episode EpisodeOf(ILibraryManager library, BaseItem album)
        {
            if (!SourceRefreshService.IsAlbum(album) || !(Plugin.Instance?.Configuration.EnableMetadata ?? false))
            {
                return null;
            }

            var id = EpisodeAlbumPhotos.IdentifierOf(album);
            return EpisodeAlbumPhotos.BelongsTo(id, SyncingSources()) && EpisodesById(library).TryGetValue(id, out var episode) ? episode : null;
        }

        // Several episodes may carry an identifier: a file rather than a missing episode, the one it names first, then the earliest
        private static Dictionary<string, Episode> EpisodesById(ILibraryManager library)
        {
            var episodes = new Dictionary<string, Episode>(StringComparer.OrdinalIgnoreCase);
            var candidates = library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Episode }, Recursive = true })
                .OfType<Episode>()
                .SelectMany(e => EpisodePhotoService.IdentifiersOf(e).Select((id, rank) => (Id: id, Rank: rank, Episode: e)))
                .OrderBy(c => c.Episode.IsVirtualItem)
                .ThenBy(c => c.Rank)
                .ThenBy(c => c.Episode.ParentIndexNumber ?? int.MaxValue)
                .ThenBy(c => c.Episode.IndexNumber ?? int.MaxValue)
                .ThenBy(c => c.Episode.Path, StringComparer.Ordinal);
            foreach (var candidate in candidates)
            {
                episodes.TryAdd(candidate.Id, candidate.Episode);
            }

            return episodes;
        }

        // true when something of the album changed
        private static bool Copy(Episode episode, BaseItem album)
        {
            var changed = false;
            var title = episode.Name?.Trim();
            if (!string.IsNullOrEmpty(title) && album.LockedFields?.Contains(MetadataField.Name) != true && !string.Equals(album.Name, title, StringComparison.Ordinal))
            {
                album.Name = title;
                changed = true;
            }

            if (episode.PremiereDate is DateTime date && album.PremiereDate?.Ticks != date.Ticks)
            {
                album.PremiereDate = date;
                album.ProductionYear = date.Year;
                changed = true;
            }

            var sortTitle = SortTitle(album.PremiereDate, episode.IndexNumber, album.Name);
            if (sortTitle != null && !string.Equals(album.ForcedSortName, sortTitle, StringComparison.Ordinal))
            {
                album.ForcedSortName = sortTitle;
                changed = true;
            }

            return changed;
        }

        /// <summary>
        /// "20260501 003 Name": release date (yyyyMMdd), episode number, name; a missing date or number is left out, and null
        /// without both. Jellyfin compares the numbers of a sort title as numbers.
        /// </summary>
        private static string SortTitle(DateTime? date, int? number, string name)
        {
            var parts = new List<string>();
            if (date is DateTime released)
            {
                parts.Add(released.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
            }

            if (number is int episode && episode >= 0)
            {
                parts.Add(episode.ToString("000", CultureInfo.InvariantCulture));
            }

            if (parts.Count == 0)
            {
                return null;
            }

            parts.Add(name);
            return string.Join(' ', parts);
        }

        private static List<Configuration.SourceConfiguration> SyncingSources()
            => EpisodeAlbumPhotos.LinkingSources().Where(s => s.SyncEpisodeAlbums).ToList();
    }
}
