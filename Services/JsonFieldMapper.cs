using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Jellyfin.Plugin.CustomMetadata.Api;
using Jellyfin.Plugin.CustomMetadata.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>
    /// Service mapping the JSON fields of your API to Jellyfin objects
    /// Supports nested JSON paths (e.g. "data.info.title")
    /// </summary>
    public class JsonFieldMapper
    {
        private readonly ILogger _logger;

        // A local source only writes the fields the person filled in: a missing path is normal there, not something to warn about.
        // Per call (the mapper is a singleton used by several refreshes at once), hence AsyncLocal.
        private static readonly System.Threading.AsyncLocal<bool> OptionalFields = new System.Threading.AsyncLocal<bool>();

        private static LogLevel MissingLevel => OptionalFields.Value ? LogLevel.Debug : LogLevel.Warning;

        public JsonFieldMapper(ILogger logger)
        {
            _logger = logger;
        }

        /// <summary>
        /// A list of texts read the way the mapping reads tags and genres ("a", "a[].x", "a[].x || b", comma-separated text, and
        /// the item field of a list of objects), without any logging. The dump's coverage screen reads its tags through it.
        /// </summary>
        public List<string> ReadStringList(JsonElement element, string path, string itemField)
        {
            return GetStringArrayValue(element, path, itemField, null);
        }

        /// <summary>
        /// Maps a JSON response to CustomMetadataResponse
        /// </summary>
        /// <param name="jsonDoc">JSON document to map</param>
        /// <param name="mapping">Mapping to use (optional). If null, uses the default VideoFieldMappings</param>
        /// <param name="optionalFields">true for a local source: missing paths are logged at Debug instead of Warning</param>
        public CustomMetadataResponse MapToMetadata(JsonDocument jsonDoc, FieldMapping mapping = null, bool optionalFields = false)
        {
            OptionalFields.Value = optionalFields;
            try
            {
                return MapToMetadataCore(jsonDoc, mapping);
            }
            finally
            {
                OptionalFields.Value = false;
            }
        }

        private CustomMetadataResponse MapToMetadataCore(JsonDocument jsonDoc, FieldMapping mapping)
        {
            _logger.LogInformation("🔄 [JSON MAPPER] ========== Starting JSON mapping ==========");
            
            // Uses the supplied mapping, otherwise the default VideoFieldMappings
            var config = mapping 
                ?? Plugin.Instance?.Configuration?.VideoFieldMappings 
                ?? Plugin.Instance?.Configuration?.FieldMappings 
                ?? new FieldMapping();
            
            _logger.LogDebug("🔄 [JSON MAPPER] Configuration mapping:");
            _logger.LogDebug("  - Title: {TitlePath}", config.Title ?? "(not configured)");
            _logger.LogDebug("  - Overview: {OverviewPath}", config.Overview ?? "(not configured)");
            _logger.LogDebug("  - PremiereDate: {PremiereDatePath}", config.PremiereDate ?? "(not configured)");
            _logger.LogDebug("  - CommunityRating: {RatingPath}", config.CommunityRating ?? "(not configured)");
            _logger.LogDebug("  - Tags: {TagsPath}", config.Tags ?? "(not configured)");
            _logger.LogDebug("  - Genres: {GenresPath}", config.Genres ?? "(not configured)");
            
            var root = jsonDoc.RootElement;

            if (root.ValueKind == JsonValueKind.Array && !(config.Title ?? string.Empty).TrimStart().StartsWith("["))
            {
                _logger.LogWarning("🔄 [JSON MAPPER] ⚠️ The API answered with a list: designate an element with [0] (for example [0].{Example}), otherwise no field is found",
                    string.IsNullOrWhiteSpace(config.Title) ? "title" : config.Title.Split(new[] { JsonPathExtractor.FallbackSeparator }, StringSplitOptions.None)[0].Trim());
            }
            
            // Log of the received JSON (truncated)
            var jsonString = jsonDoc.RootElement.GetRawText();
            var preview = jsonString.Length > 500 ? jsonString.Substring(0, 500) + "..." : jsonString;
            _logger.LogDebug("🔄 [JSON MAPPER] Raw JSON received: {JsonPreview}", preview);

            var response = new CustomMetadataResponse
            {
                Title = GetStringValue(root, config.Title, "Title"),
                Overview = GetStringValue(root, config.Overview, "Overview"),
                PremiereDate = GetDateTimeValue(root, config.PremiereDate, "PremiereDate"),
                CommunityRating = GetFloatValue(root, config.CommunityRating, "CommunityRating"),
                SeriesName = GetStringValue(root, config.SeriesName, "SeriesName"),                Tags = GetStringArrayValue(root, config.Tags, config.TagsItemField, "Tags"),
                Genres = GetStringArrayValue(root, config.Genres, config.GenresItemField, "Genres"),
                Studios = GetStringArrayValue(root, config.Studio, config.TagsItemField, "Studio"),
                Cast = GetCastArray(root, config),
                IndexNumber = GetIntValue(root, config.IndexNumber)
            };

            response.StudioCodes = GetCodes(root, config.StudioCode);
            // One code goes with one name: a comma in that name does not separate two studios
            if (response.StudioCodes.Count == 1 && response.Studios.Count > 1 && GetStringValue(root, config.Studio) is string studio && !string.IsNullOrWhiteSpace(studio))
            {
                response.Studios = new List<string> { studio };
            }

            // HTML entities ("&amp;") → text, before detecting a list-overview
            HtmlText.DecodeInPlace(response);
            if (config.OverviewIsHtml)
            {
                response.Overview = HtmlText.ToPlainText(response.Overview);
            }

            ApplyOverviewList(response, config.OverviewListTarget);
            response.Chapters = GetChapters(root, config, response.Overview);
            response.Details = GetDetails(root, config);

            _logger.LogInformation("✅ [JSON MAPPER] Mapping completed:");
            _logger.LogInformation("  - Title: {Title}", response.Title ?? "(empty)");
            _logger.LogInformation("  - Overview: {Overview}", response.Overview?.Substring(0, Math.Min(50, response.Overview?.Length ?? 0)) + "..." ?? "(empty)");
            _logger.LogInformation("  - PremiereDate: {PremiereDate}", response.PremiereDate?.ToString("yyyy-MM-dd") ?? "(empty)");
            _logger.LogInformation("  - CommunityRating: {Rating}", response.CommunityRating?.ToString() ?? "(empty)");
            _logger.LogInformation("  - Tags: {TagCount} tags", response.Tags?.Count ?? 0);
            if (response.Tags != null && response.Tags.Any())
            {
                _logger.LogInformation("    Tags: [{Tags}]", string.Join(", ", response.Tags));
            }
            _logger.LogInformation("  - Genres: {GenreCount} genres", response.Genres?.Count ?? 0);
            if (response.Genres != null && response.Genres.Any())
            {
                _logger.LogInformation("    Genres: [{Genres}]", string.Join(", ", response.Genres));
            }
            _logger.LogInformation("  - Cast: {CastCount} members", response.Cast?.Count ?? 0);
            _logger.LogInformation("  - IndexNumber: {IndexNumber}", response.IndexNumber?.ToString() ?? "(empty)");

            return response;
        }

        /// <summary>The secondary facts. Most APIs have none of them, so a missing path is not worth a line in the log</summary>
        private ItemDetails GetDetails(JsonElement root, FieldMapping config)
        {
            // A year, a rating or a yes / no is as often a number or a boolean as a text
            string Read(string path) => string.IsNullOrWhiteSpace(path) || !TryNavigateToPath(root, path, out var value) ? null : value.ValueKind switch
            {
                JsonValueKind.String => HtmlText.Decode(value.GetString())?.Trim(),
                JsonValueKind.Number => value.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => null
            };
            string Text(string path) => Read(path) is string text && text.Length > 0 ? text : null;
            // The first alternative that can be understood ("status || finished", when the status is "published"). Each is read with its
            // own path: a yes / no means what the name of its field says
            T First<T>(string path, Func<string, string, T> parse) => JsonPathExtractor.Alternatives(path).Select(p => parse(Read(p), p)).FirstOrDefault(v => v != null);
            var details = ItemDetails.First(new ItemDetails
            {
                OriginalTitle = Text(config.OriginalTitle),
                Tagline = Text(config.Tagline),
                OfficialRating = First(config.OfficialRating, ItemDetails.ParseAge),
                CriticRating = First(config.CriticRating, (text, _) => ItemDetails.ParseCritics(text)),
                SortTitle = Text(config.SortTitle),
                Year = First(config.ProductionYear, (text, _) => ItemDetails.ParseYear(text)),
                EndDate = First(config.EndDate, (text, path) => ItemDetails.ParseEnd(text) ?? GetDateTimeValue(root, path)),
                Status = First(config.Status, ItemDetails.ParseStatus),
                Trailer = First(config.Trailer, (text, _) => ItemDetails.ParseTrailer(text))
            });
            if (details != null)
            {
                _logger.LogInformation("  - Details: status {Status}, year {Year}, age {Age}, critics {Critics}, tagline '{Tagline}'", details.Status, details.Year, details.OfficialRating, details.CriticRating, details.Tagline);
            }

            return details;
        }

        /// <summary>Codes or identifiers at a path: a text, a number, a list of them, or "list[].field"</summary>
        private static List<string> GetCodes(JsonElement root, string path)
        {
            foreach (var alternative in string.IsNullOrWhiteSpace(path) ? Array.Empty<string>() : JsonPathExtractor.Alternatives(path))
            {
                var parts = alternative.Split(new[] { "[]" }, 2, StringSplitOptions.None);
                var field = parts.Length > 1 ? parts[1].TrimStart('.') : string.Empty;
                var codes = JsonPathExtractor.TryGetArray(root, parts[0].TrimEnd('.'), out var entries)
                    ? entries.Select(e => e.ValueKind == JsonValueKind.Object ? JsonPathExtractor.GetString(e, field.Length > 0 ? field : "id") : Scalar(e))
                    : new[] { JsonPathExtractor.TryNavigate(root, alternative, out var value) ? Scalar(value) : null };
                var found = codes.Select(c => c?.Trim()).Where(c => !string.IsNullOrEmpty(c)).ToList();
                if (found.Count > 0)
                {
                    return found;
                }
            }

            return new List<string>();

            static string Scalar(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : value.ValueKind == JsonValueKind.Number ? value.GetRawText() : null;
        }

        /// <summary>The sheet of one studio (null when it has no name)</summary>
        public StudioData MapToStudio(JsonDocument jsonDoc, StudioMapping mapping)
        {
            mapping ??= new StudioMapping();
            string Read(string path) => string.IsNullOrWhiteSpace(path) ? null : HtmlText.Decode(GetStringValue(jsonDoc.RootElement, path))?.Trim();
            var name = Read(mapping.Name);
            var year = System.Text.RegularExpressions.Regex.Match(Read(mapping.Year) ?? string.Empty, @"\b(1[5-9]|20)\d\d\b");
            return string.IsNullOrEmpty(name) ? null : new StudioData
            {
                Name = name,
                Logo = Read(mapping.Logo),
                Overview = HtmlText.ToPlainText(Read(mapping.Overview)),
                Website = Read(mapping.Website),
                Country = Read(mapping.Country),
                Year = year.Success ? int.Parse(year.Value, System.Globalization.CultureInfo.InvariantCulture) : 0
            };
        }

        /// <summary>
        /// PersonEndpoint response → name, photo, bio (HTML entities decoded). Missing name = null
        /// </summary>
        public PersonData MapToPerson(JsonDocument jsonDoc, PersonMapping mapping)
        {
            mapping ??= new PersonMapping();
            var root = jsonDoc.RootElement;
            string Read(string path) => string.IsNullOrWhiteSpace(path) ? null : HtmlText.Decode(GetStringValue(root, path));
            var name = Read(mapping.Name)?.Trim();

            // One value or an array of values at the path
            List<string> ReadMany(string path)
            {
                if (string.IsNullOrWhiteSpace(path)) { return new List<string>(); }
                var many = GetStringArrayValue(root, path);
                if (many.Count == 0 && GetStringValue(root, path) is string single && !string.IsNullOrWhiteSpace(single)) { many.Add(single); }
                return many.Select(v => v?.Trim()).Where(v => !string.IsNullOrEmpty(v)).Distinct().ToList();
            }

            var networks = new List<PersonNetworkValue>();
            foreach (var network in mapping.Networks ?? new List<PersonNetworkMapping>())
            {
                foreach (var value in ReadMany(network?.Path))
                {
                    networks.Add(new PersonNetworkValue { NetworkId = network.NetworkId, Value = HtmlText.Decode(value) });
                }
            }

            // Networks given as a list of {identifier, handle} objects
            var unmapped = new List<string>();
            var listMapping = mapping.NetworkList;
            if (listMapping != null && !string.IsNullOrWhiteSpace(listMapping.ItemsPath) && !string.IsNullOrWhiteSpace(listMapping.KeyPath) && !string.IsNullOrWhiteSpace(listMapping.ValuePath)
                && JsonPathExtractor.TryGetArray(root, listMapping.ItemsPath, out var entries))
            {
                foreach (var entry in entries)
                {
                    var key = JsonPathExtractor.GetString(entry, listMapping.KeyPath)?.Trim();
                    var value = JsonPathExtractor.GetString(entry, listMapping.ValuePath)?.Trim();
                    if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(value))
                    {
                        continue;
                    }

                    var target = (listMapping.Keys ?? new List<PersonNetworkKey>()).FirstOrDefault(k => string.Equals(k?.Key?.Trim(), key, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(k.NetworkId));
                    if (target == null)
                    {
                        unmapped.Add($"{key} = {value}");
                    }
                    else
                    {
                        networks.Add(new PersonNetworkValue { NetworkId = target.NetworkId, Value = HtmlText.Decode(value) });
                    }
                }
            }

            return string.IsNullOrEmpty(name)
                ? null
                : new PersonData
                {
                    Name = name,
                    Photo = GetStringValue(root, mapping.Photo)?.Trim(),
                    Bio = Read(mapping.Bio)?.Trim(),
                    BirthDate = PeopleStore.NormalizeDate(Read(mapping.BirthDate)),
                    DeathDate = PeopleStore.NormalizeDate(Read(mapping.DeathDate)),
                    BirthPlace = Read(mapping.BirthPlace)?.Trim(),
                    Website = PeopleStore.NormalizeWebsite(Read(mapping.Website)),
                    Backdrops = ReadMany(mapping.Backdrops),
                    Networks = networks,
                    UnmappedNetworks = unmapped
                };
        }

        /// <summary>
        /// Overview that is only a list of tags/genres: added to the target list, overview cleared
        /// </summary>
        private void ApplyOverviewList(CustomMetadataResponse response, string target)
        {
            if (!OverviewListDetector.IsEnabled(target))
            {
                return;
            }

            var items = OverviewListDetector.TryParse(response.Overview);
            if (items == null)
            {
                _logger.LogDebug("🏷️ [JSON MAPPER] Overview is regular text, kept as description");
                return;
            }

            var genres = OverviewListDetector.IsGenres(target);
            var list = (genres ? response.Genres : response.Tags) ?? new List<string>();
            foreach (var item in items)
            {
                if (!list.Contains(item, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(item);
                }
            }

            if (genres)
            {
                response.Genres = list;
            }
            else
            {
                response.Tags = list;
            }

            _logger.LogInformation("🏷️ [JSON MAPPER] Overview is a list → moved {Count} items to {Target}: [{Items}] (description cleared)",
                items.Count, genres ? "genres" : "tags", string.Join(", ", items));
            response.Overview = null;
        }

        /// <summary>
        /// Maps a JSON response to a list of images
        /// </summary>
        /// <summary>
        /// Maps the EpisodeListEndpoint response. Returns null if the array is not found
        /// (bad config): not to be confused with an empty array (source with no episode).
        /// </summary>
        public List<EpisodeListItem> MapToEpisodeList(JsonDocument jsonDoc, EpisodeListMapping mapping)
        {
            mapping ??= new EpisodeListMapping();
            var result = new List<EpisodeListItem>();

            if (!JsonPathExtractor.TryGetArray(jsonDoc.RootElement, mapping.ItemsPath, out var items))
            {
                _logger.LogWarning("📃 [EPISODE LIST] ⚠️ No array found at path '{ItemsPath}' (empty = root) - check 'Tableau d'épisodes' mapping", mapping.ItemsPath ?? string.Empty);
                return null;
            }

            foreach (var item in items)
            {
                var id = GetListString(item, mapping.Id);
                if (string.IsNullOrWhiteSpace(id))
                {
                    _logger.LogDebug("📃 [EPISODE LIST] Item without ID at path '{IdPath}' - skipped", mapping.Id);
                    continue;
                }

                var indexText = GetListString(item, mapping.IndexNumber);
                var durationText = GetListString(item, mapping.Duration);
                var duration = DurationParser.Parse(durationText);
                if (durationText != null && duration == null)
                {
                    _logger.LogWarning("📃 [EPISODE LIST] ⚠️ Unrecognized duration '{Duration}' at path '{Path}' for episode {Id} (expected mm:ss, hh:mm:ss, seconds or ISO 8601)",
                        durationText, mapping.Duration, id);
                }

                result.Add(new EpisodeListItem
                {
                    Id = id.Trim(),
                    Title = HtmlText.Decode(GetListString(item, mapping.Title)),
                    Overview = HtmlText.Decode(GetListString(item, mapping.Overview)),
                    PremiereDate = string.IsNullOrWhiteSpace(mapping.PremiereDate) ? null : JsonPathExtractor.GetDateTime(item, mapping.PremiereDate),
                    IndexNumber = int.TryParse(indexText, out var index) ? index : null,
                    RunTimeTicks = duration?.Ticks,
                    ThumbUrl = GetListString(item, mapping.ThumbUrl),
                    PreviewUrl = GetListString(item, mapping.PreviewUrl),
                    VideoUrl = GetListString(item, mapping.VideoUrl),
                    RawJson = item.GetRawText()
                });
            }

            _logger.LogInformation("📃 [EPISODE LIST] Mapped {Count} episodes from {Total} items", result.Count, items.Count);
            return result;
        }

        /// <summary>
        /// Empty path = field ignored (JsonPathExtractor.GetString would return the whole element)
        /// </summary>
        private static string GetListString(JsonElement item, string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            var value = JsonPathExtractor.GetString(item, path, null);
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        /// <param name="optionalFields">true for a local source: missing paths are logged at Debug instead of Warning</param>
        public List<ImageInfo> MapToImages(JsonDocument jsonDoc, FieldMapping mapping = null, bool optionalFields = false)
        {
            OptionalFields.Value = optionalFields;
            try
            {
                return MapToImagesCore(jsonDoc, mapping);
            }
            finally
            {
                OptionalFields.Value = false;
            }
        }

        private List<ImageInfo> MapToImagesCore(JsonDocument jsonDoc, FieldMapping mapping)
        {
            _logger.LogInformation("🖼️ [IMAGE MAPPER] ========== Starting image mapping ==========");
            
            // If no mapping is specified, use the default video mapping
            var config = mapping ?? Plugin.Instance?.Configuration?.VideoFieldMappings ?? new FieldMapping();
            var images = new List<ImageInfo>();

            // Log of the received JSON (preview)
            var jsonString = jsonDoc.RootElement.GetRawText();
            var preview = jsonString.Length > 500 ? jsonString.Substring(0, 500) + "..." : jsonString;
            _logger.LogDebug("🖼️ [IMAGE MAPPER] JSON preview: {JsonPreview}", preview);

            _logger.LogInformation("🖼️ [IMAGE MAPPER] === FULL IMAGE CONFIGURATION ===");
            _logger.LogInformation("🖼️ [IMAGE MAPPER] Direct URLs:");
            _logger.LogInformation("  - PosterUrl: '{PosterUrl}'", config.PosterUrl ?? "(null)");
            _logger.LogInformation("  - BackdropUrl: '{BackdropUrl}'", config.BackdropUrl ?? "(null)");
            _logger.LogInformation("  - ThumbUrl: '{ThumbUrl}'", config.ThumbUrl ?? "(null)");
            _logger.LogInformation("  - LogoUrl: '{LogoUrl}'", config.LogoUrl ?? "(null)");
            _logger.LogInformation("  - BannerUrl: '{BannerUrl}'", config.BannerUrl ?? "(null)");
            _logger.LogInformation("🖼️ [IMAGE MAPPER] Array configuration:");
            _logger.LogInformation("  - ImagesArray: '{ImagesArray}'", config.ImagesArray ?? "(null)");
            _logger.LogInformation("  - ImageUrl: '{ImageUrl}'", config.ImageUrl ?? "(null)");
            _logger.LogInformation("  - ImageType: '{ImageType}'", config.ImageType ?? "(null)");
            _logger.LogInformation("  - ImageWidth: '{ImageWidth}'", config.ImageWidth ?? "(null)");
            _logger.LogInformation("  - ImageHeight: '{ImageHeight}'", config.ImageHeight ?? "(null)");
            _logger.LogInformation("🖼️ [IMAGE MAPPER] === END CONFIGURATION ===");

            try
            {
                var root = jsonDoc.RootElement;

                // 1. Look for direct URLs in the root JSON
                _logger.LogInformation("🖼️ [IMAGE MAPPER] === Step 1: Checking direct image URLs ===");
                AddDirectImageUrl(root, config.PosterUrl, "Primary", images);
                AddDirectImageUrl(root, config.BackdropUrl, "Backdrop", images);
                AddDirectImageUrl(root, config.ThumbUrl, "Thumb", images);
                AddDirectImageUrl(root, config.LogoUrl, "Logo", images);
                AddDirectImageUrl(root, config.BannerUrl, "Banner", images);

                // 2. Look for an images array (if configured)
                _logger.LogInformation("🖼️ [IMAGE MAPPER] === Step 2: Checking images array ===");
                if (!string.IsNullOrWhiteSpace(config.ImagesArray))
                {
                    _logger.LogDebug("🖼️ [IMAGE MAPPER] Step 2: Checking images array at path '{ImagesArray}'", config.ImagesArray);
                    if (TryNavigateToPath(root, config.ImagesArray, out var imagesArrayElement))
                    {
                        if (imagesArrayElement.ValueKind == JsonValueKind.Array)
                        {
                            _logger.LogDebug("🖼️ [IMAGE MAPPER] Found array with {Count} items", imagesArrayElement.GetArrayLength());
                            foreach (var item in imagesArrayElement.EnumerateArray())
                            {
                                var image = new ImageInfo
                                {
                                    Url = GetStringValue(item, config.ImageUrl),
                                    Type = GetStringValue(item, config.ImageType),
                                    Width = GetIntValue(item, config.ImageWidth),
                                    Height = GetIntValue(item, config.ImageHeight),
                                    NoDefault = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("noDefault", out var noDefault) && noDefault.ValueKind == JsonValueKind.True
                                };

                                if (!string.IsNullOrEmpty(image.Url))
                                {
                                    _logger.LogDebug("🖼️ [IMAGE MAPPER] Added image: Type={Type}, Url={Url}", image.Type ?? "(none)", image.Url);
                                    images.Add(image);
                                }
                            }
                        }
                        else
                        {
                            _logger.LogWarning("🖼️ [IMAGE MAPPER] ⚠️ Path '{ImagesArray}' exists but is NOT an array (type: {Type})", 
                                config.ImagesArray, imagesArrayElement.ValueKind);
                        }
                    }
                    else
                    {
                        _logger.Log(MissingLevel, "🖼️ [IMAGE MAPPER] ⚠️ Images array path '{ImagesArray}' NOT FOUND in JSON", config.ImagesArray);
                    }
                }
                else
                {
                    _logger.LogDebug("🖼️ [IMAGE MAPPER] Step 2: Skipped (ImagesArray not configured)");
                }

                // 3. If the root itself is an array (legacy)
                if (root.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in root.EnumerateArray())
                    {
                        var image = new ImageInfo
                        {
                            Url = GetStringValue(item, config.ImageUrl),
                            Type = GetStringValue(item, config.ImageType),
                            Width = GetIntValue(item, config.ImageWidth),
                            Height = GetIntValue(item, config.ImageHeight)
                        };

                        if (!string.IsNullOrEmpty(image.Url))
                        {
                            images.Add(image);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "🖼️ [IMAGE MAPPER] ❌ Error mapping images from JSON: {Message}", ex.Message);
            }

            _logger.LogInformation("✅ [IMAGE MAPPER] Mapping completed: {ImageCount} images found", images.Count);
            if (images.Any())
            {
                foreach (var img in images)
                {
                    _logger.LogInformation("  - Image: Type={Type}, Url={Url}", img.Type ?? "(none)", img.Url);
                }
            }
            else
            {
                _logger.LogWarning("⚠️ [IMAGE MAPPER] No images found - check your JSON and configuration paths");
            }

            return images;
        }

        /// <summary>
        /// Adds a direct image URL if it exists in the JSON
        /// </summary>
        private void AddDirectImageUrl(JsonElement root, string urlPath, string imageType, List<ImageInfo> images)
        {
            _logger.LogDebug("🖼️ [IMAGE MAPPER] Checking {ImageType} at path: '{Path}'", imageType, urlPath ?? "(null)");
            
            if (string.IsNullOrWhiteSpace(urlPath))
            {
                _logger.LogDebug("🖼️ [IMAGE MAPPER] Skipping {ImageType}: path not configured", imageType);
                return;
            }

            var url = GetStringValue(root, urlPath, $"Image-{imageType}");
            if (!string.IsNullOrEmpty(url))
            {
                _logger.LogInformation("🖼️ [IMAGE MAPPER] ✅ FOUND {ImageType} at path '{Path}': {Url}", imageType, urlPath, url);
                images.Add(new ImageInfo
                {
                    Url = url,
                    Type = imageType
                });
            }
            else
            {
                _logger.Log(MissingLevel, "🖼️ [IMAGE MAPPER] ❌ {ImageType} NOT FOUND at path '{Path}'", imageType, urlPath);
            }
        }

        #region Private Methods

        /// <summary>
        /// Gets a string value from a JSON path
        /// Supporte: "title", "data.title", "metadata.info.title"
        /// If path is empty OR the path does not exist in the JSON, returns null
        /// </summary>
        private string GetStringValue(JsonElement element, string path, string fieldName = null)
        {
            // If path is empty, skip the field
            if (string.IsNullOrWhiteSpace(path))
            {
                if (fieldName != null)
                {
                    _logger.LogDebug("🔄 [JSON MAPPER] {FieldName}: path not configured, skipping", fieldName);
                }
                return null;
            }

            // Try to navigate to the path
            if (!TryNavigateToPath(element, path, out var value))
            {
                // The path does not exist in the JSON - normal, returns null
                if (fieldName != null)
                {
                    _logger.Log(MissingLevel, "⚠️ [JSON MAPPER] {FieldName}: path '{Path}' NOT FOUND in JSON", fieldName, path);
                }
                return null;
            }

            var result = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            
            if (fieldName != null)
            {
                if (result != null)
                {
                    var preview = result.Length > 100 ? result.Substring(0, 100) + "..." : result;
                    _logger.LogDebug("✅ [JSON MAPPER] {FieldName}: extracted '{Value}' from path '{Path}'", fieldName, preview, path);
                }
                else
                {
                    _logger.LogWarning("⚠️ [JSON MAPPER] {FieldName}: path '{Path}' exists but value is NOT A STRING (type: {Type})", 
                        fieldName, path, value.ValueKind);
                }
            }
            
            return result;
        }

        /// <summary>
        /// Gets a DateTime value from a JSON path
        /// If path is empty OR the path does not exist in the JSON, returns null
        /// </summary>
        private DateTime? GetDateTimeValue(JsonElement element, string path, string fieldName = null)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                if (fieldName != null)
                {
                    _logger.LogDebug("🔄 [JSON MAPPER] {FieldName}: path not configured, skipping", fieldName);
                }
                return null;
            }

            if (!TryNavigateToPath(element, path, out var value))
            {
                if (fieldName != null)
                {
                    _logger.Log(MissingLevel, "⚠️ [JSON MAPPER] {FieldName}: path '{Path}' NOT FOUND in JSON", fieldName, path);
                }
                return null;
            }

            if (value.ValueKind == JsonValueKind.String)
            {
                var stringValue = value.GetString();
                if (JsonPathExtractor.ParseDate(stringValue) is DateTime date)
                {
                    if (fieldName != null)
                    {
                        _logger.LogDebug("✅ [JSON MAPPER] {FieldName}: extracted date '{Date}' from path '{Path}'", 
                            fieldName, date.ToString("yyyy-MM-dd"), path);
                    }
                    return date;
                }
                else
                {
                    if (fieldName != null)
                    {
                        _logger.LogWarning("⚠️ [JSON MAPPER] {FieldName}: path '{Path}' has value '{Value}' which is NOT A VALID DATE", 
                            fieldName, path, stringValue);
                    }
                }
            }
            else
            {
                if (fieldName != null)
                {
                    _logger.LogWarning("⚠️ [JSON MAPPER] {FieldName}: path '{Path}' exists but value is NOT A STRING (type: {Type})", 
                        fieldName, path, value.ValueKind);
                }
            }

            return null;
        }

        /// <summary>
        /// Gets a float value from a JSON path
        /// If path is empty OR the path does not exist in the JSON, returns null
        /// </summary>
        private float? GetFloatValue(JsonElement element, string path, string fieldName = null)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                if (fieldName != null)
                {
                    _logger.LogDebug("🔄 [JSON MAPPER] {FieldName}: path not configured, skipping", fieldName);
                }
                return null;
            }

            if (!TryNavigateToPath(element, path, out var value))
            {
                if (fieldName != null)
                {
                    _logger.Log(MissingLevel, "⚠️ [JSON MAPPER] {FieldName}: path '{Path}' NOT FOUND in JSON", fieldName, path);
                }
                return null;
            }
            
            if (value.ValueKind == JsonValueKind.Number)
            {
                var result = value.GetSingle();
                if (fieldName != null)
                {
                    _logger.LogDebug("✅ [JSON MAPPER] {FieldName}: extracted number {Value} from path '{Path}'", 
                        fieldName, result, path);
                }
                return result;
            }
            
            if (value.ValueKind == JsonValueKind.String)
            {
                var stringValue = value.GetString();
                if (JsonPathExtractor.ParseNumber(stringValue) is float floatValue)
                {
                    if (fieldName != null)
                    {
                        _logger.LogDebug("✅ [JSON MAPPER] {FieldName}: parsed string '{StringValue}' as number {Value} from path '{Path}'", 
                            fieldName, stringValue, floatValue, path);
                    }
                    return floatValue;
                }
                else
                {
                    if (fieldName != null)
                    {
                        _logger.LogWarning("⚠️ [JSON MAPPER] {FieldName}: path '{Path}' has value '{Value}' which is NOT A VALID NUMBER", 
                            fieldName, path, stringValue);
                    }
                }
            }
            else
            {
                if (fieldName != null)
                {
                    _logger.LogWarning("⚠️ [JSON MAPPER] {FieldName}: path '{Path}' exists but value is NOT A NUMBER or STRING (type: {Type})", 
                        fieldName, path, value.ValueKind);
                }
            }
            
            return null;
        }

        /// <summary>
        /// Gets an int value from a JSON path
        /// If path is empty OR the path does not exist in the JSON, returns null
        /// </summary>
        private int? GetIntValue(JsonElement element, string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            if (!TryNavigateToPath(element, path, out var value))
            {
                return null;
            }
            
            if (value.ValueKind == JsonValueKind.Number)
            {
                // TryGetInt32: "3.0" or an out-of-range number no longer throw
                if (value.TryGetInt32(out var number))
                {
                    return number;
                }

                return value.TryGetDouble(out var real) && real >= int.MinValue && real <= int.MaxValue ? (int)real : null;
            }
            
            if (value.ValueKind == JsonValueKind.String)
            {
                if (int.TryParse(value.GetString(), out var intValue))
                {
                    return intValue;
                }
            }
            
            return null;
        }

        /// <summary>
        /// Gets a string array from a JSON path
        /// Supporte plusieurs formats :
        /// 1. Notation with []: "tagList[].label" → extracts "label" from each element
        /// 2. Tableau de strings: ["tag1", "tag2"]
        /// 3. Array of objects with a separate itemField: tagList + label
        /// 4. String simple: "tag1, tag2"
        /// </summary>
        private List<string> GetStringArrayValue(JsonElement element, string path, string itemField = null, string fieldName = null)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                if (fieldName != null)
                {
                    _logger.LogDebug("🔄 [JSON MAPPER] {FieldName}: path not configured, skipping", fieldName);
                }
                return new List<string>();
            }

            // "a[].x || b" : the first alternative that gives at least one item
            if (path.Contains(JsonPathExtractor.FallbackSeparator))
            {
                var alternatives = JsonPathExtractor.Alternatives(path);
                for (var i = 0; i < alternatives.Length; i++)
                {
                    var items = GetStringArrayValue(element, alternatives[i], itemField, i == alternatives.Length - 1 ? fieldName : null);
                    if (items.Count > 0)
                    {
                        if (fieldName != null)
                        {
                            _logger.LogDebug("🔄 [JSON MAPPER] {FieldName}: fallback - alternative {Index}/{Count} ('{Alternative}') used", fieldName, i + 1, alternatives.Length, alternatives[i]);
                        }

                        return items;
                    }
                }

                return new List<string>();
            }

            // Detection of the array[].field notation
            string arrayPath = path;
            string extractField = itemField;
            
            if (path.Contains("[]"))
            {
                var parts = path.Split(new[] { "[]" }, StringSplitOptions.None);
                arrayPath = parts[0].TrimEnd('.');
                
                if (parts.Length > 1 && !string.IsNullOrWhiteSpace(parts[1]))
                {
                    extractField = parts[1].TrimStart('.');
                }
                
                if (fieldName != null)
                {
                    _logger.LogDebug("🔄 [JSON MAPPER] {FieldName}: detected [] notation - array path: '{ArrayPath}', extract field: '{ExtractField}'", 
                        fieldName, arrayPath, extractField ?? "(none)");
                }
            }

            // Navigation to the array
            if (!TryNavigateToPath(element, arrayPath, out var value))
            {
                if (fieldName != null)
                {
                    _logger.Log(MissingLevel, "⚠️ [JSON MAPPER] {FieldName}: path '{Path}' NOT FOUND in JSON", fieldName, arrayPath);
                }
                return new List<string>();
            }
            
            if (value.ValueKind == JsonValueKind.Array)
            {
                var results = new List<string>();
                
                foreach (var item in value.EnumerateArray())
                {
                    // Cas 1: Tableau de strings simples
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var strValue = item.GetString();
                        if (!string.IsNullOrEmpty(strValue))
                        {
                            results.Add(strValue);
                        }
                    }
                    // Case 2: array of objects - extract a specific field
                    else if (item.ValueKind == JsonValueKind.Object && !string.IsNullOrWhiteSpace(extractField))
                    {
                        var fieldValue = GetStringValue(item, extractField);
                        if (!string.IsNullOrEmpty(fieldValue))
                        {
                            results.Add(fieldValue);
                        }
                    }
                }
                
                if (fieldName != null)
                {
                    if (results.Any())
                    {
                        _logger.LogDebug("✅ [JSON MAPPER] {FieldName}: extracted {Count} items from array at path '{Path}': [{Items}]", 
                            fieldName, results.Count, arrayPath, string.Join(", ", results.Take(10)));
                    }
                    else
                    {
                        _logger.LogWarning("⚠️ [JSON MAPPER] {FieldName}: array at path '{Path}' is EMPTY or items don't match expected format", 
                            fieldName, arrayPath);
                    }
                }
                
                return results;
            }
            
            // Case 3: simple comma-separated string
            if (value.ValueKind == JsonValueKind.String)
            {
                var str = value.GetString();
                if (!string.IsNullOrEmpty(str))
                {
                    var results = str.Split(',')
                        .Select(s => s.Trim())
                        .Where(s => !string.IsNullOrEmpty(s))
                        .ToList();
                    
                    if (fieldName != null)
                    {
                        _logger.LogDebug("✅ [JSON MAPPER] {FieldName}: parsed comma-separated string into {Count} items: [{Items}]", 
                            fieldName, results.Count, string.Join(", ", results));
                    }
                    
                    return results;
                }
            }
            
            if (fieldName != null)
            {
                _logger.LogWarning("⚠️ [JSON MAPPER] {FieldName}: path '{Path}' exists but value is NOT AN ARRAY or STRING (type: {Type})", 
                    fieldName, arrayPath, value.ValueKind);
            }
            
            return new List<string>();
        }

        /// <summary>
        /// Gets a cast array from a JSON path
        /// If path is empty OR the path does not exist in the JSON, returns an empty list
        /// </summary>
        /// <summary>
        /// Chapters of an episode. The path may designate a list of objects ({time, title}), a list of "12:34 Title" texts or a
        /// multi-line text; the time can be text ("12:34", "1:02:03", "6m12s") or a number (seconds, or milliseconds when the source says so).
        /// Without a chapters field, the synopsis can be read instead (option). Null when there are none.
        /// </summary>
        private List<ChapterMark> GetChapters(JsonElement root, FieldMapping config, string overview)
        {
            var marks = new List<ChapterMark>();
            var milliseconds = string.Equals(config.ChapterTimeUnit, "milliseconds", StringComparison.OrdinalIgnoreCase);

            double? Time(JsonElement item, string path)
            {
                if (string.IsNullOrWhiteSpace(path) || !TryNavigateToPath(item, path, out var t))
                {
                    return null;
                }

                if (t.ValueKind == JsonValueKind.Number && t.TryGetDouble(out var n))
                {
                    return n >= 0 && n <= 24 * 3600 * (milliseconds ? 1000 : 1) ? (milliseconds ? n / 1000 : n) : (double?)null;
                }

                return t.ValueKind == JsonValueKind.String ? ChapterParser.ParseSeconds(t.GetString(), milliseconds) : null;
            }

            if (!string.IsNullOrWhiteSpace(config.ChaptersArray) && TryNavigateToPath(root, config.ChaptersArray, out var list))
            {
                if (list.ValueKind == JsonValueKind.String)
                {
                    marks.AddRange(ChapterParser.ParseLines(list.GetString(), false));
                }
                else if (list.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in list.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            marks.AddRange(ChapterParser.ParseLines(item.GetString(), false));
                        }
                        else if (item.ValueKind == JsonValueKind.Object && Time(item, config.ChapterTime) is double seconds)
                        {
                            marks.Add(new ChapterMark { Seconds = seconds, EndSeconds = Time(item, config.ChapterEnd), Title = HtmlText.Decode(GetStringValue(item, config.ChapterTitle)) });
                        }
                    }
                }
            }

            if (marks.Count == 0 && config.ChaptersFromOverview)
            {
                var fromText = ChapterParser.ParseLines(overview, false);
                if (fromText.Count >= 2)
                {
                    marks.AddRange(fromText);
                }
            }

            marks = ChapterParser.Normalize(marks);
            if (marks.Count > 0)
            {
                _logger.LogInformation("🔄 [JSON MAPPER] 🕒 {Count} chapter(s) found", marks.Count);
            }

            return marks.Count > 0 ? marks : null;
        }

        private List<CastMember> GetCastArray(JsonElement element, FieldMapping config)
        {
            if (string.IsNullOrWhiteSpace(config.Cast))
            {
                return new List<CastMember>();
            }

            if (!TryNavigateToPath(element, config.Cast, out var value))
            {
                return new List<CastMember>();
            }
            
            if (value.ValueKind == JsonValueKind.Array)
            {
                return value.EnumerateArray()
                    // A list of plain names is a cast too
                    .Select(castElement => castElement.ValueKind == JsonValueKind.String ? new CastMember { Name = castElement.GetString()?.Trim() } : new CastMember
                    {
                        Name = GetStringValue(castElement, config.CastName),
                        Role = GetStringValue(castElement, config.CastRole),
                        Type = GetStringValue(castElement, config.CastType),
                        Order = GetIntValue(castElement, config.CastOrder),
                        Image = string.IsNullOrWhiteSpace(config.CastImage) ? null : GetStringValue(castElement, config.CastImage)
                    })
                    .Where(c => !string.IsNullOrEmpty(c.Name))
                    .ToList();
            }
            
            return new List<CastMember>();
        }

        /// <summary>
        /// Navigates a JSON object following a path
        /// Exemples:
        /// - "title" → element["title"]
        /// - "data.title" → element["data"]["title"]
        /// - "metadata.info.title" → element["metadata"]["info"]["title"]
        /// </summary>
        /// <returns>true if the path exists, false otherwise</returns>
        private bool TryNavigateToPath(JsonElement element, string path, out JsonElement result)
            => JsonPathExtractor.TryNavigate(element, path, out result);

        /// <summary>
        /// Legacy version for compatibility (throws exceptions)
        /// </summary>
        [Obsolete("Use TryNavigateToPath instead")]
        private JsonElement NavigateToPath(JsonElement element, string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("Path cannot be null or empty");
            }

            var parts = path.Split('.');
            var current = element;

            foreach (var part in parts)
            {
                if (current.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidOperationException($"Cannot navigate to '{part}' - current element is not an object");
                }

                if (!current.TryGetProperty(part, out var next))
                {
                    throw new KeyNotFoundException($"Property '{part}' not found in JSON");
                }

                current = next;
            }

            return current;
        }

        #endregion
    }
}
