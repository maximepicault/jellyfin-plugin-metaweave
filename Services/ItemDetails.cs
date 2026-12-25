using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>
    /// The secondary facts Jellyfin shows on the page of an element: original title, tagline, age rating, critics, order, and for a
    /// series its status, years and trailer. They travel as ONE object through every merge (several tags in a file, local data over
    /// an API, a source that does not answer), property by property: a fact added here cannot be forgotten on the way.
    /// </summary>
    public class ItemDetails
    {
        private static readonly PropertyInfo[] Facts = typeof(ItemDetails).GetProperties(BindingFlags.Public | BindingFlags.Instance);

        public string OriginalTitle { get; set; }

        public string Tagline { get; set; }

        /// <summary>Age rating, as Jellyfin's parental control reads it: "16", "TV-MA", "FR-12"</summary>
        public string OfficialRating { get; set; }

        /// <summary>Critics' rating, out of 100</summary>
        public float? CriticRating { get; set; }

        /// <summary>What the element is sorted by instead of its title (or of its number, for a season)</summary>
        public string SortTitle { get; set; }

        /// <summary>First year, when it is not the one of the release date (see Apply)</summary>
        public int? Year { get; set; }

        /// <summary>Series: the last broadcast</summary>
        public DateTime? EndDate { get; set; }

        /// <summary>Series: running, ended, or announced</summary>
        public SeriesStatus? Status { get; set; }

        /// <summary>Series and films: a YouTube address, the only one jellyfin-web can play (see PreviewMapper)</summary>
        public string Trailer { get; set; }

        /// <summary>Fact by fact, the first of {parts} that has it; null when none has any</summary>
        public static ItemDetails First(params ItemDetails[] parts)
        {
            var result = new ItemDetails();
            var any = false;
            foreach (var fact in Facts)
            {
                var value = parts.Where(p => p != null).Select(p => fact.GetValue(p)).FirstOrDefault(v => v != null);
                fact.SetValue(result, value);
                any |= value != null;
            }

            return any ? result : null;
        }

        /// <summary>What the library holds, to give back when a source does not answer (KnownMetadata)</summary>
        public static ItemDetails Of(BaseItem item) => First(new ItemDetails
        {
            OriginalTitle = Text(item.OriginalTitle),
            Tagline = Text(item.Tagline),
            OfficialRating = Text(item.OfficialRating),
            CriticRating = item.CriticRating,
            SortTitle = Text(item.ForcedSortName),
            Year = item is Series or Movie ? item.ProductionYear : null,
            EndDate = item is Series ? item.EndDate : null,
            Status = (item as Series)?.Status,
            Trailer = Text(TrailerOf(item))
        });

        // Shown while the trailer plays. It ends with a word joiner, which nobody sees and no other provider writes: an element also holds
        // the trailers of TMDb or of an NFO file, and only ours may be taken off
        private const string TrailerName = "Bande-annonce\u2060";

        /// <summary>The trailer a source of this plugin gave</summary>
        public static string TrailerOf(BaseItem item) => item.RemoteTrailers?.FirstOrDefault(t => t.Name == TrailerName)?.Url;

        /// <summary>
        /// Jellyfin puts the trailer of a refresh in front of those the element had: the one a source has replaced would play after it
        /// for ever. Returns whether one left.
        /// </summary>
        public static bool DropFormerTrailers(BaseItem item)
        {
            var kept = (item.RemoteTrailers ?? Array.Empty<MediaUrl>()).Where(t => t.Name != TrailerName || t.Url == TrailerOf(item)).ToArray();
            if (kept.Length == (item.RemoteTrailers?.Count ?? 0))
            {
                return false;
            }

            item.RemoteTrailers = kept;
            return true;
        }

        /// <summary>
        /// Writes the facts on the item a provider returns. {details} may be null: a series and a film still take the year of their date.
        /// {held} is what Jellyfin knew when it asked: a year that is not the one of the date it held was written elsewhere (in the name
        /// of the folder, by hand, by another provider) and stays, when the source gives none itself.
        /// </summary>
        public static void Apply(ItemDetails details, BaseItem item, ItemLookupInfo held)
        {
            details ??= new ItemDetails();
            item.OriginalTitle = details.OriginalTitle ?? item.OriginalTitle;
            item.Tagline = details.Tagline ?? item.Tagline;
            item.OfficialRating = details.OfficialRating ?? item.OfficialRating;
            item.CriticRating = details.CriticRating ?? item.CriticRating;
            if (details.SortTitle != null)
            {
                item.ForcedSortName = details.SortTitle;
            }

            if (item is Series or Movie)
            {
                item.ProductionYear = details.Year ?? (held.Year != held.PremiereDate?.Year ? held.Year : null) ?? item.PremiereDate?.Year;
                if (details.Trailer != null)
                {
                    item.RemoteTrailers = new[] { new MediaUrl { Url = details.Trailer, Name = TrailerName } };
                }
            }

            if (item is Series series)
            {
                series.EndDate = details.EndDate;
                // An end in the past says it is over, for a source that gives no status
                series.Status = details.Status ?? (details.EndDate < DateTime.UtcNow ? SeriesStatus.Ended : null);
            }
        }

        // ---- Reading what an API writes -------------------------------------------------------------------------

        // Words of a status, without accents. The first list that has the word wins
        private static readonly (SeriesStatus Status, string[] Words)[] StatusWords =
        {
            (SeriesStatus.Unreleased, new[] { "unreleased", "upcoming", "planned", "announced", "not yet aired", "not yet released", "coming soon", "in production", "post production", "scheduled", "tba", "a venir", "annonce", "annoncee", "bientot", "prochainement", "en preparation", "en production" }),
            (SeriesStatus.Ended, new[] { "ended", "end", "finished", "complete", "completed", "canceled", "cancelled", "closed", "archived", "inactive", "discontinued", "stopped", "over", "termine", "terminee", "fini", "finie", "complet", "annule", "annulee", "arrete", "arretee", "archive", "archivee", "inactif", "clos", "close" }),
            (SeriesStatus.Continuing, new[] { "continuing", "returning", "returning series", "ongoing", "on going", "airing", "currently airing", "current", "running", "releasing", "publishing", "active", "live", "in progress", "en cours", "actif", "en diffusion" })
        };

        // The name of a yes / no that tells a status: whole words ("pending" is no "end"), and their opposite ("unfinished", "inactive")
        private static readonly Regex StatusName = new Regex(
            @"\b(?:is ?|has ?|was ?|est ?|a )?(?<not>not (?:yet )?|non |no longer |pas |un|in|dis)?(?:(?<over>end(?:ed|s)?\b|over\b|finish|complet|cancel|clos|archiv|termin|fini|annul|stop)|ongoing|on going|activ|actif|airing|running|continu|current|live\b|en cours)",
            RegexOptions.Compiled);

        /// <summary>
        /// Status of a series, in English or French, or a yes / no whose field, the last name of {path}, says what it means
        /// ("finished": true, "isActive": false). Anything else is no status: "published" says nothing about the series.
        /// </summary>
        public static SeriesStatus? ParseStatus(string text, string path)
        {
            var word = Plain(text);
            if (word is "true" or "false")
            {
                if (StatusName.Match(Plain((path ?? string.Empty).Split('.').Last())) is not { Success: true } said) { return null; }

                var over = said.Groups["over"].Success != said.Groups["not"].Success;
                return over == (word == "true") ? SeriesStatus.Ended : SeriesStatus.Continuing;
            }

            foreach (var (status, words) in StatusWords)
            {
                if (words.Contains(word))
                {
                    return status;
                }
            }

            return null;
        }

        /// <summary>
        /// Age rating. A bare age stays a number for the parental control ("-16", "16+", "16 ans" → "16"); a yes / no such as "adult"
        /// or "nsfw" means 18. The other ratings are kept as they are written.
        /// </summary>
        public static string ParseAge(string text, string path)
        {
            text = Text(text);
            if (text == null)
            {
                return null;
            }

            if (bool.TryParse(text, out var flagged))
            {
                return flagged && Regex.IsMatch(Plain(path), "adult|nsfw|explicit|mature") ? "18" : null;
            }

            var age = Regex.Match(text, @"^[-–+]?\s*(\d{1,2})\s*(\+|ans?|years?)?$", RegexOptions.IgnoreCase);
            return age.Success ? age.Groups[1].Value : text;
        }

        /// <summary>Out of 100: "82%", 82, or 8.2 when the source counts out of 10</summary>
        public static float? ParseCritics(string text)
        {
            text = Text(text);
            if (text == null)
            {
                return null;
            }

            var percent = text.EndsWith('%');
            var number = JsonPathExtractor.ParseNumber(text.TrimEnd('%', ' '));
            number = number is > 0 and <= 10 && !percent ? number * 10 : number;
            return number is > 0 and <= 100 ? MathF.Round(number.Value) : null;
        }

        /// <summary>The year in "2019", "2019-04-03" or "Printemps 2019"</summary>
        public static int? ParseYear(string text)
        {
            var year = Regex.Match(text ?? string.Empty, @"\b(18|19|20|21)\d\d\b");
            return year.Success ? int.Parse(year.Value, CultureInfo.InvariantCulture) : null;
        }

        /// <summary>A date, or a year alone: its last day</summary>
        public static DateTime? ParseEnd(string text)
            => Regex.IsMatch(text?.Trim() ?? string.Empty, @"^\d{4}$")
                ? (ParseYear(text) is int year ? new DateTime(year, 12, 31, 0, 0, 0, DateTimeKind.Utc) : null)
                : JsonPathExtractor.ParseDate(text);

        private static readonly Regex YouTube = new Regex(@"^(?:https?://)?(?:www\.|m\.)?(?:youtube(?:-nocookie)?\.com/(?:watch\?(?:.*&)?v=|embed/|shorts/)|youtu\.be/)(?<id>[\w-]{11})", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Address of a YouTube video written the way jellyfin-web plays it, or null for anything else</summary>
        public static string ParseTrailer(string text)
        {
            var match = YouTube.Match(text?.Trim() ?? string.Empty);
            return match.Success ? "https://www.youtube.com/watch?v=" + match.Groups["id"].Value : null;
        }

        private static string Text(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        // Lower case, no accent, words separated by one space: "Not_Yet-Aired" → "not yet aired", "isActive" → "is active"
        private static string Plain(string value)
        {
            var spaced = Regex.Replace(value ?? string.Empty, "(?<=[a-z])(?=[A-Z])", " ").Normalize(NormalizationForm.FormD);
            var kept = new string(spaced.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray());
            return Regex.Replace(kept, @"[\s_\-]+", " ").Trim().ToLowerInvariant();
        }
    }
}
