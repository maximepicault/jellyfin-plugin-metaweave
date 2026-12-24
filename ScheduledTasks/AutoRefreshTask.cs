using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.CustomMetadata.Services;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.CustomMetadata.ScheduledTasks
{
    /// <summary>
    /// Scheduled task (Dashboard → Scheduled tasks): refreshes the items of the sources that ask for it (AutoRefreshDays).
    /// Does nothing until a source does.
    /// </summary>
    public class AutoRefreshTask : IScheduledTask
    {
        private readonly AutoRefreshService _service;

        public AutoRefreshTask(AutoRefreshService service)
        {
            _service = service;
        }

        public string Name => "Actualiser les sources";

        public string Key => "CustomMetadataAutoRefresh";

        public string Description => "Reprend les métadonnées des éléments de chaque source dont l'« Actualisation automatique » est réglée (Sources et réglages → Sources → Modifier). Les images ne sont pas remplacées.";

        public string Category => "Custom Metadata Provider";

        public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken) => _service.RunAsync(progress, cancellationToken);

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            // After the other nightly tasks of the plugin (3:00 to 5:00)
            return new[] { new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(6).Ticks } };
        }
    }
}
