using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.CustomMetadata.Configuration;
using Jellyfin.Plugin.CustomMetadata.Services;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Api
{
    /// <summary>
    /// The preview video of a real episode (its source's preview.url), streamed through the server for the Projection theme's
    /// hover preview: the source's headers (API key, custom headers) stay on the server, an http source plays on an https
    /// Jellyfin, a local source's uploaded video (a loopback address) is reachable, and Range requests are forwarded so the
    /// browser can seek. A video kept by another host than the source's gets neither its key nor its private headers.
    /// Any signed-in user (the browser passes ApiKey in the URL, a video tag sends no header).
    /// </summary>
    [ApiController]
    [Route("CustomMetadata/Preview")]
    [Authorize]
    public class PreviewController : ControllerBase
    {
        /// <summary>Client that does not follow redirects by itself (PluginServiceRegistrator): it would carry the key along to the next host</summary>
        public const string NoRedirectClient = "CustomMetadata.NoRedirect";

        private const int MaxRedirects = 5;

        private readonly EpisodePreviewService _previews;
        private readonly PreviewClipService _clips;
        private readonly ILibraryManager _library;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILogger<PreviewController> _logger;

        public PreviewController(EpisodePreviewService previews, PreviewClipService clips, ILibraryManager library, IHttpClientFactory httpClientFactory, ILogger<PreviewController> logger)
        {
            _previews = previews;
            _clips = clips;
            _library = library;
            _httpClientFactory = httpClientFactory;
            _logger = logger;
        }

        /// <summary>Which previews the episode has: its source's (Source) and the clip built by the plugin (Clip)</summary>
        [HttpGet("{itemId}/Info")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<ActionResult<PreviewInfo>> Info(Guid itemId, CancellationToken cancellationToken)
        {
            var episode = _library.GetItemById(itemId) as Episode;
            var (url, source) = await _previews.GetAsync(episode, cancellationToken);
            Response.Headers["Cache-Control"] = "private, max-age=600";
            var hasSource = !string.IsNullOrEmpty(url) && (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
            return new PreviewInfo
            {
                Source = hasSource,
                // which source gives it, so the user sees where the video comes from (its name in the plugin's settings)
                SourceName = hasSource ? (string.IsNullOrWhiteSpace(source?.Name) ? source?.Prefix : source.Name) : null,
                SourceIsLocal = hasSource && source?.IsLocal == true,
                Clip = _clips.GetClip(episode) != null
            };
        }

        /// <summary>The episode's preview clip built by the "Générer les aperçus des épisodes" task, or 404</summary>
        [HttpGet("{itemId}/Clip")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public IActionResult Clip(Guid itemId)
        {
            var clip = _clips.GetClip(_library.GetItemById(itemId) as Episode);
            if (clip == null)
            {
                return NotFound();
            }

            Response.Headers["Cache-Control"] = "private, max-age=86400";
            return PhysicalFile(clip, "video/mp4", enableRangeProcessing: true);
        }

        /// <summary>The episode's preview video, or 404 when its source has none</summary>
        [HttpGet("{itemId}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status206PartialContent)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task Stream(Guid itemId, CancellationToken cancellationToken)
        {
            var episode = _library.GetItemById(itemId) as Episode;
            var (url, source) = await _previews.GetAsync(episode, cancellationToken);
            if (string.IsNullOrEmpty(url) || !(url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            {
                Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            using var upstream = await OpenAsync(url, source, cancellationToken);
            if (upstream == null)
            {
                Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            if (!upstream.IsSuccessStatusCode)
            {
                _logger.LogWarning("🎞️ [PREVIEW] {Url} answered {Status}", url, (int)upstream.StatusCode);
                Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            Response.StatusCode = (int)upstream.StatusCode;
            var content = upstream.Content.Headers;
            Response.ContentType = content.ContentType?.ToString() is { Length: > 0 } type && !type.StartsWith("application/octet", StringComparison.OrdinalIgnoreCase) ? type : "video/mp4";
            if (content.ContentLength is long length) { Response.ContentLength = length; }
            if (content.ContentRange != null) { Response.Headers["Content-Range"] = content.ContentRange.ToString(); }
            Response.Headers["Accept-Ranges"] = upstream.Headers.AcceptRanges.Any() ? string.Join(", ", upstream.Headers.AcceptRanges) : "bytes";
            Response.Headers["Cache-Control"] = "private, max-age=3600";
            await using var body = await upstream.Content.ReadAsStreamAsync(cancellationToken);
            try
            {
                await body.CopyToAsync(Response.Body, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // the pointer left the card: the browser dropped the request
            }
        }

        /// <summary>The video's answer, redirects followed one by one so that each host only gets the headers meant for it. Null: no answer</summary>
        private async Task<HttpResponseMessage> OpenAsync(string url, SourceConfiguration source, CancellationToken cancellationToken)
        {
            var key = !string.IsNullOrEmpty(source?.ApiKey) ? source.ApiKey : Plugin.Instance?.Configuration.ApiKey ?? string.Empty;
            for (var hop = 0; hop <= MaxRedirects; hop++)
            {
                // away from the source's host nothing private is sent: the usual client, which follows the rest by itself
                var own = SourceHeaders.IsOwnAddress(source, url);
                var client = own ? _httpClientFactory.CreateClient(NoRedirectClient) : _httpClientFactory.CreateClient();
                SourceHeaders.ApplyFor(url, client, source, key, _logger, LogLevel.Debug, "🎞️ [PREVIEW]");
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (Request.Headers.TryGetValue("Range", out var range) && RangeHeaderValue.TryParse(range.ToString(), out var parsed))
                {
                    request.Headers.Range = parsed;
                }

                HttpResponseMessage response;
                try
                {
                    response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                }
                catch (Exception ex) when (ex is HttpRequestException || ex is UriFormatException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
                {
                    _logger.LogWarning("🎞️ [PREVIEW] {Url} did not answer: {Message}", url, ex.Message);
                    return null;
                }

                if (!own || (int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location == null)
                {
                    return response;
                }

                var next = new Uri(new Uri(url), response.Headers.Location);
                response.Dispose();
                if (next.Scheme != Uri.UriSchemeHttp && next.Scheme != Uri.UriSchemeHttps)
                {
                    return null;
                }

                url = next.AbsoluteUri;
            }

            _logger.LogWarning("🎞️ [PREVIEW] {Url}: too many redirects", url);
            return null;
        }
    }

    public class PreviewInfo
    {
        public bool Source { get; set; }

        public string SourceName { get; set; }

        public bool SourceIsLocal { get; set; }

        public bool Clip { get; set; }
    }
}
