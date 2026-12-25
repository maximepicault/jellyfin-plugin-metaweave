using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.CustomMetadata.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using JellyfinStudio = MediaBrowser.Controller.Entities.Studio;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>A studio of the gallery: an entry of the directory, or a studio Jellyfin knows and nobody described yet (Entry.Id null)</summary>
    public class StudioCard
    {
        public Studio Entry { get; set; }

        /// <summary>Elements of the library that carry it, under any of its names (missing episodes left out)</summary>
        public int Items { get; set; }

        /// <summary>By kind: Series, Season, Episode, Movie, Video, PhotoAlbum, Photo</summary>
        public Dictionary<string, int> Counts { get; set; } = new Dictionary<string, int>();

        /// <summary>Of these, the elements that still carry a former name or a code, and are not locked in Jellyfin</summary>
        public int Outdated { get; set; }

        /// <summary>Prefixes of the sources these elements come from</summary>
        public List<string> Prefixes { get; set; } = new List<string>();

        /// <summary>Jellyfin's own item, and which of its pictures to show when the entry has no logo (null: none)</summary>
        public Guid? JellyfinId { get; set; }

        public string JellyfinImage { get; set; }
    }

    /// <summary>A value received from the sources that leads to no known studio, or looks like another name of one</summary>
    public class StudioWaiting
    {
        public string Prefix { get; set; }

        public string Value { get; set; }

        /// <summary>A code no name came with (else a name)</summary>
        public bool IsCode { get; set; }

        public int Items { get; set; }

        /// <summary>The studio it looks like; the id is null when that one has no entry yet</summary>
        public string SuggestedId { get; set; }

        public string SuggestedName { get; set; }
    }

    public class StudioApplyStatus
    {
        public bool Running { get; set; }
        public int Total { get; set; }
        public int Done { get; set; }
        public int Changed { get; set; }
        public int Failed { get; set; }
        public DateTime? FinishedAt { get; set; }
    }

    /// <summary>
    /// The studios in the library: who carries which, what waits to be linked, and the writing of the directory into Jellyfin: the name
    /// on the elements, the logo and the text on Jellyfin's studio item. Only elements that carry the tag of a source are changed.
    /// </summary>
    public class StudioService : IHostedService
    {
        private static readonly Dictionary<string, string> Kinds = new Dictionary<string, string>
        {
            [typeof(Series).FullName] = "Series", [typeof(Season).FullName] = "Season", [typeof(Episode).FullName] = "Episode", [typeof(Movie).FullName] = "Movie",
            [typeof(Video).FullName] = "Video", [typeof(MusicVideo).FullName] = "Video", [typeof(PhotoAlbum).FullName] = "PhotoAlbum", [typeof(Photo).FullName] = "Photo"
        };

        // Words that do not tell two studios apart
        private static readonly HashSet<string> Common = new HashSet<string>(StringComparer.Ordinal)
        {
            "studio", "studios", "film", "films", "production", "productions", "les", "le", "la", "l", "du", "de", "des", "d", "the", "inc", "ltd", "llc", "sa", "sas", "sarl", "gmbh", "co"
        };

        private readonly ILibraryManager _library;
        private readonly IProviderManager _providers;
        private readonly IDbContextFactory<JellyfinDbContext> _database;
        private readonly StudioStore _store;
        private readonly LocalSourceStore _images;
        private readonly ILogger<StudioService> _logger;

        private readonly object _lock = new object();
        private (DateTime At, List<Use> Uses)? _uses;
        private volatile bool _stale;

        // Work asked for while a run is going on joins it
        private readonly HashSet<string> _askedStudios = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _askedPrefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private StudioApplyStatus _status = new StudioApplyStatus();

        // Studio name → already checked in Jellyfin since the server started, or since the directory changed
        private readonly ConcurrentDictionary<string, bool> _ensured = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        private List<Studio> _ensuredFor;
        private readonly SemaphoreSlim _writing = new SemaphoreSlim(1, 1);

        public StudioService(ILibraryManager library, IProviderManager providers, IDbContextFactory<JellyfinDbContext> database, StudioStore store, LocalSourceStore images, ILogger<StudioService> logger)
        {
            _library = library;
            _providers = providers;
            _database = database;
            _store = store;
            _images = images;
            _logger = logger;
        }

        // ---------------------------------------------------------------- each time an element is saved

        // Jellyfin MERGES the studios of a refreshed element with the ones it had: a former name would stay next to the new one. So the
        // names are settled each time an element of a source is saved (idempotent, which also ends the event this raises).
        // Inside the event, on the copy just saved: the refresh that saves it waits. Written a moment later from another thread, that
        // copy would overwrite what the refresh had saved meanwhile (a season lost its title and its identifier that way).
        public Task StartAsync(CancellationToken cancellationToken)
        {
            _library.ItemAdded += OnItemChanged;
            _library.ItemUpdated += OnItemChanged;
            _library.ItemRemoved += OnItemRemoved;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _library.ItemAdded -= OnItemChanged;
            _library.ItemUpdated -= OnItemChanged;
            _library.ItemRemoved -= OnItemRemoved;
            return Task.CompletedTask;
        }

        private void OnItemRemoved(object sender, ItemChangeEventArgs e) => _stale = true;

        private void OnItemChanged(object sender, ItemChangeEventArgs e)
        {
            var item = e.Item;
            if (!IsKind(item))
            {
                return;
            }

            _stale = true;
            if ((StudiosOf(item).Length == 0 && !StandsSomewhere()) || !IsManaged(item))
            {
                return;
            }

            try
            {
                SettleAsync(item, false).GetAwaiter().GetResult();
                var directory = _store.All();
                if (!ReferenceEquals(directory, _ensuredFor))
                {
                    _ensuredFor = directory;
                    _ensured.Clear();
                }

                // Jellyfin's studio items (logo, text) are others than the element saved: they need not hold it back
                var names = StudiosOf(item).Where(n => _ensured.TryAdd(n, true)).ToList();
                if (names.Count > 0)
                {
                    _ = Task.Run(async () =>
                    {
                        foreach (var name in names) { await WriteStudioAsync(name, CancellationToken.None); }
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "🏢 [STUDIOS] ⚠️ Could not settle the studios of '{Name}'", item.Name);
            }
        }

        /// <summary>The studios of an element. Jellyfin reads one saved without any back with a single empty name</summary>
        private static string[] StudiosOf(BaseItem item) => (item.Studios ?? Array.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();

        private static bool IsKind(BaseItem item) => item is Series || item is Season || item is Episode || item is Movie || item is Photo || item is PhotoAlbum || item is MusicVideo || item?.GetType() == typeof(Video);

        /// <summary>A source at least is a studio: its elements may have none yet</summary>
        private static bool StandsSomewhere() => (Plugin.Instance?.Configuration?.Sources ?? new List<SourceConfiguration>()).Any(s => s.StudioMode == StudioStore.ModeIs);

        private static HashSet<string> SourcePrefixes() => (Plugin.Instance?.Configuration?.Sources ?? new List<SourceConfiguration>())
            .Where(s => !s.IsPeople && !string.IsNullOrWhiteSpace(s.Prefix)).Select(s => s.Prefix.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);

        private static string PrefixOf(string tag) => tag?.IndexOf('-') is int dash && dash > 0 ? tag.Substring(0, dash) : null;

        private static bool IsManaged(BaseItem item)
        {
            var prefixes = SourcePrefixes();
            return prefixes.Count > 0 && TagsFor(item).Any(t => PrefixOf(t) is string p && prefixes.Contains(p));
        }

        /// <summary>Gives the element the studios it should carry. Returns whether it changed; one locked in Jellyfin is left alone</summary>
        private async Task<bool> SettleAsync(BaseItem item, bool fill)
        {
            if (!Settle(item, fill))
            {
                return false;
            }

            await item.SaveTextsAsync(CancellationToken.None);
            return true;
        }

        /// <summary>The same without saving it</summary>
        private bool Settle(BaseItem item, bool fill)
        {
            if (item.IsLocked || (item.LockedFields?.Contains(MetadataField.Studios) ?? false))
            {
                return false;
            }

            var studios = StudiosOf(item);
            var wanted = _store.Settle(TagsFor(item), studios, fill);
            if (wanted.SequenceEqual(studios, StringComparer.Ordinal))
            {
                return false;
            }

            item.Studios = wanted;
            return true;
        }

        // ---------------------------------------------------------------- who carries what

        /// <summary>Elements of one kind, from one source, with the same studios</summary>
        private sealed record Use(string Kind, string Prefix, string[] Studios, bool Locked, int Items);

        private static string[] Split(string studios) => (studios ?? string.Empty).Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        private List<(Guid Id, string Kind, string Prefix, string Studios, bool Locked, string Path)> ReadLibrary()
        {
            var types = Kinds.Keys.ToList();
            using var db = _database.CreateDbContext();
            var rows = db.BaseItems.AsNoTracking()
                .Where(i => types.Contains(i.Type) && i.Studios != null && i.Studios != string.Empty && i.ExtraType == null && !i.IsVirtualItem)
                .Select(i => new { i.Id, i.Type, i.Studios, i.Path, Locked = i.IsLocked || i.LockedFields.Any(f => f.Id == (int)MetadataField.Studios) }).ToList();
            var ids = db.BaseItemProviders.AsNoTracking().Where(p => p.ProviderId == "custom" || p.ProviderId == "Custom")
                .Select(p => new { p.ItemId, p.ProviderValue }).ToList().GroupBy(p => p.ItemId).ToDictionary(g => g.Key, g => g.First().ProviderValue);
            var known = SourcePrefixes();

            // Same rule as TagsFor: the name of the file or folder first (Jellyfin keeps no identifier for a tagged episode)
            string Source(Guid id, string kind, string path)
            {
                var tag = OwnTag(path) ?? ids.GetValueOrDefault(id) ?? (InAlbum(kind) ? OwnTag(Path.GetDirectoryName(path)) : null);
                return PrefixOf(tag) is string p && known.Contains(p) ? p.ToLowerInvariant() : null;
            }

            return rows.Select(r => (r.Id, Kinds[r.Type], Source(r.Id, Kinds[r.Type], r.Path), r.Studios, r.Locked, r.Path)).ToList();
        }

        private static string OwnTag(string path) => string.IsNullOrEmpty(path) ? null : TagParser.Extract(Path.GetFileName(path.TrimEnd('/', '\\')));

        private static bool InAlbum(string kind) => kind == "Photo" || kind == "Video";

        /// <summary>The identifiers of an element; a photo or a video without its own has those of its album, whose source describes it</summary>
        private static List<string> TagsFor(BaseItem item)
        {
            var tags = SourceRefreshService.TagsOf(item);
            return tags.Count == 0 && Kinds.TryGetValue(item.GetType().FullName, out var kind) && InAlbum(kind) && OwnTag(Path.GetDirectoryName(item.Path)) is string album ? new List<string> { album } : tags;
        }

        /// <param name="counter">A figure of the tab bar, asked by every page: a few seconds old will do while the library is changing</param>
        private List<Use> Uses(bool counter = false)
        {
            lock (_lock)
            {
                if (_uses == null || (_stale && (!counter || DateTime.UtcNow - _uses.Value.At > TimeSpan.FromSeconds(5))))
                {
                    _stale = false;
                    _uses = (DateTime.UtcNow, ReadLibrary().GroupBy(r => (r.Kind, r.Prefix, r.Studios, r.Locked)).Select(g => new Use(g.Key.Kind, g.Key.Prefix, Split(g.Key.Studios), g.Key.Locked, g.Count())).ToList());
                }

                return _uses.Value.Uses;
            }
        }

        private void Forget()
        {
            lock (_lock) { _uses = null; }
        }

        /// <summary>Name without what two spellings of a studio may differ by</summary>
        private static string[] Looks(string name)
        {
            var words = PeopleStore.NormalizeName(name).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var telling = words.Where(w => !Common.Contains(w)).OrderBy(w => w, StringComparer.Ordinal).ToArray();
            return words.Length == 0 ? Array.Empty<string>() : new[] { "w:" + string.Join(' ', telling.Length > 0 ? telling : words), "j:" + string.Concat(words) };
        }

        /// <summary>The gallery, and what waits to be linked</summary>
        public (List<StudioCard> Studios, List<StudioWaiting> Waiting) Catalog()
        {
            var catalog = Read();
            FindPictures(catalog.Studios);
            return catalog;
        }

        /// <summary>The values that wait to be linked, for the counters of the other pages</summary>
        public List<StudioWaiting> Waiting(bool counter) => Read(counter).Waiting;

        private (List<StudioCard> Studios, List<StudioWaiting> Waiting) Read(bool counter = false)
        {
            var cards = _store.All().ToDictionary(s => s.Id, s => new StudioCard { Entry = s });
            var unknown = new Dictionary<string, StudioCard>(StringComparer.Ordinal);
            foreach (var use in Uses(counter))
            {
                var counted = new HashSet<StudioCard>();
                foreach (var name in use.Studios)
                {
                    var studio = _store.Match(use.Prefix, name, null);
                    StudioCard card;
                    if (studio != null)
                    {
                        // Deleted between the two readings
                        if (!cards.TryGetValue(studio.Id, out card)) { continue; }
                    }
                    else if (!unknown.TryGetValue(TaxonomyStore.Key(name), out card))
                    {
                        unknown[TaxonomyStore.Key(name)] = card = new StudioCard { Entry = new Studio { Name = name } };
                    }

                    if (studio != null && use.Prefix != null && !use.Locked && !string.Equals(name, studio.Name, StringComparison.Ordinal)) { card.Outdated += use.Items; }
                    if (!counted.Add(card)) { continue; }
                    card.Items += use.Items;
                    card.Counts[use.Kind] = card.Counts.GetValueOrDefault(use.Kind) + use.Items;
                    if (use.Prefix != null && !card.Prefixes.Contains(use.Prefix)) { card.Prefixes.Add(use.Prefix); }
                }
            }

            // Codes that came without a name: Jellyfin shows the code itself
            var bare = _store.Seen().Where(s => !string.IsNullOrWhiteSpace(s.Code) && string.IsNullOrWhiteSpace(s.Name)).Select(s => TaxonomyStore.Key(s.Code)).ToHashSet(StringComparer.Ordinal);
            var waiting = new List<StudioWaiting>();
            var look = new Dictionary<string, Studio>(StringComparer.Ordinal);
            foreach (var studio in _store.All())
            {
                foreach (var key in studio.Aliases.Prepend(studio.Name).SelectMany(Looks)) { look.TryAdd(key, studio); }
            }

            foreach (var (key, card) in unknown.OrderByDescending(u => u.Value.Items).ThenBy(u => u.Key, StringComparer.Ordinal).ToList())
            {
                if (card.Prefixes.Count == 0) { continue; }   // carried by elements of other providers only: nothing to link
                var isCode = bare.Contains(key);
                var like = isCode ? null : Looks(card.Entry.Name).Select(l => look.GetValueOrDefault(l)).FirstOrDefault(s => s != null);
                if (isCode || like != null)
                {
                    waiting.Add(new StudioWaiting { Prefix = card.Prefixes[0], Value = card.Entry.Name, IsCode = isCode, Items = card.Items, SuggestedId = like?.Id, SuggestedName = like?.Name });
                    unknown.Remove(key);
                    continue;
                }

                // The most used spelling comes first: the others look like it
                foreach (var l in Looks(card.Entry.Name)) { look.TryAdd(l, card.Entry); }
            }

            var all = cards.Values.Concat(unknown.Values).OrderBy(c => TaxonomyStore.Key(c.Entry.Name), StringComparer.Ordinal).ToList();
            return (all, waiting);
        }

        private void FindPictures(List<StudioCard> cards)
        {
            var type = typeof(JellyfinStudio).FullName;
            using var db = _database.CreateDbContext();
            var items = db.BaseItems.AsNoTracking().Where(i => i.Type == type && i.Name != null)
                .Select(i => new { i.Id, i.Name, Thumb = i.Images.Any(m => m.ImageType == ImageInfoImageType.Thumb), Primary = i.Images.Any(m => m.ImageType == ImageInfoImageType.Primary) })
                .ToList().GroupBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            foreach (var card in cards)
            {
                if (items.TryGetValue(card.Entry.Name, out var item))
                {
                    card.JellyfinId = item.Id;
                    card.JellyfinImage = item.Thumb ? "Thumb" : item.Primary ? "Primary" : null;
                }
            }
        }

        // ---------------------------------------------------------------- writing the directory into the library

        public StudioApplyStatus Status()
        {
            lock (_lock) { return _status; }
        }

        /// <summary>
        /// Rewrites, in the background and one at a time, the elements that carry these studios under a former name or a code, and all
        /// those of these sources (after a change of their « Studio » setting), then Jellyfin's studio items. Asked again while it runs:
        /// the new work follows.
        /// </summary>
        public StudioApplyStatus Start(IEnumerable<string> studioIds, IEnumerable<string> prefixes = null)
        {
            lock (_lock)
            {
                _askedStudios.UnionWith((studioIds ?? Array.Empty<string>()).Where(i => !string.IsNullOrWhiteSpace(i)));
                _askedPrefixes.UnionWith((prefixes ?? Array.Empty<string>()).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()));
                if (_status.Running)
                {
                    return _status;
                }

                _status = new StudioApplyStatus { Running = true };
            }

            _ = Task.Run(RunAsync);
            return Status();
        }

        private async Task RunAsync()
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                HashSet<string> studios, prefixes;
                lock (_lock)
                {
                    if (_askedStudios.Count == 0 && _askedPrefixes.Count == 0)
                    {
                        _status.Running = false;
                        _status.FinishedAt = DateTime.UtcNow;
                        _uses = null;
                        _logger.LogInformation("🏢 [STUDIOS] ✅ {Changed} element(s) rewritten, {Failed} failed, in {Seconds:0.0} s", _status.Changed, _status.Failed, watch.Elapsed.TotalSeconds);
                        return;
                    }

                    studios = new HashSet<string>(_askedStudios, StringComparer.Ordinal);
                    prefixes = new HashSet<string>(_askedPrefixes, StringComparer.OrdinalIgnoreCase);
                    _askedStudios.Clear();
                    _askedPrefixes.Clear();
                }

                try
                {
                    // In the order of the paths, so that the elements of one folder are saved together
                    var todo = Carrying(studios).Concat(Of(prefixes)).DistinctBy(e => e.Id).OrderBy(e => e.Path, StringComparer.Ordinal).Select(e => e.Id).ToList();
                    _status.Total += todo.Count;
                    foreach (var ids in todo.Chunk(ItemSave.GroupSize))
                    {
                        // Read and changed just before their group is saved, never earlier
                        var changed = new List<BaseItem>();
                        foreach (var id in ids)
                        {
                            try
                            {
                                var item = _library.GetItemById(id);
                                if (item != null && IsManaged(item) && Settle(item, true)) { changed.Add(item); }
                            }
                            catch (Exception ex)
                            {
                                _status.Failed++;
                                _logger.LogWarning(ex, "🏢 [STUDIOS] ⚠️ Could not rewrite the studios of {Id}", id);
                            }
                        }

                        _status.Changed += await ItemSave.SaveTextsAsync(changed, (item, ex) =>
                        {
                            _status.Failed++;
                            _logger.LogWarning(ex, "🏢 [STUDIOS] ⚠️ Could not rewrite the studios of {Id}", item.Id);
                        }, CancellationToken.None);
                        _status.Done += ids.Length;
                    }

                    // The studios of a source are written even when no element had to change: their logo may be new
                    foreach (var prefix in prefixes)
                    {
                        var rule = StudioStore.RuleOf(prefix);
                        studios.UnionWith(new[] { rule?.StudioId, rule?.StudioFallbackId }.Where(i => !string.IsNullOrEmpty(i)));
                    }

                    Forget();
                    var carried = Uses().SelectMany(u => u.Studios).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var studio in studios.Select(_store.Find).Where(s => s != null && carried.Contains(s.Name)))
                    {
                        _ensured[studio.Name] = true;
                        await WriteStudioAsync(studio.Name, CancellationToken.None);
                    }
                }
                catch (Exception ex)
                {
                    _status.Failed++;
                    _logger.LogError(ex, "🏢 [STUDIOS] ❌ The studios could not be applied");
                }
            }
        }

        /// <summary>The elements that carry one of these studios under another name than its own</summary>
        private IEnumerable<(Guid Id, string Path)> Carrying(HashSet<string> studios) => studios.Count == 0
            ? Enumerable.Empty<(Guid, string)>()
            : ReadLibrary().Where(r => r.Prefix != null && Split(r.Studios).Any(n => _store.Match(r.Prefix, n, null) is { } s && studios.Contains(s.Id) && s.Name != n)).Select(r => (r.Id, r.Path));

        private IEnumerable<(Guid Id, string Path)> Of(HashSet<string> prefixes) => prefixes.Count == 0
            ? Enumerable.Empty<(Guid, string)>()
            : _library.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode, BaseItemKind.Movie, BaseItemKind.Video, BaseItemKind.PhotoAlbum, BaseItemKind.Photo },
                Recursive = true
            }).Where(i => TagsFor(i).Any(t => PrefixOf(t) is string p && prefixes.Contains(p))).Select(i => (i.Id, i.Path));

        /// <summary>What was written on Jellyfin's studio item, so that it is not written again, and can be taken back</summary>
        public class Written
        {
            public string Name { get; set; }
            public string Pictures { get; set; }
            public string Overview { get; set; }
            public string Country { get; set; }
            public int Year { get; set; }
        }

        private static string WrittenPath() => Path.Combine(Plugin.Instance?.DataFolderPath ?? Path.Combine(Path.GetTempPath(), "CustomMetadata"), "studios-written.json");

        /// <summary>
        /// Jellyfin's item of this studio: created when it is missing (without it, clicking the studio of an element finds nothing), then
        /// given the text and the pictures of the directory. What Jellyfin has and the directory does not say is left as it is.
        /// </summary>
        private async Task WriteStudioAsync(string name, CancellationToken cancellationToken)
        {
            await _writing.WaitAsync(cancellationToken);
            try
            {
                var item = _library.GetStudio(name);
                var studio = _store.FindByName(name);
                if (item == null || studio == null || !string.Equals(studio.Name, name, StringComparison.Ordinal))
                {
                    return;
                }

                Dictionary<string, Written> record;
                try { record = File.Exists(WrittenPath()) ? JsonSerializer.Deserialize<Dictionary<string, Written>>(File.ReadAllText(WrittenPath())) ?? new() : new(); }
                catch (Exception) { record = new Dictionary<string, Written>(); }

                record.TryGetValue(studio.Id, out var before);
                if (before != null && !string.Equals(before.Name, studio.Name, StringComparison.Ordinal)) { before = null; }   // another item of Jellyfin
                var dirty = false;
                if (studio.Overview != null ? item.Overview != studio.Overview : before?.Overview != null && item.Overview == before.Overview) { item.Overview = studio.Overview; dirty = true; }
                if (studio.Year != 0 ? item.ProductionYear != studio.Year : before != null && before.Year != 0 && item.ProductionYear == before.Year) { item.ProductionYear = studio.Year == 0 ? null : studio.Year; dirty = true; }
                var places = item.ProductionLocations ?? Array.Empty<string>();
                if (studio.Country != null ? !places.SequenceEqual(new[] { studio.Country }) : before?.Country != null && places.SequenceEqual(new[] { before.Country }))
                {
                    item.ProductionLocations = studio.Country == null ? Array.Empty<string>() : new[] { studio.Country };
                    dirty = true;
                }

                if (dirty) { await _library.UpdateItemAsync(item, item, ItemUpdateType.MetadataEdit, cancellationToken); }

                var pictures = $"{studio.Logo}|{(studio.Logo == null ? null : studio.Background)}|{studio.Backdrop}";
                var missing = (studio.Logo != null && !item.HasImage(ImageType.Thumb)) || (studio.Backdrop != null && !item.HasImage(ImageType.Backdrop));
                if (missing || (before?.Pictures ?? "||") != pictures)
                {
                    await WritePicturesAsync(item, studio, before?.Pictures, cancellationToken);
                }

                record[studio.Id] = new Written { Name = studio.Name, Pictures = pictures, Overview = studio.Overview, Country = studio.Country, Year = studio.Year };
                foreach (var gone in record.Keys.Where(id => _store.Find(id) == null).ToList()) { record.Remove(gone); }
                Directory.CreateDirectory(Path.GetDirectoryName(WrittenPath()));
                File.WriteAllText(WrittenPath() + ".tmp", JsonSerializer.Serialize(record));
                File.Move(WrittenPath() + ".tmp", WrittenPath(), true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _ensured.TryRemove(name, out _);
                _logger.LogWarning(ex, "🏢 [STUDIOS] ⚠️ Jellyfin's studio '{Name}' could not be written", name);
            }
            finally
            {
                _writing.Release();
            }
        }

        private async Task WritePicturesAsync(BaseItem item, Studio studio, string before, CancellationToken cancellationToken)
        {
            var had = (before ?? "||").Split('|');
            if (studio.Logo != null && _images.TryReadImage(studio.Logo, out var logo, out var logoMime))
            {
                await Save(ImageType.Logo, logo, logoMime);
                var tile = StudioTile.Make(logo, studio.Background, _logger, studio.Name);
                if (tile != null)
                {
                    await Save(ImageType.Thumb, tile, "image/png");
                    await Save(ImageType.Primary, tile, "image/png");
                }
            }
            else if (studio.Logo == null && had[0].Length > 0)
            {
                Remove(ImageType.Logo, ImageType.Thumb, ImageType.Primary);
            }

            if (studio.Backdrop != null && _images.TryReadImage(studio.Backdrop, out var backdrop, out var backdropMime))
            {
                Remove(ImageType.Backdrop);
                await Save(ImageType.Backdrop, ExifOrientation.Normalize(backdrop, _logger, studio.Name), backdropMime);
            }
            else if (studio.Backdrop == null && had.Length > 2 && had[2].Length > 0)
            {
                Remove(ImageType.Backdrop);
            }

            await _library.UpdateItemAsync(item, item, ItemUpdateType.ImageUpdate, cancellationToken);
            _logger.LogInformation("🏢 [STUDIOS] 🖼️ Pictures of '{Name}' written", studio.Name);

            async Task Save(ImageType type, byte[] data, string mime)
            {
                using var stream = new MemoryStream(data);
                await _providers.SaveImage(item, stream, mime, type, type == ImageType.Backdrop ? 0 : null, cancellationToken);
            }

            void Remove(params ImageType[] types) => item.RemoveImages(types.SelectMany(t => item.GetImages(t)).ToList());
        }
    }
}
