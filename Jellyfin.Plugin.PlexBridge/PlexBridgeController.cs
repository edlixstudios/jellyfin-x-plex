using System.Net;
using System.Text.Json;
using MediaBrowser.Common.Api;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.PlexBridge;

/// <summary>Provides Plex account and library management to Jellyfin administrators.</summary>
[ApiController]
[Route("PlexBridge")]
[Authorize(Policy = Policies.RequiresElevation)]
public sealed class PlexBridgeController(IServiceProvider services) : ControllerBase
{
    private static readonly JsonSerializerOptions DashboardJson = new(JsonSerializerDefaults.Web);
    private PlexSession Session => services.GetRequiredService<PlexSession>();
    private PlexLibrary Library => services.GetRequiredService<PlexLibrary>();
    private BridgeStorage Storage => services.GetRequiredService<BridgeStorage>();
    private PlaybackProxy Proxy => services.GetRequiredService<PlaybackProxy>();
    private ITaskManager Tasks => services.GetRequiredService<ITaskManager>();

    /// <summary>Returns the account and synchronization status.</summary>
    [HttpGet("Status")]
    public IActionResult Status()
    {
        if (PlaybackFilter.GetUserId(User) == Guid.Empty)
        {
            return Forbid();
        }

        var task = Tasks.ScheduledTasks.FirstOrDefault(worker => worker.ScheduledTask.Key == SyncTask.TaskKey);
        return Payload(new
        {
            username = Session.Username,
            needsLogin = Session.NeedsLogin,
            proxyReady = Proxy.Port != 0,
            selection = Storage.ReadSelection(),
            lastSync = Library.LastSync,
            taskState = task?.State.ToString(),
            taskFailed = task?.LastExecutionResult?.Status == TaskCompletionStatus.Failed
        });
    }

    /// <summary>Starts a Plex sign-in for the authenticated administrator.</summary>
    [HttpPost("Login")]
    public Task<IActionResult> SignIn(CancellationToken cancellationToken) =>
        Run(async admin => Payload(new { url = await Session.StartLogin(admin, cancellationToken) }), cancellationToken);

    /// <summary>Checks whether the administrator completed the current sign-in.</summary>
    [HttpPost("Login/Check")]
    public Task<IActionResult> CheckLogin(CancellationToken cancellationToken) =>
        Run(async admin => Payload(new { state = await Session.CheckLogin(admin, cancellationToken) }), cancellationToken);

    /// <summary>Lists accessible film and television sections.</summary>
    [HttpGet("Sources")]
    public Task<IActionResult> Sources(CancellationToken cancellationToken) =>
        Run(async _ => Payload(await Library.List(cancellationToken)), cancellationToken);

    /// <summary>Saves the selected sections and starts synchronization.</summary>
    [HttpPut("Selection")]
    public async Task<IActionResult> Select([FromBody] SectionReference[] selection, CancellationToken cancellationToken)
    {
        var result = await Run(async _ =>
        {
            if (Proxy.Port == 0 || Session.Username is null || Session.NeedsLogin)
            {
                return Failure(409, "Plex-Anmeldung oder Wiedergabedienst nicht bereit.");
            }

            var previous = Storage.ReadSelection();
            var sources = await Library.List(cancellationToken);
            var choices = new List<SectionChoice>();
            foreach (var reference in selection.Distinct())
            {
                var choice = sources.Sections.FirstOrDefault(item =>
                        item.ServerId == reference.ServerId && item.SectionId == reference.SectionId)
                    ?? previous.FirstOrDefault(item => item.ServerId == reference.ServerId && item.SectionId == reference.SectionId);
                if (choice is null)
                {
                    return Failure(400, "Eine ausgewählte Plex-Bibliothek ist nicht verfügbar.");
                }

                choices.Add(choice);
            }

            Storage.WriteSelection(choices.ToArray());
            return Accepted();
        }, cancellationToken);

        if (result is AcceptedResult)
        {
            Tasks.QueueScheduledTask<SyncTask>();
        }

        return result;
    }

    /// <summary>Starts a sync using the saved selection.</summary>
    [HttpPost("Sync")]
    public IActionResult Synchronize()
    {
        if (PlaybackFilter.GetUserId(User) == Guid.Empty)
        {
            return Forbid();
        }

        if (Proxy.Port == 0 || Session.Username is null || Session.NeedsLogin)
        {
            return Failure(409, "Plex-Anmeldung oder Wiedergabedienst nicht bereit.");
        }

        Tasks.QueueScheduledTask<SyncTask>();
        return Accepted();
    }

    /// <summary>Disconnects the Plex account and removes its generated libraries.</summary>
    [HttpDelete("Connection")]
    public Task<IActionResult> Disconnect(CancellationToken cancellationToken)
    {
        if (PlaybackFilter.GetUserId(User) == Guid.Empty)
        {
            return Task.FromResult<IActionResult>(Forbid());
        }

        Tasks.CancelIfRunning<SyncTask>();
        return Run(async _ =>
        {
            await Library.Disconnect(cancellationToken);
            return NoContent();
        }, cancellationToken, wait: true);
    }

    private async Task<IActionResult> Run(Func<Guid, Task<IActionResult>> action, CancellationToken cancellationToken, bool wait = false)
    {
        var admin = PlaybackFilter.GetUserId(User);
        if (admin == Guid.Empty)
        {
            return Forbid();
        }

        if (!await Session.Gate.WaitAsync(wait ? Timeout.Infinite : 0, cancellationToken))
        {
            return Failure(409, "Plex Bridge arbeitet gerade. Versuche es gleich erneut.");
        }

        try
        {
            return await action(admin);
        }
        catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.Unauthorized)
        {
            return Failure(409, "Plex hat die Anmeldung abgelehnt. Verbinde das Konto erneut.");
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or TimeoutException)
        {
            return Failure(502, "Plex antwortet gerade nicht wie erwartet. Versuche es erneut.");
        }
        catch (InvalidOperationException exception)
        {
            return Failure(409, exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Failure(500, "Jellyfin konnte die Plex-Daten nicht speichern oder entfernen.");
        }
        finally
        {
            Session.Gate.Release();
        }
    }

    private static JsonResult Payload(object value) => new(value, DashboardJson);

    private static JsonResult Failure(int status, string message) =>
        new(new { message }, DashboardJson) { StatusCode = status };

    /// <summary>Identifies a selectable Plex library on one server.</summary>
    /// <param name="ServerId">The Plex Media Server identifier.</param>
    /// <param name="SectionId">The Plex library section identifier.</param>
    public sealed record SectionReference(string ServerId, string SectionId);
}
