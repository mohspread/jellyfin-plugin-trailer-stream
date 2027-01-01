using Microsoft.AspNetCore.Http;
using System.Security.Cryptography;
using System.Text.Json;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;

namespace TrailerStream;

internal record Session(Guid User, string Id, Trailer Trailer, Format Video, Format? Audio, Account? Account = null);

internal sealed class Tickets(TimeSpan lifetime)
{
    readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 1024 });
    public string Issue(Session session)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var options = new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = lifetime };
        if (session.Account != null)
            options.AddExpirationToken(new Microsoft.Extensions.Primitives.CancellationChangeToken(session.Account.Revoked));
        cache.Set(token, session, options);
        return token;
    }
    public Session? Lookup(Guid user, string id, string token) =>
        cache.Get<Session>(token) is {} session && session.User == user && session.Id == id &&
            session.Account?.Revoked.IsCancellationRequested != true ? session : null;
}

[ApiController, Authorize, Route("TrailerStream"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class TrailerStreamController : ControllerBase
{
    static readonly Tickets Tickets = new(TimeSpan.FromMinutes(15));
    static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    static Plugin Plugin => Plugin.Current;
    static volatile string lastResult = "No trailer requested since the server started";

    internal static string LastResult => lastResult;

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

    readonly Accounts accounts;
    readonly Resolver resolver;
    readonly Proxy proxy;
    readonly Func<bool> enabled;

    public TrailerStreamController() : this(Plugin.Accounts, Plugin.Resolver, () => Plugin.Configuration.Enabled) { }
    internal TrailerStreamController(Accounts accounts, Resolver resolver, Func<bool> enabled, Proxy? proxy = null)
    {
        this.accounts = accounts;
        this.resolver = resolver;
        this.enabled = enabled;
        this.proxy = proxy ?? Proxy.Shared;
    }

    [AllowAnonymous, HttpGet("connect")]
    public IActionResult ConnectPage() => Asset("connect.html", "text/html");

    [AllowAnonymous, HttpGet("page.js")]
    public IActionResult Script() => Asset("page.js", "text/javascript");

    [AllowAnonymous, HttpGet("page.css")]
    public IActionResult Style() => Asset("page.css", "text/css");

    IActionResult Asset(string name, string type)
    {
        Response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; " +
            "connect-src 'self'; form-action 'none'; base-uri 'none'; frame-ancestors 'none'";
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers.CacheControl = "no-store";
        return File(typeof(Plugin).Assembly.GetManifestResourceStream("TrailerStream." + name)!, type + "; charset=utf-8");
    }

    [HttpGet("result")]
    public IActionResult AccountResult() => Owner == Guid.Empty ? Forbid() :
        new JsonResult(new { result = accounts.Result(Owner) }, JsonOptions);

    [HttpGet("account")]
    public IActionResult AccountStatus()
    {
        if (Owner == Guid.Empty) return Forbid();
        try
        {
            var (allowed, connected) = accounts.Status(Owner);
            return new JsonResult(new { allowed, connected }, JsonOptions);
        }
        catch (IOException) { return StatusCode(500); }
        catch (UnauthorizedAccessException) { return StatusCode(500); }
    }

    [HttpPut("account")]
    public async Task<IActionResult> Connect(CancellationToken ct)
    {
        if (Owner == Guid.Empty) return Forbid();
        try
        {
            if (!accounts.Allowed) return Forbid();
            if (Request.ContentLength > CookieFile.Limit) return BadRequest("File too large. Maximum 256 KiB.");
            var bytes = new byte[CookieFile.Limit + 1];
            int size = await Request.Body.ReadAtLeastAsync(bytes, bytes.Length, false, ct);
            if (size > CookieFile.Limit) return BadRequest("File too large. Maximum 256 KiB.");
            if (!accounts.Put(Owner, bytes.AsSpan(0, size))) return Forbid();
            return NoContent();
        }
        catch (InvalidDataException e)
        {
            return BadRequest(e.Message == CookieFile.MissingLogin ? CookieFile.MissingLogin :
                "Choose a Netscape cookies.txt file.");
        }
        catch (IOException) { return StatusCode(500); }
        catch (UnauthorizedAccessException) { return StatusCode(500); }
    }

    [HttpDelete("account")]
    public IActionResult Disconnect()
    {
        if (Owner == Guid.Empty) return Forbid();
        try
        {
            accounts.Remove(Owner);
            return NoContent();
        }
        catch (IOException) { return StatusCode(500); }
        catch (UnauthorizedAccessException) { return StatusCode(500); }
    }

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

    // Android TV allows 30 seconds for HTTP and 40 seconds to the first frame.
    internal TimeSpan ResolveBudget { get; init; } = TimeSpan.FromSeconds(28);

    [HttpGet("{id:length(11)}")]
    public async Task<IActionResult> Resolve(string id, [FromQuery] int maxHeight, [FromQuery] string codecs, CancellationToken ct)
    {
        if (Owner == Guid.Empty) return Forbid();
        if (!Resolver.Valid(id) || maxHeight <= 0 || string.IsNullOrWhiteSpace(codecs) || codecs.Length > 512)
            return BadRequest();
        if (!enabled()) return StatusCode(503);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ResolveBudget);
        Account? account = null;
        try
        {
            Trailer trailer;
            try { trailer = await resolver.Get(id, deadline.Token); }
            catch (ToolException e) when (e.Reason != Failure.Other)
            {
                deadline.Token.ThrowIfCancellationRequested();
                account = accounts.Current(Owner);
                if (account == null)
                {
                    var message = (e.Reason == Failure.Bot ? "YouTube blocked this server as a bot. " : "This trailer needs a sign-in. ") +
                        (accounts.Allowed ? "No account is connected." : "Accounts are turned off.");
                    accounts.Record(Owner, null, message);
                    throw new ToolException(message, e.Reason);
                }
                // Let the last caller's process cleanup finish even if the HTTP deadline expires.
                trailer = await resolver.Get(id, deadline.Token, account: account).WaitAsync(deadline.Token);
                accounts.Record(Owner, account, "YouTube accepted the account.");
            }
            if (trailer.Select(maxHeight, codecs) is not { } pair)
            {
                lastResult = DateTime.UtcNow.ToString("u") + " No format this device can play";
                return StatusCode(422);
            }
            lastResult = DateTime.UtcNow.ToString("u") + $" OK, {pair.Video.Height}p";
            var token = Tickets.Issue(new(Owner, id, trailer, pair.Video, pair.Audio, account));
            return Contract(trailer, pair.Video, pair.Audio, id, token);
        }
        catch (OperationCanceledException e)
        {
            Report(e);
            if (account != null) accounts.Record(Owner, account, Describe(e));
            return StatusCode(504);
        }
        catch (Exception e)
        {
            Report(e);
            if (account != null) accounts.Record(Owner, account, Describe(e));
            // 502 concerns this video only. 503 means that another video would fail too.
            return StatusCode(e is InvalidOperationException or ToolException { Reason: Failure.Bot } ? 503 : 502);
        }
    }

    internal Func<string, int?, bool, CancellationToken, Task<string[]>> Find { get; init; } = (name, year, series, ct) =>
        Resolver.Limited(() => Search.Run(Plugin.Tools.Active ?? throw new InvalidOperationException(), name, year, series, ct), ct);

    [HttpGet("search")]
    public async Task<IActionResult> OtherCopies([FromQuery] string name, [FromQuery] int? year, [FromQuery] bool series, CancellationToken ct)
    {
        if (Owner == Guid.Empty) return Forbid();
        if (string.IsNullOrWhiteSpace(name) || name.Length > Search.MaxName || year is < 1870 or > 2200) return BadRequest();
        if (!enabled()) return StatusCode(503);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ResolveBudget);
        try { return new JsonResult(new { ids = await Find(name, year, series, deadline.Token) }, JsonOptions); }
        catch (OperationCanceledException) { return StatusCode(504); }
        catch (InvalidOperationException) { return StatusCode(503); }
        catch (Exception) { return StatusCode(502); }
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
        if (!enabled()) return StatusCode(503);
        var session = Tickets.Lookup(Owner, id, token);
        var format = kind == "video" ? session?.Video : session?.Audio;
        if (session == null || format == null) return StatusCode(410);
        try
        {
            using var playback = CancellationTokenSource.CreateLinkedTokenSource(ct, session.Account?.Revoked ?? default);
            await proxy.Stream(HttpContext, format, async () =>
            {
                var updated = await resolver.Get(id, playback.Token, session.Trailer, session.Account);
                return updated.Formats.First(f => f.Id == format.Id);
            }, playback.Token);
        }
        catch (Exception e)
        {
            if (!ct.IsCancellationRequested) Report(e);
            if (session.Account != null && e is ToolException)
                accounts.Record(Owner, session.Account, Describe(e));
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
