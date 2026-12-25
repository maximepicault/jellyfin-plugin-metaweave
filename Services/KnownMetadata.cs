using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.CustomMetadata.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>
    /// What the library already knows about an item, given back by the providers when a source did not answer. Without it, a
    /// refresh that replaces the metadata during a breakdown erases the synopsis and the genres: Jellyfin takes "nothing" (or
    /// the only cast or title typed in the plugin) for the new state. A source that answers "unknown element" is an answer.
    /// </summary>
    public static class KnownMetadata
    {
        /// <summary>The library item a provider is asked about: by its path, or by its stored id for a missing episode (no file)</summary>
        public static BaseItem Find(ILibraryManager library, string path, bool isFolder, string idWithPrefix)
        {
            if (!string.IsNullOrEmpty(path))
            {
                return library.FindByPath(path, isFolder);
            }

            return library.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Episode },
                IsVirtualItem = true,
                Recursive = true
            }).FirstOrDefault(i => string.Equals(CustomId.Get(i.ProviderIds), idWithPrefix, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>{partial} (null when nothing answered) completed with what the item holds; null when the item is new and nothing answered</summary>
        public static CustomMetadataResponse Complete(CustomMetadataResponse partial, BaseItem item)
        {
            if (item == null || (string.IsNullOrWhiteSpace(item.Overview) && !item.PremiereDate.HasValue && item.Genres.Length == 0 && item.Tags.Length == 0))
            {
                return partial;
            }

            return new CustomMetadataResponse
            {
                Title = string.IsNullOrWhiteSpace(partial?.Title) ? item.Name : partial.Title,
                Overview = string.IsNullOrWhiteSpace(partial?.Overview) ? item.Overview : partial.Overview,
                SeriesName = partial?.SeriesName,
                PremiereDate = partial?.PremiereDate ?? item.PremiereDate,
                CommunityRating = partial?.CommunityRating ?? item.CommunityRating,
                IndexNumber = partial?.IndexNumber ?? (item is MediaBrowser.Controller.Entities.TV.Episode ? item.IndexNumber : null),
                Tags = Union(partial?.Tags, item.Tags),
                Genres = Union(partial?.Genres, item.Genres),
                Studios = StudioStore.Current?.Settle(SourceRefreshService.TagsOf(item), Union(partial?.Studios, item.Studios), false).ToList() ?? Union(partial?.Studios, item.Studios),
                Cast = partial?.Cast,
                InheritedTags = partial?.InheritedTags,
                Chapters = partial?.Chapters,
                Details = ItemDetails.First(partial?.Details, ItemDetails.Of(item))
            };
        }

        /// <summary>
        /// The studios to write on an element. A source set to « no studio » leaves those Jellyfin has: a refresh that replaces the
        /// metadata would erase them if the provider said nothing.
        /// </summary>
        public static string[] Studios(CustomMetadataResponse metadata, string idWithPrefix, string path, bool isFolder)
        {
            if (metadata.Studios?.Count > 0)
            {
                return metadata.Studios.ToArray();
            }

            var dash = idWithPrefix?.IndexOf('-') ?? -1;
            return dash > 0 && StudioStore.RuleOf(idWithPrefix.Substring(0, dash))?.StudioMode == StudioStore.ModeNone
                ? Union(null, Find(BaseItem.LibraryManager, path, isFolder, idWithPrefix)?.Studios).ToArray()
                : Array.Empty<string>();
        }

        /// <summary>The people of the item that the result does not name yet, added to it</summary>
        public static void KeepPeople<T>(MediaBrowser.Controller.Providers.MetadataResult<T> result, BaseItem item, ILibraryManager library)
        {
            foreach (var person in item == null ? Array.Empty<PersonInfo>() : library.GetPeople(item).ToArray())
            {
                if (result.People?.Any(p => p.Type == person.Type && string.Equals(p.Name, person.Name, StringComparison.OrdinalIgnoreCase)) != true)
                {
                    result.AddPerson(person);
                }
            }
        }

        private static List<string> Union(List<string> first, string[] second)
            => (first ?? new List<string>()).Concat(second ?? Array.Empty<string>()).Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}
