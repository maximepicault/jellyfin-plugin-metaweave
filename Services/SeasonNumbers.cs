using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>
    /// Season number (ParentIndexNumber) of the episodes that have a file. Jellyfin fills it from the season for its own
    /// episodes, but it stays empty in a tagged season folder ("Saison 2023 {dm-a3}") when the file name names no season.
    /// Jellyfin then sorts the episodes of every season together, and "Next up" skips from one season to another.
    /// </summary>
    public static class SeasonNumbers
    {
        /// <summary>Number of the season whose folder holds this file, or null</summary>
        public static int? ForFile(ILibraryManager library, string episodePath)
        {
            var folder = string.IsNullOrEmpty(episodePath) ? null : Path.GetDirectoryName(episodePath);
            return string.IsNullOrEmpty(folder) ? null : (library.FindByPath(folder, true) as Season)?.IndexNumber;
        }

        /// <summary>
        /// Gives their season's number to the episodes that have none: those of managed series, untagged files included,
        /// and the tagged ones elsewhere (dump sources). Only fills
        /// an empty number, and leaves locked episodes alone. Returns how many were changed.
        /// </summary>
        public static async Task<int> FillAsync(ILibraryManager library, ILogger logger, CancellationToken cancellationToken)
        {
            var seasons = library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Season }, Recursive = true })
                .OfType<Season>()
                .Where(s => s.IndexNumber.HasValue)
                .GroupBy(s => s.Id)
                .ToDictionary(g => g.Key, g => g.First());
            var managedSeries = library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Series, BaseItemKind.Season }, Recursive = true })
                .Where(i => CustomId.Get(i.ProviderIds) != null || HasTag(i))
                .Select(i => i is Season season ? season.SeriesId : i.Id)
                .ToHashSet();

            var episodes = library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Episode }, IsVirtualItem = false, Recursive = true })
                .OfType<Episode>()
                .Where(e => !e.ParentIndexNumber.HasValue && !e.IsLocked && (managedSeries.Contains(e.SeriesId) || HasTag(e)) && seasons.ContainsKey(e.SeasonId))
                .ToList();

            var changed = 0;
            foreach (var listed in episodes)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Read again: the list may be old by now, and saving an old copy would undo what was written since
                if (library.GetItemById(listed.Id) is not Episode episode || episode.ParentIndexNumber.HasValue || episode.IsLocked || !seasons.TryGetValue(episode.SeasonId, out var season))
                {
                    continue;
                }

                try
                {
                    episode.ParentIndexNumber = season.IndexNumber;
                    await episode.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken);
                    changed++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "🔢 [SEASON NUMBER] ⚠️ '{Name}' could not be updated: {Message}", episode.Name, ex.Message);
                }
            }

            if (changed > 0)
            {
                logger.LogInformation("🔢 [SEASON NUMBER] ✅ {Count} episode(s) got the number of their season", changed);
            }

            return changed;
        }

        private static bool HasTag(BaseItem item)
            => !string.IsNullOrEmpty(item.Path) && TagParser.Extract(Path.GetFileName(item.Path.TrimEnd('/', '\\'))) != null;
    }
}
