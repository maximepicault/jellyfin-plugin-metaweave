using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>A watched video whose former name is known, but not what it became</summary>
    public class LostVideo
    {
        /// <summary>The ids it had: a video renamed several times left several, with one name and one date</summary>
        public List<Guid> Ids { get; set; } = new();

        public string Series { get; set; }

        public string Name { get; set; }

        /// <summary>A copy: Jellyfin forgets both the name and the state in time</summary>
        public WatchState State { get; set; } = new();

        /// <summary>The administrator said it is no longer there</summary>
        public bool Gone { get; set; }

        /// <summary>The video the administrator recognised it in</summary>
        public Guid? Item { get; set; }

        /// <summary>What the user had on that video before any link: what an undo goes back to</summary>
        public WatchState Before { get; set; }

        [JsonIgnore]
        public bool Decided => Gone || Item.HasValue;
    }

    /// <summary>A video of today that may be the lost one. <paramref name="Seen"/>: the user has something on it already.</summary>
    public sealed record LinkCandidate(Guid Id, string Name, string Series, int? Season, int? Number, string Tag, bool HasImage, bool Seen);

    public sealed record LinkUser(Guid Id, string Name, int Left, int Total);

    public enum LinkResult
    {
        Done,
        NotFound
    }

    /// <summary>
    /// The watched states <see cref="WatchRepairService"/> knows a name for but could not give back: the administrator says which
    /// video each one is (page <c>watch-links.html</c>). Stored in <c>watch-links/{user}.json</c>. Writes states through
    /// <see cref="IUserDataManager"/> only (D005). A video renamed several times has several former names: their states add up on it,
    /// and to what the user already has; nothing is taken away. Log tag <c>🔗 [WATCH LINKS]</c>.
    /// </summary>
    public sealed class WatchLinksService
    {
        public const string FolderName = "watch-links";

        /// <summary>Videos proposed at once</summary>
        public const int MostCandidates = 200;

        private static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault };

        private readonly ILibraryManager _library;
        private readonly IUserManager _users;
        private readonly IUserDataManager _userData;
        private readonly ILogger<WatchLinksService> _logger;
        private readonly object _lock = new();

        public WatchLinksService(ILibraryManager library, IUserManager users, IUserDataManager userData, ILogger<WatchLinksService> logger)
        {
            _library = library;
            _users = users;
            _userData = userData;
            _logger = logger;
        }

        private static string FileOf(Guid userId)
            => Path.Combine(Plugin.Instance?.DataFolderPath ?? throw new InvalidOperationException("The plugin has no data folder"), FolderName, userId.ToString("N") + ".json");

        private static List<LostVideo> Load(Guid userId)
            => File.Exists(FileOf(userId)) ? JsonSerializer.Deserialize<List<LostVideo>>(File.ReadAllText(FileOf(userId))) ?? new() : new();

        private static void Save(Guid userId, List<LostVideo> videos)
        {
            var path = FileOf(userId);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(videos, Options));
            File.Move(path + ".tmp", path, true);
        }

        /// <summary>
        /// What a repair found: <paramref name="found"/> joins the list, <paramref name="solved"/> leaves it. The rest stays, even
        /// when its name can no longer be read anywhere. Returns how many are still to be linked.
        /// </summary>
        public int Keep(Guid userId, IEnumerable<LostVideo> found, IReadOnlySet<Guid> solved)
        {
            lock (_lock)
            {
                var videos = Merge(Load(userId), found, solved);
                if (videos.Count > 0 || File.Exists(FileOf(userId)))
                {
                    Save(userId, videos);
                }

                return videos.Count(v => !v.Decided);
            }
        }

        /// <summary>See <see cref="Keep"/>. Pure.</summary>
        public static List<LostVideo> Merge(List<LostVideo> kept, IEnumerable<LostVideo> found, IReadOnlySet<Guid> solved)
        {
            var videos = kept.Where(v => v.Decided || !v.Ids.Any(solved.Contains)).ToList();
            foreach (var one in found)
            {
                var same = videos.FirstOrDefault(v => v.Ids.Intersect(one.Ids).Any())
                    ?? videos.FirstOrDefault(v => v.Series == one.Series && v.Name == one.Name && v.State.At.HasValue && v.State.At == one.State.At);
                if (same == null)
                {
                    videos.Add(one);
                }
                else
                {
                    same.Ids = same.Ids.Union(one.Ids).ToList();
                }
            }

            return videos;
        }

        public List<LinkUser> Users()
        {
            lock (_lock)
            {
                return _users.GetUsers().Select(u => (User: u, Videos: Load(u.Id))).Where(u => u.Videos.Count > 0)
                    .Select(u => new LinkUser(u.User.Id, u.User.Username, u.Videos.Count(v => !v.Decided), u.Videos.Count))
                    .OrderByDescending(u => u.Left).ThenBy(u => u.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            }
        }

        public List<LostVideo> List(Guid userId)
        {
            lock (_lock)
            {
                return Load(userId);
            }
        }

        /// <summary>
        /// With <paramref name="search"/>, the videos with all its words in their title, series or tag; without, those of the same
        /// series, by its name or by what was linked before. Those the user has nothing on come first. Null when the lost video is
        /// unknown.
        /// </summary>
        public (List<LinkCandidate> Items, bool More)? Candidates(Guid userId, Guid lostId, string search)
        {
            var user = _users.GetUserById(userId);
            var videos = List(userId);
            var lost = videos.FirstOrDefault(v => v.Ids.Contains(lostId));
            if (user == null || lost == null)
            {
                return null;
            }

            var words = Fold(search).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var all = _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Episode, BaseItemKind.Movie }, IsVirtualItem = false, Recursive = true })
                .Where(i => !string.IsNullOrEmpty(i.Path)).DistinctBy(i => i.Id);
            if (words.Length > 0)
            {
                all = all.Where(i => Fold($"{i.Name} {(i as Episode)?.SeriesName} {string.Join(' ', TagParser.ExtractAll(TagParser.GetOwnName(i.Path)))}") is var text && words.All(text.Contains));
            }
            else
            {
                var title = WatchRepairService.TitleOf(lost.Series);
                var linked = videos.Where(v => v.Series == lost.Series && v.Item.HasValue).Select(v => (_library.GetItemById(v.Item.Value) as Episode)?.SeriesId ?? Guid.Empty).Where(id => id != Guid.Empty).ToHashSet();
                all = all.OfType<Episode>().Where(e => linked.Contains(e.SeriesId) || (title.Length > 0 && WatchRepairService.TitleOf(e.SeriesName) == title));
            }

            var found = all.Select(i => (Item: i, Episode: i as Episode, Seen: !StateOf(_userData.GetUserData(user, i)).IsEmpty))
                .OrderBy(i => i.Seen).ThenBy(i => i.Episode?.SeriesName, StringComparer.CurrentCultureIgnoreCase).ThenBy(i => i.Item.ParentIndexNumber).ThenBy(i => i.Item.IndexNumber).ThenBy(i => i.Item.Name, StringComparer.CurrentCultureIgnoreCase)
                .Take(MostCandidates + 1)
                .Select(i => new LinkCandidate(i.Item.Id, TagParser.Strip(i.Item.Name ?? string.Empty).Trim(), i.Episode?.SeriesName, i.Item.ParentIndexNumber, i.Item.IndexNumber, TagParser.Extract(TagParser.GetOwnName(i.Item.Path)), i.Item.HasImage(ImageType.Primary), i.Seen)).ToList();
            return (found.Take(MostCandidates).ToList(), found.Count > MostCandidates);
        }

        private static WatchState StateOf(UserItemData data) => data == null ? new WatchState() : new WatchState
        {
            Played = data.Played,
            PlayCount = data.PlayCount,
            At = data.LastPlayedDate,
            Position = data.PlaybackPositionTicks,
            Favorite = data.IsFavorite
        };

        /// <summary>What a video has once the states of all its former names joined what it had. Pure.</summary>
        public static WatchState Sum(WatchState before, IEnumerable<WatchState> states)
        {
            var all = states.Append(before).Where(s => s is { IsEmpty: false }).OrderBy(s => s.At).ToList();
            return all.Count == 0 ? before ?? new WatchState() : all.Aggregate(WatchMarks.Combine);
        }

        /// <summary>Lower case, without accents: "Été" is found by "ete". Pure.</summary>
        private static string Fold(string text)
            => string.Concat((text ?? string.Empty).Normalize(NormalizationForm.FormD).Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)).ToLowerInvariant();

        /// <summary>Gives the state, with its date, to the video it belongs to</summary>
        public LinkResult Link(Guid userId, Guid lostId, Guid itemId)
        {
            lock (_lock)
            {
                var videos = Load(userId);
                var lost = videos.FirstOrDefault(v => v.Ids.Contains(lostId) && !v.Decided);
                var user = _users.GetUserById(userId);
                var item = _library.GetItemById(itemId);
                if (lost == null || user == null || item is not (Episode or Movie) || item.IsVirtualItem)
                {
                    return LinkResult.NotFound;
                }

                var data = _userData.GetUserData(user, item);
                if (data == null)
                {
                    return LinkResult.NotFound;
                }

                // still what the earlier links made of it: one more joins them; else the user did something since, which counts
                var now = StateOf(data);
                var others = videos.Where(v => v.Item == itemId).ToList();
                var first = others.FirstOrDefault();
                lost.Before = first != null && WatchMarks.Same(now, Sum(first.Before, others.Select(v => v.State))) ? first.Before ?? new WatchState() : now;
                // the choice first: a state given without it could not be undone
                lost.Item = itemId;
                Save(userId, videos);
                Write(user, item, data, Sum(now, new[] { lost.State }));
                _logger.LogInformation("🔗 [WATCH LINKS] « {Series} - {Name} » is {Path}: state of {At:u} given back to user {User}", lost.Series, lost.Name, item.Path, lost.State.At, userId);
                return LinkResult.Done;
            }
        }

        public LinkResult Dismiss(Guid userId, Guid lostId)
        {
            lock (_lock)
            {
                var videos = Load(userId);
                if (videos.FirstOrDefault(v => v.Ids.Contains(lostId) && !v.Decided) is not { } lost)
                {
                    return LinkResult.NotFound;
                }

                lost.Gone = true;
                Save(userId, videos);
                return LinkResult.Done;
            }
        }

        /// <summary>Back in the list. The state given is taken back, unless the user did something with the video since.</summary>
        public LinkResult Undo(Guid userId, Guid lostId)
        {
            lock (_lock)
            {
                var videos = Load(userId);
                if (videos.FirstOrDefault(v => v.Ids.Contains(lostId) && v.Decided) is not { } lost)
                {
                    return LinkResult.NotFound;
                }

                var user = _users.GetUserById(userId);
                if (lost.Item is { } id && user != null && _library.GetItemById(id) is { } item && _userData.GetUserData(user, item) is { } data)
                {
                    var before = lost.Before ?? new WatchState();
                    var others = videos.Where(v => v != lost && v.Item == id && WatchMarks.Same(v.Before ?? new WatchState(), before)).Select(v => v.State).ToList();
                    if (WatchMarks.Same(StateOf(data), Sum(before, others.Append(lost.State))))
                    {
                        Write(user, item, data, Sum(before, others));
                        _logger.LogInformation("🔗 [WATCH LINKS] {Path}: state taken back from user {User}", item.Path, userId);
                    }
                }

                lost.Before = null;
                lost.Item = null;
                lost.Gone = false;
                Save(userId, videos);
                return LinkResult.Done;
            }
        }

        private void Write(User user, BaseItem item, UserItemData data, WatchState state)
        {
            data.Played = state.Played;
            data.PlayCount = state.PlayCount;
            data.LastPlayedDate = state.At;
            data.PlaybackPositionTicks = state.Position;
            data.IsFavorite = state.Favorite;
            _userData.SaveUserData(user, item, data, UserDataSaveReason.Import, CancellationToken.None);
        }

        /// <summary>A deleted account takes its list with it</summary>
        public void Forget(Guid userId)
        {
            lock (_lock)
            {
                File.Delete(FileOf(userId));
            }
        }
    }
}
