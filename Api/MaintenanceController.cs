using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.CustomMetadata.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Api
{
    /// <summary>Backup and restore, health of the sources, incomplete elements, notification test. Administrators only.</summary>
    [ApiController]
    [Route("CustomMetadata")]
    [Authorize(Policy = "RequiresElevation")]
    public class MaintenanceController : ControllerBase
    {
        private readonly BackupService _backup;
        private readonly QualityService _quality;
        private readonly NotificationService _notifications;
        private readonly ILogger<MaintenanceController> _logger;

        public MaintenanceController(BackupService backup, QualityService quality, NotificationService notifications, ILogger<MaintenanceController> logger)
        {
            _backup = backup;
            _quality = quality;
            _notifications = notifications;
            _logger = logger;
        }

        /// <summary>The backup file. It holds the sources' API keys: the page says so.</summary>
        [HttpGet("Backup")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<ActionResult> Download([FromQuery] bool videos, CancellationToken cancellationToken)
        {
            var path = await _backup.CreateAsync(videos, "download-" + System.Guid.NewGuid().ToString("N"), cancellationToken);
            _backup.NoteDownload();
            Response.Headers.CacheControl = "no-store";
            // Removed by the system once sent, or if the browser gives up
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
            return File(stream, "application/zip");
        }

        /// <summary>Receives a backup file (body = its bytes) and describes it. Changes nothing.</summary>
        [HttpPost("Backup/Check")]
        [DisableRequestSizeLimit]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<ActionResult<BackupCheck>> Check(CancellationToken cancellationToken)
        {
            var (id, manifest, error) = await _backup.ReceiveAsync(Request.Body, cancellationToken);
            return error != null ? BadRequest(error) : Ok(new BackupCheck { Id = id, Backup = manifest });
        }

        /// <summary>Restores a file received by Check, or the copy an earlier restore kept</summary>
        [HttpPost("Backup/Restore")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        public async Task<ActionResult<BackupCheck>> Restore([FromQuery] string id, CancellationToken cancellationToken)
        {
            var (safetyId, error) = await _backup.RestoreAsync(id, cancellationToken);
            return error != null ? Conflict(error) : Ok(new BackupCheck { Id = safetyId });
        }

        /// <summary>What the last calls to each source said (a source never called is absent)</summary>
        [HttpGet("Sources/Health")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<List<SourceHealthEntry>> Health() => Ok(SourceHealth.Snapshot(Plugin.Instance?.Configuration?.Sources, _logger));

        /// <summary>Tagged elements that lack a title, a synopsis, a picture, a date or a cast. {refresh} reads the library again.</summary>
        [HttpGet("Quality")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<QualityPage> Quality([FromQuery] string gap, [FromQuery] int start = 0, [FromQuery] int limit = 100, [FromQuery] bool refresh = false)
            => Ok(_quality.Get(gap, start, limit, refresh));

        /// <summary>Sends a test message with the settings being typed. {Error} is empty when the service accepted it.</summary>
        [HttpPost("Notifications/Test")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<ActionResult<NotificationTestResult>> TestNotification([FromBody] NotificationTest test, CancellationToken cancellationToken)
            => Ok(new NotificationTestResult
            {
                Error = await _notifications.SendAsync(test?.Type, test?.Url, test?.Token, "Custom Metadata Provider", "Message de test : les notifications arrivent bien ici.", cancellationToken)
            });
    }

    public class BackupCheck
    {
        public string Id { get; set; }
        public BackupManifest Backup { get; set; }
    }

    public class NotificationTest
    {
        public string Type { get; set; }
        public string Url { get; set; }
        public string Token { get; set; }
    }

    public class NotificationTestResult
    {
        public string Error { get; set; }
    }
}
