using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.CustomMetadata.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.CustomMetadata.Api
{
    /// <summary>
    /// Content of local sources (series → seasons → episodes typed in the plugin), edited from the
    /// configuration page. Administrators only. {dataId} = SourceConfiguration.LocalDataId.
    /// The content is sent as a whole: the editor works on the entire tree and saves it in one go.
    /// </summary>
    [ApiController]
    [Route("CustomMetadata/Local")]
    [Authorize(Policy = "RequiresElevation")]
    public class LocalSourceController : ControllerBase
    {
        private readonly LocalSourceStore _store;
        private readonly SourceResolver _resolver;
        private readonly CustomApiClient _api;

        private readonly ILibraryManager _library;
        private readonly CastApplyService _cast;

        public LocalSourceController(LocalSourceStore store, SourceResolver resolver, CustomApiClient api, ILibraryManager library, CastApplyService cast)
        {
            _library = library;
            _cast = cast;
            _store = store;
            _resolver = resolver;
            _api = api;
        }

        /// <summary>
        /// The photos and videos of the library folder(s) carrying this album tag ("loc-k3f9qa"), for the editor to describe
        /// them by file name. Found = false when no album of the library carries the tag yet (folder not renamed, or not scanned).
        /// </summary>
        [HttpGet("LibraryPhotos")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<LibraryPhotosResult> LibraryPhotos([FromQuery] string tag)
        {
            tag = (tag ?? string.Empty).Trim().Trim('{', '}');
            var albums = tag.Length == 0
                ? new List<BaseItem>()
                : _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.PhotoAlbum, BaseItemKind.Folder }, Recursive = true })
                    .Where(i => SourceRefreshService.IsAlbum(i) && SourceRefreshService.TagsOf(i).Any(t => string.Equals(t, tag, System.StringComparison.OrdinalIgnoreCase)))
                    .ToList();
            var photos = albums
                .SelectMany(a => _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Photo, BaseItemKind.Video }, ParentId = a.Id }))
                .Where(p => !string.IsNullOrEmpty(p.Path) && SourceRefreshService.IsAlbumMedia(p))
                .Select(p => new LibraryPhoto { File = Path.GetFileName(p.Path), ItemId = p.Id.ToString("N"), IsVideo = p is not Photo })
                .GroupBy(p => p.File, System.StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(p => p.File, System.StringComparer.OrdinalIgnoreCase)
                .ToList();
            return Ok(new LibraryPhotosResult { Found = albums.Count > 0, Photos = photos });
        }

        /// <summary>
        /// Episode list of an API season ("dm-123"), shaped like local episodes whose id is the API episode's tag
        /// ("dm-a1v1"): the editor merges it into a local season that overrides that season. Saves nothing.
        /// </summary>
        [HttpPost("ImportEpisodes")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<ActionResult<List<LocalEpisode>>> ImportEpisodes([FromBody] ImportEpisodesRequest request, CancellationToken cancellationToken)
        {
            var tag = (request?.Tag ?? string.Empty).Trim().Trim('{', '}');
            var prefix = _resolver.ExtractPrefixFromId(tag);
            var source = string.IsNullOrEmpty(prefix) ? null : _resolver.GetSourceByPrefix(prefix);
            if (source == null || source.IsLocal)
            {
                return BadRequest($"Aucune source API active n'a le préfixe « {prefix} ».");
            }

            if (string.IsNullOrWhiteSpace(source.EpisodeListEndpoint))
            {
                return BadRequest($"La source « {source.Name} » n'a pas d'endpoint de liste des épisodes (onglet Endpoints).");
            }

            int? pagesRead = null;
            var items = await _api.GetEpisodeListAsync(_resolver.ExtractIdWithoutPrefix(tag), source, cancellationToken, pages => pagesRead = pages);
            if (pagesRead != null)
            {
                return BadRequest(MissingEpisodeService.ListCutShort(pagesRead.Value));
            }

            if (items == null)
            {
                return BadRequest("La liste d'épisodes n'a pas pu être récupérée. Testez la source (type « Liste des épisodes ») ou consultez le journal du serveur.");
            }

            var key = source.Prefix.Trim();
            return Ok(items.Select(i => new LocalEpisode
            {
                ApiBase = new LocalEpisodeBase
                {
                    Title = i.Title,
                    Overview = i.Overview,
                    PremiereDate = i.PremiereDate?.ToString("yyyy-MM-dd"),
                    IndexNumber = i.IndexNumber,
                    Duration = i.RunTimeTicks.HasValue ? FormatDuration(System.TimeSpan.FromTicks(i.RunTimeTicks.Value)) : null,
                    Thumb = i.ThumbUrl,
                    PreviewUrl = i.PreviewUrl
                },
                Id = $"{key}-{i.Id}",
                Title = i.Title,
                Overview = i.Overview,
                PremiereDate = i.PremiereDate?.ToString("yyyy-MM-dd"),
                IndexNumber = i.IndexNumber,
                Duration = i.RunTimeTicks.HasValue ? FormatDuration(System.TimeSpan.FromTicks(i.RunTimeTicks.Value)) : null,
                Thumb = i.ThumbUrl,
                PreviewUrl = i.PreviewUrl
            }).ToList());
        }

        private static string FormatDuration(System.TimeSpan d)
            => d.TotalHours >= 1 ? $"{(int)d.TotalHours}:{d.Minutes:00}:{d.Seconds:00}" : $"{d.Minutes}:{d.Seconds:00}";

        [HttpGet("{dataId}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public ActionResult<LocalContent> Get(string dataId)
        {
            if (!LocalSourceStore.IsValidDataId(dataId))
            {
                return BadRequest("Identifiant de données invalide");
            }

            return Ok(_store.Load(dataId));
        }

        /// <summary>Saves the whole tree. Returns the normalised content (ids generated for new elements)</summary>
        [HttpPut("{dataId}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public ActionResult<LocalContent> Put(string dataId, [FromBody] LocalContent content)
        {
            if (!LocalSourceStore.IsValidDataId(dataId))
            {
                return BadRequest("Identifiant de données invalide");
            }

            if (content == null)
            {
                return BadRequest("Contenu manquant");
            }

            var named = _cast.Named();
            var saved = _store.Save(dataId, content);
            _cast.Left(named);
            return Ok(saved);
        }

        /// <summary>
        /// Uploads an image (body = file bytes). Returns its "local://img/…" address to put in an image
        /// field of the {node} element; Jellyfin reads it directly from the data folder, without network.
        /// </summary>
        [HttpPost("{dataId}/Image")]
        [RequestSizeLimit(LocalSourceStore.MaxImageBytes + 1024)]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<ActionResult<LocalImageResult>> UploadImage(string dataId, [FromQuery] string node, CancellationToken cancellationToken)
        {
            if (!LocalSourceStore.IsValidDataId(dataId))
            {
                return BadRequest("Identifiant de données invalide");
            }

            using var buffer = new MemoryStream();
            await Request.Body.CopyToAsync(buffer, cancellationToken);
            var url = _store.SaveImage(dataId, node, buffer.ToArray(), out var error);
            return url == null ? BadRequest(error) : Ok(new LocalImageResult { Url = url });
        }

        /// <summary>
        /// Uploads a preview video for an episode (body = file bytes, streamed to disk). Returns its "local://video/…" address
        /// for the episode's PreviewUrl: for a missing episode it becomes the trailer, played through the server.
        /// </summary>
        [HttpPost("{dataId}/Video")]
        [RequestSizeLimit(LocalSourceStore.MaxVideoBytes + 1024)]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<ActionResult<LocalImageResult>> UploadVideo(string dataId, [FromQuery] string node, CancellationToken cancellationToken)
        {
            if (!LocalSourceStore.IsValidDataId(dataId))
            {
                return BadRequest("Identifiant de données invalide");
            }

            var (url, error) = await _store.SaveVideoAsync(dataId, node, Request.Body, cancellationToken);
            return url == null ? BadRequest(error) : Ok(new LocalImageResult { Url = url });
        }

        /// <summary>
        /// An uploaded preview video, for the editor's player AND for Jellyfin, which reads it as a trailer (ffprobe, playback).
        /// Anonymous because neither sends a token; only the plugin's videos, under random names. Ranges are supported (seeking).
        /// </summary>
        [HttpGet("{dataId}/Video/{file}")]
        [AllowAnonymous]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public IActionResult GetVideo(string dataId, string file)
        {
            if (!_store.TryGetVideo(dataId, file, out var path, out var mime))
            {
                return NotFound();
            }

            Response.Headers["Cache-Control"] = "private, max-age=3600";
            return PhysicalFile(path, mime, enableRangeProcessing: true);
        }

        /// <summary>Reads an uploaded image (preview in the editor)</summary>
        [HttpGet("{dataId}/Image/{file}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public IActionResult GetImage(string dataId, string file)
        {
            if (!_store.TryReadImage(dataId, file, out var data, out var mime))
            {
                return NotFound();
            }

            Response.Headers["Cache-Control"] = "private, max-age=3600";
            return File(data, mime);
        }

        /// <summary>
        /// The same image for Jellyfin's image picker: the browser shows it as a preview and the server downloads it through
        /// the provider. Anonymous because an img tag sends no token; only files of the plugin's image folders, under random names.
        /// </summary>
        [HttpGet("{dataId}/Public/{file}")]
        [AllowAnonymous]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public IActionResult GetPublicImage(string dataId, string file)
        {
            if (!_store.TryReadImage(dataId, file, out var data, out var mime))
            {
                return NotFound();
            }

            // Jellyfin downloads this address (image picker): a rotation only in the EXIF tag is turned into the pixels,
            // or every resized copy would show the image unrotated (ExifOrientation; JPEG in, JPEG out)
            data = ExifOrientation.Normalize(data, null, file);

            Response.Headers["Cache-Control"] = "private, max-age=3600";
            return File(data, mime);
        }

        [HttpDelete("{dataId}")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        public IActionResult Delete(string dataId)
        {
            _store.Delete(dataId);
            return NoContent();
        }
    }

    public class LocalImageResult
    {
        public string Url { get; set; }
    }

    public class ImportEpisodesRequest
    {
        /// <summary>Tag of the API season: "dm-123" or "{dm-123}"</summary>
        public string Tag { get; set; }
    }

    public class LibraryPhotosResult
    {
        public bool Found { get; set; }
        public List<LibraryPhoto> Photos { get; set; }
    }

    public class LibraryPhoto
    {
        public string File { get; set; }
        public string ItemId { get; set; }
        public bool IsVideo { get; set; }
    }
}
