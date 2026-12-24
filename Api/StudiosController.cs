using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.CustomMetadata.Configuration;
using Jellyfin.Plugin.CustomMetadata.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Api
{
    /// <summary>
    /// Directory of studios (page « Studios »): the gallery, the values that wait to be linked, the sheets, the pictures, and their
    /// application to the library. Administrators only, except the pictures (an &lt;img&gt; sends no token).
    /// </summary>
    [ApiController]
    [Route("CustomMetadata/Studios")]
    [Authorize(Policy = "RequiresElevation")]
    public class StudiosController : ControllerBase
    {
        private readonly StudioStore _store;
        private readonly StudioService _studios;
        private readonly CustomApiClient _api;
        private readonly LocalSourceStore _images;
        private readonly ILogger<StudiosController> _logger;

        public StudiosController(StudioStore store, StudioService studios, CustomApiClient api, LocalSourceStore images, ILogger<StudiosController> logger)
        {
            _store = store;
            _studios = studios;
            _api = api;
            _images = images;
            _logger = logger;
        }

        /// <summary>An unreadable directory shown as empty would be typed again, and saved over</summary>
        private ObjectResult Unreadable() => !_store.IsUnreadable ? null : StatusCode(StatusCodes.Status409Conflict,
            "Le fichier studios.json est illisible, rien n'est enregistré par-dessus. Restaurez une sauvegarde (« Sources et réglages », « Réglages »),"
            + " ou remplacez-le par sa copie studios.json.bak dans le dossier du plugin.");

        private static List<SourceConfiguration> Sources() => (Plugin.Instance?.Configuration?.Sources ?? new List<SourceConfiguration>())
            .Where(s => !s.IsPeople && !string.IsNullOrWhiteSpace(s.Prefix)).ToList();

        [HttpGet]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        public ActionResult<StudioPage> Get()
        {
            if (Unreadable() is { } unreadable)
            {
                return unreadable;
            }

            var (studios, waiting) = _studios.Catalog();
            return Ok(new StudioPage
            {
                Studios = studios,
                Waiting = waiting,
                Status = _studios.Status(),
                Sources = Sources().GroupBy(s => s.Prefix.Trim(), StringComparer.OrdinalIgnoreCase).Select(g =>
                {
                    var rule = StudioStore.RuleOf(g.Key);
                    return new StudioSource
                    {
                        Prefix = g.Key,
                        Name = g.OrderBy(s => s.IsLocal).First().Name,
                        Mode = rule?.StudioMode ?? string.Empty,
                        StudioId = rule?.StudioMode == StudioStore.ModeIs ? rule.StudioId : null,
                        StudioFallbackId = string.IsNullOrEmpty(rule?.StudioMode) ? rule?.StudioFallbackId : null,
                        HasSheet = g.Any(HasSheet)
                    };
                }).ToList()
            });
        }

        private static bool HasSheet(SourceConfiguration source) => source.Enabled && !source.IsLocal && !source.IsDump && !string.IsNullOrWhiteSpace(source.StudioEndpoint);

        /// <summary>The names, for the choice of a studio in the settings of a source</summary>
        [HttpGet("Names")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<List<StudioName>> Names()
            => Ok(_store.All().Select(s => new StudioName { Id = s.Id, Name = s.Name, Logo = FileOf(s.Logo), Background = s.Background }).ToList());

        /// <summary>Saves one studio (no id: a new one), and applies it to the library when asked. {PreviousName}: the name Jellyfin gave a studio without an entry</summary>
        [HttpPost]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        public ActionResult<StudioSaved> Save([FromBody] StudioSave request)
        {
            if (string.IsNullOrWhiteSpace(request?.Studio?.Name))
            {
                return BadRequest("Donnez un nom au studio");
            }

            if (Unreadable() is { } unreadable)
            {
                return unreadable;
            }

            var studio = request.Studio;
            studio.Aliases ??= new List<string>();
            studio.Links ??= new List<StudioLink>();
            var id = studio.Id;
            var refusal = _store.Change(file =>
            {
                var known = string.IsNullOrEmpty(id) ? null : file.Studios.FirstOrDefault(s => s.Id == id);
                if (known == null && !string.IsNullOrEmpty(id))
                {
                    return "Ce studio a été supprimé entre-temps";
                }

                // The elements of the library, and maybe the source, still know the former name
                var former = known?.Name ?? request.PreviousName;
                if (!string.IsNullOrWhiteSpace(former)) { studio.Aliases.Add(former); }
                if (known != null) { file.Studios.Remove(known); }
                file.Studios.Add(studio);
                return null;
            });
            if (refusal != null)
            {
                return BadRequest(refusal);
            }

            return Ok(new StudioSaved { Studio = _store.Find(studio.Id), Status = request.Apply ? _studios.Start(new[] { studio.Id }) : _studios.Status() });
        }

        /// <summary>Links a value received from a source to a studio: an existing one, or a new one of that name. Its elements are rewritten at once</summary>
        [HttpPost("Link")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        public ActionResult<StudioSaved> Link([FromBody] StudioLinkRequest request)
        {
            if (string.IsNullOrWhiteSpace(request?.Value) || (string.IsNullOrWhiteSpace(request.StudioId) && string.IsNullOrWhiteSpace(request.StudioName)))
            {
                return BadRequest("Valeur ou studio manquant");
            }

            if (Unreadable() is { } unreadable)
            {
                return unreadable;
            }

            string id = null;
            var refusal = _store.Change(file =>
            {
                var studio = string.IsNullOrWhiteSpace(request.StudioId)
                    ? file.Studios.FirstOrDefault(s => TaxonomyStore.Key(s.Name) == TaxonomyStore.Key(request.StudioName))
                    : file.Studios.FirstOrDefault(s => s.Id == request.StudioId);
                if (studio == null && !string.IsNullOrWhiteSpace(request.StudioId))
                {
                    return "Ce studio a été supprimé entre-temps";
                }

                if (studio == null)
                {
                    studio = new Studio { Name = request.StudioName.Trim() };
                    file.Studios.Add(studio);
                }

                // A code only means something in its source; a name is the same studio wherever it comes from
                if (request.IsCode) { studio.Links.Add(new StudioLink { Prefix = request.Prefix, Value = request.Value }); }
                else { studio.Aliases.Add(request.Value); }
                StudioStore.EnsureIds(file);
                id = studio.Id;
                return null;
            });
            return refusal != null ? BadRequest(refusal) : Ok(new StudioSaved { Studio = _store.Find(id), Status = _studios.Start(new[] { id }) });
        }

        /// <summary>Puts {OtherId} into {Id}: its names and codes, and what {Id} has empty. The sources that point to it follow</summary>
        [HttpPost("Merge")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public ActionResult<StudioSaved> Merge([FromBody] StudioMergeRequest request)
        {
            var refusal = request == null || request.Id == request.OtherId ? "Studios manquants" : _store.Change(file =>
            {
                var kept = file.Studios.FirstOrDefault(s => s.Id == request.Id);
                var other = file.Studios.FirstOrDefault(s => s.Id == request.OtherId);
                if (kept == null || other == null)
                {
                    return "L'un des deux studios a été supprimé entre-temps";
                }

                kept.Aliases.Add(other.Name);
                kept.Aliases.AddRange(other.Aliases);
                kept.Links.AddRange(other.Links);
                kept.Overview ??= other.Overview;
                kept.Website ??= other.Website;
                kept.Country ??= other.Country;
                kept.Backdrop ??= other.Backdrop;
                if (kept.Year == 0) { kept.Year = other.Year; }
                if (kept.Logo == null)
                {
                    kept.Logo = other.Logo;
                    kept.Background = other.Background;
                }

                file.Studios.Remove(other);
                return null;
            });
            if (refusal != null)
            {
                return BadRequest(refusal);
            }

            var moved = Sources().Where(s => s.StudioId == request.OtherId || s.StudioFallbackId == request.OtherId).ToList();
            foreach (var source in moved)
            {
                if (source.StudioId == request.OtherId) { source.StudioId = request.Id; }
                if (source.StudioFallbackId == request.OtherId) { source.StudioFallbackId = request.Id; }
            }

            if (moved.Count > 0) { Plugin.Instance.SaveConfiguration(); }
            return Ok(new StudioSaved { Studio = _store.Find(request.Id), Status = _studios.Start(new[] { request.Id }) });
        }

        /// <summary>Removes the sheet. The elements keep the name; refused while a source points to it</summary>
        [HttpDelete("{id}")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public ActionResult Delete(string id)
        {
            var user = Sources().FirstOrDefault(s => (s.StudioMode == StudioStore.ModeIs && s.StudioId == id) || (string.IsNullOrEmpty(s.StudioMode) && s.StudioFallbackId == id));
            var refusal = user != null
                ? $"La source « {user.Name} » donne ce studio à ses éléments. Changez d'abord son réglage « Studio »."
                : _store.Change(file => file.Studios.RemoveAll(s => s.Id == id) == 0 ? "Ce studio a déjà été supprimé" : null);
            return refusal != null ? BadRequest(refusal) : NoContent();
        }

        /// <summary>The sheet of a studio, read again from its source. The page fills the form with it; nothing is saved here</summary>
        [HttpPost("Fetch")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<ActionResult<StudioFetched>> Fetch([FromBody] StudioLink link, CancellationToken cancellationToken)
        {
            var source = Sources().FirstOrDefault(s => HasSheet(s) && string.Equals(s.Prefix.Trim(), link?.Prefix?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (source == null || string.IsNullOrWhiteSpace(link.Value))
            {
                return BadRequest("Aucune source reliée ne donne la fiche de ses studios. L'adresse de cette fiche se règle dans la source, partie « Studio ».");
            }

            var (data, error) = await _api.GetStudioAsync(link.Value.Trim(), source, cancellationToken);
            if (data == null)
            {
                return BadRequest(error);
            }

            var (url, svg, imageError) = await _api.SaveStudioImageAsync(data.Logo, source, cancellationToken);
            return Ok(new StudioFetched { Data = data, Url = url, Svg = svg, Error = svg != null ? null : string.IsNullOrWhiteSpace(data.Logo) ? "La fiche de cette source n'a pas de logo" : imageError });
        }

        /// <summary>Downloads a picture from a pasted address. No source is concerned: none of their keys is sent</summary>
        [HttpPost("Image/Fetch")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<ActionResult<StudioFetched>> FetchImage([FromBody] StudioImageRequest request, CancellationToken cancellationToken)
        {
            if (!Uri.TryCreate(request?.Url?.Trim(), UriKind.Absolute, out var address) || (address.Scheme != Uri.UriSchemeHttp && address.Scheme != Uri.UriSchemeHttps))
            {
                return BadRequest("Adresse d'image invalide : elle commence par https://");
            }

            var (url, svg, error) = await _api.SaveStudioImageAsync(address.AbsoluteUri, null, cancellationToken);
            return url == null && svg == null ? BadRequest(error) : Ok(new StudioFetched { Url = url, Svg = svg });
        }

        /// <summary>Uploads a logo or a background (body = image bytes); it belongs to nobody until the studio is saved</summary>
        [HttpPost("Image")]
        [RequestSizeLimit(LocalSourceStore.MaxImageBytes + 1024)]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<ActionResult<StudioFetched>> Upload(CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream();
            await Request.Body.CopyToAsync(buffer, cancellationToken);
            var url = _images.SaveImage(StudioStore.ImagesDataId, "s", buffer.ToArray(), out var error);
            return url == null ? BadRequest(error) : Ok(new StudioFetched { Url = url });
        }

        /// <summary>A picture of the directory. ANONYMOUS: only these pictures are served, under a random name</summary>
        [HttpGet("Image/{file}")]
        [AllowAnonymous]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public IActionResult Image(string file)
        {
            if (!_images.TryReadImage(StudioStore.ImagesDataId, file, out var data, out var mime))
            {
                return NotFound();
            }

            Response.Headers["Cache-Control"] = "private, max-age=86400";
            return File(data, mime);
        }

        /// <summary>The 16:9 picture Jellyfin will show for this logo, small. ANONYMOUS, as above. {background}: "rrggbb", none = automatic</summary>
        [HttpGet("Image/{file}/Tile")]
        [AllowAnonymous]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public IActionResult Tile(string file, [FromQuery] string background)
        {
            var tile = _images.TryReadImage(StudioStore.ImagesDataId, file, out var data, out _)
                ? StudioTile.Make(data, string.IsNullOrWhiteSpace(background) ? null : "#" + background, _logger, file, StudioTile.Width / 2)
                : null;
            if (tile == null)
            {
                return NotFound();
            }

            Response.Headers["Cache-Control"] = "private, max-age=86400";
            return File(tile, "image/png");
        }

        /// <summary>Gives the elements of a source the studio its settings say</summary>
        [HttpPost("Apply")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public ActionResult<StudioApplyStatus> Apply([FromQuery] string prefix)
            => string.IsNullOrWhiteSpace(prefix) ? BadRequest("Source manquante") : Ok(_studios.Start(null, new[] { prefix }));

        [HttpGet("Status")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<StudioApplyStatus> Status() => Ok(_studios.Status());

        private static string FileOf(string url) => url == null ? null : url.Substring(url.LastIndexOf('/') + 1);
    }

    public class StudioPage
    {
        public List<StudioCard> Studios { get; set; }
        public List<StudioWaiting> Waiting { get; set; }
        public List<StudioSource> Sources { get; set; }
        public StudioApplyStatus Status { get; set; }
    }

    /// <summary>A source (a prefix, whatever its connectors) and its « Studio » setting</summary>
    public class StudioSource
    {
        public string Prefix { get; set; }
        public string Name { get; set; }
        public string Mode { get; set; }
        public string StudioId { get; set; }
        public string StudioFallbackId { get; set; }

        /// <summary>It gives the sheet of a studio (name, logo…) from its code</summary>
        public bool HasSheet { get; set; }
    }

    public class StudioName
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Logo { get; set; }
        public string Background { get; set; }
    }

    public class StudioSave
    {
        public Studio Studio { get; set; }
        public string PreviousName { get; set; }
        public bool Apply { get; set; }
    }

    public class StudioSaved
    {
        public Studio Studio { get; set; }
        public StudioApplyStatus Status { get; set; }
    }

    public class StudioLinkRequest
    {
        public string Prefix { get; set; }
        public string Value { get; set; }
        public bool IsCode { get; set; }
        public string StudioId { get; set; }
        public string StudioName { get; set; }
    }

    public class StudioMergeRequest
    {
        public string Id { get; set; }
        public string OtherId { get; set; }
    }

    public class StudioImageRequest
    {
        public string Url { get; set; }
    }

    public class StudioFetched
    {
        public StudioData Data { get; set; }

        /// <summary>Address of the picture kept by the plugin</summary>
        public string Url { get; set; }

        /// <summary>Text of an SVG picture, for the page to turn into a PNG and upload</summary>
        public string Svg { get; set; }
        public string Error { get; set; }
    }
}
