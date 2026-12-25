using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.CustomMetadata.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>What "Appliquer aux épisodes" must update. All empty = every episode that has a cast.</summary>
    public class CastApplyRequest
    {
        /// <summary>Directory people that changed (name, photo…): the episodes that contain them</summary>
        public List<string> PersonIds { get; set; } = new List<string>();

        /// <summary>API episodes whose cast changed ("dm-a1v1" tags)</summary>
        public List<string> EpisodeKeys { get; set; } = new List<string>();

        /// <summary>Seasons whose cast changed (folder tags "dm-a1")</summary>
        public List<string> SeasonKeys { get; set; } = new List<string>();

        /// <summary>Series whose cast changed (folder tags "dm-serie")</summary>
        public List<string> SeriesKeys { get; set; } = new List<string>();

        /// <summary>Photo albums whose people changed (folder tags)</summary>
        public List<string> AlbumKeys { get; set; } = new List<string>();

        /// <summary>Photos and videos with their own tag whose people changed</summary>
        public List<string> MediaKeys { get; set; } = new List<string>();

        /// <summary>
        /// Typed keys ("series:dm-x", "season:dm-a1") whose children must be refreshed even if the element is not (or no longer)
        /// marked "cascade": the screen sends the ones whose cascade was on before or after the change, so that turning it off cleans the children.
        /// </summary>
        public List<string> ExpandKeys { get; set; } = new List<string>();

        /// <summary>
        /// Only the elements named, not what a cascade reaches below them, and only their people: what the screen asks for as soon as a
        /// distribution is saved. Nothing is enriched again: a title corrected in Jellyfin must not be lost for a person added.
        /// </summary>
        public bool Own { get; set; }

        /// <summary>Local sources whose content changed (prefixes): their episodes that have a cast</summary>
        public List<string> Prefixes { get; set; } = new List<string>();
    }

    public class CastApplyResult
    {
        /// <summary>Episodes whose enrichment was restarted (in the background, by Jellyfin)</summary>
        public int Queued { get; set; }

        public int Missing { get; set; }
    }

    /// <summary>
    /// Names, photos and casts are copied into Jellyfin when an episode is enriched. After a change to
    /// the directory or to a cast, episodes that are ALREADY enriched keep the old version: this service restarts their
    /// enrichment (metadata only, images untouched) for the affected ones, without touching the rest of the series; for a distribution
    /// just saved, and for the elements no provider of the plugin sees, it writes the people alone (see SetPeopleAsync).
    /// </summary>
    public class CastApplyService
    {
        private readonly ILibraryManager _libraryManager;
        private readonly IFileSystem _fileSystem;
        private readonly LocalSourceStore _local;
        private readonly CastOverlayStore _overlay;
        private readonly CastInheritance _inheritance;
        private readonly PeopleStore _people;
        private readonly SourceResolver _resolver;
        private readonly ILogger<CastApplyService> _logger;
        private readonly IProviderManager _providerManager;

        private readonly AlbumCastService _albumCast;
        private readonly EpisodeAlbumSync _albumSync;
        private readonly LibraryIndexService _index;
        private readonly CustomApiClient _api;

        public CastApplyService(
            CustomApiClient api,
            AlbumCastService albumCast,
            EpisodeAlbumSync albumSync,
            LibraryIndexService index,
            IProviderManager providerManager,
            ILibraryManager libraryManager,
            IFileSystem fileSystem,
            LocalSourceStore local,
            CastOverlayStore overlay,
            CastInheritance inheritance,
            PeopleStore people,
            SourceResolver resolver,
            ILogger<CastApplyService> logger)
        {
            _albumCast = albumCast;
            _albumSync = albumSync;
            _index = index;
            _api = api;
            _providerManager = providerManager;
            _people = people;
            _resolver = resolver;
            _inheritance = inheritance;
            _libraryManager = libraryManager;
            _fileSystem = fileSystem;
            _local = local;
            _overlay = overlay;
            _logger = logger;
        }

        /// <summary>Typed keys ("episode:dm-a1v1", "season:dm-a1", "series:dm-x") of the elements concerned by the request</summary>
        public HashSet<string> AffectedKeys(CastApplyRequest request)
        {
            request ??= new CastApplyRequest();
            var persons = new HashSet<string>((request.PersonIds ?? new List<string>()).Select(p => p.Trim()), StringComparer.OrdinalIgnoreCase);
            var keys = new HashSet<string>(
                (request.EpisodeKeys ?? new List<string>()).Select(k => CastOverlayStore.TypedKey("episode", k))
                    .Concat((request.SeasonKeys ?? new List<string>()).Select(k => CastOverlayStore.TypedKey("season", k)))
                    .Concat((request.SeriesKeys ?? new List<string>()).Select(k => CastOverlayStore.TypedKey("series", k)))
                    .Concat((request.AlbumKeys ?? new List<string>()).Select(k => CastOverlayStore.TypedKey("album", k)))
                    .Concat((request.MediaKeys ?? new List<string>()).Select(k => CastOverlayStore.TypedKey("media", k))),
                StringComparer.OrdinalIgnoreCase);
            var prefixes = new HashSet<string>((request.Prefixes ?? new List<string>()).Select(p => p.Trim().ToLowerInvariant()), StringComparer.OrdinalIgnoreCase);
            var everything = persons.Count == 0 && keys.Count == 0 && prefixes.Count == 0;
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            bool Touches(IEnumerable<LocalCastEntry> cast) => cast != null && cast.Any(c => persons.Count > 0 && persons.Contains(c.PersonId ?? string.Empty));

            // Cast of API episodes (People screen)
            foreach (var entry in _overlay.Load().Episodes)
            {
                var key = CastOverlayStore.TypedKey(entry.Type, entry.Key);
                if (everything || keys.Contains(key) || Touches(entry.Cast)
                    || (entry.Excluded?.Any(t => t.StartsWith("id:", StringComparison.OrdinalIgnoreCase) && persons.Contains(t.Substring(3))) ?? false))
                {
                    result.Add(key);
                }
            }

            // Keys named by the request even when they no longer have an entry (a distribution that was emptied must be cleaned too)
            foreach (var key in keys)
            {
                result.Add(key);
            }

            // Cast typed in the local sources
            foreach (var source in Plugin.Instance?.Configuration?.Sources?.Where(s => s.IsLocal && !string.IsNullOrEmpty(s.LocalDataId)) ?? Enumerable.Empty<Configuration.SourceConfiguration>())
            {
                var prefix = (source.Prefix ?? string.Empty).Trim().ToLowerInvariant();
                var wholeSource = everything || prefixes.Contains(prefix);
                foreach (var (album, cast) in LocalSourceStore.AlbumCasts(_local.Load(source.LocalDataId)))
                {
                    if (cast != null && cast.Count > 0 && (wholeSource || Touches(cast)))
                    {
                        result.Add(CastOverlayStore.TypedKey("album", $"{prefix}-{album.Id}"));
                    }
                }

            }

            foreach (var (prefix, episode) in LocalEpisodes().Where(e => everything || prefixes.Contains(e.Prefix) || Touches(e.Episode.Cast)))
            {
                result.Add(CastOverlayStore.TypedKey("episode", $"{prefix}-{episode.Id}"));
            }

            // Somebody left them since the last run: they may name nobody any more
            result.UnionWith(Pending(false).Concat(Pending(true)).Where(k => everything || persons.Count > 0 || prefixes.Contains(k.Substring(k.IndexOf(':') + 1).Split('-')[0])));
            return result;
        }

        /// <summary>The episodes of the local sources that name somebody, with the prefix of their source</summary>
        private IEnumerable<(string Prefix, LocalEpisode Episode)> LocalEpisodes()
            => (Plugin.Instance?.Configuration?.Sources ?? new List<Configuration.SourceConfiguration>()).Where(s => s.IsLocal && !string.IsNullOrEmpty(s.LocalDataId))
                .SelectMany(s => _local.Load(s.LocalDataId).Series.SelectMany(x => x.Seasons).SelectMany(x => x.Episodes).Where(e => e.Cast?.Count > 0)
                    .Select(e => ((s.Prefix ?? string.Empty).Trim().ToLowerInvariant(), e)));

        // One run at a time: two successive "Appliquer" runs follow each other instead of overlapping
        private static readonly System.Threading.SemaphoreSlim RunLock = new System.Threading.SemaphoreSlim(1, 1);

        /// <summary>
        /// Restarts the enrichment of the library episodes concerned, one by one, in the background.
        /// Not Jellyfin's QueueRefresh queue: several requests at once trigger an internal exception there
        /// ("Guid can't be empty") that drops some of the episodes.
        /// </summary>
        public CastApplyResult Apply(CastApplyRequest request)
        {
            // The directory's details (bio, dates, place) live on Jellyfin's own person items, whether or not an episode changes
            var personIds = (request?.PersonIds ?? new List<string>()).ToList();
            if (personIds.Count > 0 || request?.Own != true)
            {
                _ = System.Threading.Tasks.Task.Run(() => SyncPersonItemsAsync(personIds, System.Threading.CancellationToken.None));
            }

            var wanted = AffectedKeys(request);
            var awaited = Awaited(wanted, request?.Own != true);
            // A source's people take the directory's name and picture: those elements follow a changed person too
            var naming = _albumCast.ItemsNaming(personIds);
            var result = new CastApplyResult();
            if (wanted.Count == 0 && naming.Count == 0)
            {
                return result;
            }

            // Episodes, seasons and series with a tag matching a concerned key
            bool Wanted(BaseItem item, string type) => CastCatalog.Keys(item).Any(k => wanted.Contains(CastOverlayStore.TypedKey(type, k)));
            var expand = new HashSet<string>((request?.ExpandKeys ?? new List<string>()).Select(k => k.Trim().ToLowerInvariant()), StringComparer.OrdinalIgnoreCase);
            expand.UnionWith(Pending(true));
            var episodes = new List<BaseItem>();
            var direct = new List<BaseItem>();   // only their people are written: a distribution just saved, or children our providers never see
            var seen = new HashSet<Guid>();
            void Take(BaseItem item)
            {
                if (seen.Add(item.Id)) { (request?.Own != true && HandledByProvider(item) ? episodes : direct).Add(item); }
            }

            foreach (var (kind, type) in new[] { (BaseItemKind.Series, "series"), (BaseItemKind.Season, "season"), (BaseItemKind.Episode, "episode") })
            {
                if (!wanted.Any(k => k.StartsWith(type + ":", StringComparison.OrdinalIgnoreCase))) { continue; }

                foreach (var item in _libraryManager.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { kind }, Recursive = true }).Where(i => Wanted(i, type)))
                {
                    Take(item);

                    // A series / season marked "cascade" (or that was, see ExpandKeys): everything below it inherits its cast
                    if (type != "episode" && request?.Own != true && CastCatalog.Keys(item).Any(k => _overlay.IsCascading(type, k) || expand.Contains(CastOverlayStore.TypedKey(type, k))))
                    {
                        var below = type == "series" ? new[] { BaseItemKind.Season, BaseItemKind.Episode } : new[] { BaseItemKind.Episode };
                        foreach (var child in _libraryManager.GetItemList(new InternalItemsQuery { AncestorIds = new[] { item.Id }, IncludeItemTypes = below, Recursive = true }))
                        {
                            Take(child);
                        }
                    }
                }
            }

            var albumItems = AlbumItems(wanted);
            var reached = albumItems.Select(a => a.Id).ToHashSet();
            albumItems.AddRange(naming.Where(i => reached.Add(i.Id)));
            result.Queued = episodes.Count + direct.Count + albumItems.Count;
            result.Missing = episodes.Concat(direct).Count(e => e.IsVirtualItem);
            if (albumItems.Count > 0)
            {
                // Only the links change: no enrichment is restarted
                _ = System.Threading.Tasks.Task.Run(async () =>
                {
                    foreach (var item in albumItems)
                    {
                        await _albumCast.ApplyAsync(item, System.Threading.CancellationToken.None);
                    }
                });
            }

            if (episodes.Count > 0 || direct.Count > 0)
            {
                _ = System.Threading.Tasks.Task.Run(async () =>
                {
                    var strangers = Strangers();
                    await RefreshAllAsync(episodes);
                    await ApplyDirectAsync(direct, System.Threading.CancellationToken.None);
                    Forget(awaited);
                    _albumSync.ApplyAll();   // the albums following these episodes take their new people

                    // Jellyfin creates a person with the first element that names them: only now can their page be written
                    var known = strangers.Except(Strangers()).ToList();
                    if (known.Count > 0)
                    {
                        await SyncPersonItemsAsync(known, System.Threading.CancellationToken.None);
                    }
                });
            }

            _logger.LogInformation("👥 [CAST APPLY] {Queued} elements to update, the people alone for {Direct} ({Missing} missing, {Keys} keys wanted)", result.Queued, direct.Count, result.Missing, wanted.Count);
            return result;
        }

        /// <summary>The albums, photos and videos a changed album or media key reaches: the element it names and everything below it</summary>
        private List<BaseItem> AlbumItems(HashSet<string> wanted)
        {
            var keys = new HashSet<string>(
                wanted.Where(k => k.StartsWith("album:", StringComparison.Ordinal) || k.StartsWith("media:", StringComparison.Ordinal)).Select(k => k.Substring(k.IndexOf(':') + 1)),
                StringComparer.OrdinalIgnoreCase);
            if (keys.Count == 0)
            {
                return new List<BaseItem>();
            }

            var items = _libraryManager.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.PhotoAlbum, BaseItemKind.Folder, BaseItemKind.Photo, BaseItemKind.Video }, Recursive = true })
                .Where(i => (SourceRefreshService.IsAlbum(i) || SourceRefreshService.IsAlbumMedia(i)) && !string.IsNullOrEmpty(i.Path))
                .ToList();
            bool Named(BaseItem item) => AlbumCatalog.ScreenKeys(item).Any(keys.Contains);
            // Albums named otherwise than by a tag in the path (no identifier, or one typed in Jellyfin): their content by folder
            var folders = items.Where(i => SourceRefreshService.IsAlbum(i) && Named(i)).Select(i => i.Path.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar).ToList();

            return items.Where(i => keys.Any(k => i.Path.Contains("{" + k + "}", StringComparison.OrdinalIgnoreCase))
                    || Named(i)
                    || folders.Any(f => i.Path.StartsWith(f, StringComparison.Ordinal)))
                .ToList();
        }

        /// <summary>Ids of the directory's people Jellyfin has no page for</summary>
        private List<string> Strangers()
            => _people.Load().People.Where(p => !string.IsNullOrWhiteSpace(p.Name) && _libraryManager.GetPerson(p.Name) == null).Select(p => p.Id).ToList();

        /// <summary>
        /// Writes the directory's details (biography, birth and death dates, birth place) on a person of Jellyfin; true when something
        /// changed. A field left empty in the directory never erases what Jellyfin has.
        /// </summary>
        public static bool WriteDetails(Person person, MediaBrowser.Controller.Entities.Person item)
        {
            static DateTime? Day(string text) => DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var day) ? day : null;
            var dirty = false;
            if (!string.IsNullOrWhiteSpace(person.Bio) && item.Overview != person.Bio) { item.Overview = person.Bio; dirty = true; }
            if (Day(person.BirthDate) is DateTime birth && (item.PremiereDate != birth || item.ProductionYear != birth.Year))
            {
                item.PremiereDate = birth;
                item.ProductionYear = birth.Year;   // Jellyfin's "year" field of the person: the birth year
                dirty = true;
            }

            if (Day(person.DeathDate) is DateTime death && item.EndDate != death) { item.EndDate = death; dirty = true; }
            if (!string.IsNullOrWhiteSpace(person.BirthPlace) && !(item.ProductionLocations ?? Array.Empty<string>()).SequenceEqual(new[] { person.BirthPlace }))
            {
                item.ProductionLocations = new[] { person.BirthPlace };
                dirty = true;
            }

            return dirty;
        }

        /// <summary>
        /// Copies the directory's details and backgrounds onto Jellyfin's person items, so the person page shows them. No ids = every
        /// person of the directory. A person Jellyfin does not know yet (no element names them) is skipped: Apply comes back to it once
        /// it is created, and CustomPersonProvider answers when Jellyfin itself asks.
        /// </summary>
        public async System.Threading.Tasks.Task<int> SyncPersonItemsAsync(IEnumerable<string> personIds, System.Threading.CancellationToken cancellationToken)
        {
            var ids = new HashSet<string>((personIds ?? Enumerable.Empty<string>()).Select(i => i.Trim()), StringComparer.OrdinalIgnoreCase);
            var changed = 0;
            foreach (var person in _people.Load().People.Where(p => ids.Count == 0 || ids.Contains(p.Id ?? string.Empty)))
            {
                try
                {
                    var item = _libraryManager.GetPerson(person.Name);
                    if (item == null)
                    {
                        continue;
                    }

                    if (WriteDetails(person, item))
                    {
                        await _libraryManager.UpdateItemAsync(item, item, ItemUpdateType.MetadataEdit, cancellationToken);
                        changed++;
                    }

                    if (await SyncBackdropsAsync(person, item, cancellationToken))
                    {
                        changed++;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "👥 [CAST APPLY] ⚠️ Cannot update the Jellyfin person '{Name}'", person.Name);
                }
            }

            _logger.LogInformation("👥 [CAST APPLY] ✅ Details written on {Changed} Jellyfin person items", changed);
            return changed;
        }

        /// <summary>
        /// Background images of the directory person → Jellyfin's person item (replaces the ones we wrote before). The signature
        /// (file names) is remembered in cast-backdrops.json so an unchanged list is not downloaded again at every Apply.
        /// </summary>
        private async System.Threading.Tasks.Task<bool> SyncBackdropsAsync(Person person, BaseItem item, System.Threading.CancellationToken cancellationToken)
        {
            var urls = (person.Backdrops ?? new List<string>()).Where(LocalSourceStore.IsLocalImageUrl).ToList();
            var signature = string.Join("|", urls.Select(u => u.Substring(u.LastIndexOf('/') + 1)));
            var path = Path.Combine(Plugin.Instance?.DataFolderPath ?? Path.Combine(Path.GetTempPath(), "CustomMetadata"), "cast-backdrops.json");
            Dictionary<string, string> record;
            try { record = File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? new() : new(); }
            catch (Exception) { record = new Dictionary<string, string>(); }

            var present = item.GetImages(ImageType.Backdrop).Count();
            record.TryGetValue(person.Id, out var known);
            if (known == signature && (urls.Count == 0 || present >= urls.Count))
            {
                return false;
            }

            // Nothing was ever written by us and nothing is wanted: leave Jellyfin's own backdrops alone
            if (known == null && urls.Count == 0)
            {
                return false;
            }

            item.RemoveImages(item.GetImages(ImageType.Backdrop).ToList());
            var index = 0;
            foreach (var url in urls)
            {
                if (!_local.TryReadImage(url, out var data, out var mime))
                {
                    continue;
                }

                using var stream = new MemoryStream(ExifOrientation.Normalize(data, _logger, url));
                await _providerManager.SaveImage(item, stream, mime, ImageType.Backdrop, index++, cancellationToken);
            }

            await _libraryManager.UpdateItemAsync(item, item, ItemUpdateType.ImageUpdate, cancellationToken);
            record[person.Id] = signature;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, JsonSerializer.Serialize(record));
            _logger.LogInformation("👥 [CAST APPLY] 🖼️ {Count} backdrops written on '{Name}'", index, person.Name);
            return true;
        }

        // ---- The people alone, written straight into Jellyfin ----
        // For a distribution just saved, and for the files and folders with no {prefix-id} of an enabled source: those never go through
        // our providers (they are left to Jellyfin's own), so a cascade cannot reach them by an enrichment. Who this plugin gave is
        // remembered in cast-inherited.json, so that a removal, or a cascade turned off, takes back those people and nobody else.

        private bool HandledByProvider(BaseItem item)
            => CastCatalog.Keys(item).Any(k => _resolver.GetSourceByPrefix(_resolver.ExtractPrefixFromId(k)) != null);

        private static string PersonKey(PersonInfo p) => (p.Name ?? string.Empty).Trim().ToLowerInvariant() + "|" + p.Type;

        // Item id → whom a run gave it, and, marked "|", who was there before a distribution named them.
        // "series:dm-x" → whom the distribution of that key stopped naming, until a run takes them back; "series:dm-x/*" → the same for
        // what it cascades to. "+series:dm-x" and "+series:dm-x/*" → everybody it names, with the date it began to ("<date> <person>"; no
        // date: before this was noted). Kept in memory: every element of a run asks for it.
        private static (DateTime Stamp, Dictionary<string, List<string>> People)? _record;
        private static readonly object RecordLock = new object();
        private const string BelowMark = "/*";
        private const string SinceMark = "+";
        private const string ThereMark = "|";   // no name begins with it: it ends them (PersonKey)

        private static string RecordPath() => Path.Combine(Plugin.Instance?.DataFolderPath ?? Path.Combine(Path.GetTempPath(), "CustomMetadata"), "cast-inherited.json");

        // Both under RecordLock. Null: the file is there and cannot be read. Nobody is then known as ours, so nobody is taken back, and
        // nothing is written over it (D059)
        private Dictionary<string, List<string>> Record()
        {
            var path = RecordPath();
            var stamp = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
            if (_record?.Stamp == stamp) { return _record.Value.People; }

            try
            {
                _record = (stamp, stamp == DateTime.MinValue ? new() : JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(path)) ?? new());
                return _record.Value.People;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "👥 [CAST APPLY] ❌ Cannot read {Path}: nobody is taken off the elements any more, and nothing is written over it", path);
                // A damaged file stays so until it is replaced; anything else (rights, disk) may pass: tried again next time
                _record = ex is JsonException ? (stamp, null) : null;
                return null;
            }
        }

        private static void SaveRecord(Dictionary<string, List<string>> record)
        {
            var path = RecordPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(record));
            File.Move(tmp, path, true);
            _record = (File.GetLastWriteTimeUtc(path), record);
        }

        private static List<string> Noted(Dictionary<string, List<string>> record, string key) => record.GetValueOrDefault(key) ?? new List<string>();

        private void Remember(Dictionary<string, List<string>> written)
        {
            lock (RecordLock)
            {
                if (Record() is { } record)
                {
                    var changed = false;
                    foreach (var (key, people) in written)
                    {
                        if (people.Count == 0) { changed |= record.Remove(key); }
                        else if (!Noted(record, key).SequenceEqual(people)) { record[key] = people; changed = true; }
                    }

                    if (changed) { SaveRecord(record); }
                }
            }

            written.Clear();
        }

        /// <summary>
        /// Whom the distributions and the local sources name, by typed key. To be read before one of them or the directory is saved, and
        /// given to <see cref="Left"/> afterwards. Null when a file cannot be read.
        /// </summary>
        public (DateTime At, Dictionary<string, (List<string> People, bool Cascade)> ByKey)? Named()
        {
            var at = DateTime.UtcNow;
            if (_people.IsUnreadable || _overlay.IsUnreadable) { return null; }

            var named = new Dictionary<string, (List<string> People, bool Cascade)>(StringComparer.OrdinalIgnoreCase);
            void Add(string key, List<LocalCastEntry> cast, bool cascade)
            {
                var people = _people.ResolveCast(cast).Where(m => !string.IsNullOrWhiteSpace(m.Name)).Select(m => PersonKey(CastMapper.ToPersonInfo(m)));
                var held = named.GetValueOrDefault(key, (People: new List<string>(), Cascade: false));
                named[key] = (held.People.Union(people).ToList(), held.Cascade || cascade);
            }

            foreach (var entry in _overlay.Load().Episodes.Where(e => CastOverlayStore.NormalizeType(e.Type) is "series" or "season" or "episode"))
            {
                Add(CastOverlayStore.TypedKey(entry.Type, entry.Key), entry.Cast, entry.Cascade);
            }

            foreach (var (prefix, episode) in LocalEpisodes()) { Add(CastOverlayStore.TypedKey("episode", $"{prefix}-{episode.Id}"), episode.Cast, false); }
            return (at, named);
        }

        /// <summary>
        /// Notes whom each distribution stopped naming since {before} (taken off, renamed or deleted from the directory, cascade turned
        /// off), for the next run to take back, as a scan gives their people to elements no run of this service wrote; and since when it
        /// names the others: somebody an element had before that was not given by it.
        /// </summary>
        public void Left((DateTime At, Dictionary<string, (List<string> People, bool Cascade)> ByKey)? before)
        {
            if (before is not { } was || Named() is not { } now) { return; }

            lock (RecordLock)
            {
                if (Record() is not { } record) { return; }

                var noted = new Dictionary<string, List<string>>();
                void Note(string key, List<string> former, List<string> still)
                {
                    var left = noted[key] = Noted(record, key).Union(former.Except(still)).ToList();
                    var since = Noted(record, SinceMark + key).ToLookup(line => Since(line).Person);
                    noted[SinceMark + key] = still.Union(left)
                        .Select(p => former.Contains(p) || left.Contains(p) ? since[p].FirstOrDefault() ?? p : was.At.ToString("O", CultureInfo.InvariantCulture) + " " + p).ToList();
                }

                var nobody = (People: new List<string>(), Cascade: false);
                var known = record.Keys.Where(k => k.Contains(':')).Select(k => k.TrimStart('+').Replace(BelowMark, string.Empty, StringComparison.Ordinal));
                foreach (var key in was.ByKey.Keys.Concat(now.ByKey.Keys).Concat(known).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
                {
                    var former = was.ByKey.GetValueOrDefault(key, nobody);
                    var still = now.ByKey.GetValueOrDefault(key, nobody);
                    Note(key, former.People, still.People);
                    Note(key + BelowMark, former.Cascade ? former.People : nobody.People, still.Cascade ? still.People : nobody.People);
                }

                Remember(noted);
            }
        }

        private static (DateTime At, string Person) Since(string line)
        {
            var space = line.IndexOf(' ');
            return space > 0 && DateTime.TryParseExact(line.AsSpan(0, space), "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? (at, line.Substring(space + 1)) : (DateTime.MinValue, line);
        }

        /// <summary>The typed keys somebody left and that no run has applied since; with {below}, those whose cascade gives them no longer</summary>
        private HashSet<string> Pending(bool below)
        {
            lock (RecordLock)
            {
                return (Record()?.Keys ?? Enumerable.Empty<string>()).Where(k => k.Contains(':') && !k.StartsWith(SinceMark, StringComparison.Ordinal) && k.EndsWith(BelowMark, StringComparison.Ordinal) == below)
                    .Select(k => below ? k.Substring(0, k.Length - BelowMark.Length) : k).ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
        }

        /// <summary>Whom a run is to take back for these keys; with {below}, what they cascade to included</summary>
        private Dictionary<string, List<string>> Awaited(IReadOnlyCollection<string> keys, bool below)
        {
            lock (RecordLock)
            {
                var record = Record() ?? new Dictionary<string, List<string>>();
                return keys.Concat(below ? keys.Select(k => k + BelowMark) : Enumerable.Empty<string>()).Where(record.ContainsKey).ToDictionary(k => k, k => record[k].ToList());
            }
        }

        /// <summary>The run is over, each element has its own entry by now: only whoever left since it began is still to be taken back</summary>
        private void Forget(Dictionary<string, List<string>> awaited)
        {
            lock (RecordLock)
            {
                if (Record() is { } record) { Remember(awaited.ToDictionary(a => a.Key, a => Noted(record, a.Key).Except(a.Value).ToList())); }
            }
        }

        /// <summary>
        /// Whom this plugin gave to the element, as far as it knows, and who was there before a distribution named them. A run writes both
        /// down. A scan gives people too, to the elements our providers see: whoever its distributions name, unless the element was last
        /// saved before they began to.
        /// </summary>
        private (HashSet<string> Ours, HashSet<string> Others) GivenBefore(BaseItem item, Dictionary<string, List<string>> written)
        {
            static IEnumerable<string> Keys(BaseItem element, string mark) => element == null ? Enumerable.Empty<string>() : CastCatalog.Keys(element).Select(k => CastOverlayStore.TypedKey(TypeOf(element), k) + mark);

            var keys = Keys(item, string.Empty);
            if (item is Episode episode) { keys = keys.Concat(Keys(episode.Season, BelowMark)).Concat(Keys(episode.Series, BelowMark)); }
            if (item is Season season) { keys = keys.Concat(Keys(season.Series, BelowMark)); }
            var names = HandledByProvider(item) ? keys.ToList() : new List<string>();
            lock (RecordLock)
            {
                var record = Record() ?? new Dictionary<string, List<string>>();
                var id = item.Id.ToString("N");
                var entry = (written.GetValueOrDefault(id) ?? Noted(record, id)).ToLookup(p => p.StartsWith(ThereMark, StringComparison.Ordinal), p => p.TrimStart('|'));
                var ours = entry[false].ToHashSet();
                var others = entry[true].ToHashSet();
                foreach (var person in names.SelectMany(n => Noted(record, SinceMark + n)).Select(Since).GroupBy(s => s.Person, s => s.At))
                {
                    if (!ours.Contains(person.Key) && person.All(at => at > item.DateLastSaved)) { others.Add(person.Key); }
                }

                ours.UnionWith(names.SelectMany(n => Noted(record, n)));
                ours.ExceptWith(others);
                return (ours, others);
            }
        }

        private static string TypeOf(BaseItem item) => item is Series ? "series" : (item is Season ? "season" : "episode");

        /// <summary>Who the People screen gives to this item: its own distribution (the key may be the fallback "jf-…" of an element without tag) and what it inherits</summary>
        private List<PersonInfo> Given(BaseItem item)
        {
            var keys = CastCatalog.Keys(item).ToList();
            var inherited = item switch
            {
                Series => new List<LocalCastEntry>(),
                Season => _inheritance.ForSeason(item.Path),
                _ => _inheritance.ForEpisode(item.Path, CustomId.Get(item.ProviderIds))
            };
            return _people.ResolveCast(CastInheritance.Combine(_overlay.Get(TypeOf(item), keys), inherited))
                .Where(m => !string.IsNullOrWhiteSpace(m.Name)).Select(CastMapper.ToPersonInfo).ToList();
        }

        /// <summary>
        /// Refreshes an element, its people included. Jellyfin replaces them by those of the first provider that names somebody, and leaves
        /// them alone when none does (MetadataService, 12.4): whoever left a distribution is taken back before, while the date of the
        /// element still tells who was there first, and whoever another provider left out is given after.
        /// </summary>
        public async System.Threading.Tasks.Task RefreshAsync(BaseItem item, System.Threading.CancellationToken cancellationToken)
        {
            var written = new Dictionary<string, List<string>>();
            try { await RefreshAsync(item, written, cancellationToken); }
            finally { Remember(written); }
        }

        private async System.Threading.Tasks.Task RefreshAsync(BaseItem item, Dictionary<string, List<string>> written, System.Threading.CancellationToken cancellationToken)
        {
            await SetPeopleAsync(item, written, cancellationToken);
            await item.RefreshMetadata(
                new MetadataRefreshOptions(new DirectoryService(_fileSystem))
                {
                    MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                    ReplaceAllMetadata = true,
                    ImageRefreshMode = MetadataRefreshMode.None
                },
                cancellationToken);
            await SetPeopleAsync(item, written, cancellationToken);
        }

        // The list is made and written in one go, whoever else is at it: of two distributions saved one after the other, the last must stay
        private static readonly System.Threading.SemaphoreSlim WriteLock = new System.Threading.SemaphoreSlim(1, 1);

        /// <summary>
        /// Gives an element the people the People screen names for it, and takes back those it named before. Nothing else is touched:
        /// neither the other metadata, nor the people somebody else gave (its source, another provider, Jellyfin's editor). One of those
        /// the screen names too keeps their place, takes the role it gives, and stays when it no longer names them. Returns whether the
        /// list changed.
        /// </summary>
        private async System.Threading.Tasks.Task<bool> SetPeopleAsync(BaseItem item, Dictionary<string, List<string>> written, System.Threading.CancellationToken cancellationToken)
        {
            var (before, others) = GivenBefore(item, written);
            void Write(IEnumerable<string> ours, IEnumerable<string> there) => written[item.Id.ToString("N")] = ours.Concat(there.Select(p => ThereMark + p)).ToList();
            Write(before, others);

            // A locked element is left alone, as Jellyfin leaves it; and a file that cannot be read names nobody without meaning it (D059)
            if (!(Plugin.Instance?.Configuration?.EnableCasting ?? true) || item.IsLocked || (item.LockedFields ?? Array.Empty<MetadataField>()).Contains(MetadataField.Cast)
                || _people.IsUnreadable || _overlay.IsUnreadable)
            {
                return false;
            }

            // A missing episode has no path: its season is told to the cascade
            if (item is Episode { IsVirtualItem: true } missing) { _inheritance.Register(CustomId.Get(missing.ProviderIds), missing.SeasonId); }

            static string Line(PersonInfo person) => PersonKey(person) + "|" + person.Role?.Trim();
            var sources = CastCatalog.Keys(item).Select(k => (Key: k, Source: _resolver.GetSourceByPrefix(_resolver.ExtractPrefixFromId(k)))).Where(s => s.Source != null).ToList();
            var scanned = sources.Count > 0;
            var asked = !scanned;
            var silent = false;
            var theirs = new HashSet<string>();   // the people the sources name themselves: they keep their place and their role
            while (true)
            {
                await WriteLock.WaitAsync(cancellationToken);
                try
                {
                    var given = Given(item).DistinctBy(PersonKey).ToList();
                    var existing = _libraryManager.GetPeople(item) ?? new List<PersonInfo>();
                    var was = existing.Select(Line).ToList();
                    var there = existing.Select(PersonKey).ToHashSet();
                    var stay = there.Where(k => silent || theirs.Contains(k)).ToHashSet();
                    // Somebody else gave them: they only take the role. (What a run of ours gave is all in {before} for an element no provider of ours sees)
                    var met = given.Select(PersonKey).Where(k => there.Contains(k) && !before.Contains(k) && (!scanned || others.Contains(k))).ToHashSet();
                    foreach (var (person, named) in existing.Join(given, PersonKey, PersonKey, (person, named) => (person, named)))
                    {
                        person.ImageUrl = named.ImageUrl;
                        if (met.Contains(PersonKey(named)) && !stay.Contains(PersonKey(named)) && !string.IsNullOrWhiteSpace(named.Role)) { person.Role = named.Role; }
                    }

                    var ours = given.Where(p => !stay.Contains(PersonKey(p)) && !met.Contains(PersonKey(p))).ToList();
                    var replaced = before.Concat(ours.Select(PersonKey)).Except(stay).ToHashSet();
                    var list = existing.Where(p => !replaced.Contains(PersonKey(p))).Concat(ours).ToList();

                    // Somebody leaves, or changes place or role: the sources may name them, and are asked first. A list that only grows is written as it is
                    if (asked || list.Take(existing.Count).Select(Line).SequenceEqual(was))
                    {
                        // Jellyfin takes the photo of a person from the lists written, while it has none: one added to the directory since goes with this one
                        var changed = !list.Select(Line).SequenceEqual(was) || given.Any(p => p.ImageUrl != null && _libraryManager.GetPerson(p.Name)?.HasImage(ImageType.Primary) != true);
                        if (changed)
                        {
                            for (var i = 0; i < list.Count; i++) { list[i].SortOrder = i; }
                            await _libraryManager.UpdatePeopleAsync(item, list, cancellationToken);
                            _index.Changed(item.Id);
                            _logger.LogInformation("👥 [CAST APPLY] '{Name}': {Before} people before, {After} now", item.Name, existing.Count, list.Count);
                        }

                        // One that did not answer took nobody away (D049): the former people are still to be taken back
                        Write(given.Select(PersonKey).Except(met).Union(silent ? before : new HashSet<string>()), others.Where(there.Contains).Union(met));
                        if (changed && item.IsFileProtocol) { await _providerManager.SaveMetadataAsync(item, ItemUpdateType.MetadataEdit); }   // its NFO file, where the library writes one
                        return changed;
                    }
                }
                finally
                {
                    WriteLock.Release();
                }

                foreach (var (key, source) in sources)
                {
                    var answer = await _api.GetMetadataAsync(_resolver.ExtractIdWithoutPrefix(key), TypeOf(item), source, cancellationToken, unanswered: () => silent = true);
                    theirs.UnionWith((answer?.Cast ?? new List<CastMember>()).Where(m => !string.IsNullOrWhiteSpace(m.Name)).Select(m => PersonKey(CastMapper.ToPersonInfo(m))));
                }

                asked = true;
            }
        }

        // How many elements are written between two saves of cast-inherited.json
        private const int RememberEvery = 200;

        /// <summary>Writes the people of these elements, without touching the rest of their metadata</summary>
        private async System.Threading.Tasks.Task<int> ApplyDirectAsync(List<BaseItem> items, System.Threading.CancellationToken cancellationToken)
        {
            if (items.Count == 0)
            {
                return 0;
            }

            var changed = 0;
            var written = new Dictionary<string, List<string>>();
            try
            {
                foreach (var listed in items)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        // Read again: the list may be old by now, and the element deleted since
                        if (_libraryManager.GetItemById(listed.Id) is { } item && await SetPeopleAsync(item, written, cancellationToken)) { changed++; }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "👥 [CAST APPLY] ⚠️ Cannot set the people of '{Name}'", listed.Name);
                    }

                    if (written.Count >= RememberEvery) { Remember(written); }
                }
            }
            finally
            {
                Remember(written);
            }

            if (changed > 0)
            {
                _albumSync.ApplyAll();   // writing people saves no item: nothing else would tell the albums
            }

            _logger.LogInformation("👥 [CAST APPLY] ✅ People written on {Changed}/{Total} items", changed, items.Count);
            return changed;
        }

        /// <summary>
        /// Keeps the tag-less children of every cascading series / season up to date (new files, changed casts).
        /// Called by the scheduled task: cheap, and touches nothing but their people list.
        /// </summary>
        public System.Threading.Tasks.Task<int> SyncUntaggedAsync(System.Threading.CancellationToken cancellationToken)
        {
            var cascading = _overlay.Load().Episodes.Where(e => e.Cascade && e.Cast != null && e.Cast.Count > 0 && CastOverlayStore.NormalizeType(e.Type) != "episode").ToList();
            // Elements without any tag that have their own distribution (key "jf-<item id>")
            var ownIds = _overlay.Load().Episodes
                .Where(e => e.Cast != null && e.Cast.Count > 0 && CastCatalog.IsSynthetic(e.Key))
                .Select(e => Guid.TryParseExact(CastOverlayStore.NormalizeKey(e.Key).Substring(CastCatalog.SyntheticPrefix.Length), "N", out var g) ? g : Guid.Empty)
                .Where(g => g != Guid.Empty)
                .ToList();
            if (cascading.Count == 0 && ownIds.Count == 0)
            {
                return System.Threading.Tasks.Task.FromResult(0);
            }

            var direct = new List<BaseItem>();
            var seen = new HashSet<Guid>();
            foreach (var ownId in ownIds)
            {
                var ownItem = _libraryManager.GetItemById(ownId);
                if ((ownItem is Series || ownItem is Season || ownItem is Episode) && seen.Add(ownItem.Id))
                {
                    direct.Add(ownItem);
                }
            }

            foreach (var (kind, type) in new[] { (BaseItemKind.Series, "series"), (BaseItemKind.Season, "season") })
            {
                var keys = new HashSet<string>(cascading.Where(e => CastOverlayStore.NormalizeType(e.Type) == type).Select(e => CastOverlayStore.NormalizeKey(e.Key)), StringComparer.OrdinalIgnoreCase);
                foreach (var item in _libraryManager.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { kind }, Recursive = true }).Where(i => CastCatalog.Keys(i).Any(keys.Contains)))
                {
                    var below = type == "series" ? new[] { BaseItemKind.Season, BaseItemKind.Episode } : new[] { BaseItemKind.Episode };
                    foreach (var child in _libraryManager.GetItemList(new InternalItemsQuery { AncestorIds = new[] { item.Id }, IncludeItemTypes = below, Recursive = true }))
                    {
                        if (!child.IsVirtualItem && !HandledByProvider(child) && seen.Add(child.Id))
                        {
                            direct.Add(child);
                        }
                    }
                }
            }

            return ApplyDirectAsync(direct, cancellationToken);
        }

        private async System.Threading.Tasks.Task RefreshAllAsync(List<BaseItem> episodes)
        {
            await RunLock.WaitAsync();
            try
            {
                var done = 0;
                var written = new Dictionary<string, List<string>>();
                foreach (var listed in episodes)
                {
                    // Read again: refreshing a copy listed at the start of a long run would undo what was written since, and bring back
                    // an element deleted since
                    if (_libraryManager.GetItemById(listed.Id) is not { } episode) { continue; }

                    try
                    {
                        await RefreshAsync(episode, written, System.Threading.CancellationToken.None);
                        done++;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "👥 [CAST APPLY] ⚠️ Refresh failed for episode '{Name}'", episode.Name);
                    }

                    if (written.Count >= RememberEvery) { Remember(written); }
                }

                Remember(written);

                _logger.LogInformation("👥 [CAST APPLY] ✅ {Done}/{Total} episodes refreshed", done, episodes.Count);
            }
            finally
            {
                RunLock.Release();
            }
        }
    }
}
