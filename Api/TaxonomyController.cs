using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.CustomMetadata.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.CustomMetadata.Api
{
    /// <summary>
    /// "Genres et tags" screen: the rules (ignore, rename, merge, fix the spelling, create) and their application. Administrators only.
    /// </summary>
    [ApiController]
    [Route("CustomMetadata/Taxonomy")]
    [Authorize(Policy = "RequiresElevation")]
    public class TaxonomyController : ControllerBase
    {
        private readonly TaxonomyStore _store;
        private readonly TaxonomyService _service;

        private readonly TermImageStore _images;
        private readonly LocalSourceStore _files;
        private readonly LibraryIndexService _index;

        public TaxonomyController(TaxonomyStore store, TaxonomyService service, TermImageStore images, LocalSourceStore files, LibraryIndexService index)
        {
            _images = images;
            _files = files;
            _index = index;
            _store = store;
            _service = service;
        }

        /// <summary>Every term of the library and of the rules, with the rule that applies to it</summary>
        [HttpGet]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<TaxonomyCatalog> Get() => Ok(new TaxonomyCatalog { Terms = _service.Catalog() });

        /// <summary>Saves the rules (cleaned: see TaxonomyStore.Save) and returns them with the catalog</summary>
        [HttpPut]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public ActionResult<TaxonomyCatalog> Put([FromBody] TaxonomyFile file)
        {
            if (file == null)
            {
                return BadRequest("Règles manquantes");
            }

            _store.Save(_service.NormalizeTargets(file));
            TaxonomyService.InvalidateNames();
            return Ok(new TaxonomyCatalog { Terms = _service.Catalog() });
        }

        /// <summary>Names to suggest in the fields of the local editor, by kind ("genre", "tag"), the most used first.
        /// Optional: <c>kind</c> (genre|tag), <c>q</c> (search text, matched among all terms), <c>limit</c> (per list, 300 at most).</summary>
        [HttpGet("Names")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<Dictionary<string, List<string>>> Names([FromQuery] string kind = null, [FromQuery] string q = null, [FromQuery] int limit = 300) => Ok(_service.Names(kind, q, limit));

        /// <summary>The picture of every genre and tag of the library: chosen by hand, or automatic</summary>
        [HttpGet("Images")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<List<TermPicture>> Images()
        {
            var snapshot = _index.Snapshot();
            var query = new LibraryIndexQuery(snapshot.Entries, snapshot.ById, new Dictionary<Guid, bool>(), new IndexRequest());
            var chosen = _images.All();
            var result = new List<TermPicture>();
            foreach (var kind in new[] { TaxonomyStore.GenreKind, TaxonomyStore.TagKind })
            {
                var values = snapshot.Entries.SelectMany(e => kind == TaxonomyStore.GenreKind ? e.Genres : e.Tags)
                    .GroupBy(TaxonomyStore.Key)
                    .Select(g => new IndexValue { Value = g.First() })
                    .ToList();
                query.Pictures(values, kind, name => _images.Find(chosen, kind, name), own => snapshot.ById.TryGetValue(own.ItemId.Value, out var e) && (own.Thumb ? e.HasThumb : e.HasBackdrop));
                result.AddRange(values.Select(v => new TermPicture
                {
                    Kind = kind,
                    Key = TaxonomyStore.Key(v.Value),
                    Chosen = _images.Find(chosen, kind, v.Value) != null,
                    Picture = v.Picture,
                    Thumb = v.Thumb,
                    Image = v.Image
                }));
            }

            return result;
        }

        // candidates sent per list: a search narrows the rest down
        private const int CandidateLimit = 60;

        /// <summary>The pictures that can stand for a term: backdrops (series and films first) and episode pictures,
        /// 60 of each at most, with the total of each</summary>
        [HttpGet("Images/Candidates")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<TermCandidates> Candidates([FromQuery] string kind, [FromQuery] string name, [FromQuery] string q = null)
        {
            var k = TaxonomyStore.NormalizeKind(kind);
            var key = TaxonomyStore.Key(name);
            var snapshot = _index.Snapshot();
            var search = TaxonomyStore.Key(q);
            bool Holds(IndexEntry e) => (k == TaxonomyStore.GenreKind ? e.Genres : e.Tags).Any(t => TaxonomyStore.Key(t) == key);
            bool Named(string text) => TaxonomyStore.Key(text).Contains(search, StringComparison.Ordinal);

            // without a search: the items holding the term (an episode stands through its series when it has no backdrop);
            // with one: any series or film of that name
            IEnumerable<IndexEntry> items = search.Length > 0
                ? snapshot.Entries.Where(e => (e.Type == "Series" || e.Type == "Movie") && Named(e.Name))
                : snapshot.Entries
                    .Where(Holds)
                    .Select(e => e.HasBackdrop || !e.SeriesId.HasValue || !snapshot.ById.TryGetValue(e.SeriesId.Value, out var s) ? e : s);
            var backdrops = items.Where(e => e.HasBackdrop).DistinctBy(e => e.Id)
                .OrderBy(e => e.Type == "Series" || e.Type == "Movie" ? 0 : 1).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            // without a search: the episodes holding the term; when none does (genres often sit on the series only), those of
            // the series holding it. With one: the episodes of that name or of a series of that name
            var pictured = snapshot.Entries.Where(e => e.Type == "Episode" && e.HasThumb);
            var fromSeries = false;
            var episodes = pictured.Where(e => search.Length > 0 ? Named(e.Name) || Named(e.SeriesName) : Holds(e)).ToList();
            if (search.Length == 0 && !snapshot.Entries.Any(e => e.Type == "Episode" && Holds(e)))
            {
                episodes = pictured.Where(e => e.SeriesId.HasValue && snapshot.ById.TryGetValue(e.SeriesId.Value, out var s) && Holds(s)).ToList();
                fromSeries = episodes.Count > 0;
            }

            // a few of each series first, so that one long series does not fill the whole list
            var shown = episodes
                .GroupBy(e => e.SeriesId ?? e.Id)
                .SelectMany(g => g.OrderBy(e => e.SeasonNumber).ThenBy(e => e.Number).Select((e, rank) => (Entry: e, Rank: rank)))
                .OrderBy(x => x.Rank).ThenBy(x => x.Entry.SeriesName, StringComparer.CurrentCultureIgnoreCase)
                .Take(CandidateLimit)
                .Select(x => x.Entry)
                .OrderBy(e => e.SeriesName, StringComparer.CurrentCultureIgnoreCase).ThenBy(e => e.SeasonNumber).ThenBy(e => e.Number);

            return new TermCandidates
            {
                Backdrops = backdrops.Take(CandidateLimit).Select(e => new TermCandidate { Id = e.Id, Name = e.Name }).ToList(),
                BackdropCount = backdrops.Count,
                Episodes = shown.Select(e => new TermCandidate { Id = e.Id, Name = EpisodeLabel(e) }).ToList(),
                EpisodeCount = episodes.Count,
                EpisodesFromSeries = fromSeries
            };
        }

        private static string EpisodeLabel(IndexEntry e)
        {
            var number = e.Number.HasValue ? (e.SeasonNumber.HasValue ? "S" + e.SeasonNumber : string.Empty) + "E" + e.Number : null;
            return string.Join(" · ", new[] { e.SeriesName, number, e.Name }.Where(part => !string.IsNullOrWhiteSpace(part)));
        }

        /// <summary>Chooses the backdrop of an item, or with <c>thumb</c> the picture of an episode, for a term</summary>
        [HttpPut("Images")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public ActionResult ChooseImage([FromQuery] string kind, [FromQuery] string name, [FromQuery] Guid itemId, [FromQuery] bool thumb = false)
        {
            var k = TaxonomyStore.NormalizeKind(kind);
            if (k == null || string.IsNullOrWhiteSpace(name) || !_index.Snapshot().ById.TryGetValue(itemId, out var item) || !(thumb ? item.HasThumb : item.HasBackdrop))
            {
                return BadRequest(thumb ? "Cet épisode n'a pas de vignette" : "Ce titre n'a pas d'image de fond");
            }

            _images.Set(k, name, new TermImage { ItemId = itemId, Thumb = thumb });
            return NoContent();
        }

        /// <summary>Uploads the picture of a term (body = image bytes)</summary>
        [HttpPost("Images")]
        [RequestSizeLimit(LocalSourceStore.MaxImageBytes + 1024)]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<ActionResult> UploadImage([FromQuery] string kind, [FromQuery] string name, CancellationToken cancellationToken)
        {
            var k = TaxonomyStore.NormalizeKind(kind);
            if (k == null || string.IsNullOrWhiteSpace(name))
            {
                return BadRequest("Terme manquant");
            }

            using var buffer = new MemoryStream();
            await Request.Body.CopyToAsync(buffer, cancellationToken);
            var url = _files.SaveImage(TermImageStore.ImagesDataId, "t", buffer.ToArray(), out var error);
            if (url == null)
            {
                return BadRequest(error);
            }

            _images.Set(k, name, new TermImage { File = url.Substring(url.LastIndexOf('/') + 1) });
            return NoContent();
        }

        /// <summary>Back to the automatic picture</summary>
        [HttpDelete("Images")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public ActionResult ResetImage([FromQuery] string kind, [FromQuery] string name)
        {
            var k = TaxonomyStore.NormalizeKind(kind);
            if (k == null || string.IsNullOrWhiteSpace(name))
            {
                return BadRequest("Terme manquant");
            }

            _images.Set(k, name, null);
            return NoContent();
        }

        /// <summary>
        /// An uploaded picture. ANONYMOUS: an &lt;img&gt; sends no token. Only these pictures are served, under a random name.
        /// </summary>
        [HttpGet("Image/{file}")]
        [AllowAnonymous]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public IActionResult Image(string file)
        {
            if (!_files.TryReadImage(TermImageStore.ImagesDataId, file, out var data, out var mime))
            {
                return NotFound();
            }

            Response.Headers["Cache-Control"] = "private, max-age=86400";
            return File(data, mime);
        }

        /// <summary>How many items "Appliquer" would change</summary>
        [HttpGet("Impact")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<TaxonomyImpact> Impact() => Ok(_service.Impact());

        /// <summary>Rewrites, in the background, the items that hold a term a rule changes</summary>
        [HttpPost("Apply")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<TaxonomyApplyStatus> Apply() => Ok(_service.Start());

        [HttpGet("Apply/Status")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<TaxonomyApplyStatus> ApplyStatus() => Ok(TaxonomyService.Status);
    }

    public class TermPicture
    {
        public string Kind { get; set; }

        public string Key { get; set; }

        public bool Chosen { get; set; }

        public Guid? Picture { get; set; }

        public bool Thumb { get; set; }

        public string Image { get; set; }
    }

    public class TermCandidate
    {
        public Guid Id { get; set; }

        public string Name { get; set; }
    }

    public class TermCandidates
    {
        public List<TermCandidate> Backdrops { get; set; }

        public int BackdropCount { get; set; }

        public List<TermCandidate> Episodes { get; set; }

        public int EpisodeCount { get; set; }

        /// <summary>No episode holds the term: these are the episodes of the series that do</summary>
        public bool EpisodesFromSeries { get; set; }
    }

    public class TaxonomyCatalog
    {
        public List<TaxonomyTerm> Terms { get; set; } = new List<TaxonomyTerm>();
    }
}
