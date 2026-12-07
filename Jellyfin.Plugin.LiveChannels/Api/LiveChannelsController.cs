using System;
using System.IO;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.LiveChannels.Models;
using Jellyfin.Plugin.LiveChannels.Services;
using Jellyfin.Plugin.LiveChannels.Tasks;
using Siphonophore.Stolon;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.LiveChannels.Api;

/// <summary>
/// A small admin-only helper for the configuration page. All channel content (channels, guide, streams,
/// and logos) is served in-process through Jellyfin's Live TV; this controller exposes no content endpoints,
/// only what the configuration page uses: the encoder check, the stress test, the schedule reset, the
/// active-session list, and the page strings. Every endpoint but the page strings requires an elevated
/// (administrator) token, so a session can only be listed or closed from the dashboard.
/// </summary>
[ApiController]
[Authorize(Policy = "RequiresElevation")]
[Route("livechannels")]
public class LiveChannelsController : ControllerBase
{
    // The claim Jellyfin's authentication puts the user's id in.
    private const string UserIdClaim = "Jellyfin-UserId";

    private readonly EncoderResolver _encoders;
    private readonly LiveChannelsTvService _tv;
    private readonly StressTestService _stress;
    private readonly ITaskManager _taskManager;
    private readonly IApplicationPaths _paths;
    private readonly ChannelService _channels;

    /// <summary>
    /// Initializes a new instance of the <see cref="LiveChannelsController"/> class.
    /// </summary>
    /// <param name="encoders">The encoder resolver, used to report the active hardware acceleration.</param>
    /// <param name="tv">The Live TV service, which owns the active channel streams.</param>
    /// <param name="stress">The encoder stress test the Troubleshooting tool can run.</param>
    /// <param name="taskManager">The scheduled task manager, which Reset schedule starts the guide and card tasks through.</param>
    /// <param name="paths">The application paths, which locate the schedule cache Reset schedule clears.</param>
    /// <param name="channels">The channel service, which counts the Popular channel's titles for the Dashboard.</param>
    public LiveChannelsController(EncoderResolver encoders, LiveChannelsTvService tv, StressTestService stress, ITaskManager taskManager, IApplicationPaths paths, ChannelService channels)
    {
        _encoders = encoders;
        _tv = tv;
        _stress = stress;
        _taskManager = taskManager;
        _paths = paths;
        _channels = channels;
    }

