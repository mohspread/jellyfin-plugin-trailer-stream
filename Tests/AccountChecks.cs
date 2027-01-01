using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using TrailerStream;

public sealed class AccountChecks : IDisposable
{
    const string Secret = "OBVIOUSLY_FAKE_VALUE";
    const string Id = "abcdefghijk";
    const string Prefix = ".youtube.com\tTRUE\t/\tTRUE\t4102444800\t";
    const string Login = Prefix + "LOGIN_INFO\t" + Secret + "\n";
    const string Line = Login + Prefix + "SAPISID\t" + Secret + "\n";
    static readonly Trailer Sample = new("Test", 1000, [
        new("1", new("https://test.googlevideo.com/x"), "video/mp4", "avc1", "aac",
            640, 360, 30, 1, DateTimeOffset.UtcNow.AddHours(1))]);
    readonly Guid user = Guid.NewGuid(), other = Guid.NewGuid();
    readonly string data = Directory.CreateTempSubdirectory().FullName;
    readonly Accounts accounts;
    string Root => Path.Combine(data, "accounts");
    string Stored => Path.Combine(Root, user.ToString("N"));
    static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    public AccountChecks() => accounts = new(data, true);
    public void Dispose() => Directory.Delete(data, true);

    [Fact]
    public void Filter()
    {
        var input = "# Comment\r\n#HttpOnly_" + Line.Replace("\n", "\r\n") +
            "m.youtube.com\tFALSE\t/\tFALSE\t4102444800\tTEST\tFAKE_TWO\n" +
            Line.Replace("4102444800", "1").Replace(Secret, "EXPIRED");
        foreach (var host in new[] { "notyoutube.com", "youtube.com.evil.com", "google.com" })
            input += Line.Replace("youtube.com", host).Replace(Secret, "FOREIGN");
        var result = Encoding.UTF8.GetString(CookieFile.Filter(Bytes(input)));
        Assert.Contains("#HttpOnly_" + Line, result);
        Assert.Contains("FAKE_TWO", result);
        Assert.DoesNotContain("EXPIRED", result);
        Assert.DoesNotContain("FOREIGN", result);
    }

    [Fact]
    public void FullBrowserExportsAreAccepted()
    {
        var odd = "shop.example\tTRUE\t/\tFALSE\t1.5\todd name\t{\"a\": 1, FOREIGN}\n";
        var result = Encoding.UTF8.GetString(CookieFile.Filter(Bytes("\uFEFF# Netscape HTTP Cookie File\n" + odd + Line)));
        Assert.Contains(Secret, result);
        Assert.DoesNotContain("FOREIGN", result);
    }

    [Fact]
    public void RejectInvalidWithoutEcho()
    {
        foreach (var input in new[] { "", "# comment", Line.Replace("youtube", "notyoutube"),
            Line.Replace("4102444800", "0"), Line + "broken", Line + "# comment\0",
            Line + Line.Replace("TRUE", "yes"), Line + Line.Replace("4102444800", "-1"),
            Line + Line.Replace("/", "x"), Line + Line.Replace("FAKE", "A B"),
            Line + Line.Replace(".youtube", "..youtube"), Line + Line.Replace(Secret, "x\ry"),
            Line + Line.Replace(Secret, "x\ty"), Line + Line.Replace(Secret, "x\u007f") })
        {
            var error = Assert.Throws<InvalidDataException>(() => CookieFile.Filter(Bytes(input)));
            Assert.DoesNotContain(Secret, error.ToString());
        }
        Assert.Throws<InvalidDataException>(() => CookieFile.Filter([.. Bytes(Line), 0xff]));
    }

