using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>
    /// Messages to the administrator's own channel (Discord, ntfy, or any address that takes JSON): new missing episodes,
    /// downloads, a source that stops answering. Off until an address is set. Sending never delays or breaks the caller.
    /// The address is a secret (a Discord webhook lets anyone post): it is never logged.
    /// </summary>
    public class NotificationService : IHostedService
    {
        public const string Discord = "discord";
        public const string Ntfy = "ntfy";
        public const string Json = "json";
        private const int MaxNames = 8;

        private readonly IHttpClientFactory _clients;
        private readonly ILogger<NotificationService> _logger;

        public NotificationService(IHttpClientFactory clients, ILogger<NotificationService> logger)
        {
            _clients = clients;
            _logger = logger;
        }

        private static PluginConfiguration Config => Plugin.Instance?.Configuration;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            SourceHealth.Changed += OnSourceChanged;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            SourceHealth.Changed -= OnSourceChanged;
            return Task.CompletedTask;
        }

        private void OnSourceChanged(SourceHealthEntry source, bool down)
        {
            if (Config?.NotifySourceDown != true)
            {
                return;
            }

            Post(down ? "Source en panne : " + source.Name : "Source rétablie : " + source.Name,
                down ? "La source ne répond plus (" + source.LastError + "). Les nouveaux médias ne sont pas enrichis en attendant." : "La source répond de nouveau.");
        }

        /// <summary>Episodes that were not in the previous report. The first analysis has nothing to compare with: no message.</summary>
        public void MissingEpisodes(MissingEpisodesReport before, MissingEpisodesReport after)
        {
            if (Config?.NotifyMissing != true || before == null || after == null)
            {
                return;
            }

            // A season unreachable last time (no list) or seen for the first time brings its whole list at once: not news
            var known = before.Seasons.Where(s => string.IsNullOrEmpty(s.Error)).GroupBy(s => s.SeasonId).ToDictionary(
                g => g.Key, g => g.SelectMany(s => s.Missing.Concat(s.Ignored)).Select(e => e.Id).ToHashSet(StringComparer.OrdinalIgnoreCase));
            var added = after.Seasons.Where(s => known.ContainsKey(s.SeasonId))
                .SelectMany(s => s.Missing.Where(e => !known[s.SeasonId].Contains(e.Id)).Select(e => s.SeriesName + " · " + e.Title))
                .ToList();
            if (added.Count > 0)
            {
                Post(added.Count == 1 ? "Un nouvel épisode manquant" : added.Count + " nouveaux épisodes manquants", Names(added));
            }
        }

        public void Downloads(IReadOnlyCollection<string> done, IReadOnlyCollection<string> failed)
        {
            if (Config?.NotifyDownloads != true || done.Count + failed.Count == 0)
            {
                return;
            }

            var title = done.Count == 0 ? "Téléchargements en échec : " + failed.Count
                : "Téléchargements terminés : " + done.Count + (failed.Count > 0 ? ", en échec : " + failed.Count : string.Empty);
            Post(title, (done.Count > 0 ? Names(done) : string.Empty) + (failed.Count > 0 ? (done.Count > 0 ? "\n\n" : string.Empty) + "En échec :\n" + Names(failed) : string.Empty));
        }

        private static string Names(IReadOnlyCollection<string> names)
            => string.Join("\n", names.Take(MaxNames).Select(n => "• " + n)) + (names.Count > MaxNames ? "\n… et " + (names.Count - MaxNames) + " de plus" : string.Empty);

        private void Post(string title, string text)
        {
            var config = Config;
            if (string.IsNullOrEmpty(config?.NotificationType) || string.IsNullOrWhiteSpace(config.NotificationUrl))
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                var error = await SendAsync(config.NotificationType, config.NotificationUrl, config.NotificationToken, title, text, CancellationToken.None);
                if (error == null)
                {
                    _logger.LogInformation("🔔 [NOTIFY] Sent through {Type}: {Title}", config.NotificationType, title);
                }
                else
                {
                    _logger.LogWarning("🔔 [NOTIFY] ⚠️ Not sent through {Type}: {Error}", config.NotificationType, error);
                }
            });
        }

        /// <summary>Sends one message. Returns null, or why it was not accepted (French, shown on the settings page).</summary>
        public async Task<string> SendAsync(string type, string url, string token, string title, string text, CancellationToken cancellationToken)
        {
            if (!Uri.TryCreate((url ?? string.Empty).Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return "L'adresse n'est pas une URL http ou https.";
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, uri);
            switch (type)
            {
                case Discord:
                    // 2000 characters at most; no mention is ever triggered by an episode title
                    var content = "**" + title + "**\n" + text;
                    request.Content = JsonBody(new { content = content.Length > 1900 ? content.Substring(0, 1900) + "…" : content, allowed_mentions = new { parse = Array.Empty<string>() } });
                    break;
                case Ntfy:
                    request.Content = new StringContent(text, Encoding.UTF8, "text/plain");
                    // Headers are ASCII: ntfy reads the RFC 2047 form
                    request.Headers.TryAddWithoutValidation("Title", "=?UTF-8?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(title)) + "?=");
                    break;
                case Json:
                    // "title"/"message" for Gotify and home automation, "text" for Slack and Mattermost
                    request.Content = JsonBody(new { title, message = text, text = title + "\n" + text });
                    break;
                default:
                    return "Type de notification inconnu.";
            }

            if (!string.IsNullOrWhiteSpace(token))
            {
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token.Trim());
            }

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                using var response = await _clients.CreateClient().SendAsync(request, timeout.Token);
                return response.IsSuccessStatusCode ? null : "Le service a répondu HTTP " + (int)response.StatusCode + ".";
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return "Le service n'a pas répondu en 15 secondes.";
            }
            catch (HttpRequestException ex)
            {
                return "Service injoignable : " + ex.Message;
            }
        }

        private static StringContent JsonBody(object value) => new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");
    }
}
