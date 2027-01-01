using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using TrailerStream;

public class Checks
{
    const string Id = "YoHD9XEInc0";
    static readonly Format Video = new("137", new("https://rr1.googlevideo.com/play"), "video/mp4",
        "avc1.42", "none", 1920, 1080, 30, 500, DateTimeOffset.UtcNow.AddHours(2));
    static readonly Format Audio = Video with { Id = "140", Video = "none", Audio = "mp4a.40.2", Mime = "audio/mp4" };
    static readonly Trailer Sample = new("Test", 1234, [Video, Audio]);

    [Fact]
    public void OnlyIds()
    {
        Assert.True(Resolver.Valid("_-012345abc"));
        foreach (var bad in new[] { "", Id + "\n", Id + "x", "https://a.b", "abcdefghijé", "../12345678" })
            Assert.False(Resolver.Valid(bad));
    }

    [Theory]
    [InlineData("https://a.b.googlevideo.com/x", true)]
    [InlineData("http://a.googlevideo.com", false)]
    [InlineData("https://googlevideo.com", false)]
    [InlineData("https://a.googlevideo.com.attacker.org", false)]
    [InlineData("https://a.googlevideo.com@localhost", false)]
    [InlineData("https://user@a.googlevideo.com", false)]
    [InlineData("https://a.googlevideo.com:8443", false)]
    public void Hosts(string url, bool allowed) => Assert.Equal(allowed, Trailer.Allowed(new(url)));

    [Fact]
    public void Selection()
    {
        var best = Video with { Fps = 60, Rate = 600 };
        var opus = Audio with { Audio = "opus", Rate = 800 };
        var trailer = Sample with { Formats = [Video, best with { Rate = 400 }, best, Audio, opus,
            Video with { Height = 2160 }, Video with { Video = "vp09", Fps = 100 }] };
        Assert.Equal((best, opus), trailer.Select(1080, "h264,opus,aac")!.Value);
        Assert.Null(trailer.Select(720, "avc1,aac"));
        Assert.Null(trailer.Select(1080, "av1,aac"));
        Assert.Null(trailer.Select(1080, "avc1"));
        Assert.Equal(Audio, trailer.Select(1080, "avc1,aac")!.Value.Audio);
    }

    [Fact]
    public void CombinedContract()
    {
        var trailer = Trailer.Parse("""
        {"title":"Film","duration":1.25,"formats":[
        {"protocol":"m3u8","url":"https://a.googlevideo.com/"},
        {"protocol":"https","url":"https://localhost/"},
        {"format_id":"18","protocol":"https","ext":"mp4","height":360,"width":640,
         "acodec":"mp4a.40.2","vcodec":"avc1","url":"https://a.googlevideo.com/play"}]}
        """);
        Assert.Single(trailer.Formats);
        var pair = trailer.Select(480, "h264,aac")!.Value;
        var result = TrailerStreamController.Contract(trailer, pair.Video, pair.Audio, Id, "abc");
        var json = JsonSerializer.Serialize(result.Value, (JsonSerializerOptions)result.SerializerSettings!);
        Assert.Equal("""{"title":"Film","durationMs":1250,"video":{"path":"/TrailerStream/YoHD9XEInc0/video/abc","mimeType":"video/mp4","codec":"avc1","width":640,"height":360},"audio":null}""", json);
    }

    [Fact]
    public async Task ChecksumMismatch() =>
        await Assert.ThrowsAsync<InvalidDataException>(() => Installer.Verify(new MemoryStream([1]), new string('0', 64), default));

