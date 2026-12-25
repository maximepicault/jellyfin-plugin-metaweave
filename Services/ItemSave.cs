using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>
    /// Saving an element of which only texts changed (studios, genres, tags, numbers, title). Saved as MetadataEdit, Jellyfin
    /// opens every picture of the element again (size, blurhash), although none changed. MetadataImport only reads the pictures
    /// that changed, but writes no NFO file, so that is asked for apart.
    /// </summary>
    public static class ItemSave
    {
        /// <summary>How many elements a long run reads, changes and saves together</summary>
        public const int GroupSize = 25;

        /// <summary>Writes the element and its NFO file, where its library has one. Its pictures must be as they were</summary>
        public static async Task SaveTextsAsync(this BaseItem item, CancellationToken cancellationToken)
        {
            await SaveNfoAsync(item).ConfigureAwait(false);
            await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataImport, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// The same for several elements: those of one folder are written in one transaction, then announced one by one. A group
        /// that fails is saved element by element, so that a bad one is alone to fail. Returns how many were written.
        /// </summary>
        public static async Task<int> SaveTextsAsync(IReadOnlyList<BaseItem> items, Action<BaseItem, Exception> failed, CancellationToken cancellationToken)
        {
            var saved = 0;
            // Only saving a video alone copies its genres to its other versions
            var alone = items.Where(i => i is Video { LocalAlternateVersions.Length: > 0 }).ToList();
            foreach (var group in items.Except(alone).GroupBy(i => i.ParentId).Select(g => g.ToList()))
            {
                try
                {
                    foreach (var item in group)
                    {
                        await SaveNfoAsync(item).ConfigureAwait(false);
                    }

                    // The parent only goes in the announcement
                    await BaseItem.LibraryManager.UpdateItemsAsync(group, group[0].GetParent(), ItemUpdateType.MetadataImport, cancellationToken).ConfigureAwait(false);
                    saved += group.Count;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    alone.AddRange(group);
                }
            }

            foreach (var item in alone)
            {
                try
                {
                    await item.SaveTextsAsync(cancellationToken).ConfigureAwait(false);
                    saved++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failed(item, ex);
                }
            }

            return saved;
        }

        private static async Task SaveNfoAsync(BaseItem item)
        {
            if (item.IsFileProtocol)
            {
                await BaseItem.ProviderManager.SaveMetadataAsync(item, ItemUpdateType.MetadataEdit).ConfigureAwait(false);
            }
        }
    }
}
