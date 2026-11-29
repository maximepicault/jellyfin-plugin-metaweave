using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.CustomMetadata.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model;
using MediaBrowser.Model.MediaSegments;

namespace Jellyfin.Plugin.CustomMetadata.Providers
{
    /// <summary>
    /// Gives Jellyfin the "Intro" segment of the episodes covered by an intro clip (skip button or automatic skip,
    /// as each user's playback settings say). Registered by PluginServiceRegistrator, not found by reflection.
    /// Jellyfin calls it from its "Media Segment Scan" task and when the plugin applies a result.
    /// </summary>
    public class IntroSegmentProvider : IMediaSegmentProvider
    {
        private readonly IntroService _intros;

        public IntroSegmentProvider(IntroService intros)
        {
            _intros = intros;
        }

        public string Name => IntroService.SegmentProviderName;

        // Every episode, covered or not: an empty answer is what removes the segment of a clip that was deleted
        public ValueTask<bool> Supports(BaseItem item) => ValueTask.FromResult(item is Episode);

        /// <summary>A failed detection throws: Jellyfin then keeps the segments it already has</summary>
        public async Task<IReadOnlyList<MediaSegmentDto>> GetMediaSegments(MediaSegmentGenerationRequest request, CancellationToken cancellationToken)
        {
            var intro = await _intros.IntroOfAsync(request.ItemId, cancellationToken);
            if (intro == null)
            {
                return Array.Empty<MediaSegmentDto>();
            }

            return new[]
            {
                new MediaSegmentDto
                {
                    Id = Guid.NewGuid(),
                    ItemId = request.ItemId,
                    Type = MediaSegmentType.Intro,
                    StartTicks = TimeSpan.FromSeconds(intro.Value.Start).Ticks,
                    EndTicks = TimeSpan.FromSeconds(intro.Value.End).Ticks
                }
            };
        }

        public Task CleanupExtractedData(Guid itemId, CancellationToken cancellationToken)
        {
            _intros.Forget(itemId);
            return Task.CompletedTask;
        }
    }
}
