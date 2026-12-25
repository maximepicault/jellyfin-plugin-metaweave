using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.CustomMetadata.Configuration;
using Jellyfin.Plugin.CustomMetadata.Services;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Api
{
    public class CustomApiClient
    {
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILogger _logger;
        private readonly MetadataCacheService _cacheService;
        private readonly JsonFieldMapper _fieldMapper;
        private readonly ResilientHttp _http;
        private readonly LocalSourceStore _localStore;
        private readonly StudioStore _studios;

        // Studio sheets being read, and those that failed a moment ago (a source that is down must not cost one call per element)
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task> _studioReads = new System.Collections.Concurrent.ConcurrentDictionary<string, Task>(StringComparer.OrdinalIgnoreCase);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _studioFailures = new System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan StudioRetry = TimeSpan.FromMinutes(10);

        public CustomApiClient(
            IHttpClientFactory httpClientFactory, 
            ILogger logger,
            MetadataCacheService cacheService,
            LocalSourceStore localStore = null,
            DumpStore dumpStore = null,
            StudioStore studios = null)
        {
            _httpClientFactory = httpClientFactory;
            _logger = logger;
            _cacheService = cacheService;
            _fieldMapper = new JsonFieldMapper(logger);
            _http = new ResilientHttp(logger, localStore, dumpStore);
            _localStore = localStore;
            _studios = studios;
        }

        /// <summary>
        /// URL missing or a placeholder from the config examples ("votre-api.com", "example.com"):
        /// the source is not configured, the API is not called.
        /// </summary>
        private static bool IsPlaceholderUrl(string url)
        {
            return string.IsNullOrWhiteSpace(url) ||
                   url.Contains("votre-api.com") ||
                   url.Contains("example.com");
        }

        /// <summary>
        /// Endpoint + mapping to use depending on the item type.
        /// "series" → Series*, "season"/"source" → Source*, everything else (video, episode, movie) → Video*.
        /// Label/MappingName are only used for logs.
        /// </summary>
        private static (string Endpoint, FieldMapping Mapping, string Label, string MappingName) ResolveEndpoint(
            string itemType,
            SourceConfiguration source)
        {
            // A dump holds standalone episodes only, served at one fixed address (DumpStore.ServeAsync): the endpoints
            // typed in a saved configuration do not matter
            if (source.IsDump)
            {
                var kind = itemType?.ToLowerInvariant();
                var entryEndpoint = kind is "series" or "season" or "source" ? "/unsupported/{id}" : DumpStore.ItemEndpoint;
                return (entryEndpoint, source.VideoFieldMappings ?? new FieldMapping(), "DUMP ENTRY", "VideoFieldMappings");
            }

            switch (itemType?.ToLowerInvariant())
            {
                case "series":
                    return (source.SeriesEndpoint ?? "/series/{id}", source.SeriesFieldMappings ?? new FieldMapping(), "SERIES", "SeriesFieldMappings");
                // A local source serves its albums in the default shape, whatever its saved mappings say
                case "album":
                    return source.IsLocal
                        ? (LocalSourceStore.AlbumEndpoint, new FieldMapping(), "ALBUM", "AlbumFieldMappings")
                        : (source.AlbumEndpoint ?? "/albums/{id}", source.AlbumFieldMappings ?? new FieldMapping(), "ALBUM", "AlbumFieldMappings");
                case "photo":
                    return (source.PhotoEndpoint ?? "/photos/{id}", source.IsLocal ? new FieldMapping() : source.PhotoFieldMappings ?? new FieldMapping(), "PHOTO", "PhotoFieldMappings");
                case "season":
                case "source":
                    return (source.SourceEndpoint ?? "/sources/{id}", source.SourceFieldMappings ?? new FieldMapping(), "SOURCE/SEASON", "SourceFieldMappings");
                default:
                    var video = source.VideoFieldMappings ?? new FieldMapping();
                    // A local source serves the end of its chapters as "end" (LocalSourceStore.Serve), whatever its saved mapping says
                    // (sources saved before chapters had an end have none)
                    if (source.IsLocal && string.IsNullOrWhiteSpace(video.ChapterEnd))
                    {
                        video = video.Clone();
                        video.ChapterEnd = "end";
                    }

                    return (source.VideoEndpoint ?? "/videos/{id}", video, "VIDEO/EPISODE", "VideoFieldMappings");
            }
        }

        /// <summary>
        /// Gets the API key from a source or the global config
        /// </summary>
        private string GetApiKey(SourceConfiguration source = null)
        {
            if (source != null && !string.IsNullOrEmpty(source.ApiKey))
            {
                return source.ApiKey;
            }
            return Plugin.Instance?.Configuration.ApiKey ?? "";
        }

        private bool IsCacheEnabled()
        {
            return Plugin.Instance?.Configuration.EnableCache ?? true;
        }

        /// <summary>
        /// Builds the identifier used in the cache key: "{prefix}-{itemId}"
        /// The providers pass the ID WITHOUT prefix: without this step, two sources returning
        /// the same ID would share the same cache entry.
        /// MetadataCacheService.GetCacheKey() splits at the first hyphen ("mv1-SOURCE-YT" → MV1 / SOURCE-YT),
        /// which works because a source prefix cannot contain a hyphen.
        /// </summary>
        private static string GetCacheId(SourceConfiguration source, string itemId)
        {
            if (string.IsNullOrWhiteSpace(source?.Prefix))
            {
                return itemId;
            }

            return $"{source.Prefix.Trim().ToLowerInvariant()}-{itemId}";
        }

        /// <summary>
        /// Adds the HTTP headers (API key + the source's custom headers)
        /// Includes default headers to get around anti-bot protections
        /// </summary>
        private void AddHeadersToClient(HttpClient client, SourceConfiguration source = null)
        {
            _logger.LogInformation("📋 [HEADERS] ========== Adding HTTP headers ==========");
            SourceHeaders.Apply(client, source, GetApiKey(source), _logger, LogLevel.Information, "📋 [HEADERS]");
        }

        /// <summary>
        /// Fetches the metadata from the API (with cache)
        /// MULTI-SOURCE VERSION: uses a specific SourceConfiguration
        /// </summary>
        /// <param name="bypassCache">
        /// true for a refresh requested by the user (ItemLookupInfo.IsAutomated = false):
        /// the item's metadata AND image entries are invalidated before the call, otherwise
        /// "Replace metadata / images" would return the cached data (up to CacheTTLHours).
        /// Jellyfin calls the remote image providers after the metadata ones: they therefore find the cache empty.
        /// </param>
        public async Task<CustomMetadataResponse> GetMetadataAsync(
            string itemId, 
            string itemType,
            SourceConfiguration source,
            CancellationToken cancellationToken,
            bool bypassCache = false,
            Action unanswered = null)
        {
            var response = await GetSourceMetadataAsync(itemId, itemType, source, cancellationToken, bypassCache, unanswered);
            return await WithStudiosAsync(response, itemId, source, cancellationToken);
        }

        /// <summary>
        /// The answer with the studios of the directory in place of what the source sent (StudioStore.Resolve). Done after the cache, on
        /// a copy: a studio renamed or linked in the plugin shows at once, and the cached answer stays what the source said.
        /// </summary>
        /// <param name="itemId">Identifier of the element in the source; null when it has none of its own (a photo of an album's list)</param>
        public async Task<CustomMetadataResponse> WithStudiosAsync(CustomMetadataResponse response, string itemId, SourceConfiguration source, CancellationToken cancellationToken)
        {
            if (response == null || _studios == null || string.IsNullOrWhiteSpace(source?.Prefix))
            {
                return response;
            }

            if (!string.IsNullOrWhiteSpace(source.StudioEndpoint) && string.IsNullOrEmpty(StudioStore.RuleOf(source.Prefix)?.StudioMode))
            {
                foreach (var (code, name) in StudioStore.Pair(response.StudioCodes, response.Studios).Where(p => p.Code != null))
                {
                    await LearnStudioAsync(code, name, source, cancellationToken);
                }
            }

            var copy = response.Clone();
            copy.Studios = _studios.Resolve(source.Prefix, itemId, response.StudioCodes, response.Studios);
            return copy;
        }

        /// <summary>Reads the sheet of a studio the first time its code is met, and puts it in the directory</summary>
        private async Task LearnStudioAsync(string code, string name, SourceConfiguration source, CancellationToken cancellationToken)
        {
            // A code already linked was learned, or linked by hand: the sheet is then read again only when it is asked for
            if (_studios.IsLinked(source.Prefix, code) || _studios.IsUnreadable)
            {
                return;
            }

            var key = source.Prefix + "|" + code;
            if (_studioFailures.TryGetValue(key, out var failed) && DateTime.UtcNow - failed < StudioRetry)
            {
                return;
            }

            // Elements are read several at a time: the first that meets a code reads its sheet, the others wait for it
            try
            {
                await _studioReads.GetOrAdd(key, _ => ReadAsync());
            }
            finally
            {
                _studioReads.TryRemove(key, out _);
            }

            async Task ReadAsync()
            {
                try
                {
                    var (data, error) = await GetStudioAsync(code, source, cancellationToken);
                    if (data == null)
                    {
                        _logger.LogWarning("🏢 [STUDIOS] ⚠️ No sheet for studio '{Code}' of source '{Source}': {Error}", code, source.Name, error);
                        _studioFailures[key] = DateTime.UtcNow;
                        return;
                    }

                    var (logo, _, logoError) = await SaveStudioImageAsync(data.Logo, source, cancellationToken);
                    if (logoError != null)
                    {
                        _logger.LogWarning("🏢 [STUDIOS] ⚠️ Logo of '{Name}' not kept: {Error}", data.Name, logoError);
                    }

                    if (_studios.Learn(source.Prefix, code, data, logo) == null)
                    {
                        _studioFailures[key] = DateTime.UtcNow;
                    }
                }
                catch (OperationCanceledException)
                {
                    // The import was stopped: read again at the next one
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "🏢 [STUDIOS] ⚠️ The sheet of studio '{Code}' could not be kept", code);
                    _studioFailures[key] = DateTime.UtcNow;
                }
            }
        }

        /// <summary>
        /// Sheet of ONE studio (SourceConfiguration.StudioEndpoint), by its code. No cache: it is read once, then kept in the directory.
        /// Error → Studio null + a message in French (shown in the UI). The logo is a full address.
        /// </summary>
        public async Task<(StudioData Studio, string Error)> GetStudioAsync(string code, SourceConfiguration source, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(source?.StudioEndpoint) || source.IsLocal || source.IsDump || source.IsPeople)
            {
                return (null, "Cette source n'a pas d'adresse de fiche de studio");
            }

            if (IsPlaceholderUrl(source.BaseUrl))
            {
                return (null, "URL de base absente ou d'exemple");
            }

            var url = ResilientHttp.BuildUrl(source.BaseUrl, source.StudioEndpoint, code);
            var client = _httpClientFactory.CreateClient(SourceRedirectHandler.ClientName);
            AddHeadersToClient(client, source);
            _logger.LogInformation("🏢 [STUDIOS] GET {Url} (source '{SourceName}')", url, source.Name);
            var fetch = await _http.GetStringAsync(client, url, source, "🏢 [STUDIOS]", cancellationToken);
            if (!fetch.IsSuccess)
            {
                return (null, $"La source n'a pas répondu ({(fetch.StatusCode.HasValue ? $"HTTP {fetch.StatusCode}" : fetch.Error)}) pour le studio « {code} »");
            }

            try
            {
                using var json = JsonDocument.Parse(fetch.Content);
                var studio = _fieldMapper.MapToStudio(json, source.StudioMappings);
                if (studio == null)
                {
                    return (null, "Réponse reçue mais aucun nom trouvé : vérifiez le champ « Nom » de la fiche d'un studio");
                }

                studio.Logo = PreviewMapper.ResolveUrl(studio.Logo, source.BaseUrl);
                return (studio, null);
            }
            catch (JsonException)
            {
                return (null, "La réponse n'est pas du JSON valide");
            }
        }

        /// <summary>
        /// Downloads the logo or the background of a studio and keeps it in the plugin. An SVG cannot be drawn by the server: its text is
        /// returned, for the page to turn into a PNG. {source}: whose headers to use (null: a pasted address).
        /// </summary>
        public async Task<(string Url, string Svg, string Error)> SaveStudioImageAsync(string url, SourceConfiguration source, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(url) || _localStore == null)
            {
                return (null, null, null);
            }

            var (data, _, error) = await DownloadImageAsync(url, source, false, cancellationToken);
            if (data == null)
            {
                return (null, null, "Image non téléchargée : " + (error ?? "réponse vide"));
            }

            if (LocalSourceStore.DetectImage(data) == null && data.Length <= 1_000_000)
            {
                var text = System.Text.Encoding.UTF8.GetString(data);
                if (text.Contains("<svg", StringComparison.OrdinalIgnoreCase) && !text.Contains("<html", StringComparison.OrdinalIgnoreCase))
                {
                    return (null, text, "Ce logo est un SVG : ouvrez la fiche du studio et reprenez-le avec « Prendre celui de la source »");
                }
            }

            var saved = _localStore.SaveImage(StudioStore.ImagesDataId, "s", data, out var refused);
            return (saved, null, saved == null ? refused : null);
        }

        private async Task<CustomMetadataResponse> GetSourceMetadataAsync(
            string itemId,
            string itemType,
            SourceConfiguration source,
            CancellationToken cancellationToken,
            bool bypassCache,
            Action unanswered)
        {
            var api = await GetApiMetadataAsync(itemId, itemType, source, cancellationToken, bypassCache, unanswered);

            // A local series/season may take over the one of this API element: applied here, after the (cached) API
            // answer, so a change typed in the plugin shows up at once
            var local = LocalOverride(itemId, itemType, source);
            if (local == null)
            {
                return api;
            }

            var own = await FetchMetadataFromApiAsync(local.Value.Node.Id, itemType, local.Value.Source, cancellationToken);
            _logger.LogInformation("🗂️ [LOCAL SOURCE] {Tag} is overridden by the local {Kind} '{Title}' of source '{Source}'",
                GetCacheId(source, itemId), itemType, local.Value.Node.Title ?? local.Value.Node.Id, local.Value.Source.Name);
            var merged = MergeOverride(api, own);
            _logger.LogInformation("🗂️ [LOCAL SOURCE]   API gave: title='{ApiTitle}', {ApiTags} tags, {ApiGenres} genres, overview {ApiOverview}; local gave: title='{LocalTitle}', {LocalTags} tags, {LocalGenres} genres, overview {LocalOverview} → used: title='{Title}', {Tags} tags, {Genres} genres",
                api?.Title, api?.Tags?.Count ?? 0, api?.Genres?.Count ?? 0, string.IsNullOrWhiteSpace(api?.Overview) ? "empty" : "set",
                own?.Title, own?.Tags?.Count ?? 0, own?.Genres?.Count ?? 0, string.IsNullOrWhiteSpace(own?.Overview) ? "empty" : "set",
                merged?.Title, merged?.Tags?.Count ?? 0, merged?.Genres?.Count ?? 0);
            return merged;
        }

        /// <summary>The local node that overrides this API series/season/episode (null when none, or for any other type of item)</summary>
        private (SourceConfiguration Source, LocalNode Node)? LocalOverride(string itemId, string itemType, SourceConfiguration source)
        {
            if (_localStore == null || source == null || source.IsLocal || source.IsPeople || string.IsNullOrWhiteSpace(source.Prefix))
            {
                return null;
            }

            var kind = (itemType ?? string.Empty).ToLowerInvariant() switch
            {
                "series" => "series",
                "season" or "source" => "season",
                "episode" or "video" => "episode",
                _ => null
            };
            return kind == null ? null : _localStore.FindOverride(GetCacheId(source, itemId), kind);
        }

        /// <summary>
        /// Local fields win when they are filled in; what the local node leaves empty keeps the API value.
        /// Works on a copy: the API answer may be the cached instance.
        /// </summary>
        private static List<string> UnionText(List<string> first, List<string> second)
            => (first ?? new List<string>()).Concat(second ?? new List<string>())
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

        private static CustomMetadataResponse MergeOverride(CustomMetadataResponse api, CustomMetadataResponse local)
        {
            if (local == null)
            {
                return api;
            }

            if (api == null)
            {
                return local;
            }

            return new CustomMetadataResponse
            {
                Title = string.IsNullOrWhiteSpace(local.Title) ? api.Title : local.Title,
                Overview = string.IsNullOrWhiteSpace(local.Overview) ? api.Overview : local.Overview,
                SeriesName = api.SeriesName,
                // Lists are added together (local first), never one instead of the other
                Tags = UnionText(local.Tags, api.Tags),
                Genres = UnionText(local.Genres, api.Genres),
                Studios = UnionText(local.Studios, api.Studios),
                StudioCodes = api.StudioCodes,
                Cast = MetadataMerger.UnionCast(new[] { local.Cast, api.Cast }),
                PremiereDate = local.PremiereDate ?? api.PremiereDate,
                CommunityRating = local.CommunityRating ?? api.CommunityRating,
                IndexNumber = local.IndexNumber ?? api.IndexNumber,
                // A list typed locally replaces the API's (two lists of time codes cannot be added together)
                Chapters = local.Chapters != null && local.Chapters.Count > 0 ? local.Chapters : api.Chapters,
                Details = ItemDetails.First(local.Details, api.Details)
            };
        }

        private async Task<CustomMetadataResponse> GetApiMetadataAsync(
            string itemId,
            string itemType,
            SourceConfiguration source,
            CancellationToken cancellationToken,
            bool bypassCache,
            Action unanswered)
        {
            if (source == null)
            {
                _logger.LogError("📡 [API CLIENT] ❌ Source is NULL! Cannot fetch metadata.");
                return null;
            }
            
            _logger.LogDebug("📡 [API CLIENT] Using source '{SourceName}' (prefix: {Prefix})", source.Name, source.Prefix);
            
            var cacheKey = $"metadata:{itemType}:{GetCacheId(source, itemId)}";

            // Local source: reads a local file, no API to spare. No cache: a change
            // typed in the plugin is taken into account immediately, without waiting for expiry
            if (source.IsLocal || source.IsDump)
            {
                return await FetchMetadataFromApiAsync(itemId, itemType, source, cancellationToken, unanswered);
            }

            if (bypassCache && IsCacheEnabled())
            {
                var imagesKey = $"images:{GetCacheId(source, itemId)}:{itemType}";
                _logger.LogInformation("💾 [CACHE] Manual refresh → invalidating {MetadataKey} and {ImagesKey}", cacheKey, imagesKey);
                await _cacheService.InvalidateAsync(cacheKey);
                await _cacheService.InvalidateAsync(imagesKey);
            }

            // If the cache is disabled, call the API directly
            if (!IsCacheEnabled())
            {
                return await FetchMetadataFromApiAsync(itemId, itemType, source, cancellationToken, unanswered);
            }

            // Use the cache
            return await _cacheService.GetOrCreateAsync(
                cacheKey,
                () => FetchMetadataFromApiAsync(itemId, itemType, source, cancellationToken, unanswered),
                cancellationToken
            );
        }

        /// <summary>
        /// LEGACY VERSION (backward compatibility): fetches the metadata using the global config
        /// </summary>
        public async Task<CustomMetadataResponse> GetMetadataAsync(
            string itemId, 
            string itemType,
            CancellationToken cancellationToken)
        {
            _logger.LogDebug("📡 [API CLIENT] Using legacy mode (global config as source)");
            
            // Build a source from the global config
            var config = Plugin.Instance?.Configuration;
            if (config == null)
            {
                _logger.LogError("📡 [API CLIENT] ❌ Plugin configuration is NULL!");
                return null;
            }
            
            var globalSource = SourceConfiguration.FromLegacyConfig(config, "Global Configuration (Legacy)");
            
            // Call the multi-source version with the built source
            return await GetMetadataAsync(itemId, itemType, globalSource, cancellationToken);
        }

        /// <summary>
        /// MULTI-SOURCE VERSION: fetches the metadata from the API using a specific source
        /// </summary>
        private async Task<CustomMetadataResponse> FetchMetadataFromApiAsync(
            string itemId,
            string itemType,
            SourceConfiguration source,
            CancellationToken cancellationToken,
            Action unanswered = null)
        {
            try
            {
                if (source == null)
                {
                    _logger.LogError("📡 [API CALL] ❌ Source is NULL!");
                    return null;
                }
                
                // URL validation
                if (IsPlaceholderUrl(source.BaseUrl))
                {
                    _logger.LogWarning("📡 [API CALL] ⚠️ No valid API URL configured for source '{SourceName}'!", source.Name ?? "(unnamed)");
                    _logger.LogWarning("📡 [API CALL] ⚠️ Current URL: '{Url}' - Please configure a real API URL in the plugin settings.", source.BaseUrl ?? "(null)");
                    return null;
                }
                
                _logger.LogInformation("📡 [API CALL] Source: '{SourceName}' (prefix: {Prefix})", source.Name, source.Prefix);
                
                // Determine the right endpoint and mapping depending on the type
                var (endpoint, mapping, label, mappingName) = ResolveEndpoint(itemType, source);
                _logger.LogDebug("📂 [TYPE] Processing as {Label}", label);
                _logger.LogInformation("🗺️ [MAPPING] Using source's {MappingName}", mappingName);
                
                var client = _httpClientFactory.CreateClient(SourceRedirectHandler.ClientName);
                // A dump entry is read from the catalogue kept in memory: no request, nothing to send, so no headers and no "GET"
                if (!source.IsDump)
                {
                    AddHeadersToClient(client, source);
                }

                var url = ResilientHttp.BuildUrl(source.BaseUrl, endpoint, itemId);
                
                if (source.IsDump)
                {
                    _logger.LogInformation("📦 [DUMP] Entry {ItemId} of '{Source}' read from the catalogue in memory (no request is sent to the dump's site)", itemId, source.Name);
                }
                else
                {
                    _logger.LogInformation("📡 [API CALL] GET {Url}", url);
                }
                
                var fetch = await _http.GetStringAsync(client, url, source, "📡 [API CALL]", cancellationToken);
                
                if (!fetch.IsSuccess)
                {
                    if (!IsUnknownElement(fetch.StatusCode))
                    {
                        unanswered?.Invoke();
                    }

                    if (fetch.StatusCode.HasValue)
                    {
                        _logger.LogWarning("⚠️ [API RESPONSE] Status {StatusCode} for {Url}", (HttpStatusCode)fetch.StatusCode.Value, url);
                    }
                    else
                    {
                        _logger.LogError("❌ [API ERROR] Error fetching metadata for {ItemType} {ItemId}: {Error} ({Attempts} attempt(s))",
                            itemType, itemId, fetch.Error, fetch.Attempts);
                    }

                    return null;
                }

                var content = fetch.Content;
                _logger.LogDebug("📡 [API RESPONSE] Received {Length} bytes", content.Length);

                // Parse and map the JSON
                using var jsonDoc = JsonDocument.Parse(content);
                var metadata = _fieldMapper.MapToMetadata(jsonDoc, mapping, source?.IsLocal == true || source?.IsDump == true);

                if (!source.IsDump)
                {
                    _logger.LogInformation("✅ [API SUCCESS] Metadata fetched for {ItemType} {ItemId}", itemType, itemId);
                }
                return metadata;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "❌ [API ERROR] Error fetching metadata for {ItemType} {ItemId}", itemType, itemId);
                unanswered?.Invoke();
                return null;
            }
        }

        /// <summary>
        /// Fetches the images from the API (with cache)
        /// VERSION MULTI-SOURCE
        /// </summary>
        /// <param name="unanswered">Called when a source could not be read: the list is then incomplete, and what it lacks must not be taken as removed</param>
        public async Task<List<ImageInfo>> GetImagesAsync(
            string itemId, 
            string itemType, 
            SourceConfiguration source,
            CancellationToken cancellationToken,
            Action unanswered = null)
        {
            // A dump source that must not give images to Jellyfin: its image fields only feed the coverage screen's previews
            if (source != null && source.IsDump && source.Dump != null && !source.Dump.UseImages)
            {
                return new List<ImageInfo>();
            }

            var api = await GetApiImagesAsync(itemId, itemType, source, cancellationToken);
            if (api == null)
            {
                unanswered?.Invoke();
                api = new List<ImageInfo>();
            }

            // The images of a local override come first (the first of each type is the one Jellyfin selects)
            var local = LocalOverride(itemId, itemType, source);
            if (local == null)
            {
                return api;
            }

            var own = await FetchImagesFromApiAsync(local.Value.Node.Id, itemType, local.Value.Source, cancellationToken);
            if (own == null)
            {
                unanswered?.Invoke();
                return api;
            }

            return own.Concat(api).ToList();
        }

        private async Task<List<ImageInfo>> GetApiImagesAsync(
            string itemId,
            string itemType,
            SourceConfiguration source,
            CancellationToken cancellationToken)
        {
            if (source == null)
            {
                _logger.LogError("🖼️ [IMAGE FETCH] ❌ Source is NULL! Cannot fetch images.");
                return null;
            }
            
            _logger.LogDebug("🖼️ [IMAGE FETCH] Using source '{SourceName}' (prefix: {Prefix})", source.Name, source.Prefix);
            
            var cacheKey = $"images:{GetCacheId(source, itemId)}:{itemType}";

            if (!IsCacheEnabled() || source.IsLocal || source.IsDump)
            {
                return await FetchImagesFromApiAsync(itemId, itemType, source, cancellationToken);
            }

            return await _cacheService.GetOrCreateAsync(
                cacheKey,
                () => FetchImagesFromApiAsync(itemId, itemType, source, cancellationToken),
                cancellationToken
            );
        }

        /// <summary>
        /// MULTI-SOURCE VERSION: fetches the images from the API using a specific source.
        /// Null when the source could not be read, which is not the same as "no image": null is never cached, and a refresh
        /// removes nothing on the strength of it. A 404 of an API counts as unread too (a proxy in front of a stopped API
        /// answers that); only a local source, read from the plugin's own files, can say that the element is gone.
        /// </summary>
        private async Task<List<ImageInfo>> FetchImagesFromApiAsync(
            string itemId,
            string itemType,
            SourceConfiguration source,
            CancellationToken cancellationToken)
        {
            try
            {
                if (source == null)
                {
                    _logger.LogError("🖼️ [IMAGE FETCH] ❌ Source is NULL!");
                    return null;
                }
                
                // URL validation
                if (IsPlaceholderUrl(source.BaseUrl))
                {
                    _logger.LogWarning("🖼️ [IMAGE FETCH] ⚠️ No valid API URL configured for source '{SourceName}'!", source.Name ?? "(unnamed)");
                    _logger.LogWarning("🖼️ [IMAGE FETCH] ⚠️ Current URL: '{Url}' - Please configure a real API URL in the plugin settings.", source.BaseUrl ?? "(null)");
                    return null;
                }
                
                _logger.LogInformation("🖼️ [IMAGE FETCH] Starting for itemType='{ItemType}', itemId='{ItemId}'", itemType, itemId);
                _logger.LogInformation("🖼️ [IMAGE FETCH] Source: '{SourceName}' (prefix: {Prefix})", source.Name, source.Prefix);
                
                // Determine the right endpoint and mapping depending on the type
                var (endpoint, mapping, label, mappingName) = ResolveEndpoint(itemType, source);
                if (source.IsLocal && string.IsNullOrWhiteSpace(mapping.ImagesArray))
                {
                    // The gallery of a local node is served as "images": configs saved before it existed have no path for it
                    mapping = System.Text.Json.JsonSerializer.Deserialize<FieldMapping>(System.Text.Json.JsonSerializer.Serialize(mapping));
                    mapping.ImagesArray = "images"; mapping.ImageUrl = "url"; mapping.ImageType = "type";
                }

                _logger.LogInformation("🖼️ [IMAGE FETCH] Using {Label} mapping", label);
                _logger.LogInformation("🖼️ [IMAGE FETCH]   {MappingName}.PosterUrl: '{PosterUrl}'", mappingName, mapping.PosterUrl ?? "(null)");
                _logger.LogInformation("🖼️ [IMAGE FETCH]   {MappingName}.ImagesArray: '{ImagesArray}'", mappingName, mapping.ImagesArray ?? "(null)");

                // Call the metadata endpoint (which also contains the images)
                var client = _httpClientFactory.CreateClient(SourceRedirectHandler.ClientName);
                if (!source.IsDump)
                {
                    AddHeadersToClient(client, source);
                }

                var url = ResilientHttp.BuildUrl(source.BaseUrl, endpoint, itemId);
                _logger.LogDebug("🖼️ [IMAGE FETCH] {Mode}: {Url}", source.IsDump ? "Entry read from the dump in memory" : "Calling URL", url);
                
                var fetch = await _http.GetStringAsync(client, url, source, "🖼️ [IMAGE FETCH]", cancellationToken);

                if (!fetch.IsSuccess)
                {
                    if (fetch.StatusCode.HasValue)
                    {
                        _logger.LogWarning("🖼️ [IMAGE FETCH] ⚠️ API returned {StatusCode}", (HttpStatusCode)fetch.StatusCode.Value);
                    }
                    else
                    {
                        _logger.LogError("🖼️ [IMAGE FETCH] ❌ Error fetching images for item {ItemId} of type {ItemType}: {Error} ({Attempts} attempt(s))",
                            itemId, itemType, fetch.Error, fetch.Attempts);
                    }

                    return source.IsLocal && IsUnknownElement(fetch.StatusCode) ? new List<ImageInfo>() : null;
                }

                var content = fetch.Content;
                
                // Extract the images from the JSON with the right mapping
                using var jsonDoc = JsonDocument.Parse(content);
                var images = _fieldMapper.MapToImages(jsonDoc, mapping, source.IsLocal || source.IsDump);
                if (!source.IsLocal && !source.IsDump)
                {
                    // "/images/a.jpg" is completed with the base address, as for the previews and the list of episodes
                    images?.ForEach(i => i.Url = PreviewMapper.ResolveUrl(i.Url, source.BaseUrl));
                }

                return images;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "🖼️ [IMAGE FETCH] ❌ Error fetching images for item {ItemId} of type {ItemType}", itemId, itemType);
                return null;
            }
        }

        /// <summary>The source answered that it does not know the element: an answer, unlike a failure</summary>
        private static bool IsUnknownElement(int? status) => status == (int)HttpStatusCode.NotFound || status == (int)HttpStatusCode.Gone;

        /// <summary>
        /// The raw answer of an album, for its list of photos: "{}" when the source does not know it, null when the source is not
        /// configured or does not answer.
        /// </summary>
        public async Task<string> GetAlbumJsonAsync(string itemId, SourceConfiguration source, CancellationToken cancellationToken)
        {
            if (source == null || IsPlaceholderUrl(source.BaseUrl))
            {
                return null;
            }

            var url = ResilientHttp.BuildUrl(source.BaseUrl, ResolveEndpoint("album", source).Endpoint, itemId);
            var client = _httpClientFactory.CreateClient(SourceRedirectHandler.ClientName);
            AddHeadersToClient(client, source);
            var fetch = await _http.GetStringAsync(client, url, source, "📸 [ALBUM FETCH]", cancellationToken);
            if (!fetch.IsSuccess)
            {
                _logger.LogWarning("📸 [ALBUM FETCH] ⚠️ {Error} for album {ItemId}", fetch.Error, itemId);
                return IsUnknownElement(fetch.StatusCode) ? "{}" : null;
            }

            return fetch.Content;
        }

        /// <summary>
        /// Fetches the COMPLETE episode list of a source/season through EpisodeListEndpoint (no cache)
        /// Returns null on error (even partial): an incomplete list would make false "missing" episodes
        /// appear or delete virtual episodes wrongly.
        /// </summary>
        /// <param name="cutShort">Called with the page limit when the source has more pages than that: the list returned is then
        /// only its beginning. Whoever counts, deletes or orders on the strength of the list must look at it.</param>
        public async Task<List<EpisodeListItem>> GetEpisodeListAsync(
            string sourceItemId,
            SourceConfiguration source,
            CancellationToken cancellationToken,
            Action<int> cutShort = null)
        {
            if (source == null || string.IsNullOrWhiteSpace(source.EpisodeListEndpoint))
            {
                return null;
            }

            if (IsPlaceholderUrl(source.BaseUrl))
            {
                _logger.LogWarning("📃 [EPISODE LIST] ⚠️ No valid API URL configured for source '{SourceName}'", source.Name ?? "(unnamed)");
                return null;
            }

            var mapping = source.EpisodeListMappings ?? new EpisodeListMapping();
            var baseUrl = ResilientHttp.BuildUrl(source.BaseUrl, source.EpisodeListEndpoint, sourceItemId);
            var paginated = !string.IsNullOrWhiteSpace(mapping.PageParameter);
            var maxPages = paginated ? Math.Max(1, mapping.MaxPages) : 1;

            var client = _httpClientFactory.CreateClient(SourceRedirectHandler.ClientName);
            AddHeadersToClient(client, source);

            var all = new List<EpisodeListItem>();
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // With pages, one more than the limit is asked: only its answer tells a list that ends there from one that goes on
            for (var i = 0; i < maxPages + (paginated ? 1 : 0); i++)
            {
                var url = paginated ? AppendPageParameter(baseUrl, mapping, mapping.FirstPage + i) : baseUrl;

                try
                {
                    _logger.LogInformation("📃 [EPISODE LIST] GET {Url}", url);
                    var fetch = await _http.GetStringAsync(client, url, source, "📃 [EPISODE LIST]", cancellationToken);
                    if (!fetch.IsSuccess)
                    {
                        if (i > 0 && fetch.StatusCode == (int)HttpStatusCode.NotFound)
                        {
                            // Many paginated APIs return 404 after the last page
                            _logger.LogDebug("📃 [EPISODE LIST] 404 on page {Page} - end of list", mapping.FirstPage + i);
                            break;
                        }

                        if (fetch.StatusCode.HasValue)
                        {
                            _logger.LogWarning("📃 [EPISODE LIST] ⚠️ Status {StatusCode} for {Url}", (HttpStatusCode)fetch.StatusCode.Value, url);
                        }
                        else
                        {
                            _logger.LogError("📃 [EPISODE LIST] ❌ Error fetching {Url}: {Error} ({Attempts} attempt(s))", url, fetch.Error, fetch.Attempts);
                        }

                        // Incomplete list = null: the season is left as it is
                        return null;
                    }

                    var content = fetch.Content;
                    using var jsonDoc = JsonDocument.Parse(content);
                    var page = _fieldMapper.MapToEpisodeList(jsonDoc, mapping);
                    if (page == null)
                    {
                        // Array not found: error on the 1st page (bad config), end of list afterwards
                        if (i == 0)
                        {
                            return null;
                        }

                        break;
                    }

                    // Empty page, or an API that ignores the parameter and always returns the same page → end
                    var newItems = page.Where(e => seenIds.Add(e.Id)).ToList();
                    if (newItems.Count == 0)
                    {
                        break;
                    }

                    if (i == maxPages)
                    {
                        _logger.LogWarning("📃 [EPISODE LIST] ⚠️ The list of '{SourceItemId}' goes on after {Max} pages (source '{SourceName}'): cut short, raise the page limit",
                            sourceItemId, maxPages, source.Name);
                        cutShort?.Invoke(maxPages);
                        break;
                    }

                    all.AddRange(newItems);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "📃 [EPISODE LIST] ❌ Error fetching {Url}", url);
                    return null;
                }
            }

            _logger.LogInformation("📃 [EPISODE LIST] ✅ {Count} episodes for source '{SourceName}' / '{SourceItemId}'",
                all.Count, source.Name, sourceItemId);
            return all;
        }

        /// <summary>
        /// People source: fetches ONE person by identifier (PersonEndpoint). No cache: the call is
        /// triggered by hand from the People screen. Error → Person null + a message in French (shown in the UI).
        /// </summary>
        public async Task<(PersonData Person, string Error)> GetPersonAsync(string externalId, SourceConfiguration source, CancellationToken cancellationToken)
        {
            if (source == null || !source.IsPeople)
            {
                return (null, "Source de personnes introuvable");
            }

            if (IsPlaceholderUrl(source.BaseUrl))
            {
                return (null, "URL de base absente ou d'exemple : configurez la source de personnes");
            }

            var url = ResilientHttp.BuildUrl(source.BaseUrl, source.PersonEndpoint, externalId);
            var client = _httpClientFactory.CreateClient(SourceRedirectHandler.ClientName);
            AddHeadersToClient(client, source);
            _logger.LogInformation("👥 [PEOPLE] GET {Url} (source '{SourceName}')", url, source.Name);
            var fetch = await _http.GetStringAsync(client, url, source, "👥 [PEOPLE]", cancellationToken);
            if (!fetch.IsSuccess)
            {
                var detail = fetch.StatusCode.HasValue ? $"HTTP {fetch.StatusCode}" : fetch.Error;
                return (null, $"La source n'a pas répondu ({detail}) pour l'identifiant « {externalId} »");
            }

            try
            {
                using var jsonDoc = JsonDocument.Parse(fetch.Content);
                var person = _fieldMapper.MapToPerson(jsonDoc, source.PersonMappings);
                if (person == null)
                {
                    return (null, jsonDoc.RootElement.ValueKind == JsonValueKind.Array
                        ? "Réponse reçue mais aucun nom trouvé : la réponse est une liste, désignez son premier élément avec [0] (par exemple [0].name)"
                        : "Réponse reçue mais aucun nom trouvé : vérifiez le champ « Nom » de la source de personnes");
                }

                person.Photo = PersonPhotoUrl.Resolve(person.Photo, source.PersonMappings?.PhotoBaseUrl, source.BaseUrl);
                person.Backdrops = (person.Backdrops ?? new List<string>())
                    .Select(b => PersonPhotoUrl.Resolve(b, source.PersonMappings?.PhotoBaseUrl, source.BaseUrl))
                    .Where(b => !string.IsNullOrEmpty(b)).ToList();
                return (person, null);
            }
            catch (JsonException)
            {
                return (null, "La réponse n'est pas du JSON valide");
            }
        }

        /// <summary>
        /// Downloads an image with the source's HTTP config (headers, HTTP/2, timeout).
        /// Used where Jellyfin would otherwise download with its own client, without these settings
        /// (missing-episode thumbnails). Error → Data null + Error set, never an HTTP exception.
        /// </summary>
        /// <param name="landscapeIfPortrait">Converts a portrait image to 16:9 (PortraitThumbConverter)</param>
        public async Task<(byte[] Data, string MimeType, string Error)> DownloadImageAsync(
            string url,
            SourceConfiguration source,
            bool landscapeIfPortrait,
            CancellationToken cancellationToken)
        {
            // Image uploaded into a local source: read from the data folder
            if (LocalSourceStore.IsLocalImageUrl(url))
            {
                if (_localStore == null || !_localStore.TryReadImage(url, out var localData, out var localMime))
                {
                    return (null, null, "Image locale introuvable");
                }

                // a rotation only in the EXIF tag is turned into the pixels first: Jellyfin's resizer and the 16:9 conversion ignore it
                localData = ExifOrientation.Normalize(localData, _logger, url);

                if (landscapeIfPortrait && PortraitThumbConverter.ToLandscapeIfPortrait(localData, _logger, url) is byte[] landscapeLocal)
                {
                    return (landscapeLocal, "image/jpeg", null);
                }

                return (localData, localMime, null);
            }

            var client = _httpClientFactory.CreateClient();
            SourceHeaders.Apply(client, source, null, _logger, LogLevel.Debug, "🖼️ [IMAGE DOWNLOAD]");
            client.Timeout = TimeSpan.FromSeconds(source != null && source.TimeoutSeconds > 0 ? source.TimeoutSeconds : 30);

            try
            {
                var response = await client.GetAsync(url, cancellationToken);
                if (response.StatusCode == HttpStatusCode.Forbidden)
                {
                    // CORS rejection: same request with the opposite Origin/Referer choice (once)
                    var body = await response.Content.ReadAsStringAsync(cancellationToken);
                    if (SourceHeaders.LooksLikeCorsRejection(403, body) && SourceHeaders.FlipOrigin(client, source, _logger, "🖼️ [IMAGE DOWNLOAD]") is bool sending)
                    {
                        response.Dispose();
                        response = await client.GetAsync(url, cancellationToken);
                        if (response.IsSuccessStatusCode)
                        {
                            SourceHeaders.RememberOrigin(source, sending);
                        }
                    }
                }

                using var _ = response;
                if (!response.IsSuccessStatusCode)
                {
                    return (null, null, $"HTTP {(int)response.StatusCode} {response.ReasonPhrase} (HTTP/{response.Version})");
                }

                // Content-Type missing or generic (application/octet-stream) → deduced from the extension
                var mimeType = response.Content.Headers.ContentType?.MediaType;
                if (string.IsNullOrEmpty(mimeType) || !mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                {
                    mimeType = MediaBrowser.Model.Net.MimeTypes.GetMimeType(new Uri(url).AbsolutePath);
                }

                var data = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                if (landscapeIfPortrait && PortraitThumbConverter.ToLandscapeIfPortrait(data, _logger, url) is byte[] landscape)
                {
                    return (landscape, "image/jpeg", null);
                }

                return (data, mimeType, null);
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                return (null, null, ex is OperationCanceledException ? "Timeout" : ex.Message);
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is UriFormatException || ex is NotSupportedException)
            {
                return (null, null, "adresse d'image invalide (« " + url + " »)");
            }
        }

        /// <summary>
        /// "Test" button: downloads an episode's thumbnails (Primary/Thumb) and tells whether the
        /// portrait → 16:9 conversion would apply (real dimensions, EXIF, bars, readable format)
        /// </summary>
        private async Task<List<string>> CheckThumbnailsAsync(List<ImageInfo> images, SourceConfiguration source, CancellationToken cancellationToken)
        {
            var checks = new List<string>();
            var urls = (images ?? new List<ImageInfo>())
                .Where(i => i.Type == "Primary" || i.Type == "Thumb")
                .Select(i => PreviewMapper.ResolveUrl(i.Url, source.BaseUrl))
                .Where(u => !string.IsNullOrEmpty(u))
                .Distinct()
                .Take(3);

            foreach (var url in urls)
            {
                var (data, _, error) = await DownloadImageAsync(url, source, false, cancellationToken);
                var verdict = data == null ? "téléchargement impossible : " + error : PortraitThumbConverter.Describe(data);
                _logger.LogInformation("🧪 [SOURCE TEST] 📐 {Url}: {Verdict}", url, verdict);
                checks.Add($"{url} : {verdict}");
            }

            return checks;
        }

        /// <summary>
        /// "Test" button: the first images, downloaded the way Jellyfin will (source headers), as small data addresses the
        /// page can display. A browser could not show them itself (headers, referrer checks, relative paths).
        /// </summary>
        private async Task<List<ImagePreview>> PreviewImagesAsync(List<ImageInfo> images, SourceConfiguration source, CancellationToken cancellationToken)
        {
            var previews = new List<ImagePreview>();
            foreach (var image in (images ?? new List<ImageInfo>()).Where(i => !string.IsNullOrWhiteSpace(i.Url)).Take(SourceTestResult.MaxImagePreviews))
            {
                var url = PreviewMapper.ResolveUrl(image.Url, source.BaseUrl);
                var preview = new ImagePreview { Type = image.Type, Url = image.Url };
                try
                {
                    var (data, mime, error) = await DownloadImageAsync(url, source, false, cancellationToken);
                    if (data == null)
                    {
                        preview.Error = error ?? "téléchargement impossible";
                    }
                    else
                    {
                        // Reduced to a small JPEG: the test screen does not need the full picture (several MB for a poster)
                        var small = PortraitThumbConverter.Thumbnail(data, SourceTestResult.PreviewMaxSide);
                        if (small != null)
                        {
                            preview.DataUri = $"data:image/jpeg;base64,{Convert.ToBase64String(small)}";
                        }
                        else if (data.Length <= SourceTestResult.MaxPreviewBytes)
                        {
                            // Format the server cannot decode (AVIF, HEIC…): sent as it is when small enough, the browser may know it
                            preview.DataUri = $"data:{mime ?? "image/jpeg"};base64,{Convert.ToBase64String(data)}";
                        }
                        else
                        {
                            preview.Error = $"format illisible par le serveur et image trop lourde pour l'aperçu ({data.Length / 1024} Ko)";
                        }
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is UriFormatException)
                {
                    preview.Error = "adresse invalide : " + ex.Message;
                }

                previews.Add(preview);
            }

            return previews;
        }

        private static string AppendPageParameter(string url, EpisodeListMapping mapping, int page)
        {
            var separator = url.Contains('?') ? "&" : "?";
            return $"{url}{separator}{Uri.EscapeDataString(mapping.PageParameter.Trim())}={page}";
        }

        /// <summary>
        /// "Test" button of the configuration page: calls a source's endpoint (even unsaved)
        /// WITHOUT cache and returns the raw response + what the mapping extracts from it.
        /// itemType : "video" | "season" | "series" | "episodelist" | "album" | "photo" | "albumphotos" | "person"
        /// </summary>
        public async Task<SourceTestResult> TestSourceAsync(
            SourceConfiguration source,
            string itemType,
            string itemId,
            CancellationToken cancellationToken)
        {
            var result = new SourceTestResult { ItemType = itemType, Id = itemId };

            if (source == null)
            {
                result.Error = "Aucune source fournie";
                return result;
            }

            if (IsPlaceholderUrl(source.BaseUrl))
            {
                result.Error = "URL de base absente ou d'exemple (votre-api.com / example.com)";
                return result;
            }

            var isEpisodeList = string.Equals(itemType, "episodelist", StringComparison.OrdinalIgnoreCase);
            var isPerson = string.Equals(itemType, "person", StringComparison.OrdinalIgnoreCase);
            var isPhotoList = string.Equals(itemType, "albumphotos", StringComparison.OrdinalIgnoreCase);
            var isStudio = string.Equals(itemType, "studio", StringComparison.OrdinalIgnoreCase);
            if (isStudio && string.IsNullOrWhiteSpace(source.StudioEndpoint))
            {
                result.Error = "Adresse de la fiche d'un studio vide";
                return result;
            }

            if (string.Equals(itemType, "photo", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(source.PhotoEndpoint))
            {
                result.Error = "Adresse d'une photo vide";
                return result;
            }

            FieldMapping mapping = null;
            string url;

            if (isPerson)
            {
                url = ResilientHttp.BuildUrl(source.BaseUrl, source.PersonEndpoint, itemId);
            }
            else if (isStudio)
            {
                url = ResilientHttp.BuildUrl(source.BaseUrl, source.StudioEndpoint, itemId);
            }
            else if (isEpisodeList)
            {
                if (string.IsNullOrWhiteSpace(source.EpisodeListEndpoint))
                {
                    result.Error = "Endpoint « Liste des épisodes » vide";
                    return result;
                }

                var listMapping = source.EpisodeListMappings ?? new EpisodeListMapping();
                url = ResilientHttp.BuildUrl(source.BaseUrl, source.EpisodeListEndpoint, itemId);
                if (!string.IsNullOrWhiteSpace(listMapping.PageParameter))
                {
                    url = AppendPageParameter(url, listMapping, listMapping.FirstPage);
                }
            }
            else
            {
                string endpoint;
                (endpoint, mapping, _, _) = ResolveEndpoint(isPhotoList ? "album" : itemType, source);
                url = ResilientHttp.BuildUrl(source.BaseUrl, endpoint, itemId);
            }

            _logger.LogInformation("🧪 [SOURCE TEST] GET {Url} (source '{SourceName}', type {ItemType})", url, source.Name, itemType);

            var client = _httpClientFactory.CreateClient(SourceRedirectHandler.ClientName);
            AddHeadersToClient(client, source);
            var fetch = await _http.GetStringAsync(client, url, source, "🧪 [SOURCE TEST]", cancellationToken);

            result.Url = url;
            result.RequestHeaders = SourceHeaders.Describe(client);
            result.HttpVersion = fetch.HttpVersion;
            result.ErrorBody = fetch.ErrorBody;
            result.StatusCode = fetch.StatusCode;
            result.Attempts = fetch.Attempts;
            result.DurationMs = fetch.DurationMs;
            result.Error = fetch.Error;
            if (!fetch.IsSuccess && SourceHeaders.LooksLikeCorsRejection(fetch.StatusCode, fetch.ErrorBody))
            {
                result.Error += " - l'API refuse l'Origin (CORS), même après un essai avec et sans. Dans l'onglet Réseau, réglez « Origin » sur une origine qu'elle autorise (par exemple l'adresse de son interface web), ou désactivez l'envoi d'Origin et Referer.";
            }


            if (!fetch.IsSuccess)
            {
                _logger.LogWarning("🧪 [SOURCE TEST] ❌ {Error} for {Url}", fetch.Error, url);
                return result;
            }

            // The clickable tree of the test screen is built from a trimmed copy of the WHOLE answer, not from the raw text below
            // (cut at MaxRawLength: a list of episodes is easily longer)
            try
            {
                using var sampleDoc = JsonDocument.Parse(fetch.Content);
                result.PickJson = JsonPickSample.Build(sampleDoc.RootElement, out var pickCounts);
                result.PickCounts = pickCounts;
            }
            catch (JsonException)
            {
                // Not JSON: nothing to click, the raw text is still shown
            }

            result.RawJson = fetch.Content.Length > SourceTestResult.MaxRawLength
                ? fetch.Content.Substring(0, SourceTestResult.MaxRawLength) + $"\n… (tronqué : {SourceTestResult.MaxRawLength / 1000} Ko affichés sur {fetch.Content.Length / 1000} Ko)"
                : fetch.Content;

            try
            {
                using var jsonDoc = JsonDocument.Parse(fetch.Content);
                if (isPerson)
                {
                    result.Person = _fieldMapper.MapToPerson(jsonDoc, source.PersonMappings);
                    if (result.Person == null)
                    {
                        result.Error = "Aucun nom trouvé : vérifiez le champ « Nom » du mapping";
                        return result;
                    }

                    result.Person.Photo = PersonPhotoUrl.Resolve(result.Person.Photo, source.PersonMappings?.PhotoBaseUrl, source.BaseUrl);
                }
                else if (isStudio)
                {
                    result.Studio = _fieldMapper.MapToStudio(jsonDoc, source.StudioMappings);
                    if (result.Studio == null)
                    {
                        result.Error = "Aucun nom trouvé : vérifiez le champ « Nom » de la fiche d'un studio";
                        return result;
                    }

                    if (!string.IsNullOrWhiteSpace(result.Studio.Logo))
                    {
                        result.ImagePreviews = await PreviewImagesAsync(new List<ImageInfo> { new ImageInfo { Type = "Logo", Url = result.Studio.Logo } }, source, cancellationToken);
                    }
                }
                else if (isEpisodeList)
                {
                    var episodes = _fieldMapper.MapToEpisodeList(jsonDoc, source.EpisodeListMappings ?? new EpisodeListMapping());
                    if (episodes == null)
                    {
                        result.Error = "Tableau d'épisodes introuvable : vérifiez « Tableau d'épisodes » dans le mapping";
                        return result;
                    }

                    episodes.ForEach(e => e.RawJson = null);
                    result.EpisodeCount = episodes.Count;
                    result.Episodes = episodes.Take(SourceTestResult.MaxEpisodes).ToList();
                }
                else if (isPhotoList)
                {
                    var photos = PhotoList.Read(jsonDoc.RootElement, source, _fieldMapper);
                    if (photos == null)
                    {
                        result.Error = "Liste de photos introuvable : vérifiez « Liste des photos » dans la section Photo";
                        return result;
                    }

                    result.PhotoCount = photos.Count;
                    result.Photos = photos.Take(SourceTestResult.MaxEpisodes).Select(p => new SourcePhotoPreview { File = p.File, Title = p.Data.Title }).ToList();
                }
                else
                {
                    result.Metadata = _fieldMapper.MapToMetadata(jsonDoc, mapping);
                    result.Studios = StudioStore.Pair(result.Metadata?.StudioCodes, result.Metadata?.Studios).Select(p =>
                    {
                        var known = _studios?.Match(source.Prefix, p.Code, p.Name);
                        return new SourceStudioPreview { Code = p.Code, Name = p.Name, StudioId = known?.Id, Studio = known?.Name };
                    }).ToList();
                    result.Images = _fieldMapper.MapToImages(jsonDoc, mapping);
                    if (!string.Equals(itemType, "season", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(itemType, "series", StringComparison.OrdinalIgnoreCase))
                    {
                        result.ThumbnailChecks = await CheckThumbnailsAsync(result.Images, source, cancellationToken);
                    }

                    result.ImagePreviews = await PreviewImagesAsync(result.Images, source, cancellationToken);
                }

                result.Success = true;
                _logger.LogInformation("🧪 [SOURCE TEST] ✅ HTTP {StatusCode} in {DurationMs} ms for {Url}", fetch.StatusCode, fetch.DurationMs, url);
            }
            catch (JsonException ex)
            {
                result.Error = "La réponse n'est pas du JSON valide : " + ex.Message;
                _logger.LogWarning("🧪 [SOURCE TEST] ❌ Invalid JSON from {Url}: {Message}", url, ex.Message);
            }

            return result;
        }
    }

    /// <summary>A photo of the album's list, as the test screen shows it</summary>
    public class SourcePhotoPreview
    {
        public string File { get; set; }
        public string Title { get; set; }
    }

    /// <summary>A studio as the tested answer gives it, and the one it is linked to (StudioId null: none yet)</summary>
    public class SourceStudioPreview
    {
        public string Code { get; set; }
        public string Name { get; set; }
        public string StudioId { get; set; }
        public string Studio { get; set; }
    }

    /// <summary>
    /// Result of the "Test" button of the configuration page
    /// </summary>
    public class SourceTestResult
    {
        // The test screen is where one reads an answer to write the mappings: a big answer (a long synopsis, a list of episodes) must come in full.
        // The limits only protect the page from an absurd answer; the screen scrolls inside its boxes.
        public const int MaxRawLength = 3_000_000;
        public const int MaxEpisodes = 1000;
        public const int MaxImagePreviews = 6;
        public const int MaxPreviewBytes = 600 * 1024;
        public const int PreviewMaxSide = 320;

        public bool Success { get; set; }
        public string ItemType { get; set; }

        /// <summary>Test "albumphotos": the photos found in the album's answer</summary>
        public int? PhotoCount { get; set; }
        public List<SourcePhotoPreview> Photos { get; set; }
        public string Id { get; set; }
        public string Url { get; set; }
        public int? StatusCode { get; set; }
        public int Attempts { get; set; }
        public long DurationMs { get; set; }
        public string Error { get; set; }
        public string HttpVersion { get; set; }
        public List<string> RequestHeaders { get; set; }

        /// <summary>Start of an error response body (Cloudflare page, "Invalid CORS request" message…)</summary>
        public string ErrorBody { get; set; }
        public string RawJson { get; set; }

        /// <summary>Trimmed copy of the whole answer (lists cut to their first element) for the "click to fill" tree; null if it is not JSON</summary>
        public string PickJson { get; set; }

        /// <summary>Real length of the lists cut in PickJson, by path ("" = a list at the root)</summary>
        public Dictionary<string, int> PickCounts { get; set; }

        public CustomMetadataResponse Metadata { get; set; }
        public PersonData Person { get; set; }

        /// <summary>Test "studio": the sheet of a studio</summary>
        public StudioData Studio { get; set; }

        /// <summary>The studios the element names, and the entry of the directory each one leads to</summary>
        public List<SourceStudioPreview> Studios { get; set; }

        public List<ImageInfo> Images { get; set; }

        /// <summary>The first images, downloaded by the plugin, for the test screen to display</summary>
        public List<ImagePreview> ImagePreviews { get; set; }

        /// <summary>Episode thumbnails: real dimensions and the portrait → 16:9 conversion decision</summary>
        public List<string> ThumbnailChecks { get; set; }
        public int? EpisodeCount { get; set; }
        public List<EpisodeListItem> Episodes { get; set; }
    }

    // Classes to map your API's responses
    public class CustomMetadataResponse
    {
        public string Title { get; set; }
        public string Overview { get; set; }
        public string SeriesName { get; set; }
        public List<string> Tags { get; set; }
        public List<string> Genres { get; set; }

        /// <summary>A photo whose source adds its album's tags to it (SourceConfiguration.PhotoInheritAlbumTags)</summary>
        public List<string> InheritedTags { get; set; }

        /// <summary>Studios (FieldMapping.Studio); once out of GetMetadataAsync, those of the directory (StudioStore.Resolve)</summary>
        public List<string> Studios { get; set; }

        /// <summary>Codes of the studios in the source (FieldMapping.StudioCode)</summary>
        public List<string> StudioCodes { get; set; }

        /// <summary>A copy to adjust without touching the cached answer</summary>
        public CustomMetadataResponse Clone() => (CustomMetadataResponse)MemberwiseClone();
        public List<CastMember> Cast { get; set; }
        public DateTime? PremiereDate { get; set; }
        public float? CommunityRating { get; set; }

        /// <summary>Episode number (FieldMapping.IndexNumber)</summary>
        public int? IndexNumber { get; set; }

        /// <summary>Chapters (time codes and names) of the episode; null when the source gives none</summary>
        public List<ChapterMark> Chapters { get; set; }

        /// <summary>Secondary facts (tagline, age rating, status of a series…); null when the source gives none</summary>
        public ItemDetails Details { get; set; }
    }

    /// <summary>A chapter of an episode: a time code and a name</summary>
    public class ChapterMark
    {
        /// <summary>Start, in seconds</summary>
        public double Seconds { get; set; }

        /// <summary>End, when the source gives one (Jellyfin has none: it closes the chapter with an extra one, see ChapterParser.WithGaps)</summary>
        public double? EndSeconds { get; set; }

        public string Title { get; set; }
    }

    public class CastMember
    {
        public string Name { get; set; }
        public string Role { get; set; }
        public string Type { get; set; } // "Actor", "Director", "Writer", etc.
        public int? Order { get; set; }

        /// <summary>URL of the person's photo (http/https), shown on their page in Jellyfin</summary>
        public string Image { get; set; }
    }

    public class ImagePreview
    {
        public string Type { get; set; }
        public string Url { get; set; }

        /// <summary>"data:image/jpeg;base64,…" (null when the download failed: see Error)</summary>
        public string DataUri { get; set; }
        public string Error { get; set; }
    }

    public class ImageInfo
    {
        public string Url { get; set; }
        public string Type { get; set; } // "Primary", "Backdrop", "Banner", etc.
        public int? Width { get; set; }
        public int? Height { get; set; }

        /// <summary>A local gallery image kept but never applied as the default of its type (set from the optional "noDefault" field of an images array item)</summary>
        public bool NoDefault { get; set; }
    }

    /// <summary>
    /// An episode of the list returned by EpisodeListEndpoint
    /// </summary>
    public class EpisodeListItem
    {
        public string Id { get; set; }

        /// <summary>Full "prefix-id" key when it is not the list source's prefix + Id (local episode added to an API season)</summary>
        public string Key { get; set; }
        public string Title { get; set; }
        public string Overview { get; set; }
        public DateTime? PremiereDate { get; set; }
        public int? IndexNumber { get; set; }

        /// <summary>Duration of the episode (EpisodeListMapping.Duration) → RunTimeTicks</summary>
        public long? RunTimeTicks { get; set; }

        public string ThumbUrl { get; set; }
        public string PreviewUrl { get; set; }

        /// <summary>Full video (EpisodeListMapping.VideoUrl) for the AutoDownloadVideos option</summary>
        public string VideoUrl { get; set; }

        /// <summary>Overview recognised as a list of tags/genres (VideoFieldMappings.OverviewListTarget): cleared</summary>
        public bool OverviewIsList { get; set; }

        /// <summary>Items of this list</summary>
        public List<string> OverviewItems { get; set; }

        /// <summary>Raw JSON of the element (missing-episodes cache)</summary>
        public string RawJson { get; set; }
    }
}