    [Fact]
    public async Task Timeout() =>
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Runner.Run("/bin/sleep", ["10"], default, 100));

    [Fact]
    public async Task Sharing()
    {
        var tcs = new TaskCompletionSource<Trailer>();
        int calls = 0;
        var resolver = new Resolver((_, ct) => { calls++; return tcs.Task.WaitAsync(ct); });
        using var stop = new CancellationTokenSource();
        var first = resolver.Get(Id, stop.Token);
        var second = resolver.Get(Id, default);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        tcs.SetResult(Sample);
        Assert.Same(Sample, await second);
        Assert.Same(Sample, await resolver.Get(Id, default));
        Assert.Equal(1, calls);
        await resolver.Get(Id, default, Sample);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task TicketsAreBoundAndExpire()
    {
        var tickets = new Tickets(TimeSpan.FromMilliseconds(200));
        var user = Guid.NewGuid();
        var token = tickets.Issue(new(user, Id, Sample, Video, Audio));
        Assert.NotNull(tickets.Lookup(user, Id, token));
        Assert.Null(tickets.Lookup(Guid.NewGuid(), Id, token));
        Assert.Null(tickets.Lookup(user, "other", token));
        await Task.Delay(250);
        Assert.Null(tickets.Lookup(user, Id, token));
    }

    [Fact]
    public void Auth()
    {
        var type = typeof(TrailerStreamController);
        Assert.NotNull(type.GetCustomAttribute<AuthorizeAttribute>());
        var routes = type.GetMethods().Where(m => m.IsDefined(typeof(AllowAnonymousAttribute)))
            .Select(m => m.GetCustomAttribute<HttpGetAttribute>()!.Template).Order();
        Assert.Equal(["connect", "page.css", "page.js"], routes);
        foreach (var route in type.GetMethods().SelectMany(m => m.GetCustomAttributes<Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute>()))
            Assert.NotEqual(11, route.Template!.Length);
        foreach (var name in new[] { "Status", "Update" })
            Assert.Equal(Policies.RequiresElevation, type.GetMethod(name)!.GetCustomAttribute<AuthorizeAttribute>()!.Policy);
    }

    class Origin(HttpStatusCode? failure = null) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            if (++Calls == 1 && failure.HasValue) return Task.FromResult(new HttpResponseMessage(failure.Value));
            var range = request.Headers.Range!.Ranges.Single();
            Assert.True(range.To - range.From < 4 * 1024 * 1024);
            const int size = 5000000;
            var start = (int)range.From!.Value;
            var end = Math.Min((int)range.To!.Value, size - 1);
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(new byte[end - start + 1])
            };
            response.Headers.Add("Set-Cookie", "secret=value");
            response.Content.Headers.ContentRange = new(start, end, size);
            return Task.FromResult(response);
        }
    }

    [Theory]
    [InlineData("", 200, 5000000, null, 2)]
    [InlineData("bytes=2-5", 206, 4, "bytes 2-5/5000000", 1)]
    [InlineData("bytes=4999998-", 206, 2, "bytes 4999998-4999999/5000000", 1)]
    [InlineData("bytes=-7", 206, 7, "bytes 4999993-4999999/5000000", 2)]
    [InlineData("bytes=3-2", 416, 0, null, 0)]
    [InlineData("bytes=0-1,4-5", 416, 0, null, 0)]
    [InlineData("bytes=-0", 416, 0, null, 0)]
    public async Task Ranges(string range, int status, int length, string? contentRange, int calls)
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        context.Request.Headers.Range = range;
        context.Request.Headers.Authorization = "secret";
        context.Request.Headers.Cookie = "private";
        var origin = new Origin();
        await new Proxy(new(origin)).Stream(context, Video, () => throw new Exception());
        Assert.Equal(status, context.Response.StatusCode);
        Assert.Equal(length, context.Response.Body.Length);
        Assert.Equal(contentRange, (string?)context.Response.Headers.ContentRange);
        Assert.False(context.Response.Headers.ContainsKey("Set-Cookie"));
        Assert.Equal(calls, origin.Calls);
    }

    [Fact]
    public async Task RefreshAndRejectRedirect()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Range = "bytes=0-5";
        var origin = new Origin(HttpStatusCode.Forbidden);
        await new Proxy(new(origin)).Stream(context, Video, () => Task.FromResult(Video));
        Assert.Equal(2, origin.Calls);
        var proxy = new Proxy(new(new Origin(HttpStatusCode.Redirect)));
        await Assert.ThrowsAsync<InvalidDataException>(() => proxy.Stream(context, Video, () => throw new Exception()));
    }

    [Fact]
    public void DashboardAndSchedule()
    {
        var resources = typeof(Plugin).Assembly.GetManifestResourceNames();
        Assert.Contains("TrailerStream.settings.html", resources);
        Assert.Contains("TrailerStream.settings.js", resources);
        var trigger = Assert.Single(new UpdateTask().GetDefaultTriggers());
        Assert.Equal(MediaBrowser.Model.Tasks.TaskTriggerInfoType.WeeklyTrigger, trigger.Type);
        Assert.False(new Settings().Enabled);
    }

    [Fact]
    public async Task DisconnectCancelsOrigin()
    {
        using var stop = new CancellationTokenSource();
        var context = new DefaultHttpContext { RequestAborted = stop.Token };
        var origin = new Origin();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new Proxy(new(origin)).Stream(context, Video, () => throw new Exception()));
        Assert.Equal(0, origin.Calls);
    }

    sealed class LiveFactAttribute : FactAttribute
    {
        public LiveFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TRAILER_LIVE_DIR")))
                Skip = "Requires an explicit live test directory";
        }
    }

    [LiveFact]
    [Trait("Category", "Live")]
    public async Task Inception()
    {
        var dir = Environment.GetEnvironmentVariable("TRAILER_LIVE_DIR");
        if (dir == null) return;
        var installer = new Installer(dir);
        var tools = installer.Active ?? await installer.Update(null, default);
        var trailer = await Resolver.Extract(tools, Id, default);
        var pair = trailer.Select(1080, "avc1,vp9,av1,aac,opus")!.Value;
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        context.Request.Headers.Range = "bytes=0-1023";
        await Proxy.Shared.Stream(context, pair.Video, () => throw new InvalidDataException());
        Assert.Equal(206, context.Response.StatusCode);
        Assert.Equal(1024, context.Response.Body.Length);
    }

    [Fact]
    public void FailureReasonsHideLinks()
    {
        Assert.Equal("ERROR: failed [link] now",
            Runner.Reason("WARNING: x\nERROR: failed https://r1.googlevideo.com/secret?sig=1 now\n"));
        Assert.Equal("Trailer extraction failed", Runner.Reason("noise"));
        Assert.Equal(Failure.Other, Runner.Classify("WARNING: Sign in\nERROR: failed https://r1.googlevideo.com/secret?sig=1 now\n"));
        Assert.DoesNotContain("secret", TrailerStreamController.Describe(new Exception("secret")));
    }
}
