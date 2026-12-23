using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.CustomMetadata.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.CustomMetadata.Api
{
    /// <summary>
    /// The theme's home, search, « Dans le même esprit » and year screens. Any signed-in user, over the items and the watched
    /// states of that user only: nobody's year can be asked for by somebody else, administrators included.
    /// </summary>
    [ApiController]
    [Route("CustomMetadata/Discover")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public class DiscoverController : ControllerBase
    {
        // claim set by Jellyfin's authentication handler
        private const string UserIdClaim = "Jellyfin-UserId";

        private readonly LibraryIndexService _index;
        private readonly IUserManager _users;
        private readonly TermImageStore _termImages;
        private readonly WatchHistoryService _history;

        public DiscoverController(LibraryIndexService index, IUserManager users, TermImageStore termImages, WatchHistoryService history)
        {
            _index = index;
            _users = users;
            _termImages = termImages;
            _history = history;
        }

        public class DiscoverTerm : DiscoverShare
        {
            public string Kind { get; set; }

            /// <summary>Same as IndexValue: an item's backdrop or thumbnail, or an uploaded file</summary>
            public Guid? Picture { get; set; }

            public bool Thumb { get; set; }

            public string Image { get; set; }
        }

        public class SearchAnswer
        {
            public Dictionary<string, DiscoverGroup> Types { get; set; }

            public IReadOnlyList<BaseItemDto> Details { get; set; }

            public List<DiscoverTerm> Terms { get; set; }

            public int TermsTotal { get; set; }

            public List<DiscoverShare> People { get; set; }

            public int PeopleTotal { get; set; }

            public Dictionary<string, IndexPerson> Persons { get; set; }
        }

        public class RowsAnswer
        {
            public int Total { get; set; }

            public List<DiscoverRow> Rows { get; set; }

            public IReadOnlyList<BaseItemDto> Details { get; set; }
        }

        public class YearAnswer
        {
            public DiscoverYear Stats { get; set; }

            /// <summary>The pictures of the year's genres, as on the « Genres et tags » page</summary>
            public List<DiscoverTerm> Genres { get; set; }

            public IReadOnlyList<BaseItemDto> Details { get; set; }

            public Dictionary<string, IndexPerson> Persons { get; set; }
        }

        private bool Open(out User user, out IndexSnapshot snapshot, out HashSet<Guid> visible, out LibraryDiscovery discovery)
        {
            user = Guid.TryParse(User.FindFirst(UserIdClaim)?.Value, out var id) && id != Guid.Empty ? _users.GetUserById(id) : null;
            snapshot = null;
            visible = null;
            discovery = null;
            if (user == null)
            {
                // an API key has no user: there would be nobody whose rights and watched states to apply
                return false;
            }

            snapshot = _index.Snapshot();
            var allowed = visible = _index.Visible(user, Guid.Empty, snapshot);
            discovery = new LibraryDiscovery(snapshot.Entries.Where(e => allowed.Contains(e.Id)), snapshot.ById);
            return true;
        }

        private Dictionary<string, IndexPerson> Persons(IEnumerable<DiscoverShare> people) =>
            _index.Persons(people.Select(p => p.Name).ToList()).ToDictionary(p => p.Key, p => new IndexPerson { Id = p.Value.Id, HasImage = p.Value.HasImage });

        /// <summary>Every word of <paramref name="q"/> somewhere in the item; <paramref name="type"/> narrows the rows, never the totals.</summary>
        [HttpGet("Search")]
        public ActionResult<SearchAnswer> Search([FromQuery] string q, [FromQuery] string type = "", [FromQuery] int limit = 12)
        {
            var words = LibraryDiscovery.Words(q);
            if (words.Length == 0 || !Open(out var user, out var snapshot, out var visible, out var discovery))
            {
                return BadRequest();
            }

            limit = Math.Clamp(limit, 1, LibraryDiscovery.MaxRows);
            var types = discovery.Search(words, type ?? string.Empty, limit);
            var genres = discovery.Names(e => e.Genres, words, 12);
            var known = genres.Values.Select(g => LibraryDiscovery.Plain(g.Name)).ToHashSet();
            var tags = discovery.Names(e => e.Tags, words, 24);
            var people = discovery.Names(e => e.People, words, Math.Min(limit * 2, LibraryDiscovery.MaxRows));

            var terms = genres.Values.Select(g => (Kind: "genres", Share: g)).Concat(tags.Values.Where(t => !known.Contains(LibraryDiscovery.Plain(t.Name))).Select(t => (Kind: "tags", Share: t))).ToList();
            return new SearchAnswer
            {
                Types = types,
                Details = _index.Details(user, types.Values.SelectMany(t => t.Rows).Select(r => r.Id)),
                Terms = Pictured(terms, user, snapshot, visible),
                TermsTotal = genres.Total + tags.Total,
                People = people.Values,
                PeopleTotal = people.Total,
                Persons = Persons(people.Values)
            };
        }

        /// <summary>The most used genres and tags, for a search page with nothing typed yet</summary>
        [HttpGet("Terms")]
        public ActionResult<List<DiscoverTerm>> Terms()
        {
            if (!Open(out var user, out var snapshot, out var visible, out var discovery))
            {
                return BadRequest();
            }

            var none = Array.Empty<string>();
            var genres = discovery.Names(e => e.Genres, none, 8).Values;
            var known = discovery.Names(e => e.Genres, none, int.MaxValue).Values.Select(g => LibraryDiscovery.Plain(g.Name)).ToHashSet();
            var tags = discovery.Names(e => e.Tags, none, 60).Values.Where(t => !known.Contains(LibraryDiscovery.Plain(t.Name))).Take(16);
            return Pictured(genres.Select(g => ("genres", g)).Concat(tags.Select(t => ("tags", t))).ToList(), user, snapshot, visible);
        }

        // the pictures of the « Genres et tags » page, chosen as in the filtered lists (LibraryIndexQuery.Pictures)
        private List<DiscoverTerm> Pictured(List<(string Kind, DiscoverShare Share)> terms, User user, IndexSnapshot snapshot, HashSet<Guid> visible)
        {
            var query = new LibraryIndexQuery(snapshot.Entries.Where(e => visible.Contains(e.Id) && !e.IsVirtual).ToList(), snapshot.ById, _index.Watched(user.Id), new IndexRequest());
            var chosen = _termImages.All();
            var answer = new List<DiscoverTerm>();
            foreach (var group in terms.GroupBy(t => t.Kind))
            {
                var kind = group.Key == "genres" ? TaxonomyStore.GenreKind : TaxonomyStore.TagKind;
                var values = group.Select(t => new IndexValue { Facet = group.Key, Value = t.Share.Name, Count = t.Share.Count }).ToList();
                query.Pictures(values, kind, name => _termImages.Find(chosen, kind, name),
                    own => visible.Contains(own.ItemId.Value) && snapshot.ById.TryGetValue(own.ItemId.Value, out var entry) && (own.Thumb ? entry.HasThumb : entry.HasBackdrop));
                answer.AddRange(values.Select(v => new DiscoverTerm
                {
                    Kind = group.Key, Name = v.Value, Count = v.Count, Picture = v.Picture, Thumb = v.Thumb, Image = v.Image,
                    Id = group.Key == "genres" ? _index.GenreId(v.Value) : null
                }));
            }

            return answer;
        }

        /// <summary>What can be finished in so many minutes</summary>
        [HttpGet("Time")]
        public ActionResult<RowsAnswer> Time([FromQuery] int minutes, [FromQuery] int limit = 24)
        {
            if (minutes < 1 || minutes > 600 || !Open(out var user, out _, out _, out var discovery))
            {
                return BadRequest();
            }

            return Rows(user, discovery.Fitting(TimeSpan.FromMinutes(minutes).Ticks, _index.Plays(user.Id), Math.Clamp(limit, 1, LibraryDiscovery.MaxRows)));
        }

        /// <summary>Items sharing something telling with this one, each with what it shares</summary>
        [HttpGet("Similar")]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public ActionResult<RowsAnswer> Similar([FromQuery] Guid id, [FromQuery] int limit = 12)
        {
            if (!Open(out var user, out var snapshot, out var visible, out var discovery))
            {
                return BadRequest();
            }

            if (!visible.Contains(id) || !snapshot.ById.TryGetValue(id, out var item))
            {
                return NotFound();
            }

            return Rows(user, discovery.Similar(item, _index.Plays(user.Id), Math.Clamp(limit, 1, 24)));
        }

        private RowsAnswer Rows(User user, DiscoverGroup group) =>
            new() { Total = group.Total, Rows = group.Rows, Details = _index.Details(user, group.Rows.Select(r => r.Id)) };

        /// <summary>The caller's own year; <paramref name="zone"/> is the browser's time zone (Europe/Paris), for days and hours.</summary>
        [HttpGet("Year")]
        public ActionResult<YearAnswer> Year([FromQuery] int year, [FromQuery] string zone = null)
        {
            if (year < 1970 || year > 9000 || !Open(out var user, out var snapshot, out var visible, out var discovery))
            {
                return BadRequest();
            }

            if (string.IsNullOrEmpty(zone) || !TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var local))
            {
                local = TimeZoneInfo.Utc;
            }

            var stats = discovery.Year(year, local, _history.Update(user.Id, snapshot));
            foreach (var genre in stats.Genres)
            {
                genre.Id = _index.GenreId(genre.Name);
            }

            var shown = stats.TopSeries.Concat(stats.Finished.Take(12)).Concat(stats.Replayed).Concat(stats.MonthTop).Concat(new[] { stats.First, stats.Last, stats.Longest }).Select(s => s?.Id)
                .Concat(stats.Genres.Select(g => g.From)).Concat(stats.Wall.Select(id => (Guid?)id));
            return new YearAnswer
            {
                Stats = stats,
                Genres = Pictured(stats.Genres.Select(g => ("genres", g)).ToList(), user, snapshot, visible),
                Details = _index.Details(user, shown.Where(id => id.HasValue).Select(id => id.Value).Distinct()),
                Persons = Persons(stats.People)
            };
        }
    }
}
