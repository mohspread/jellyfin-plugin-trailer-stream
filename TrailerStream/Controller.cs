using Microsoft.AspNetCore.Http;
using System.Security.Cryptography;
using System.Text.Json;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;

namespace TrailerStream;

internal record Session(Guid User, string Id, Trailer Trailer, Format Video, Format? Audio);

internal sealed class Tickets(TimeSpan lifetime)
{
    readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 1024 });
    public string Issue(Session session)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        cache.Set(token, session, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = lifetime });
        return token;
    }
    public Session? Lookup(Guid user, string id, string token) =>
        cache.Get<Session>(token) is {} session && session.User == user && session.Id == id ? session : null;
}

[ApiController, Authorize, Route("TrailerStream"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class TrailerStreamController : ControllerBase
{
    static readonly Tickets Tickets = new(TimeSpan.FromMinutes(15));
    static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    static Plugin Plugin => Plugin.Current;
    static volatile string lastResult = "No trailer requested since the server started";

    static void Report(Exception error) => lastResult = DateTime.UtcNow.ToString("u") + " " + Describe(error);

    internal static string Describe(Exception error) => error switch
    {
        ToolException => error.Message,
        OperationCanceledException => "Timed out or cancelled",
        InvalidOperationException => "Tools are not installed. Use Update now",
        HttpRequestException => "Could not reach the video server",
        _ => "Unexpected response from YouTube or the video server"
    };

    Guid Owner => Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var id) ? id : Guid.Empty;

    [HttpGet("admin/status"), Authorize(Policy = Policies.RequiresElevation)]
    public IActionResult Status()
    {
        var tools = Plugin.Tools.Active;
        return new JsonResult(new { status = Plugin.Tools.Status, version = tools?.Version,
            runtime = tools?.Runtime, jsVersion = tools?.JsVersion, lastResult }, JsonOptions);
    }

    [HttpPost("admin/update"), Authorize(Policy = Policies.RequiresElevation)]
    public async Task<IActionResult> Update(CancellationToken ct)
    {
        try
        {
            await Plugin.Tools.Update(Plugin.Configuration.CustomPath, ct);
            return Status();
        }
        catch (Exception) { return StatusCode(502); }
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> Resolve(string id, [FromQuery] int maxHeight, [FromQuery] string codecs, CancellationToken ct)
    {
        if (Owner == Guid.Empty) return Forbid();
        if (!Resolver.Valid(id) || maxHeight <= 0 || string.IsNullOrWhiteSpace(codecs) || codecs.Length > 512)
            return BadRequest();
        if (!Plugin.Configuration.Enabled) return StatusCode(503);
        try
        {
            var trailer = await Plugin.Resolver.Get(id, ct);
            if (trailer.Select(maxHeight, codecs) is not { } pair)
            {
                lastResult = DateTime.UtcNow.ToString("u") + " No format this device can play";
                return StatusCode(422);
            }
            lastResult = DateTime.UtcNow.ToString("u") + $" OK, {pair.Video.Height}p";
            var token = Tickets.Issue(new(Owner, id, trailer, pair.Video, pair.Audio));
            return Contract(trailer, pair.Video, pair.Audio, id, token);
        }
        catch (OperationCanceledException e) { Report(e); return StatusCode(504); }
        catch (Exception e) { Report(e); return StatusCode(502); }
    }

    internal static JsonResult Contract(Trailer trailer, Format v, Format? a, string id, string token) =>
        new(new
        {
            trailer.Title, trailer.DurationMs,
            video = new { path = $"/TrailerStream/{id}/video/{token}", mimeType = v.Mime, codec = v.Video, v.Width, v.Height },
            audio = a == null ? null : new { path = $"/TrailerStream/{id}/audio/{token}", mimeType = a.Mime, codec = a.Audio }
        }, JsonOptions);

    [HttpGet("{id}/{kind}/{token}")]
    public async Task<IActionResult> Media(string id, string kind, string token, CancellationToken ct)
    {
        if (Owner == Guid.Empty) return Forbid();
        if (!Resolver.Valid(id) || kind is not ("video" or "audio") || token.Length != 64) return BadRequest();
        if (!Plugin.Configuration.Enabled) return StatusCode(503);
        var session = Tickets.Lookup(Owner, id, token);
        var format = kind == "video" ? session?.Video : session?.Audio;
        if (session == null || format == null) return StatusCode(410);
        try
        {
            await Proxy.Shared.Stream(HttpContext, format, async () =>
            {
                var updated = await Plugin.Resolver.Get(id, ct, session.Trailer);
                return updated.Formats.First(f => f.Id == format.Id);
            });
        }
        catch (Exception e)
        {
            if (!ct.IsCancellationRequested) Report(e);
            if (Response.HasStarted || ct.IsCancellationRequested) HttpContext.Abort();
            else
            {
                Response.Clear();
                return StatusCode(502);
            }
        }
        return new EmptyResult();
    }
}
