using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.CustomMetadata.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Providers;

namespace Jellyfin.Plugin.CustomMetadata.Providers
{
    /// <summary>Link to the web site of a studio on its page in Jellyfin (which has no field for it)</summary>
    public class StudioUrlProvider : IExternalUrlProvider
    {
        private readonly StudioStore _studios;

        public StudioUrlProvider(StudioStore studios)
        {
            _studios = studios;
        }

        /// <inheritdoc />
        public string Name => "Site officiel";

        /// <inheritdoc />
        public IEnumerable<string> GetExternalUrls(BaseItem item)
        {
            var website = item is MediaBrowser.Controller.Entities.Studio ? _studios.FindByName(item.Name)?.Website : null;
            return website == null ? Enumerable.Empty<string>() : new[] { website };
        }
    }
}