    TrailerStreamController Controller(Guid owner, Resolver? resolver = null, Proxy? proxy = null, int budget = 28000)
    {
        var context = new DefaultHttpContext();
        context.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("Jellyfin-UserId", owner.ToString("N")), new Claim(ClaimTypes.Role, "Administrator")], "fake"));
        context.Request.QueryString = new("?userId=" + other);
        context.Request.Body = new MemoryStream(Bytes(Line));
        return new(accounts, resolver ?? new Resolver((_, _) => Task.FromResult(Sample)), () => true, proxy)
            { ResolveBudget = TimeSpan.FromMilliseconds(budget), ControllerContext = new ControllerContext { HttpContext = context } };
    }

    [Fact]
    public async Task ClaimOnlyAndOffSwitch()
    {
        Assert.False(new Settings().AllowAccounts);
        var invalid = Controller(Guid.Empty);
        Assert.IsType<ForbidResult>(invalid.AccountStatus());
        Assert.IsType<ForbidResult>(invalid.Disconnect());
        Assert.IsType<ForbidResult>(await invalid.Connect(default));
        var admin = Controller(user);
        Assert.IsType<NoContentResult>(await admin.Connect(default));
        Assert.True(File.Exists(Stored));
        Assert.Null(accounts.Current(other));
        var current = accounts.Current(user)!;
        accounts.Enable(false);
        Assert.True(current.Revoked.IsCancellationRequested);
        Assert.Null(accounts.Current(user));
        Assert.IsType<ForbidResult>(await admin.Connect(default));
        Assert.Equal("""{"allowed":false,"connected":true}""",
            JsonSerializer.Serialize(Assert.IsType<JsonResult>(admin.AccountStatus()).Value));
        Assert.IsType<NoContentResult>(Controller(other).Disconnect());
        Assert.True(File.Exists(Stored));
        Assert.IsType<NoContentResult>(admin.Disconnect());
        Assert.False(File.Exists(Stored));
    }

    [Fact]
    public async Task BoundedEvenWithoutContentLength()
    {
        var admin = Controller(user);
        var full = Bytes(Line + "#" + new string('x', CookieFile.Limit - Line.Length - 1));
        admin.Request.Body = new MemoryStream(full);
        Assert.IsType<NoContentResult>(await admin.Connect(default));
        foreach (var bad in new byte[][] { [.. full, 10], Bytes(Secret) })
        {
            admin.Request.Body = new MemoryStream(bad);
            Assert.IsType<BadRequestObjectResult>(await admin.Connect(default));
        }
        Assert.Contains(Secret, File.ReadAllText(Stored));
    }

    [Fact]
    public async Task PrivateCopiesAndFilteredRefresh()
    {
        if (!OperatingSystem.IsLinux()) return;
        accounts.Put(user, Bytes(Line));
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Assert.Equal(mode | UnixFileMode.UserExecute, File.GetUnixFileMode(Root));
        Assert.Equal(mode, File.GetUnixFileMode(Stored));
        UnixFileMode copy = default;
        await accounts.Run(accounts.Current(user)!, (path, _) =>
        {
            if (OperatingSystem.IsLinux()) copy = File.GetUnixFileMode(path);
            File.WriteAllText(path, Line.Replace(Secret, "FAKE_REFRESH") + Line.Replace("youtube", "google"));
            return Task.FromResult(Sample);
        }, default);
        Assert.Equal(mode, copy);
        Assert.Equal(mode, File.GetUnixFileMode(Stored));
        Assert.Contains("FAKE_REFRESH", File.ReadAllText(Stored));
        Assert.DoesNotContain(Secret, File.ReadAllText(Stored));
        File.WriteAllText(Path.Combine(Root, ".tmp-leftover"), "FAKE");
        _ = new Accounts(data, false);
        Assert.Equal(Stored, Assert.Single(Directory.GetFiles(Root)));
    }

    [Fact]
    public void SymlinksNeverModifyTarget()
    {
        var target = Path.Combine(data, "target");
        Directory.CreateDirectory(target);
        Directory.CreateSymbolicLink(Root, target);
        Assert.Throws<IOException>(() => accounts.Put(user, Bytes(Line)));
        Assert.Empty(Directory.GetFiles(target));
        Directory.Delete(Root);
        accounts.Put(user, Bytes(Line));
        var victim = Path.Combine(target, "victim");
        File.Move(Stored, victim);
        File.CreateSymbolicLink(Stored, victim);
        Assert.Null(accounts.Current(user));
        accounts.Put(user, Bytes(Line.Replace(Secret, "FAKE_NEW")));
        Assert.Contains(Secret, File.ReadAllText(victim));
        Assert.Null(new FileInfo(Stored).LinkTarget);
    }

    [Theory]
    [InlineData("replace")]
    [InlineData("remove")]
    [InlineData("disable")]
    public async Task RevocationDuringRun(string action)
    {
        accounts.Put(user, Bytes(Line));
        var old = accounts.Current(user)!;
        var tickets = new Tickets(TimeSpan.FromMinutes(1));
        var token = tickets.Issue(new(user, Id, Sample, Sample.Formats[0], null, old));
        var done = new TaskCompletionSource<Trailer>();
        var running = accounts.Run(old, (path, _) =>
        {
            File.WriteAllText(path, Line.Replace(Secret, "STALE"));
            return done.Task;
        }, default);
        if (action == "replace") accounts.Put(user, Bytes(Line.Replace(Secret, "FAKE_NEW")));
        else if (action == "remove") accounts.Remove(user);
        else accounts.Enable(false);
        done.SetResult(Sample);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Null(tickets.Lookup(user, Id, token));
        Assert.Empty(Directory.GetFiles(Root, ".tmp-*"));
        if (action == "remove") Assert.False(File.Exists(Stored));
        else Assert.Contains(action == "replace" ? "FAKE_NEW" : Secret, File.ReadAllText(Stored));
    }

    [Fact]
    public async Task CacheAndConcurrentWorkByAccount()
    {
        accounts.Put(user, Bytes(Line));
        accounts.Put(other, Bytes(Line.Replace(Secret, "FAKE_OTHER")));
        int calls = 0;
        var gate = new TaskCompletionSource();
        var resolver = new Resolver(async (_, path, ct) =>
        {
            Interlocked.Increment(ref calls);
            await gate.Task.WaitAsync(ct);
            return Sample with { Title = path == null ? "public" :
                File.ReadAllText(path).Contains(Secret) ? "first" : "second" };
        }, accounts);
        Task<Trailer> Get(Guid owner) => resolver.Get(Id, default, account: accounts.Current(owner));
        var first = Get(user);
        var shared = Get(user);
        var second = Get(other);
        var anonymous = Get(Guid.Empty);
        gate.SetResult();
        Assert.Equal("first", (await first).Title);
        Assert.Same(await first, await shared);
        Assert.Equal("second", (await second).Title);
        Assert.Equal("public", (await anonymous).Title);
        Assert.Same(await first, await Get(user));
        Assert.Equal(3, calls);
        accounts.Put(user, Bytes(Line));
        Assert.NotSame(await first, await Get(user));
        accounts.Remove(user);
        Assert.Same(await anonymous, await Get(user));
        Assert.Equal(4, calls);
    }

    [Fact]
    public async Task FailureIsPrivateAndNeverRetries()
    {
        accounts.Put(user, Bytes(Line));
        int calls = 0;
        var resolver = new Resolver((_, path, _) =>
        {
            calls++;
            if (path == null) throw new ToolException("Login", Failure.Login);
            File.WriteAllText(path!, Line.Replace(Secret, "STALE"));
            throw new ToolException(Secret);
        }, accounts);
        var response = await Controller(user, resolver).Resolve(Id, 720, "aac,h264", default);
        Assert.Equal(502, Assert.IsType<StatusCodeResult>(response).StatusCode);
        Assert.Equal(2, calls);
        Assert.DoesNotContain(Secret, TrailerStreamController.LastResult);
        Assert.DoesNotContain(user.ToString("N"), TrailerStreamController.LastResult);
        Assert.Contains(Secret, File.ReadAllText(Stored));
        Assert.Equal(Stored, Assert.Single(Directory.GetFiles(Root)));
    }

    [Fact]
    public async Task TimeoutAndCancellationCleanUp()
    {
        accounts.Put(user, Bytes(Line));
        foreach (var cancel in new[] { false, true })
        {
            using var stop = new CancellationTokenSource();
            var running = accounts.Run(accounts.Current(user)!, async (_, ct) =>
            {
                await Runner.Run("/bin/sleep", ["10"], ct, cancel ? 5000 : 100);
                return Sample;
            }, stop.Token);
            if (cancel) stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
            Assert.Equal(Stored, Assert.Single(Directory.GetFiles(Root)));
        }
    }

    [Fact]
    public async Task JellyfinDeletionRevokesAndStopsLateUploads()
    {
        accounts.Put(user, Bytes(Line));
        accounts.Put(other, Bytes(Line));
        var current = accounts.Current(user)!;
        var fake = new Jellyfin.Database.Implementations.Entities.User("fake", "fake", "fake") { Id = user };
        await new AccountCleanup(accounts).OnEvent(new(fake));
        Assert.True(current.Revoked.IsCancellationRequested);
        Assert.False(File.Exists(Stored));
        Assert.False(accounts.Put(user, Bytes(Line)));
        Assert.NotNull(accounts.Current(other));
    }

    [Fact]
    public async Task RejectReflectedValuesAndSymlinkOnRefresh()
    {
        accounts.Put(user, Bytes(Line));
        var current = accounts.Current(user)!;
        foreach (var result in new[] {
            Sample with { Title = "Echo " + Secret },
            Sample with { Formats = [Sample.Formats[0] with { Url = new("https://test.googlevideo.com/?x=" + Secret) }] }
        })
        {
            var error = await Assert.ThrowsAsync<ToolException>(() =>
                accounts.Run(current, (_, _) => Task.FromResult(result), default));
            Assert.DoesNotContain(Secret, error.ToString());
        }
        await Assert.ThrowsAsync<ToolException>(() => accounts.Run(current, (path, _) =>
        {
            File.Delete(path);
            File.CreateSymbolicLink(path, Stored);
            return Task.FromResult(Sample);
        }, default));
        Assert.Equal(Stored, Assert.Single(Directory.GetFiles(Root)));
    }

    sealed class MediaOrigin : HttpMessageHandler
    {
        public HttpRequestMessage? Request;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = request;
            var content = new ByteArrayContent([1]);
            content.Headers.ContentRange = new(0, 0, 1);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content });
        }
    }

    [Fact]
    public async Task MediaRenewsWithSameAccountAndNoProxyCookies()
    {
        accounts.Put(user, Bytes(Line));
        accounts.Put(other, Bytes(Line.Replace(Secret, "FAKE_OTHER")));
        var calls = new List<bool>();
        var resolver = new Resolver((_, path, _) =>
        {
            if (path == null) throw new ToolException("Login", Failure.Login);
            calls.Add(path != null && File.ReadAllText(path).Contains(Secret));
            return Task.FromResult(calls.Count == 1 ? Sample with {
                Formats = [Sample.Formats[0] with { Expires = DateTimeOffset.MinValue }]
            } : Sample);
        }, accounts);
        var origin = new MediaOrigin();
        using var client = new HttpClient(origin);
        var controller = Controller(user, resolver, new Proxy(client));
        var result = await controller.Resolve(Id, 720, "aac,h264", default);
        var json = JsonSerializer.Serialize(Assert.IsType<JsonResult>(result).Value);
        Assert.DoesNotContain(Secret, json);
        using var doc = JsonDocument.Parse(json);
        var token = doc.RootElement.GetProperty("video").GetProperty("path").GetString()!.Split('/').Last();
        controller.Request.Headers.Cookie = "fake=" + Secret;
        Assert.IsType<EmptyResult>(await controller.Media(Id, "video", token, default));
        Assert.Equal([true, true], calls);
        Assert.NotNull(origin.Request);
        Assert.False(origin.Request.Headers.Contains("Cookie"));
        Assert.DoesNotContain(Secret, origin.Request.ToString());
        accounts.Enable(false);
        Assert.Equal(410, Assert.IsType<StatusCodeResult>(await controller.Media(Id, "video", token, default)).StatusCode);
    }

    [Fact]
    public async Task FakeToolGetsOnlyPathAndItsStderrIsPrivate()
    {
        if (!OperatingSystem.IsLinux()) return;
        var script = Path.Combine(data, "fake-tool");
        File.WriteAllText(script, """
            #!/bin/sh
            for arg do
                case "$arg" in *OBVIOUSLY_FAKE_VALUE*) exit 2;; esac
                if [ "$previous" = "--cookies" ]; then
                    test -f "$arg" && echo "$arg" > seen
                    echo "ERROR: $(cat "$arg")" >&2
                fi
                previous="$arg"
            done
            exit 1
            """);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        accounts.Put(user, Bytes(Line));
        var error = await Assert.ThrowsAsync<ToolException>(() => accounts.Run(accounts.Current(user)!,
            (path, ct) => Resolver.Extract(new(script, "deno", script, "", ""), Id, ct, path), default));
        Assert.DoesNotContain(Secret, error.ToString());
        var seen = File.ReadAllText(Path.Combine(data, "seen")).Trim();
        Assert.StartsWith(Path.Combine(Root, ".tmp-"), seen);
        Assert.False(File.Exists(seen));
    }

    [Fact]
    public async Task LastCallerCancellationWaitsForCleanup()
    {
        accounts.Put(user, Bytes(Line));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = new Resolver(async (_, _, ct) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return Sample;
        }, accounts);
        using var cancellation = new CancellationTokenSource();
        var request = resolver.Get(Id, cancellation.Token, account: accounts.Current(user));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        Assert.Equal(Stored, Assert.Single(Directory.GetFiles(Root)));
    }

    [Fact]
    public void StaticAssets()
    {
        const string warning = "It's recommended to use a spare Google account.";
        var c = Controller(Guid.Empty);
        Assert.IsType<ForbidResult>(c.AccountResult());
        foreach (Func<IActionResult> action in new Func<IActionResult>[] { c.ConnectPage, c.Script, c.Style })
        {
            c.Response.Headers.Clear();
            using var reader = new StreamReader(Assert.IsType<FileStreamResult>(action()).FileStream);
            var body = reader.ReadToEnd();
            Assert.NotEmpty(body);
            if (action == c.ConnectPage) Assert.Contains(warning, body);
            var headers = c.Response.Headers;
            Assert.Equal("no-store", headers.CacheControl.ToString());
            Assert.Equal("nosniff", headers.XContentTypeOptions.ToString());
            Assert.Equal("no-referrer", headers["Referrer-Policy"].ToString());
            Assert.Equal("default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; form-action 'none'; base-uri 'none'; frame-ancestors 'none'",
                headers.ContentSecurityPolicy.ToString());
        }
        using var admin = new StreamReader(typeof(Plugin).Assembly.GetManifestResourceStream("TrailerStream.settings.html")!);
        Assert.Contains(warning, admin.ReadToEnd());
    }

    [Theory]
    [InlineData(15)]
    [InlineData(16)]
    public async Task ReflectedValueBoundary(int length)
    {
        var value = new string('x', length);
        accounts.Put(user, Bytes(Line.Replace(Secret, value)));
        var run = accounts.Run(accounts.Current(user)!, (_, _) => Task.FromResult(Sample with { Title = value }), default);
        if (length == 16) await Assert.ThrowsAsync<ToolException>(() => run);
        else Assert.Equal(value, (await run).Title);
    }

    [Fact]
    public async Task LoginRequiresBothCookiesAndExpiryPromptsReconnect()
    {
        foreach (var incomplete in new[] { Login, Line.Replace("LOGIN_INFO", "SID"), Line.Replace("SAPISID", "__Secure-3PSID") })
        {
            var c = Controller(user);
            c.Request.Body = new MemoryStream(Bytes(incomplete));
            var error = Assert.IsType<BadRequestObjectResult>(await c.Connect(default));
            Assert.Equal(CookieFile.MissingLogin, error.Value);
        }
        foreach (var name in new[] { "__Secure-1PAPISID", "__Secure-3PAPISID" })
            Assert.True(accounts.Put(user, Bytes(Line.Replace("SAPISID", name))));
        File.WriteAllText(Stored, Line.Replace("4102444800", "1"));
        var expired = await Assert.ThrowsAsync<ToolException>(() =>
            accounts.Run(accounts.Current(user)!, (_, _) => Task.FromResult(Sample), default));
        Assert.Contains("Reconnect", expired.Message);
    }

    [Fact]
    public async Task SessionAndShortCookies()
    {
        var session = Prefix.Replace("4102444800", "0") + "YSC\tFAKE\n";
        var pref = Prefix + "PREF\t" + Secret + "\n";
        Assert.Throws<InvalidDataException>(() => CookieFile.Filter(Bytes(session + pref)));
        accounts.Put(user, Bytes(session + Line.Replace(Secret, "1") + pref.Replace(Secret, "GPS=1")));
        Assert.DoesNotContain("YSC", File.ReadAllText(Stored));
        var trailer = Sample with { Title = "PREF GPS=1" };
        Assert.Same(trailer, await accounts.Run(accounts.Current(user)!, (_, _) => Task.FromResult(trailer), default));
    }

    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Time = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Time;
    }

    [Theory]
    [InlineData("Please sign in", "Reconnect")]
    [InlineData("Sign in to confirm you're not a bot", "Reconnect")]
    [InlineData("Sign in to confirm your age", "18+")]
    [InlineData("This video is age-restricted", "18+")]
    public async Task ChallengeIsSharedButResultsArePrivate(string error, string expected)
    {
        var clock = new Clock();
        var calls = new List<string?>();
        var resolver = new Resolver((_, path, _) =>
        {
            calls.Add(path == null ? null : File.ReadAllText(path));
            throw new ToolException(Secret, Runner.Classify("ERROR: [youtube] abcdefghijk: " + error));
        }, accounts, clock);
        accounts.Put(user, Bytes(Line));
        var first = Controller(user, resolver);
        var second = Controller(other, resolver);
        static string Result(TrailerStreamController c) =>
            JsonSerializer.SerializeToElement(Assert.IsType<JsonResult>(c.AccountResult()).Value).GetProperty("result").GetString()!;
        await second.Resolve(Id, 720, "aac,h264", default);
        Assert.Contains("No account is connected", Result(second));
        await first.Resolve(Id, 720, "aac,h264", default);
        Assert.Contains(expected, Result(first));
        Assert.Contains(expected, TrailerStreamController.LastResult);
        Assert.DoesNotContain(Secret, Result(first));
        Assert.DoesNotContain(expected, Result(second));
        Assert.Equal(2, calls.Count);
        Assert.Null(calls[0]);
        Assert.Contains(Secret, calls[1]);
        accounts.Put(other, Bytes(Line.Replace(Secret, "SECOND")));
        await second.Resolve(Id, 720, "aac,h264", default);
        Assert.Contains("SECOND", calls[2]);
        accounts.Enable(false);
        await first.Resolve(Id, 720, "aac,h264", default);
        Assert.Equal(3, calls.Count);
        clock.Time += TimeSpan.FromMinutes(11);
        await first.Resolve(Id, 720, "aac,h264", default);
        Assert.Equal(4, calls.Count);
        Assert.Null(calls[3]);
    }

    [Theory]
    [InlineData("Private video. Sign in if you've been granted access")]
    [InlineData("Video removed")]
    [InlineData("Requested format is not available")]
    [InlineData("Connection refused")]
    public async Task OtherFailuresNeverRetry(string error)
    {
        accounts.Put(user, Bytes(Line));
        int calls = 0;
        var resolver = new Resolver((_, _, _) =>
        {
            calls++;
            throw new ToolException("Failed", Runner.Classify("WARNING: age-restricted\nERROR: " + error));
        }, accounts);
        await Controller(user, resolver).Resolve(Id, 720, "aac,h264", default);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task PublicPlaybackAndRefreshStayAnonymous()
    {
        accounts.Put(user, Bytes(Line));
        var calls = new List<string?>();
        var resolver = new Resolver((_, path, _) =>
        {
            calls.Add(path);
            return Task.FromResult(calls.Count == 2 ? Sample with {
                Formats = [Sample.Formats[0] with { Expires = DateTimeOffset.MinValue }]
            } : Sample);
        }, accounts);
        using var client = new HttpClient(new MediaOrigin());
        var first = Controller(user, resolver, new Proxy(client));
        await first.Resolve(Id, 720, "aac,h264", default);
        await Controller(other, resolver).Resolve(Id, 720, "aac,h264", default);
        var unsupported = await first.Resolve(Id, 720, "av1", default);
        Assert.Equal(422, Assert.IsType<StatusCodeResult>(unsupported).StatusCode);
        Assert.Single(calls);
        const string fresh = "12345678901";
        var result = await first.Resolve(fresh, 720, "aac,h264", default);
        var json = JsonSerializer.SerializeToElement(Assert.IsType<JsonResult>(result).Value);
        var token = json.GetProperty("video").GetProperty("path").GetString()!.Split('/').Last();
        Assert.IsType<EmptyResult>(await first.Media(fresh, "video", token, default));
        Assert.Equal(3, calls.Count);
        Assert.All(calls, Assert.Null);
    }

    [Fact]
    public async Task DeadlineIncludesSlotWait()
    {
        int calls = 0;
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = new Resolver(async (_, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 2) busy.SetResult();
            await release.Task.WaitAsync(ct);
            return Sample;
        });
        var a = resolver.Get("12345678901", default);
        var b = resolver.Get("12345678902", default);
        try
        {
            await busy.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var c = Controller(user, resolver, budget: 100);
            var response = await c.Resolve(Id, 720, "aac,h264", default).WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(504, Assert.IsType<StatusCodeResult>(response).StatusCode);
            Assert.Equal(2, calls);
        }
        finally { release.SetResult(); }
        await Task.WhenAll(a, b);
    }

    [Fact]
    public async Task DeadlineCancelsFallback()
    {
        accounts.Put(user, Bytes(Line));
        int calls = 0;
        var resolver = new Resolver(async (_, path, ct) =>
        {
            calls++;
            if (path == null) throw new ToolException("Login", Failure.Login);
            await Task.Delay(Timeout.Infinite, ct);
            return Sample;
        }, accounts);
        var c = Controller(user, resolver, budget: 200);
        var response = await c.Resolve(Id, 720, "aac,h264", default).WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(504, Assert.IsType<StatusCodeResult>(response).StatusCode);
        Assert.Equal(2, calls);
        Assert.True(SpinWait.SpinUntil(() => Directory.GetFiles(Root, ".tmp-*").Length == 0, 2000));
    }
}
