using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.CustomMetadata.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.CustomMetadata.Api
{
    /// <summary>
    /// Intro clips of series and seasons, what was found in their episodes, and the corrections.
    /// Administrators only. Error messages are French: a page shows them.
    /// </summary>
    [ApiController]
    [Route("CustomMetadata/Intros")]
    [Authorize(Policy = "RequiresElevation")]
    public class IntroController : ControllerBase
    {
        private readonly IntroService _intros;
        private readonly IntroStore _store;
        private readonly ILibraryManager _library;

        public IntroController(IntroService intros, IntroStore store, ILibraryManager library)
        {
            _intros = intros;
            _store = store;
            _library = library;
        }

        /// <summary>Every clip with the count of its episodes by state, and the progress of the background analysis</summary>
        [HttpGet]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<IntroOverview> Get() => Ok(new IntroOverview
        {
            Clips = _store.References().Select(Describe).ToList(),
            Status = _intros.Status()
        });

        [HttpGet("Status")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<IntroStatus> Status() => Ok(_intros.Status());

        /// <summary>Gives a series or season its intro clip (body = the video file, MP4, WebM or MKV, 3 to 180 s)</summary>
        [HttpPost("{itemId:guid}")]
        [RequestSizeLimit(IntroService.MaxClipBytes + 1024)]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<IntroClipInfo>> Upload(Guid itemId, [FromQuery] int searchMinutes = 10, CancellationToken cancellationToken = default)
        {
            var scope = _library.GetItemById(itemId);
            if (scope is not Series && scope is not Season)
            {
                return NotFound("Série ou saison introuvable.");
            }

            try
            {
                var reference = await _intros.SaveClipAsync(scope, Request.Body, searchMinutes, cancellationToken);
                return Ok(Describe(reference));
            }
            catch (IntroDetectionException ex)
            {
                return BadRequest(ex.Message);
            }
        }

        /// <summary>Gives a series or season an intro clip cut out of one of its episodes</summary>
        [HttpPost("{itemId:guid}/Cut")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<IntroClipInfo>> Cut(Guid itemId, [FromBody] IntroCut cut, CancellationToken cancellationToken)
        {
            var scope = _library.GetItemById(itemId);
            if (scope is not Series && scope is not Season)
            {
                return NotFound("Série ou saison introuvable.");
            }

            if (cut == null || _library.GetItemById(cut.EpisodeId) is not Episode episode)
            {
                return NotFound("Épisode introuvable.");
            }

            try
            {
                var reference = await _intros.CutClipAsync(scope, episode, cut.Start, cut.End, cut.SearchMinutes, cancellationToken);
                return Ok(Describe(reference));
            }
            catch (IntroDetectionException ex)
            {
                return BadRequest(ex.Message);
            }
        }

        /// <summary>The clip itself, for the page's player (a &lt;video&gt; sends no header: ApiKey in the address)</summary>
        [HttpGet("{itemId:guid}/Clip")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public IActionResult GetClip(Guid itemId)
        {
            var reference = _store.Reference(itemId);
            var path = reference == null ? null : _store.ClipPath(reference);
            if (path == null || !System.IO.File.Exists(path))
            {
                return NotFound();
            }

            var mime = path.EndsWith(".webm", StringComparison.OrdinalIgnoreCase)
                ? "video/webm"
                : (path.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase) ? "video/x-matroska" : "video/mp4");
            return PhysicalFile(path, mime, enableRangeProcessing: true);
        }

        [HttpDelete("{itemId:guid}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public ActionResult Delete(Guid itemId) => _intros.RemoveClip(itemId) ? Ok() : NotFound();

        /// <summary>What is known of each episode under a series or season (nothing is analysed here)</summary>
        [HttpGet("{itemId:guid}/Episodes")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public ActionResult<List<IntroEpisodeInfo>> Episodes(Guid itemId)
        {
            var scope = _library.GetItemById(itemId);
            return scope == null ? NotFound() : Ok(_intros.EpisodesOf(scope).Select(Describe).ToList());
        }

        /// <summary>Analyses the episodes in the background and applies the segments; <paramref name="force"/> redoes the known ones</summary>
        [HttpPost("{itemId:guid}/Analyze")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public ActionResult<IntroStatus> Analyze(Guid itemId, [FromQuery] bool force = false)
        {
            var scope = _library.GetItemById(itemId);
            if (scope == null || _store.Reference(itemId) == null)
            {
                return NotFound("Aucun extrait d'intro pour cet élément.");
            }

            _intros.Enqueue(itemId, _intros.EpisodesOf(scope).Where(e => _intros.ReferenceFor(e) != null), force);
            return Ok(_intros.Status());
        }

        /// <summary>Sets an episode's times by hand, or refuses its intro; an empty body goes back to the detection</summary>
        [HttpPut("Episodes/{episodeId:guid}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<IntroEpisodeInfo>> SetEpisode(Guid episodeId, [FromBody] IntroChoice choice, CancellationToken cancellationToken)
        {
            if (_library.GetItemById(episodeId) is not Episode episode)
            {
                return NotFound("Épisode introuvable.");
            }

            try
            {
                await _intros.SetChoiceAsync(episode, choice?.Start, choice?.End, choice?.Ignored ?? false, cancellationToken);
                return Ok(Describe(episode));
            }
            catch (IntroDetectionException ex)
            {
                return BadRequest(ex.Message);
            }
        }

        private IntroClipInfo Describe(IntroReference reference)
        {
            var scope = Guid.TryParse(reference.ItemId, out var id) ? _library.GetItemById(id) : null;
            var info = new IntroClipInfo
            {
                ItemId = reference.ItemId,
                Name = scope?.Name,
                SeriesName = (scope as Season)?.SeriesName,
                SeriesId = (scope as Season)?.SeriesId.ToString("N"),
                SeasonNumber = (scope as Season)?.IndexNumber,
                Type = scope == null ? "Missing" : scope.GetType().Name,
                DurationSeconds = reference.DurationSeconds,
                SearchMinutes = reference.SearchMinutes,
                AddedUtc = reference.AddedUtc
            };
            if (scope != null)
            {
                // A season with its own clip is not counted under its series
                foreach (var episode in _intros.EpisodesOf(scope).Where(e => _intros.ReferenceFor(e)?.File == reference.File))
                {
                    var state = _intros.State(episode, reference).State;
                    info.Counts[state] = info.Counts.TryGetValue(state, out var n) ? n + 1 : 1;
                    info.Episodes++;
                }
            }

            return info;
        }

        private IntroEpisodeInfo Describe(Episode episode)
        {
            var reference = _intros.ReferenceFor(episode);
            var (state, result) = _intros.State(episode, reference);
            var manual = state == "manual";
            var found = state == "found";
            return new IntroEpisodeInfo
            {
                Id = episode.Id.ToString("N"),
                Name = episode.Name,
                Season = episode.ParentIndexNumber,
                Number = episode.IndexNumber,
                RunTimeSeconds = episode.RunTimeTicks > 0 ? TimeSpan.FromTicks(episode.RunTimeTicks.Value).TotalSeconds : null,
                ClipItemId = reference?.ItemId,
                State = state,
                Start = manual ? result.ManualStart : (found ? result.Start : null),
                End = manual ? result.ManualEnd : (found ? result.End : null),
                Likeness = found || state == "absent" ? result.Likeness : null,
                PlacedOnPicture = found && result.PlacedOnPicture,
                Error = state == "error" ? result.Error : null,
                ProviderEnabled = _intros.ProviderEnabled(episode)
            };
        }
    }

    public class IntroOverview
    {
        public List<IntroClipInfo> Clips { get; set; }

        public IntroStatus Status { get; set; }
    }

    public class IntroClipInfo
    {
        public string ItemId { get; set; }

        public string Name { get; set; }

        public string SeriesName { get; set; }

        /// <summary>The series of a season's clip</summary>
        public string SeriesId { get; set; }

        public int? SeasonNumber { get; set; }

        /// <summary>"Series", "Season", or "Missing" when the item is gone from the library</summary>
        public string Type { get; set; }

        public double DurationSeconds { get; set; }

        public int SearchMinutes { get; set; }

        public DateTime AddedUtc { get; set; }

        public int Episodes { get; set; }

        public Dictionary<string, int> Counts { get; set; } = new Dictionary<string, int>();
    }

    public class IntroEpisodeInfo
    {
        public string Id { get; set; }

        public string Name { get; set; }

        public int? Season { get; set; }

        public int? Number { get; set; }

        public double? RunTimeSeconds { get; set; }

        public string ClipItemId { get; set; }

        /// <summary>"pending", "found", "absent", "error", "manual" or "ignored"</summary>
        public string State { get; set; }

        public double? Start { get; set; }

        public double? End { get; set; }

        /// <summary>How alike the sounds are (1 = identical)</summary>
        public double? Likeness { get; set; }

        public bool PlacedOnPicture { get; set; }

        public string Error { get; set; }

        public bool ProviderEnabled { get; set; }
    }

    public class IntroCut
    {
        public Guid EpisodeId { get; set; }

        public double Start { get; set; }

        public double End { get; set; }

        public int SearchMinutes { get; set; } = 10;
    }

    public class IntroChoice
    {
        public double? Start { get; set; }

        public double? End { get; set; }

        public bool Ignored { get; set; }
    }
}
