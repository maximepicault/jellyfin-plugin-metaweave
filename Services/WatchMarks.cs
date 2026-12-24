using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>What a user did with a video, or the heart they put on a series or a season</summary>
    public class WatchState
    {
        public bool Played { get; set; }

        public int PlayCount { get; set; }

        /// <summary>The last time it was played, UTC; on a mark emptied on purpose, when it was</summary>
        public DateTime? At { get; set; }

        public long Position { get; set; }

        public bool Favorite { get; set; }

        [JsonIgnore]
        public bool IsEmpty => !Played && Position == 0 && !Favorite;
    }

    /// <summary>One user's state of one item, found again by the {PREFIX-ID} tag of its file or folder, or by its content</summary>
    public class WatchMark : WatchState
    {
        /// <summary>See <see cref="WatchMarks.KeyOf"/>; "Print:…" for a video without a tag</summary>
        public string Key { get; set; }

        /// <summary>See <see cref="MediaPrints"/>; null for a folder, or while the file was not read</summary>
        public string Print { get; set; }

        public Guid Item { get; set; }

        /// <summary>Tells two copies of one video apart: the new item is the one whose path is the closest</summary>
        public string Path { get; set; }

        /// <summary>The item was no longer in the library at the last pass</summary>
        public bool Gone { get; set; }

        /// <summary>The last time it was still there</summary>
        public DateTime? GoneAt { get; set; }

        public void Take(WatchState state)
        {
            Played = state.Played;
            PlayCount = state.PlayCount;
            At = state.At;
            Position = state.Position;
            Favorite = state.Favorite;
        }
    }

    /// <summary>
    /// Keeps each user's watched state under the tags of the files, and under their content (<see cref="MediaPrints"/>) for those
    /// without a tag or whose tag changed, and puts it back when a renamed or moved file or folder comes
    /// back as a new item: for Jellyfin another path is another item, and it often fails to link the old state to it. Writes
    /// through <see cref="IUserDataManager"/> only, never in the database (D005). Stored in <c>watch-marks/{user}.json</c>.
    /// Log tag <c>🔁 [WATCH MARKS]</c>.
    /// </summary>
    public sealed class WatchMarksService : IHostedService, IDisposable
    {
        public const string FolderName = "watch-marks";

        private static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault };
        private static readonly TimeSpan AfterStart = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan AfterLibraryChange = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan AfterUserChange = TimeSpan.FromSeconds(3);

        // as Jellyfin stores them; the plugin has classes of the same names
        private static readonly string EpisodeType = typeof(Episode).FullName;
        private static readonly string MovieType = typeof(Movie).FullName;
        private static readonly string SeriesType = typeof(Series).FullName;
        private static readonly string SeasonType = typeof(Season).FullName;

        private readonly IDbContextFactory<JellyfinDbContext> _database;
        private readonly ILibraryManager _library;
        private readonly IUserManager _users;
        private readonly IUserDataManager _userData;
        private readonly MediaPrints _prints;
        private readonly ILogger<WatchMarksService> _logger;
        private readonly CancellationTokenSource _stopping = new();
        private readonly object _passLock = new();
        private readonly ConcurrentDictionary<(Guid User, Guid Item), WatchMark> _pending = new();
        private readonly object _lock = new();
        private readonly Timer _passTimer;
        private readonly Timer _saveTimer;

        public WatchMarksService(IDbContextFactory<JellyfinDbContext> database, ILibraryManager library, IUserManager users, IUserDataManager userData, MediaPrints prints, ILogger<WatchMarksService> logger)
        {
            _database = database;
            _library = library;
            _users = users;
            _userData = userData;
            _prints = prints;
            _logger = logger;
            _passTimer = new Timer(_ => Guard(PassWhenQuiet));
            _saveTimer = new Timer(_ => Guard(SavePending));
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _library.ItemAdded += OnLibraryChanged;
            _library.ItemRemoved += OnLibraryChanged;
            _library.ItemUpdated += OnItemUpdated;
            _userData.UserDataSaved += OnUserDataSaved;
            _passTimer.Change(AfterStart, Timeout.InfiniteTimeSpan);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _library.ItemAdded -= OnLibraryChanged;
            _library.ItemRemoved -= OnLibraryChanged;
            _library.ItemUpdated -= OnItemUpdated;
            _stopping.Cancel();
            _userData.UserDataSaved -= OnUserDataSaved;
            _passTimer.Change(Timeout.Infinite, Timeout.Infinite);
            _saveTimer.Change(Timeout.Infinite, Timeout.Infinite);
            Guard(SavePending);
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            _passTimer.Dispose();
            _saveTimer.Dispose();
            _stopping.Dispose();
        }

        private void Guard(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "🔁 [WATCH MARKS] ❌ Pass failed: nothing lost, the next one starts again");
            }
        }

        private void OnLibraryChanged(object sender, ItemChangeEventArgs e)
        {
            if (e?.Item is { IsVirtualItem: false } and (Episode or Movie or Series or Season))
            {
                _passTimer.Change(AfterLibraryChange, Timeout.InfiniteTimeSpan);
            }
        }

        /// <summary>A file cut or replaced in place has another content: read again before it can be renamed</summary>
        private void OnItemUpdated(object sender, ItemChangeEventArgs e)
        {
            if (e?.Item is { IsVirtualItem: false, Path: not null } and (Episode or Movie))
            {
                var (id, path) = (e.Item.Id, e.Item.Path);
                Guard(() =>
                {
                    if (_prints.Changed(path))
                    {
                        // at once: a pass may be far when several files are cut in a row. Not on Jellyfin's thread
                        _ = Task.Run(() => Guard(() => Follow(id, path)));
                    }
                });
            }
        }

        /// <summary>The marks of a file whose content changed get its new print</summary>
        private void Follow(Guid id, string path)
        {
            var print = _prints.Reread(path);
            SavePending();
            foreach (var user in _users.GetUsers().ToList())
            {
                lock (_lock)
                {
                    var marks = Load(user.Id, out var before);
                    foreach (var mark in marks.Where(m => m.Item == id && !m.Gone))
                    {
                        mark.Print = print;
                        if (mark.Key.StartsWith("Print:", StringComparison.Ordinal))
                        {
                            mark.Key = WatchMarks.KeyOfPrint(print);
                        }
                    }

                    Save(user.Id, marks, before);
                }
            }

            _logger.LogInformation("🔁 [WATCH MARKS] Content changed, read again: {Path}", path);
        }

        private void OnUserDataSaved(object sender, UserDataSaveEventArgs e)
        {
            var item = e?.Item;
            if (item == null || e.UserData == null || item.IsVirtualItem || item is not (Episode or Movie or Series or Season))
            {
                return;
            }

            var key = WatchMarks.KeyOf(item is Series ? SeriesType : item is Season ? SeasonType : EpisodeType, item.Path, Prefixes());
            var print = item is Series or Season ? null : _prints.Of(item.Path);
            key ??= WatchMarks.KeyOfPrint(print);
            if (key == null)
            {
                return;
            }

            var mark = new WatchMark { Key = key, Print = print, Item = item.Id, Path = item.Path };
            mark.Take(StateOf(e.UserData, item is not (Series or Season)));
            // only the user's own click empties a state
            if (mark.IsEmpty && e.SaveReason is not (UserDataSaveReason.TogglePlayed or UserDataSaveReason.UpdateUserRating or UserDataSaveReason.UpdateUserData))
            {
                return;
            }

            if (mark.IsEmpty)
            {
                mark.At = DateTime.UtcNow;
            }

            _pending[(e.UserId, item.Id)] = mark;
            _saveTimer.Change(AfterUserChange, Timeout.InfiniteTimeSpan);
        }

        private static WatchState StateOf(UserItemData data, bool video) => new()
        {
            Played = video && data.Played,
            PlayCount = video ? data.PlayCount : 0,
            At = video && data.LastPlayedDate.HasValue ? DateTime.SpecifyKind(data.LastPlayedDate.Value, DateTimeKind.Utc) : null,
            Position = video ? data.PlaybackPositionTicks : 0,
            Favorite = data.IsFavorite
        };

        internal static HashSet<string> Prefixes()
            => (Plugin.Instance?.Configuration?.Sources ?? new()).Where(s => !s.IsPeople && !string.IsNullOrWhiteSpace(s.Prefix))
                .Select(s => s.Prefix.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);

        private static string FolderOf()
            => Path.Combine(Plugin.Instance?.DataFolderPath ?? throw new InvalidOperationException("The plugin has no data folder"), FolderName);

        private static string FileOf(Guid userId) => Path.Combine(FolderOf(), userId.ToString("N") + ".json");

        /// <summary>What users just did, written at once: a rename may follow</summary>
        private void SavePending()
        {
            lock (_lock)
            {
                foreach (var user in _pending.Keys.Select(k => k.User).Distinct().ToList())
                {
                    var marks = Load(user, out var before);
                    var taken = _pending.Where(p => p.Key.User == user).ToList();
                    foreach (var change in taken)
                    {
                        WatchMarks.Note(marks, change.Value);
                    }

                    Save(user, marks, before);
                    foreach (var change in taken)
                    {
                        // one replaced meanwhile stays for the next time
                        _pending.TryRemove(change);
                    }
                }
            }
        }

        private void PassWhenQuiet()
        {
            // a scan adds the new items before it removes the old ones, and numbers them later
            if (_library.IsScanRunning)
            {
                _passTimer.Change(AfterLibraryChange, Timeout.InfiniteTimeSpan);
                return;
            }

            Pass(CancellationToken.None);
        }

        /// <summary>Copies every user's state and puts back what a rename lost</summary>
        public void Pass(CancellationToken cancellationToken)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
            lock (_passLock)
            {
                // what the tags tell at once, then what the content of the new files tells
                PutBack(stop.Token);
                if (_prints.Read(stop.Token) > 0)
                {
                    PutBack(stop.Token);
                }
            }
        }

        private void PutBack(CancellationToken cancellationToken)
        {
            SavePending();
            var all = Live(Prefixes(), out var lastPass);
            foreach (var user in _users.GetUsers().ToList())
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (_lock)
                {
                    // the states first: those of an item removed in between are then still right
                    var states = States(user.Id);
                    var marks = Load(user.Id, out var before);
                    var back = 0;
                    foreach (var (mark, target) in WatchMarks.Match(marks, all, states, lastPass))
                    {
                        var item = _library.GetItemById(target);
                        var data = item == null ? null : _userData.GetUserData(user, item);
                        if (data == null)
                        {
                            continue;
                        }

                        var now = StateOf(data, item is not (Series or Season));
                        var both = WatchMarks.Combine(now, mark);
                        if (!WatchMarks.Same(now, both))
                        {
                            data.Played = both.Played;
                            data.PlayCount = both.PlayCount;
                            data.LastPlayedDate = both.At;
                            data.PlaybackPositionTicks = both.Position;
                            data.IsFavorite = both.Favorite;
                            _userData.SaveUserData(user, item, data, UserDataSaveReason.Import, cancellationToken);
                            back++;
                        }

                        marks.RemoveAll(m => m != mark && m.Item == target);
                        if (!mark.IsEmpty || !both.IsEmpty)
                        {
                            mark.Take(both);
                        }

                        mark.Item = target;
                        mark.Key = all[target].Key;
                        mark.Print = all[target].Print;
                        mark.Path = all[target].Path;
                        mark.Gone = false;
                        mark.GoneAt = null;
                    }

                    Save(user.Id, marks, before);
                    if (back > 0)
                    {
                        _logger.LogInformation("🔁 [WATCH MARKS] ✅ {Count} watched state(s) put back for user {User} after a rename or a move", back, user.Id);
                    }
                }
            }
        }

        private Dictionary<Guid, WatchState> States(Guid userId)
        {
            using var db = _database.CreateDbContext();
            return db.UserData.AsNoTracking()
                .Where(u => u.UserId == userId && (u.Played || u.PlaybackPositionTicks > 0 || u.IsFavorite))
                .Select(u => new { u.ItemId, u.Played, u.PlayCount, u.LastPlayedDate, u.PlaybackPositionTicks, u.IsFavorite })
                .ToList()
                // several rows per item are possible (one per data key)
                .GroupBy(u => u.ItemId)
                .ToDictionary(g => g.Key, g => new WatchState
                {
                    Played = g.Any(u => u.Played),
                    PlayCount = g.Max(u => u.PlayCount),
                    At = g.Max(u => u.LastPlayedDate) is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null,
                    Position = g.OrderByDescending(u => u.LastPlayedDate).First().PlaybackPositionTicks,
                    Favorite = g.Any(u => u.IsFavorite)
                });
        }

        private Dictionary<Guid, LiveItem> Live(HashSet<string> prefixes, out DateTime? lastPass)
        {
            using var db = _database.CreateDbContext();
            var items = db.BaseItems.AsNoTracking()
                .Where(i => !i.IsVirtualItem && i.Path != null
                    && (i.Type == EpisodeType || i.Type == MovieType || (i.Path.Contains("{") && (i.Type == SeriesType || i.Type == SeasonType))))
                .Select(i => new { i.Id, i.Type, i.Path })
                .ToList();
            var (files, last) = _prints.See(items.Where(i => i.Type == EpisodeType || i.Type == MovieType).Select(i => i.Path).ToList());
            lastPass = last;
            return items.ToDictionary(i => i.Id, i =>
            {
                var (print, seen) = files.GetValueOrDefault(i.Path);
                return new LiveItem(WatchMarks.KeyOf(i.Type, i.Path, prefixes) ?? WatchMarks.KeyOfPrint(print), i.Path, print, seen);
            });
        }

        private List<WatchMark> Load(Guid userId, out string before)
        {
            before = null;
            var path = FileOf(userId);
            if (!File.Exists(path))
            {
                return new List<WatchMark>();
            }

            var text = File.ReadAllText(path);
            try
            {
                var marks = JsonSerializer.Deserialize<List<WatchMark>>(text) ?? new List<WatchMark>();
                before = text;
                return marks;
            }
            catch (JsonException ex)
            {
                // set aside, never overwritten: it may be repaired by hand
                var aside = path + "." + DateTime.UtcNow.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".bak";
                File.Move(path, aside);
                _logger.LogError(ex, "🔁 [WATCH MARKS] ❌ Unreadable file, set aside as {Path}", aside);
                return new List<WatchMark>();
            }
        }

        private static void Save(Guid userId, List<WatchMark> marks, string before)
        {
            var now = JsonSerializer.Serialize(marks.OrderBy(m => m.Key, StringComparer.Ordinal).ThenBy(m => m.Item), Options);
            if (now == before || (before == null && marks.Count == 0))
            {
                return;
            }

            Directory.CreateDirectory(FolderOf());
            var path = FileOf(userId);
            File.WriteAllText(path + ".tmp", now);
            File.Move(path + ".tmp", path, true);
        }

        /// <summary>The items a user marked unwatched on purpose</summary>
        public List<Guid> Emptied(Guid userId)
        {
            lock (_lock)
            {
                return Load(userId, out _).Where(m => m.IsEmpty).Select(m => m.Item).ToList();
            }
        }

        /// <summary>A deleted account takes its marks with it</summary>
        public void Forget(Guid userId)
        {
            lock (_lock)
            {
                foreach (var key in _pending.Keys.Where(k => k.User == userId).ToList())
                {
                    _pending.TryRemove(key, out _);
                }

                File.Delete(FileOf(userId));
            }
        }
    }

    /// <summary>An item of the library. No <paramref name="Key"/>: nothing to know it by (yet). <paramref name="Seen"/>: see <see cref="MediaPrint"/>.</summary>
    public sealed record LiveItem(string Key, string Path, string Print, DateTime? Seen);

    /// <summary>Which state goes to which item. Pure.</summary>
    public static class WatchMarks
    {
        /// <summary>
        /// "Season:dm-a1", "Video:dm-1+dm-2": every tag of the item's own name, so that a file that bundles two episodes is not
        /// taken for one of them. Null without a tag of one of the plugin's sources ({imdb-…}, {edition-…} are not theirs).
        /// </summary>
        public static string KeyOf(string type, string path, IReadOnlySet<string> prefixes)
        {
            var tags = TagParser.ExtractAll(TagParser.GetOwnName(path)).Where(t => prefixes.Contains(t.Split('-', 2)[0])).ToList();
            if (tags.Count == 0)
            {
                return null;
            }

            var kind = type.EndsWith(".Series", StringComparison.Ordinal) ? "Series" : type.EndsWith(".Season", StringComparison.Ordinal) ? "Season" : "Video";
            return kind + ":" + string.Join('+', tags).ToLowerInvariant();
        }

        public static string KeyOfPrint(string print) => print == null ? null : "Print:" + print;

        private static bool IsVideo(string key) => key.StartsWith("Video:", StringComparison.Ordinal) || key.StartsWith("Print:", StringComparison.Ordinal);

        /// <summary>What a user just did</summary>
        public static void Note(List<WatchMark> marks, WatchMark now)
        {
            var kept = marks.Find(m => m.Item == now.Item);
            if (now.IsEmpty)
            {
                // unwatched on purpose: nothing older under this tag may come back
                marks.RemoveAll(m => m != kept && m.Gone && m.Key == now.Key);
                if (kept == null && !marks.Exists(m => m.Key == now.Key))
                {
                    return;
                }
            }

            if (kept != null)
            {
                marks.Remove(kept);
            }

            marks.Add(now);
        }

        /// <summary>
        /// Brings the marks up to date with the library and says which ones go to another item. A state that is empty in Jellyfin
        /// but not here is left alone: emptying comes from <see cref="Note"/> only. <paramref name="lastPass"/>: when the library was
        /// last looked at, all that is not there any more was still there.
        /// </summary>
        public static List<(WatchMark Mark, Guid Target)> Match(List<WatchMark> marks, IReadOnlyDictionary<Guid, LiveItem> live, IReadOnlyDictionary<Guid, WatchState> states, DateTime? lastPass)
        {
            var result = new List<(WatchMark, Guid)>();
            var byItem = marks.GroupBy(m => m.Item).ToDictionary(g => g.Key, g => g.First());
            foreach (var (id, item) in live.Where(l => l.Value.Key != null))
            {
                byItem.TryGetValue(id, out var mark);
                if (mark is { Gone: true })
                {
                    // the same path is back, without its state or with an older one
                    result.Add((mark, id));
                    continue;
                }

                if (states.TryGetValue(id, out var state) && !(IsVideo(item.Key) ? state.IsEmpty : !state.Favorite))
                {
                    if (mark == null)
                    {
                        marks.Add(mark = new WatchMark { Item = id });
                    }

                    mark.Take(IsVideo(item.Key) ? state : new WatchState { Favorite = true });
                }

                if (mark != null)
                {
                    mark.Key = item.Key;
                    mark.Print = item.Print;
                    mark.Path = item.Path;
                }
            }

            // an item emptied on purpose takes nothing back, now or at a later rename: also when that was before this pass saw
            // that the former item is gone
            var emptied = marks.Where(m => live.ContainsKey(m.Item) && !m.Gone && m.IsEmpty).Select(m => m.Item).ToHashSet();
            var emptiedAt = marks.Where(m => emptied.Contains(m.Item)).ToLookup(m => m.Key, m => m.At);
            marks.RemoveAll(m => !live.ContainsKey(m.Item) && emptiedAt[m.Key].Any(at => !(m.At > at)));
            var gone = marks.Where(m => !live.ContainsKey(m.Item)).ToList();
            foreach (var mark in gone.Where(m => !m.Gone))
            {
                mark.Gone = true;
                mark.GoneAt = lastPass;
            }

            var taken = result.Select(r => r.Item2).ToHashSet();
            var byKey = live.Where(l => l.Value.Key != null && !emptied.Contains(l.Key) && !taken.Contains(l.Key)).ToLookup(l => l.Value.Key, l => (Id: l.Key, l.Value.Path));
            foreach (var group in gone.GroupBy(m => m.Key))
            {
                var free = byKey[group.Key].OrderBy(i => i.Id).ToList();
                foreach (var mark in group.OrderBy(m => m.IsEmpty).ThenByDescending(m => m.Played).ThenByDescending(m => m.At))
                {
                    if (free.Count == 0)
                    {
                        break;
                    }

                    // one state per item: two copies of a video keep theirs
                    var target = free.MaxBy(i => Likeness(i.Path, mark.Path));
                    free.Remove(target);
                    if (mark.IsEmpty && byItem.ContainsKey(target.Id))
                    {
                        // the user already did something with the new item
                        marks.Remove(mark);
                        continue;
                    }

                    result.Add((mark, target.Id));
                }
            }

            // the tag is another one, or came or went: the same content, in a file that came since. A copy that was there already is
            // not the renamed file; between several, the file name decides, or nothing does
            taken = result.Select(r => r.Item2).ToHashSet();
            var moved = result.Select(r => r.Item1).ToHashSet();
            var byPrint = live.Where(l => l.Value.Print != null && l.Value.Key != null && !taken.Contains(l.Key)).ToLookup(l => l.Value.Print);
            foreach (var group in gone.Where(m => m.Print != null && m.GoneAt.HasValue && !moved.Contains(m) && marks.Contains(m)).GroupBy(m => m.Print).ToList())
            {
                foreach (var mark in group)
                {
                    var came = byPrint[mark.Print].Where(l => l.Value.Seen >= mark.GoneAt && !taken.Contains(l.Key)).ToList();
                    if (came.Count > 1 || group.Count() > 1)
                    {
                        came = came.Where(l => System.IO.Path.GetFileName(l.Value.Path) == System.IO.Path.GetFileName(mark.Path)).ToList();
                    }

                    if (came.Count != 1)
                    {
                        continue;
                    }

                    var target = came[0].Key;
                    if (emptied.Contains(target) || (mark.IsEmpty && byItem.ContainsKey(target)))
                    {
                        // what the user did with the new item comes after
                        marks.Remove(mark);
                        continue;
                    }

                    taken.Add(target);
                    result.Add((mark, target));
                }
            }

            return result;
        }

        /// <summary>How close two paths are: the folders they share from the start first (same library), then the names from the end</summary>
        internal static int Likeness(string a, string b)
        {
            string[] x = (a ?? string.Empty).Split('/', '\\'), y = (b ?? string.Empty).Split('/', '\\');
            int least = Math.Min(x.Length, y.Length), start = 0, end = 0;
            while (start < least && x[start] == y[start])
            {
                start++;
            }

            while (end < least - start && x[^(end + 1)] == y[^(end + 1)])
            {
                end++;
            }

            return (start * 1000) + end;
        }

        /// <summary>
        /// The state found on the new item and the kept one: nothing is taken away, and the latest viewing says where it was left.
        /// Except after an "unwatched" on purpose: a path used before gets its old state back from Jellyfin, older than that.
        /// </summary>
        public static WatchState Combine(WatchState now, WatchState kept)
        {
            if (kept.IsEmpty)
            {
                return now.At <= kept.At ? new WatchState() : now;
            }

            return new WatchState
            {
                Played = now.Played || kept.Played,
                PlayCount = Math.Max(now.PlayCount, kept.PlayCount),
                At = now.At > kept.At || kept.At == null ? now.At : kept.At,
                Position = now.At > kept.At ? now.Position : kept.Position,
                Favorite = now.Favorite || kept.Favorite
            };
        }

        public static bool Same(WatchState a, WatchState b)
            => a.Played == b.Played && a.PlayCount == b.PlayCount && a.At == b.At && a.Position == b.Position && a.Favorite == b.Favorite;
    }
}
