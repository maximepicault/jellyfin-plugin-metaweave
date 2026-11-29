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
    /// Named intros (a clip and the series that use it), what was found in the episodes, the automatic search of series,
    /// and the corrections. Administrators only. Error messages are French: a page shows them.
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

        /// <summary>Every intro, every series that uses one (with the count of episodes by state), and the background run</summary>
        [HttpGet]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<IntroOverview> Get()
        {
            List<Episode> all = null;
            var series = new Dictionary<Guid, IntroSeriesInfo>();
            var seen = new HashSet<Guid>();
            var infos = new List<IntroInfo>();
            foreach (var intro in _store.Intros())
            {
                var info = Describe(intro);
                foreach (var episode in _intros.CoveredBy(intro, () => all ??= _intros.AllEpisodes()))
                {
                    var state = _intros.State(episode, intro).State;
                    Count(info.Counts, state);
                    info.Episodes++;
                    if (!series.TryGetValue(episode.SeriesId, out var line))
                    {
                        series[episode.SeriesId] = line = new IntroSeriesInfo { Id = episode.SeriesId.ToString("N"), Name = episode.SeriesName };
                    }

                    Count(line.Counts, state);
                    if (seen.Add(episode.Id))
                    {
                        line.Episodes++;
                    }

                    if (!line.IntroIds.Contains(intro.Id))
                    {
                        line.IntroIds.Add(intro.Id);
                    }

                    if (!info.SeriesIds.Contains(line.Id))
                    {
                        info.SeriesIds.Add(line.Id);
                    }
                }

                infos.Add(info);
            }

            return Ok(new IntroOverview
            {
                Intros = infos,
                Series = series.Values.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList(),
                Status = _intros.Status()
            });
        }

        [HttpGet("Status")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<IntroStatus> Status() => Ok(_intros.Status());

        /// <summary>A new intro whose clip is the request body (MP4, WebM or MKV, 3 to 180 s)</summary>
        [HttpPost]
        [RequestSizeLimit(IntroService.MaxClipBytes + 1024)]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public Task<ActionResult<IntroInfo>> Create(
            [FromQuery] string name,
            [FromQuery(Name = "target")] string[] targets,
            [FromQuery] bool allSeries,
            [FromQuery] int searchMinutes = 10,
            CancellationToken cancellationToken = default) =>
            Answer(() => _intros.SaveUploadAsync(_intros.NewIntro(name, targets, allSeries, searchMinutes), Request.Body, cancellationToken));

        /// <summary>A new intro whose clip is cut out of an episode</summary>
        [HttpPost("Cut")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<IntroInfo>> CreateByCut([FromBody] IntroCut cut, CancellationToken cancellationToken)
        {
            if (cut == null || _library.GetItemById(cut.EpisodeId) is not Episode episode)
            {
                return NotFound("Épisode introuvable.");
            }

            return await Answer(() => _intros.SaveCutAsync(
                _intros.NewIntro(cut.Name, cut.Targets, cut.AllSeries, cut.SearchMinutes ?? 10), episode, cut.Start, cut.End, cancellationToken));
        }

        /// <summary>Replaces an intro's clip with the request body</summary>
        [HttpPost("{id:guid}/File")]
        [RequestSizeLimit(IntroService.MaxClipBytes + 1024)]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<IntroInfo>> ReplaceByFile(Guid id, [FromQuery] int? searchMinutes, CancellationToken cancellationToken)
        {
            var intro = Find(id);
            if (intro == null)
            {
                return NotFound("Intro introuvable.");
            }

            intro.SearchMinutes = Math.Clamp(searchMinutes ?? intro.SearchMinutes, 0, IntroService.MaxSearchMinutes);
            return await Answer(() => _intros.SaveUploadAsync(intro, Request.Body, cancellationToken));
        }

        /// <summary>Replaces an intro's clip with a cut of an episode</summary>
        [HttpPost("{id:guid}/Cut")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<IntroInfo>> ReplaceByCut(Guid id, [FromBody] IntroCut cut, CancellationToken cancellationToken)
        {
            var intro = Find(id);
            if (intro == null || cut == null || _library.GetItemById(cut.EpisodeId) is not Episode episode)
            {
                return NotFound("Intro ou épisode introuvable.");
            }

            intro.SearchMinutes = Math.Clamp(cut.SearchMinutes ?? intro.SearchMinutes, 0, IntroService.MaxSearchMinutes);
            return await Answer(() => _intros.SaveCutAsync(intro, episode, cut.Start, cut.End, cancellationToken));
        }

        /// <summary>Renames an intro or changes the series that use it; what is left out stays as it is</summary>
        [HttpPut("{id:guid}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public ActionResult<IntroInfo> Change(Guid id, [FromBody] IntroChange change)
        {
            try
            {
                var intro = _intros.Change(id.ToString("N"), change?.Name, change?.Targets, change?.AllSeries, change?.SearchMinutes);
                return intro == null ? NotFound("Intro introuvable.") : Ok(Describe(intro));
            }
            catch (IntroDetectionException ex)
            {
                return BadRequest(ex.Message);
            }
        }

        [HttpDelete("{id:guid}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public ActionResult Delete(Guid id) => _intros.Remove(id.ToString("N")) ? Ok() : NotFound();

        /// <summary>The clip itself, for the page's player (a &lt;video&gt; sends no header: ApiKey in the address)</summary>
        [HttpGet("{id:guid}/Clip")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public IActionResult GetClip(Guid id)
        {
            var intro = Find(id);
            var path = intro == null ? null : _store.ClipPath(intro);
            if (path == null || !System.IO.File.Exists(path))
            {
                return NotFound();
            }

            var mime = path.EndsWith(".webm", StringComparison.OrdinalIgnoreCase)
                ? "video/webm"
                : (path.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase) ? "video/x-matroska" : "video/mp4");
            return PhysicalFile(path, mime, enableRangeProcessing: true);
        }

        /// <summary>What is known of an intro in each episode that uses it (nothing is analysed here)</summary>
        [HttpGet("{id:guid}/Episodes")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public ActionResult<List<IntroEpisodeInfo>> Episodes(Guid id)
        {
            var intro = Find(id);
            return intro == null ? NotFound("Intro introuvable.") : Ok(_intros.CoveredBy(intro).Select(e => Describe(e, intro)).ToList());
        }

        /// <summary>Every intro of every episode of a series (one line per episode and intro)</summary>
        [HttpGet("Series/{seriesId:guid}/Episodes")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public ActionResult<List<IntroEpisodeInfo>> SeriesEpisodes(Guid seriesId)
        {
            if (_library.GetItemById(seriesId) is not Series series)
            {
                return NotFound("Série introuvable.");
            }

            var all = _store.Intros();
            return Ok(_intros.EpisodesOf(series)
                .SelectMany(e => _intros.IntrosFor(e, all).Select(i => Describe(e, i)))
                .ToList());
        }

        /// <summary>The episodes with a file of a series or season, to cut a clip out of one</summary>
        [HttpGet("Scope/{itemId:guid}/Episodes")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public ActionResult<List<IntroSource>> ScopeEpisodes(Guid itemId)
        {
            var scope = _library.GetItemById(itemId);
            return scope is not Series && scope is not Season
                ? NotFound("Série ou saison introuvable.")
                : Ok(_intros.EpisodesOf(scope)
                    .Select(e => new IntroSource { Id = e.Id.ToString("N"), Name = e.Name, Season = e.ParentIndexNumber, Number = e.IndexNumber })
                    .ToList());
        }

        /// <summary>Analyses an intro's episodes in the background and applies the segments; <paramref name="force"/> redoes the known ones</summary>
        [HttpPost("{id:guid}/Analyze")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public ActionResult<IntroStatus> Analyze(Guid id, [FromQuery] bool force = false)
        {
            var intro = Find(id);
            if (intro == null)
            {
                return NotFound("Intro introuvable.");
            }

            _intros.Enqueue(intro.Id, "analyse", _intros.CoveredBy(intro), force);
            return Ok(_intros.Status());
        }

        /// <summary>Looks for an intro in the first episodes of every series (in the background; nothing is changed)</summary>
        [HttpPost("{id:guid}/Search")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public ActionResult<IntroSearch> StartSearch(Guid id)
        {
            var intro = Find(id);
            return intro == null ? NotFound("Intro introuvable.") : Ok(_intros.StartSearch(intro));
        }

        /// <summary>Progress and findings of the last search; empty answer when none ran since the server started</summary>
        [HttpGet("{id:guid}/Search")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<IntroSearch> GetSearch(Guid id) =>
            Ok(_intros.Search(id.ToString("N")) ?? new IntroSearch(id.ToString("N"), false, 0, 0, new List<IntroSearchMatch>()));

        /// <summary>Sets an episode's times by hand for an intro, or refuses it; an empty body goes back to the detection</summary>
        [HttpPut("Episodes/{episodeId:guid}/{id:guid}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<IntroEpisodeInfo>> SetEpisode(
            Guid episodeId, Guid id, [FromBody] IntroChoice choice, CancellationToken cancellationToken)
        {
            var intro = Find(id);
            if (intro == null || _library.GetItemById(episodeId) is not Episode episode)
            {
                return NotFound("Intro ou épisode introuvable.");
            }

            try
            {
                await _intros.SetChoiceAsync(episode, intro, choice?.Start, choice?.End, choice?.Ignored ?? false, cancellationToken);
                return Ok(Describe(episode, intro));
            }
            catch (IntroDetectionException ex)
            {
                return BadRequest(ex.Message);
            }
        }

        private IntroEntry Find(Guid id) => _store.Intro(id.ToString("N"));

        private async Task<ActionResult<IntroInfo>> Answer(Func<Task<IntroEntry>> save)
        {
            try
            {
                return Ok(Describe(await save()));
            }
            catch (IntroDetectionException ex)
            {
                return BadRequest(ex.Message);
            }
        }

        private static void Count(Dictionary<string, int> counts, string state) =>
            counts[state] = counts.TryGetValue(state, out var n) ? n + 1 : 1;

        private IntroInfo Describe(IntroEntry intro) => new IntroInfo
        {
            Id = intro.Id,
            Name = intro.Name,
            DurationSeconds = intro.DurationSeconds,
            SearchMinutes = intro.SearchMinutes,
            AllSeries = intro.AllSeries,
            AddedUtc = intro.AddedUtc,
            // A new clip has a new address, so the page's player does not keep the former one
            ClipVersion = intro.File,
            Targets = intro.Targets.Select(DescribeTarget).ToList()
        };

        private IntroTargetInfo DescribeTarget(string itemId)
        {
            var item = Guid.TryParse(itemId, out var id) ? _library.GetItemById(id) : null;
            var season = item as Season;
            return new IntroTargetInfo
            {
                ItemId = itemId,
                Type = item == null ? "Missing" : item.GetType().Name,
                Name = item?.Name,
                SeriesId = season?.SeriesId.ToString("N") ?? (item is Series ? itemId : null),
                SeriesName = season?.SeriesName ?? (item as Series)?.Name
            };
        }

        private IntroEpisodeInfo Describe(Episode episode, IntroEntry intro)
        {
            var (state, result) = _intros.State(episode, intro);
            var manual = state == "manual";
            var found = state == "found";
            return new IntroEpisodeInfo
            {
                Id = episode.Id.ToString("N"),
                Name = episode.Name,
                Season = episode.ParentIndexNumber,
                Number = episode.IndexNumber,
                SeriesId = episode.SeriesId.ToString("N"),
                SeriesName = episode.SeriesName,
                IntroId = intro.Id,
                RunTimeSeconds = episode.RunTimeTicks > 0 ? TimeSpan.FromTicks(episode.RunTimeTicks.Value).TotalSeconds : null,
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
        public List<IntroInfo> Intros { get; set; }

        public List<IntroSeriesInfo> Series { get; set; }

        public IntroStatus Status { get; set; }
    }

    public class IntroInfo
    {
        public string Id { get; set; }

        public string Name { get; set; }

        public double DurationSeconds { get; set; }

        public int SearchMinutes { get; set; }

        public bool AllSeries { get; set; }

        public DateTime AddedUtc { get; set; }

        public string ClipVersion { get; set; }

        public List<IntroTargetInfo> Targets { get; set; }

        /// <summary>Series where it is searched (overview only)</summary>
        public List<string> SeriesIds { get; set; } = new List<string>();

        public int Episodes { get; set; }

        public Dictionary<string, int> Counts { get; set; } = new Dictionary<string, int>();
    }

    public class IntroTargetInfo
    {
        public string ItemId { get; set; }

        /// <summary>"Series", "Season", or "Missing" when the item is gone from the library</summary>
        public string Type { get; set; }

        public string Name { get; set; }

        public string SeriesId { get; set; }

        public string SeriesName { get; set; }
    }

    public class IntroSeriesInfo
    {
        public string Id { get; set; }

        public string Name { get; set; }

        public List<string> IntroIds { get; set; } = new List<string>();

        public int Episodes { get; set; }

        /// <summary>Episode and intro pairs by state</summary>
        public Dictionary<string, int> Counts { get; set; } = new Dictionary<string, int>();
    }

    public class IntroEpisodeInfo
    {
        public string Id { get; set; }

        public string Name { get; set; }

        public int? Season { get; set; }

        public int? Number { get; set; }

        public string SeriesId { get; set; }

        public string SeriesName { get; set; }

        public string IntroId { get; set; }

        public double? RunTimeSeconds { get; set; }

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

    public class IntroSource
    {
        public string Id { get; set; }

        public string Name { get; set; }

        public int? Season { get; set; }

        public int? Number { get; set; }
    }

    public class IntroCut
    {
        /// <summary>New intros only</summary>
        public string Name { get; set; }

        /// <summary>New intros only</summary>
        public List<string> Targets { get; set; }

        /// <summary>New intros only</summary>
        public bool AllSeries { get; set; }

        public Guid EpisodeId { get; set; }

        public double Start { get; set; }

        public double End { get; set; }

        public int? SearchMinutes { get; set; }
    }

    public class IntroChange
    {
        public string Name { get; set; }

        public List<string> Targets { get; set; }

        public bool? AllSeries { get; set; }

        public int? SearchMinutes { get; set; }
    }

    public class IntroChoice
    {
        public double? Start { get; set; }

        public double? End { get; set; }

        public bool Ignored { get; set; }
    }
}
