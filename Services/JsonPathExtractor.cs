using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>
    /// JSON value extractor using dot notation
    /// Exemples :
    /// - "title" → root.title
    /// - "data.video.name" → root.data.video.name
    /// - "metadata.tags" → root.metadata.tags
    /// - "title || name" → title, or name when title is missing, null or empty
    /// - "[0].name" → name of the first element of a root list; "results[0].name" → of the first element of "results"
    /// - "\"FR-16\"" → a fixed value, the same for every element; "rating || \"FR-16\"" → when the API gives none
    /// </summary>
    public static class JsonPathExtractor
    {
        /// <summary>
        /// Extracts a string value from a JSON path
        /// </summary>
        public static string GetString(JsonElement root, string path, string defaultValue = "")
        {
            try
            {
                var element = NavigateToElement(root, path);
                if (element.HasValue)
                {
                    return element.Value.ValueKind == JsonValueKind.String 
                        ? element.Value.GetString() 
                        : element.Value.ToString();
                }
            }
            catch
            {
                // If the path does not exist, return the default value
            }

            return defaultValue;
        }

        /// <summary>
        /// Extracts an int value from a JSON path
        /// </summary>
        public static int? GetInt(JsonElement root, string path)
        {
            try
            {
                var element = NavigateToElement(root, path);
                if (element.HasValue && element.Value.ValueKind == JsonValueKind.Number)
                {
                    return element.Value.GetInt32();
                }
            }
            catch
            {
                // Ignore parsing errors
            }

            return null;
        }

        /// <summary>
        /// Extracts a float value from a JSON path
        /// </summary>
        public static float? GetFloat(JsonElement root, string path)
        {
            try
            {
                var element = NavigateToElement(root, path);
                if (element.HasValue && element.Value.ValueKind == JsonValueKind.Number)
                {
                    return element.Value.GetSingle();
                }
            }
            catch
            {
                // Ignore parsing errors
            }

            return null;
        }

        private static readonly Regex DayMonthYear = new Regex(@"^\d{1,2}[/.\-]\d{1,2}[/.\-]\d{4}\b", RegexOptions.Compiled);
        private static readonly string[] DayFirst =
        {
            "d/M/yyyy", "d.M.yyyy", "d-M-yyyy", "d/M/yyyy H:mm", "d.M.yyyy H:mm", "d-M-yyyy H:mm", "d/M/yyyy H:mm:ss", "d.M.yyyy H:mm:ss", "d-M-yyyy H:mm:ss"
        };

        /// <summary>
        /// A date written by an API, in UTC like every date Jellyfin keeps: "2024-04-03" is the 3rd wherever the server is (a date
        /// without a time zone, taken as local time, was stored as the evening of the 2nd in Paris).
        /// Jellyfin's display language only decides where the text does not say: "03/04/2024", the 3 April or the 4 March.
        /// </summary>
        public static DateTime? ParseDate(string text)
        {
            const DateTimeStyles Utc = DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces;
            text = text?.Trim();
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }

            var ambiguous = DayMonthYear.IsMatch(text);
            var display = Plugin.Instance?.DisplayCulture ?? CultureInfo.InvariantCulture;
            if (DateTime.TryParse(text, ambiguous ? display : CultureInfo.InvariantCulture, Utc, out var date)
                || DateTime.TryParse(text, ambiguous ? CultureInfo.InvariantCulture : display, Utc, out date)
                || DateTime.TryParseExact(text, DayFirst, CultureInfo.InvariantCulture, Utc, out date))
            {
                return date;
            }

            return null;
        }

        /// <summary>A number written as text by an API: "8.5" or "8,5", whatever the server's language</summary>
        public static float? ParseNumber(string text)
        {
            text = text?.Trim() ?? string.Empty;
            if (text.Contains(',') && !text.Contains('.') && text.IndexOf(',') == text.LastIndexOf(','))
            {
                text = text.Replace(',', '.');
            }

            return float.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var number) ? number : null;
        }

        /// <summary>
        /// Extracts a date from a JSON path
        /// </summary>
        public static DateTime? GetDateTime(JsonElement root, string path)
        {
            try
            {
                var element = NavigateToElement(root, path);
                if (element.HasValue && element.Value.ValueKind == JsonValueKind.String)
                {
                    return ParseDate(element.Value.GetString());
                }
            }
            catch
            {
                // Ignore parsing errors
            }

            return null;
        }

        /// <summary>
        /// Extracts a string array from a JSON path
        /// </summary>
        public static List<string> GetStringArray(JsonElement root, string path)
        {
            var result = new List<string>();

            try
            {
                var element = NavigateToElement(root, path);
                if (element.HasValue && element.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in element.Value.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            result.Add(item.GetString());
                        }
                        else
                        {
                            result.Add(item.ToString());
                        }
                    }
                }
            }
            catch
            {
                // Return an empty list on error
            }

            return result;
        }

        /// <summary>
        /// Extracts an object array from a JSON path
        /// </summary>
        public static List<JsonElement> GetObjectArray(JsonElement root, string path)
        {
            var result = new List<JsonElement>();

            try
            {
                var element = NavigateToElement(root, path);
                if (element.HasValue && element.Value.ValueKind == JsonValueKind.Array)
                {
                    result.AddRange(element.Value.EnumerateArray());
                }
            }
            catch
            {
                // Return an empty list on error
            }

            return result;
        }

        /// <summary>
        /// Like GetObjectArray, but tells "empty array" (true) from "path missing / not an array" (false)
        /// Empty path = the root
        /// </summary>
        public static bool TryGetArray(JsonElement root, string path, out List<JsonElement> items)
        {
            items = new List<JsonElement>();
            var element = NavigateToElement(root, path);
            if (!element.HasValue || element.Value.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            items.AddRange(element.Value.EnumerateArray());
            return true;
        }

        /// <summary>
        /// The single place that follows a path ("a.b.c", with positions "[0]" / "items[0]"). False when the path is
        /// empty or does not exist; JsonFieldMapper uses it too, so every mapped field reads lists the same way.
        /// </summary>
        public static bool TryNavigate(JsonElement root, string path, out JsonElement result)
        {
            result = default;
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            var element = NavigateToElement(root, path);
            if (!element.HasValue)
            {
                return false;
            }

            result = element.Value;
            return true;
        }

        // "name", "name[0]", "[0]" or "name[0][1]": a property (optional) followed by one or more array positions
        private static readonly System.Text.RegularExpressions.Regex IndexedPart =
            new System.Text.RegularExpressions.Regex(@"^(?<name>[^\[\]]*)(?<idx>(\[\d+\])+)$", System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>Separates alternative paths: the first one that exists and is not empty wins ("title || name")</summary>
        public const string FallbackSeparator = "||";

        /// <summary>The alternatives of a path ("a || b" → a, b); a path without "||" gives itself</summary>
        public static string[] Alternatives(string path)
        {
            return (path ?? string.Empty).Split(new[] { FallbackSeparator }, StringSplitOptions.None)
                .Select(p => p.Trim())
                .Where(p => p.Length > 0)
                .ToArray();
        }

        /// <summary>A value worth using: not null, not an empty or blank text, not an empty list</summary>
        public static bool IsUsable(JsonElement value)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.Null:
                case JsonValueKind.Undefined:
                    return false;
                case JsonValueKind.String:
                    return !string.IsNullOrWhiteSpace(value.GetString());
                case JsonValueKind.Array:
                    return value.GetArrayLength() > 0;
                default:
                    return true;
            }
        }

        /// <summary>
        /// Walks the JSON tree following the path. "a || b || c" is a fallback: the first alternative that exists
        /// and is not null / empty is used (a path without "||" is returned as it is, even if empty). Besides "a.b.c",
        /// a position in a list is written "[0]" (first element of the root list) or "items[0]" (first element of the
        /// list "items"), so "[0].name", "results[0].user.name" and "data.items[1].tags" work. "[]" (all the elements)
        /// is not handled here: the callers that accept it split the path before.
        /// </summary>
        private static JsonElement? NavigateToElement(JsonElement root, string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return root;
            }

            if (path.Contains(FallbackSeparator))
            {
                foreach (var alternative in Alternatives(path))
                {
                    var found = NavigateSingle(root, alternative);
                    if (found.HasValue && IsUsable(found.Value))
                    {
                        return found;
                    }
                }

                return null;
            }

            return NavigateSingle(root, path);
        }

        private static JsonElement? NavigateSingle(JsonElement root, string path)
        {
            var written = path.Trim();
            if (written.Length > 2 && written[0] == '"' && written[^1] == '"')
            {
                return JsonSerializer.SerializeToElement(written.Substring(1, written.Length - 2));
            }

            JsonElement current = root;
            foreach (var part in path.Split('.'))
            {
                var indexed = IndexedPart.Match(part);
                var name = indexed.Success ? indexed.Groups["name"].Value : part;

                if (name.Length > 0)
                {
                    if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(name, out var next))
                    {
                        return null;
                    }

                    current = next;
                }

                if (!indexed.Success)
                {
                    continue;
                }

                foreach (System.Text.RegularExpressions.Capture position in indexed.Groups["idx"].Captures)
                {
                    var text = position.Value.Trim('[', ']');
                    if (current.ValueKind != JsonValueKind.Array || !int.TryParse(text, out var index) || index >= current.GetArrayLength())
                    {
                        return null;
                    }

                    current = current[index];
                }
            }

            return current;
        }
    }
}
