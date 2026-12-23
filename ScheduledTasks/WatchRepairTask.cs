using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.CustomMetadata.Services;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.CustomMetadata.ScheduledTasks
{
    /// <summary>Task started by hand: gives back the watched states lost before the plugin kept them</summary>
    public class WatchRepairTask : IScheduledTask
    {
        private readonly WatchRepairService _repair;

        public WatchRepairTask(WatchRepairService repair)
        {
            _repair = repair;
        }

        public string Name => "Retrouver les « vu » perdus";

        public string Key => "CustomMetadataWatchRepair";

        public string Description => "Rend à chaque utilisateur les « vu », points de reprise et favoris perdus après un renommage, quand Jellyfin les a encore et que l'épisode est sûr. Ne retire rien. Le résultat est dans l'activité du tableau de bord.";

        public string Category => "Custom Metadata Provider";

        public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken) => _repair.RunAsync(progress, cancellationToken);

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Enumerable.Empty<TaskTriggerInfo>();
    }
}
