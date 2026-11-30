using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.CustomMetadata.Services;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.CustomMetadata.Api
{
    /// <summary>
    /// Cutting a passage out of an episode's file (queued, one at a time), and the originals kept until validated.
    /// Administrators only. Error messages are French: a page shows them.
    /// </summary>
    [ApiController]
    [Route("CustomMetadata/Intros/FileCut")]
    [Authorize(Policy = "RequiresElevation")]
    public class IntroCutController : ControllerBase
    {
        private readonly CutService _cuts;
        private readonly CutStore _store;
        private readonly ILibraryManager _library;

        public IntroCutController(CutService cuts, CutStore store, ILibraryManager library)
        {
            _cuts = cuts;
            _store = store;
            _library = library;
        }

        /// <summary>The cut being made (or the last one) and the cuts whose original is still kept</summary>
        [HttpGet]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<CutOverview> Get() => Ok(Overview());

        private CutOverview Overview()
        {
            var (job, waiting) = _cuts.State();
            return new CutOverview
            {
                Job = job,
                Queue = waiting.Select((q, i) => new CutWaiting
                {
                    Id = q.Id,
                    EpisodeId = q.EpisodeId,
                    Label = q.Label,
                    Mode = q.Mode,
                    Start = q.Start,
                    End = q.End,
                    Position = i + 1
                }).ToList(),
                Failed = _cuts.Failures(),
                Pending = _store.Records().Where(r => r.State == CutRecord.Cut).OrderByDescending(r => r.CutUtc).Select(Describe).ToList()
            };
        }

        /// <summary>What removing a passage would do, with each method (nothing is written)</summary>
        [HttpGet("Plan")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<CutPlan>> Plan(
            [FromQuery] Guid episodeId, [FromQuery] double start, [FromQuery] double end, CancellationToken cancellationToken)
        {
            if (_library.GetItemById(episodeId) is not Episode episode)
            {
                return NotFound("Épisode introuvable.");
            }

            try
            {
                return Ok(await _cuts.PlanAsync(episode, start, end, cancellationToken));
            }
            catch (CutException ex)
            {
                return BadRequest(ex.Message);
            }
        }

        /// <summary>Queues a cut (Mode "fast" or "precise"); it starts at once when nothing else is being cut</summary>
        [HttpPost]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<CutOverview>> Start([FromBody] CutRequest request, CancellationToken cancellationToken)
        {
            if (request == null || _library.GetItemById(request.EpisodeId) is not Episode episode)
            {
                return NotFound("Épisode introuvable.");
            }

            try
            {
                await _cuts.EnqueueAsync(episode, request.Start, request.End, request.Mode, cancellationToken);
                return Ok(Overview());
            }
            catch (CutException ex)
            {
                return BadRequest(ex.Message);
            }
        }

        /// <summary>Takes a cut out of the queue</summary>
        [HttpDelete("Queue/{id:guid}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public ActionResult Unqueue(Guid id) => _cuts.Unqueue(id.ToString("N")) ? Ok() : NotFound();

        [HttpPost("Cancel")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public ActionResult Cancel() => _cuts.Cancel() ? Ok() : NotFound();

        /// <summary>Forgets the message of an episode's failed cut</summary>
        [HttpPost("Failures/{episodeId:guid}/Dismiss")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public ActionResult Dismiss(Guid episodeId) => _cuts.Dismiss(episodeId.ToString("N")) ? Ok() : NotFound();

        /// <summary>Originals and work files found beside the videos that no waiting cut accounts for (nothing is changed)</summary>
        [HttpGet("Files")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<ActionResult<List<CutLeftover>>> Files(CancellationToken cancellationToken) =>
            Ok(await _cuts.LeftoversAsync(true, cancellationToken));

        /// <summary>Puts a found original back in place of the video (or subtitle) at its name</summary>
        [HttpPost("Files/{id}/Restore")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public Task<ActionResult> RestoreFile(string id, CancellationToken cancellationToken) =>
            Act(() => _cuts.ResolveLeftoverAsync(id, true, cancellationToken));

        /// <summary>Deletes a found file for good</summary>
        [HttpPost("Files/{id}/Delete")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public Task<ActionResult> DeleteFile(string id, CancellationToken cancellationToken) =>
            Act(() => _cuts.ResolveLeftoverAsync(id, false, cancellationToken));

        /// <summary>Puts the original back</summary>
        [HttpPost("{id:guid}/Restore")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public Task<ActionResult> Restore(Guid id, CancellationToken cancellationToken) =>
            Act(() => _cuts.RestoreAsync(id.ToString("N"), cancellationToken));

        /// <summary>Deletes the original for good</summary>
        [HttpPost("{id:guid}/Validate")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public Task<ActionResult> Validate(Guid id, CancellationToken cancellationToken) =>
            Act(() => _cuts.ValidateAsync(id.ToString("N"), cancellationToken));

        private async Task<ActionResult> Act(Func<Task> action)
        {
            try
            {
                await action();
                return Ok();
            }
            catch (CutException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException)
            {
                return BadRequest("Les fichiers n'ont pas pu être modifiés : " + ex.Message);
            }
        }

        private CutInfo Describe(CutRecord record)
        {
            var episode = Guid.TryParse(record.EpisodeId, out var id) ? _library.GetItemById(id) as Episode : null;
            return new CutInfo
            {
                Id = record.Id,
                EpisodeId = record.EpisodeId,
                SeriesName = episode?.SeriesName,
                Name = episode?.Name,
                Season = episode?.ParentIndexNumber,
                Number = episode?.IndexNumber,
                File = System.IO.Path.GetFileName(record.Path),
                Mode = record.Mode,
                Start = record.Start,
                End = record.End,
                CutUtc = record.CutUtc,
                OriginalSize = record.OriginalSize,
                Size = record.Size,
                Changed = !System.IO.File.Exists(record.Path) || new System.IO.FileInfo(record.Path).Length != record.Size,
                OriginalMissing = !System.IO.File.Exists(record.Path + CutService.BackupSuffix)
            };
        }
    }

    public class CutOverview
    {
        public CutJob Job { get; set; }

        /// <summary>Cuts waiting for their turn, in order</summary>
        public List<CutWaiting> Queue { get; set; }

        public List<CutInfo> Pending { get; set; }

        /// <summary>Episodes whose last cut failed, with the reason</summary>
        public List<CutJob> Failed { get; set; }
    }

    public class CutInfo
    {
        public string Id { get; set; }

        public string EpisodeId { get; set; }

        public string SeriesName { get; set; }

        public string Name { get; set; }

        public int? Season { get; set; }

        public int? Number { get; set; }

        public string File { get; set; }

        public string Mode { get; set; }

        /// <summary>The removed passage, in the original's seconds</summary>
        public double Start { get; set; }

        public double End { get; set; }

        public DateTime CutUtc { get; set; }

        public long OriginalSize { get; set; }

        public long Size { get; set; }

        /// <summary>The video is no longer the file the plugin wrote (replaced or removed)</summary>
        public bool Changed { get; set; }

        /// <summary>The kept original is no longer beside the video: the cut cannot be undone</summary>
        public bool OriginalMissing { get; set; }
    }

    public class CutWaiting
    {
        public string Id { get; set; }

        public string EpisodeId { get; set; }

        public string Label { get; set; }

        public string Mode { get; set; }

        public double Start { get; set; }

        public double End { get; set; }

        /// <summary>1 = next</summary>
        public int Position { get; set; }
    }

    public class CutRequest
    {
        public Guid EpisodeId { get; set; }

        public double Start { get; set; }

        public double End { get; set; }

        public string Mode { get; set; }
    }
}
