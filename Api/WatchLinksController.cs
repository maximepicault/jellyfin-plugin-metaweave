using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.CustomMetadata.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.CustomMetadata.Api
{
    public class WatchLinkRequest
    {
        public Guid UserId { get; set; }

        public Guid LostId { get; set; }

        /// <summary>Only to link</summary>
        public Guid ItemId { get; set; }
    }

    /// <summary>Page « Relier les anciens « vu » » (<c>watch-links.html</c>), see <see cref="WatchLinksService"/>. Administrators only.</summary>
    [ApiController]
    [Route("CustomMetadata/WatchLinks")]
    [Authorize(Policy = "RequiresElevation")]
    public class WatchLinksController : ControllerBase
    {
        private readonly WatchLinksService _links;

        public WatchLinksController(WatchLinksService links)
        {
            _links = links;
        }

        /// <summary>The users with former videos, and how many are still to be linked</summary>
        [HttpGet("Users")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<List<LinkUser>> Users() => Ok(_links.Users());

        /// <summary>A user's videos still to be linked</summary>
        [HttpGet]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult GetList([FromQuery] Guid userId)
        {
            var all = _links.List(userId);
            return Ok(new
            {
                Total = all.Count,
                Items = all.Where(v => !v.Decided).Select(v => new { Id = v.Ids[0], v.Series, v.Name, v.State.At, v.State.Played })
            });
        }

        [HttpGet("Candidates")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public ActionResult Candidates([FromQuery] Guid userId, [FromQuery] Guid lostId, [FromQuery] string search = null)
            => _links.Candidates(userId, lostId, search) is { } found ? Ok(new { found.Items, found.More }) : NotFound("Cette vidéo n'est plus dans la liste. Rechargez la page.");

        [HttpPost("Link")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        public ActionResult Link([FromBody] WatchLinkRequest request) => Answer(_links.Link(request.UserId, request.LostId, request.ItemId));

        [HttpPost("Dismiss")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public ActionResult Dismiss([FromBody] WatchLinkRequest request) => Answer(_links.Dismiss(request.UserId, request.LostId));

        [HttpPost("Undo")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public ActionResult Undo([FromBody] WatchLinkRequest request) => Answer(_links.Undo(request.UserId, request.LostId));

        private ActionResult Answer(LinkResult result) => result switch
        {
            LinkResult.Done => NoContent(),
            LinkResult.AlreadyWatched => Conflict("Cette vidéo a déjà été vue ou commencée par cet utilisateur."),
            _ => NotFound("Cette vidéo n'est plus dans la liste. Rechargez la page.")
        };
    }
}