    /// <summary>
    /// Serves the strings the pages show, in one language. The strings are not secret, so the route allows
    /// anonymous requests, as every page that loads them does.
    /// </summary>
    /// <param name="language">The language, such as de or pt-BR. Blank gives US English.</param>
    /// <returns>The strings by key, or 304 when the page already has them.</returns>
    [HttpGet("Translations")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    public IActionResult Translations([FromQuery] string? language)
        => StolonTranslations.Serve(language, Request, Response);

    /// <summary>
    /// A channel's Next up card in a style as a looping GIF, for the settings page. It names a sample movie.
    /// </summary>
    /// <param name="channelId">The channel, or blank for one not saved yet.</param>
    /// <param name="style">The card's style.</param>
    /// <param name="mediaPath">The image, GIF or video on the server a Custom card is drawn over.</param>
    /// <param name="tone">The card's tone.</param>
    /// <param name="showDetails">Whether a Custom card draws its details over the file.</param>
    /// <param name="language">The language the sample is named in.</param>
    /// <param name="cancellationToken">Ends the render when the page goes away.</param>
    /// <returns>The GIF; 400 for an unknown style or tone; 404 when it cannot be rendered. A Custom file that is missing shows the Default look, as the card itself does.</returns>
    [HttpGet("NextUpPreview")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [Produces("image/gif")]
    public async Task<ActionResult> NextUpPreview([FromQuery] string? channelId, [FromQuery] PlaceholderStyle style, [FromQuery] string? mediaPath, [FromQuery] CardTone tone, [FromQuery] bool? showDetails, [FromQuery] string? language, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(style) || !Enum.IsDefined(tone))
        {
            return BadRequest();
        }

        var look = new BreakLook { Style = style, MediaPath = mediaPath?.Trim() ?? string.Empty, Tone = tone, ShowDetails = showDetails ?? true };
        var gif = await _tv.RenderNextUpPreviewAsync(channelId, look, language, cancellationToken).ConfigureAwait(false);
        return gif is null ? NotFound() : File(gif, "image/gif");
    }

    /// <summary>A channel's warm up card in a style as a looping GIF, for the settings page.</summary>
    /// <param name="channelId">The channel, or blank for one not saved yet.</param>
    /// <param name="style">The card's style.</param>
    /// <param name="mediaPath">The image, GIF or video on the server a Custom card is drawn over.</param>
    /// <param name="tone">The card's tone.</param>
    /// <param name="showDetails">Whether a Custom card draws its details over the file.</param>
    /// <param name="cancellationToken">Ends the render when the page goes away.</param>
    /// <returns>The GIF; 400 for an unknown style or tone; 404 when it cannot be rendered. A Custom file that is missing shows the Default look, as the card itself does.</returns>
    [HttpGet("WarmUpPreview")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [Produces("image/gif")]
    public async Task<ActionResult> WarmUpPreview([FromQuery] string? channelId, [FromQuery] PlaceholderStyle style, [FromQuery] string? mediaPath, [FromQuery] CardTone tone, [FromQuery] bool? showDetails, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(style) || !Enum.IsDefined(tone))
        {
            return BadRequest();
        }

        var look = new BreakLook { Style = style, MediaPath = mediaPath?.Trim() ?? string.Empty, Tone = tone, ShowDetails = showDetails ?? true };
        var gif = await _tv.RenderWarmUpPreviewAsync(channelId, look, cancellationToken).ConfigureAwait(false);
        return gif is null ? NotFound() : File(gif, "image/gif");
    }

    /// <summary>
    /// Resets every channel from scratch: clears the cached schedules and buffer cards, then starts Jellyfin's
    /// Refresh Guide task (which rebuilds every schedule from the current configuration) and the plugin's
    /// Generate Buffer Cards task (which renders the cards again). The program on air keeps its slot: the cleared
    /// schedules are set aside for the rebuild to continue from, as a configuration save does.
    /// </summary>
    /// <returns>No content when both tasks were started; 500 when either could not be found.</returns>
    [HttpPost("schedule/reset")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    public ActionResult ResetSchedule()
    {
        ChannelService.ClearScheduleCache(_paths);
        _tv.ClearBufferCards();
        var started = 0;
        foreach (var worker in _taskManager.ScheduledTasks)
        {
            if (worker.ScheduledTask.Key is "RefreshGuide" or GenerateBufferCardsTask.TaskKey)
            {
                _taskManager.QueueScheduledTask(worker.ScheduledTask, new TaskOptions());
                started++;
            }
        }

        return started == 2 ? NoContent() : StatusCode(StatusCodes.Status500InternalServerError);
    }

    /// <summary>
    /// Starts the encoder stress test against a library item. Refused while any channel is streaming: the test
    /// saturates the encoder deliberately, and live viewers would both skew the measurement and suffer for it.
    /// </summary>
    /// <param name="itemId">The library item to encode.</param>
    /// <returns>Accepted when started; conflict when busy or streams are active.</returns>
    [HttpPost("stresstest/{itemId}")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult StartStressTest(Guid itemId)
    {
        if (_tv.GetActiveSessions().Count > 0)
        {
            return Conflict(StolonTranslations.Get(TranslationKeys.ErrorStopStreamsFirst, Language));
        }

        var error = _stress.TryStart(itemId);
        return error is null ? Accepted() : Conflict(StolonTranslations.Get(error, Language));
    }

    /// <summary>Reports the stress test's progress and, once finished, its recommendation.</summary>
    /// <returns>The current stress test status.</returns>
    [HttpGet("stresstest")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult StressTestStatus()
    {
        var status = _stress.GetStatus();
        return new JsonResult(status.Error is null ? status : status with { Error = StolonTranslations.Get(status.Error, Language) });
    }

    /// <summary>Cancels a running stress test.</summary>
    /// <returns>No content.</returns>
    [HttpDelete("stresstest")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public ActionResult CancelStressTest()
    {
        _stress.Cancel();
        return NoContent();
    }

    /// <summary>
    /// Reports the hardware acceleration the channel encoder will use, as configured in Jellyfin's Playback
    /// settings. Used by the Troubleshooting tool to confirm whether streams are hardware-accelerated.
    /// </summary>
    /// <returns>A small JSON object with the acceleration label and whether it is hardware.</returns>
    [HttpGet("encoders")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult Encoders()
    {
        var (label, hardware) = _encoders.DescribeAcceleration();
        return new JsonResult(new { acceleration = hardware ? label : StolonTranslations.Get(label, Language), hardware });
    }

    /// <summary>
    /// Counts the titles the Popular channel has in its loop, for the Dashboard.
    /// </summary>
    /// <returns>A small JSON object with the distinct movies and episodes.</returns>
    [HttpGet("popular")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult Popular()
    {
        var (movies, episodes) = _channels.PopularCounts();
        return new JsonResult(new { movies, episodes });
    }

    /// <summary>
    /// Lists every channel stream currently encoding, for the Sessions tool.
    /// </summary>
    /// <returns>The active sessions, ordered by channel number.</returns>
    [HttpGet("sessions")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult Sessions() => new JsonResult(_tv.GetActiveSessions());

    /// <summary>
    /// Returns the channel logo for an active session, so the Sessions tool can show it.
    /// </summary>
    /// <param name="id">The live stream id.</param>
    /// <returns>The logo image, or 404 when the session or its logo is gone.</returns>
    [HttpGet("sessions/{id}/logo")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult SessionLogo(string id)
    {
        // Match the request against the live sessions and use our own stored id, so the file path that reaches
        // disk comes from the plugin's logo directory rather than from the request.
        var match = FindSession(id);
        if (match is null)
        {
            return NotFound();
        }

        var path = _tv.GetSessionLogoPath(match.Id);
        if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path))
        {
            return NotFound();
        }

        return PhysicalFile(path, ContentTypeFor(path));
    }

    /// <summary>
    /// Returns a session's ffmpeg diagnostic log (every command the session spawned plus each process's exit
    /// summary and stderr tail), for the Sessions tool's log viewer. The log lives inside the session directory
    /// and is deleted with it, so nothing accumulates.
    /// </summary>
    /// <param name="id">The live stream id.</param>
    /// <returns>The log as plain text; empty when the session or its log is gone.</returns>
    [HttpGet("sessions/{id}/log")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult SessionLog(string id)
    {
        // Resolve by our own stored id (the request only selects which live session), so no request string
        // reaches the filesystem.
        var match = FindSession(id);
        var path = match is null ? null : _tv.GetSessionLogPath(match.Id);
        if (path is null || !System.IO.File.Exists(path))
        {
            return Content(string.Empty, "text/plain; charset=utf-8");
        }

        // Share-tolerant read: the producer may be appending at this moment.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return Content(reader.ReadToEnd(), "text/plain; charset=utf-8");
    }

    /// <summary>
    /// Closes an active channel stream, stopping its encoder. Used by the Sessions tool's kill button.
    /// </summary>
    /// <param name="id">The live stream id to close.</param>
    /// <returns>No content once the stream has been asked to stop.</returns>
    [HttpDelete("sessions/{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public ActionResult CloseSession(string id)
    {
        // Kill by our own stored id (the request only selects which live session), so no request string reaches
        // the stream-directory delete. KillSession, not CloseLiveStream: a client close lingers the encoder for
        // a possible instant re-tune, but the dashboard kill is an explicit "free this encoder NOW".
        var match = FindSession(id);
        if (match is not null)
        {
            _tv.KillSession(match.Id, User.FindFirst(ClaimTypes.Name)?.Value, UserIdOf(User));
        }

        return NoContent();
    }

    // The page's language, which every message this controller returns is in.
    private string Language => StolonTranslations.RequestLanguage(Request);

    // The id of the signed-in user, or empty for a request with no user, such as one made with an API key.
    private static Guid UserIdOf(ClaimsPrincipal? user)
        => Guid.TryParse(user?.FindFirst(UserIdClaim)?.Value, out var id) ? id : Guid.Empty;

    private ActiveSession? FindSession(string id)
    {
        foreach (var session in _tv.GetActiveSessions())
        {
            if (string.Equals(session.Id, id, StringComparison.Ordinal))
            {
                return session;
            }
        }

        return null;
    }

    private static string ContentTypeFor(string path)
    {
        var ext = Path.GetExtension(path);
        if (ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
        {
            return "image/jpeg";
        }

        if (ext.Equals(".webp", StringComparison.OrdinalIgnoreCase))
        {
            return "image/webp";
        }

        if (ext.Equals(".gif", StringComparison.OrdinalIgnoreCase))
        {
            return "image/gif";
        }

        return "image/png";
    }
}
