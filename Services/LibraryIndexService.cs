using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>One video item of the library, with what the theme's filtered lists filter and sort on.</summary>
    public sealed class IndexEntry
    {
        public Guid Id;
        public string Type;
        public string Name;
        public string SortName;
        public Guid? SeriesId;
        public string SeriesName;
        public Guid? SeasonId;
        public string SeasonName;
        public Guid? TopParentId;
        public int? Number;
        public int? SeasonNumber;
        public DateTime? Premiere;
        public DateTime? Created;
        public int? Year;
        public bool IsVirtual;
        public float? Rating;
        public long Ticks;
        public bool HasBackdrop;

        /// <summary>An episode with its own picture (primary image)</summary>
        public bool HasThumb;
        public string Overview;

        /// <summary>Parental rating (« 12 », « Tous publics »...)</summary>
        public string Classification;

        /// <summary>The parental rating Jellyfin filters by: its own, one typed over it, or the one of the series</summary>
        public int? AccessRating;
        public int? AccessSubRating;

        /// <summary>A series: Continuing, Ended or Unreleased, as Jellyfin names them</summary>
        public string Status;
        public string[] Genres;
        public string[] Tags;
        public string[] Studios;
        public string[] People;

        /// <summary>The place of the item's season in its series (see <see cref="LibraryIndexService"/>): depends on the other items</summary>
        [JsonIgnore]
        public int SeasonOrder;

        public IndexEntry Copy() => (IndexEntry)MemberwiseClone();
    }

    public sealed class PlayedItem
    {
        public bool Played;
        public int PlayCount;
        public DateTime? LastPlayedUtc;
        public long PositionTicks;
    }

    /// <summary>The library's video items as read at one moment. Shared between requests: never modified.</summary>
    public sealed class IndexSnapshot
    {
        public IReadOnlyList<IndexEntry> Entries;
        public IReadOnlyDictionary<Guid, IndexEntry> ById;

        /// <summary>
        /// Another number each time who may see what can differ: an item added, gone or moved, its tags or its parental rating.
        /// Other people or another title do not make it move.
        /// </summary>
        public long AccessVersion;

        /// <summary>When the whole library was read; what changed since then was read again item by item</summary>
        public DateTime ReadUtc;
    }

    /// <summary>
    /// What the theme's filtered lists (« Index ») need to filter, count and page a library on the server: one snapshot of
    /// every video item (genres, tags, studios, cast), kept in memory and read from Jellyfin's database in a few queries
    /// (asking the library item by item for the cast would cost one query per item). READ ONLY: nothing is ever written
    /// (D005). An item that changed is read again at the next request, alone, so an edit shows at once. Which items a user may
    /// see is asked to Jellyfin's own library (access, parental rating, blocked tags), and the watched states are read at each
    /// request. Log tag <c>🗂️ [LIBRARY INDEX]</c>.
    /// </summary>
    public sealed class LibraryIndexService : IHostedService
    {
        // a scan announces changes without pause: after a read, what is known is served for five times as long as it took,
        // never so long that somebody who has just edited something would notice
        private const int Rest = 5;
        private static readonly TimeSpan MaxRest = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

        // Jellyfin announces a refreshed item BEFORE it writes its people (MetadataService.SaveItemAsync): a change is read
        // again for this long, or a read made in between would leave the new people out until the next whole read
        private static readonly TimeSpan Settling = TimeSpan.FromSeconds(10);

        // more changes than this (a scan that finds files by the thousand): the whole library is read instead, and less often
        private const int MaxAgain = 2000;
        private static readonly TimeSpan MaxRestWhole = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan AccessAge = TimeSpan.FromSeconds(60);

        private static readonly BaseItemKind[] Kinds =
        {
            BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode, BaseItemKind.Movie, BaseItemKind.Video, BaseItemKind.MusicVideo
        };

        private readonly IDbContextFactory<JellyfinDbContext> _database;
        private readonly ILibraryManager _library;
        private readonly IDtoService _dtos;
        private readonly ILogger<LibraryIndexService> _logger;
        private readonly ConcurrentDictionary<(Guid User, Guid Parent), (HashSet<Guid> Ids, long Version, DateTime BuiltUtc)> _access = new();
        private readonly ConcurrentDictionary<Guid, DateTime> _changed = new();
        private readonly object _reading = new();
        private IndexSnapshot _snapshot;
        private long _restUntil;

        public LibraryIndexService(IDbContextFactory<JellyfinDbContext> database, ILibraryManager library, IDtoService dtos, ILogger<LibraryIndexService> logger)
        {
            _database = database;
            _library = library;
            _dtos = dtos;
            _logger = logger;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _library.ItemAdded += OnLibraryChanged;
            _library.ItemUpdated += OnLibraryChanged;
            _library.ItemRemoved += OnLibraryChanged;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _library.ItemAdded -= OnLibraryChanged;
            _library.ItemUpdated -= OnLibraryChanged;
            _library.ItemRemoved -= OnLibraryChanged;
            return Task.CompletedTask;
        }

        private void OnLibraryChanged(object sender, ItemChangeEventArgs e)
        {
            if (e?.Item is Episode || e?.Item is Series || e?.Item is Season || e?.Item is Video)
            {
                Changed(e.Item.Id);
            }
        }

        /// <summary>
        /// This item is to be read again. Called by whoever writes the people of an item directly: Jellyfin announces nothing
        /// when only they change (<c>ILibraryManager.UpdatePeopleAsync</c>).
        /// </summary>
        public void Changed(Guid id) => _changed[id] = DateTime.UtcNow;

        public IndexSnapshot Snapshot()
        {
            var known = _snapshot;
            if (known != null && !IsDue(known))
            {
                return known;
            }

            lock (_reading)
            {
                known = _snapshot;
                if (known != null && !IsDue(known))
                {
                    return known;
                }

                var watch = Stopwatch.StartNew();
                var started = DateTime.UtcNow;
                var changed = _changed.ToArray();
                try
                {
                    _snapshot = known == null || changed.Length > MaxAgain || started - known.ReadUtc > MaxAge
                        ? ReadAll(known, started)
                        : ReadAgain(known, changed.Select(c => c.Key).ToHashSet());
                    foreach (var change in changed.Where(c => started - c.Value > Settling))
                    {
                        // stays when it changed once more during the read
                        _changed.TryRemove(change);
                    }
                }
                catch (Exception ex) when (known != null)
                {
                    // the changes stay listed: the next request tries again
                    _logger.LogWarning(ex, "🗂️ [LIBRARY INDEX] ⚠️ The library could not be read again, what is known is served: {Message}", ex.Message);
                }

                var rest = watch.Elapsed * Rest;
                var most = changed.Length > MaxAgain ? MaxRestWhole : MaxRest;
                Interlocked.Exchange(ref _restUntil, (DateTime.UtcNow + (rest < most ? rest : most)).Ticks);
                return _snapshot;
            }
        }

        private bool IsDue(IndexSnapshot known)
        {
            var now = DateTime.UtcNow;
            return now.Ticks >= Interlocked.Read(ref _restUntil) && (!_changed.IsEmpty || now - known.ReadUtc > MaxAge);
        }

        /// <summary>
        /// The ids of the video items <paramref name="user"/> may see, in <paramref name="parentId"/> when given. Null for
        /// a scope this index cannot read (a view grouping several libraries).
        /// </summary>
        public HashSet<Guid> Visible(User user, Guid parentId, IndexSnapshot snapshot)
        {
            var key = (user.Id, parentId);
            if (_access.TryGetValue(key, out var kept) && kept.Version == snapshot.AccessVersion && DateTime.UtcNow - kept.BuiltUtc < AccessAge)
            {
                return kept.Ids;
            }

            var query = new InternalItemsQuery(user) { IncludeItemTypes = Kinds, Recursive = true };
            HashSet<Guid> ids;
            var parent = parentId == Guid.Empty ? null : _library.GetItemById<BaseItem>(parentId, user);
            if (parentId == Guid.Empty)
            {
                ids = _library.GetItemIds(query).ToHashSet();
            }
            else if (parent == null)
            {
                ids = new HashSet<Guid>();
            }
            else if (parent is CollectionFolder library)
            {
                // a library is not an ancestor of its items: they hang under the folders of its paths
                var folders = library.GetPhysicalFolders().Select(f => f.Id).ToHashSet();
                ids = Visible(user, Guid.Empty, snapshot)
                    .Where(id => snapshot.ById.TryGetValue(id, out var e) && e.TopParentId.HasValue && folders.Contains(e.TopParentId.Value))
                    .ToHashSet();
            }
            else if (parent is UserView)
            {
                return null;
            }
            else
            {
                query.AncestorIds = new[] { parentId };
                ids = _library.GetItemIds(query).ToHashSet();
            }

            _access[key] = (ids, snapshot.AccessVersion, DateTime.UtcNow);
            return ids;
        }

        /// <summary>
        /// The items of a page of results, as <c>/Items?Ids=</c> would answer them. Rights are asked again for each item,
        /// at this very request, by Jellyfin's own check: the ids the search worked on may be a minute old, and a query by
        /// ids would not apply the user's libraries by itself.
        /// </summary>
        public IReadOnlyList<BaseItemDto> Details(User user, IEnumerable<Guid> ids)
        {
            var items = ids.Select(id => _library.GetItemById<BaseItem>(id, user)).Where(item => item != null).ToList();
            var options = new DtoOptions(false)
            {
                Fields = new[] { ItemFields.Tags, ItemFields.DateCreated },
                ImageTypes = new[] { ImageType.Primary, ImageType.Backdrop, ImageType.Thumb },
                ImageTypeLimit = 1
            };
            return _dtos.GetBaseItemDtos(items, options, user);
        }

        /// <summary>The items the user finished (true) or started (false); the others are untouched.</summary>
        public Dictionary<Guid, bool> Watched(Guid userId)
        {
            using var db = _database.CreateDbContext();
            var rows = db.UserData.AsNoTracking()
                .Where(u => u.UserId == userId && (u.Played || u.PlaybackPositionTicks > 0))
                .Select(u => new { u.ItemId, u.Played })
                .ToList();
            var watched = new Dictionary<Guid, bool>(rows.Count);
            foreach (var row in rows)
            {
                // several rows per item are possible (one per data key): finished wins
                watched[row.ItemId] = row.Played || (watched.TryGetValue(row.ItemId, out var played) && played);
            }

            return watched;
        }

        /// <summary>The items the user put among their favourites</summary>
        public HashSet<Guid> Favorites(Guid userId)
        {
            using var db = _database.CreateDbContext();
            return db.UserData.AsNoTracking().Where(u => u.UserId == userId && u.IsFavorite).Select(u => u.ItemId).ToHashSet();
        }

        /// <summary>What the user played: when for the last time, how often, and where it was left. One line per item.</summary>
        public Dictionary<Guid, PlayedItem> Plays(Guid userId)
        {
            using var db = _database.CreateDbContext();
            return db.UserData.AsNoTracking()
                .Where(u => u.UserId == userId && (u.Played || u.PlaybackPositionTicks > 0))
                .Select(u => new { u.ItemId, u.Played, u.PlayCount, u.LastPlayedDate, u.PlaybackPositionTicks })
                .ToList()
                // several rows per item are possible (one per data key)
                .GroupBy(u => u.ItemId)
                .ToDictionary(g => g.Key, g => new PlayedItem
                {
                    Played = g.Any(u => u.Played),
                    PlayCount = g.Max(u => u.PlayCount),
                    LastPlayedUtc = g.Max(u => u.LastPlayedDate),
                    PositionTicks = g.OrderByDescending(u => u.LastPlayedDate).First().PlaybackPositionTicks
                });
        }

        /// <summary>The id Jellyfin gives a genre, for a link to its list</summary>
        public Guid GenreId(string name) => _library.GetGenreId(name);

        /// <summary>The person items behind names of the cast: their id, and whether they have a picture.</summary>
        public Dictionary<string, (Guid Id, bool HasImage)> Persons(IReadOnlyCollection<string> names)
        {
            var found = new Dictionary<string, (Guid, bool)>(StringComparer.OrdinalIgnoreCase);
            if (names.Count == 0)
            {
                return found;
            }

            using var db = _database.CreateDbContext();
            // the plugin has a Person of its own: Jellyfin's is meant here
            var type = typeof(MediaBrowser.Controller.Entities.Person).FullName;
            var wanted = names.ToList();
            var people = db.BaseItems.AsNoTracking()
                .Where(i => i.Type == type && wanted.Contains(i.Name))
                .Select(i => new { i.Id, i.Name, HasImage = i.Images.Any(m => m.ImageType == ImageInfoImageType.Primary) })
                .ToList();
            foreach (var person in people)
            {
                if (!found.TryGetValue(person.Name, out var kept) || (!kept.Item2 && person.HasImage))
                {
                    found[person.Name] = (person.Id, person.HasImage);
                }
            }

            return found;
        }

        private IndexSnapshot ReadAll(IndexSnapshot known, DateTime started)
        {
            var watch = Stopwatch.StartNew();
            var entries = Read(null);
            OrderSeasons(entries);
            _logger.LogInformation("🗂️ [LIBRARY INDEX] {Count} videos read in {Ms} ms", entries.Count, watch.ElapsedMilliseconds);
            return new IndexSnapshot { Entries = entries, ById = entries.ToDictionary(e => e.Id), AccessVersion = (known?.AccessVersion ?? 0) + 1, ReadUtc = started };
        }

        /// <summary>The same library with these items as they are now: changed, new or gone.</summary>
        private IndexSnapshot ReadAgain(IndexSnapshot known, HashSet<Guid> ids)
        {
            var watch = Stopwatch.StartNew();
            var read = Read(ids.ToList()).ToDictionary(e => e.Id);
            var differ = ids.Where(id => !Same(known.ById.GetValueOrDefault(id), read.GetValueOrDefault(id))).ToHashSet();
            if (differ.Count == 0)
            {
                return known;
            }

            var access = differ.Any(id => !SameAccess(known.ById.GetValueOrDefault(id), read.GetValueOrDefault(id)));

            // the seasons of a series are ordered among themselves: its items are copied, those of the known list being in use
            var series = differ.SelectMany(id => new[] { known.ById.GetValueOrDefault(id)?.SeriesId, read.GetValueOrDefault(id)?.SeriesId }).Where(id => id.HasValue).ToHashSet();
            var entries = new List<IndexEntry>(known.Entries.Count + differ.Count);
            var ordered = new List<IndexEntry>();
            foreach (var entry in known.Entries)
            {
                if (differ.Contains(entry.Id))
                {
                    // its place in the list is kept: the automatic pictures of the genres depend on it
                    if (read.Remove(entry.Id, out var now))
                    {
                        entries.Add(now);
                        ordered.Add(now);
                    }
                }
                else if (entry.SeriesId.HasValue && series.Contains(entry.SeriesId))
                {
                    var copy = entry.Copy();
                    entries.Add(copy);
                    ordered.Add(copy);
                }
                else
                {
                    entries.Add(entry);
                }
            }

            var added = read.Values.Where(e => differ.Contains(e.Id)).ToList();
            entries.AddRange(added);
            ordered.AddRange(added);
            OrderSeasons(ordered);
            _logger.LogDebug("🗂️ [LIBRARY INDEX] {Count} changed videos read again in {Ms} ms", differ.Count, watch.ElapsedMilliseconds);
            return new IndexSnapshot { Entries = entries, ById = entries.ToDictionary(e => e.Id), AccessVersion = known.AccessVersion + (access ? 1 : 0), ReadUtc = known.ReadUtc };
        }

        private static readonly JsonSerializerOptions EveryField = new() { IncludeFields = true };

        // most announcements (a picture, a scan that found nothing new) change nothing of what is kept here
        private static bool Same(IndexEntry a, IndexEntry b)
            => a == null || b == null ? a == b : JsonSerializer.Serialize(a, EveryField) == JsonSerializer.Serialize(b, EveryField);

        private static bool SameAccess(IndexEntry a, IndexEntry b)
            => a != null && b != null && a.TopParentId == b.TopParentId && a.SeriesId == b.SeriesId && a.SeasonId == b.SeasonId && a.IsVirtual == b.IsVirtual
                && a.Classification == b.Classification && a.AccessRating == b.AccessRating && a.AccessSubRating == b.AccessSubRating && a.Tags.SequenceEqual(b.Tags, StringComparer.Ordinal);

        /// <summary>The video items as the database holds them, or only those of <paramref name="only"/></summary>
        private List<IndexEntry> Read(List<Guid> only)
        {
            var types = new Dictionary<string, string>
            {
                [typeof(Series).FullName] = "Series",
                [typeof(Season).FullName] = "Season",
                [typeof(Episode).FullName] = "Episode",
                [typeof(Movie).FullName] = "Movie",
                [typeof(Video).FullName] = "Video",
                [typeof(MusicVideo).FullName] = "Video"
            };
            var typeNames = types.Keys.ToList();
            var strings = new Dictionary<string, string>(StringComparer.Ordinal);
            string Shared(string value) => value == null ? null : strings.TryGetValue(value, out var kept) ? kept : strings[value] = value;
            string[] Split(string values) => string.IsNullOrEmpty(values)
                ? Array.Empty<string>()
                : values.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Shared).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

            using var db = _database.CreateDbContext();
            var items = db.BaseItems.AsNoTracking().Where(i => typeNames.Contains(i.Type));
            var links = db.PeopleBaseItemMap.AsNoTracking();
            var images = db.BaseItemImageInfos.AsNoTracking();
            if (only != null)
            {
                items = items.Where(i => only.Contains(i.Id));
                links = links.Where(m => only.Contains(m.ItemId));
                images = images.Where(m => only.Contains(m.ItemId));
            }

            var seriesType = typeof(Series).FullName;

            // extras (trailers, bonus videos) and alternate versions are not items of their own in a list.
            // PrimaryVersionId is read by name: its type changed with Jellyfin 12, reading it this way does not bind to it
            var rows = items.Where(i => i.ExtraType == null && EF.Property<object>(i, "PrimaryVersionId") == null).Select(i => new
            {
                i.Id, i.Type, i.Name, i.SortName, i.SeriesId, i.SeriesName, i.SeasonId, i.SeasonName, i.TopParentId, i.IndexNumber, i.ParentIndexNumber,
                i.PremiereDate, i.DateCreated, i.ProductionYear, i.IsVirtualItem, i.CommunityRating, i.RunTimeTicks, i.Overview, i.OfficialRating, i.InheritedParentalRatingValue, i.InheritedParentalRatingSubValue, i.Genres, i.Tags, i.Studios,
                // a series' status has no column: Jellyfin keeps it in the JSON of what has none
                Data = i.Type == seriesType ? i.Data : null
            }).ToList();

            var cast = links
                .Where(m => items.Any(i => i.Id == m.ItemId))
                .Select(m => new { m.ItemId, m.People.Name })
                .ToList()
                .GroupBy(m => m.ItemId)
                .ToDictionary(g => g.Key, g => g.Select(m => Shared(m.Name)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());

            var backdrops = images
                .Where(m => m.ImageType == ImageInfoImageType.Backdrop)
                .Select(m => m.ItemId)
                .Distinct()
                .ToHashSet();

            var episodeType = typeof(Episode).FullName;
            var thumbs = images
                .Where(m => m.ImageType == ImageInfoImageType.Primary && items.Any(i => i.Id == m.ItemId && i.Type == episodeType))
                .Select(m => m.ItemId)
                .Distinct()
                .ToHashSet();

            return rows.Select(r => new IndexEntry
            {
                Id = r.Id,
                Type = types[r.Type],
                Name = r.Name ?? string.Empty,
                SortName = r.SortName ?? r.Name ?? string.Empty,
                SeriesId = r.SeriesId,
                SeriesName = Shared(r.SeriesName),
                SeasonId = r.SeasonId,
                SeasonName = Shared(r.SeasonName),
                TopParentId = r.TopParentId,
                Number = r.IndexNumber,
                SeasonNumber = r.ParentIndexNumber,
                Premiere = r.PremiereDate,
                Created = r.DateCreated,
                // a freshly added episode may have its date but no year yet
                Year = r.ProductionYear ?? r.PremiereDate?.Year,
                IsVirtual = r.IsVirtualItem,
                Rating = r.CommunityRating,
                Ticks = r.RunTimeTicks ?? 0,
                HasBackdrop = backdrops.Contains(r.Id),
                HasThumb = thumbs.Contains(r.Id),
                Overview = r.Overview,
                Classification = Shared(r.OfficialRating),
                AccessRating = r.InheritedParentalRatingValue,
                AccessSubRating = r.InheritedParentalRatingSubValue,
                Status = Shared(StatusIn(r.Data)),
                Genres = Split(r.Genres),
                Tags = Split(r.Tags),
                Studios = Split(r.Studios),
                People = cast.TryGetValue(r.Id, out var people) ? people : Array.Empty<string>()
            }).ToList();
        }

        private static string StatusIn(string data)
        {
            if (string.IsNullOrEmpty(data))
            {
                return null;
            }

            try
            {
                using var json = JsonDocument.Parse(data);
                return json.RootElement.TryGetProperty(nameof(Series.Status), out var status) && status.ValueKind == JsonValueKind.String ? status.GetString() : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>
        /// Where each season comes in its series: its number, else the number in its name, else (arcs...) its first
        /// release; specials last. Jellyfin often leaves episodes without a season number, so a season is judged as a whole.
        /// </summary>
        private static void OrderSeasons(List<IndexEntry> entries)
        {
            var seasons = entries
                .Where(e => e.Type == "Episode" || e.Type == "Season")
                .GroupBy(e => (Series: e.SeriesId, Season: e.Type == "Season" ? e.Id : e.SeasonId, Name: e.Type == "Episode" && e.SeasonId == null ? e.SeasonName : null))
                .Select(g =>
                {
                    var name = g.Select(e => e.Type == "Season" ? e.Name : e.SeasonName).FirstOrDefault(n => !string.IsNullOrEmpty(n)) ?? string.Empty;
                    var numbers = g.Select(e => e.Type == "Season" ? e.Number : e.SeasonNumber).Where(n => n.HasValue).Select(n => n.Value).ToList();
                    var special = numbers.Any(n => n <= 0);
                    int? number = numbers.Where(n => n > 0).Select(n => (int?)n).FirstOrDefault();
                    if (number == null)
                    {
                        var digits = new string(name.SkipWhile(c => !char.IsAsciiDigit(c)).TakeWhile(char.IsAsciiDigit).ToArray());
                        number = int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
                    }

                    return new
                    {
                        g.Key.Series,
                        Items = g.ToList(),
                        Group = special ? 2 : number.HasValue ? 0 : 1,
                        Number = number ?? 0,
                        Date = g.Min(e => e.Premiere) ?? DateTime.MaxValue,
                        Name = name
                    };
                });

            foreach (var series in seasons.GroupBy(s => s.Series))
            {
                var order = 0;
                foreach (var season in series.OrderBy(s => s.Group).ThenBy(s => s.Number).ThenBy(s => s.Date).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
                {
                    foreach (var entry in season.Items)
                    {
                        entry.SeasonOrder = order;
                    }

                    order++;
                }
            }
        }
    }
}
