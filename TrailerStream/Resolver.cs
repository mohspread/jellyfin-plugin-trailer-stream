using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;

namespace TrailerStream;

internal record Format(string Id, Uri Url, string Mime, string Video, string Audio,
    int Width, int Height, double Fps, double Rate, DateTimeOffset Expires);

internal record Trailer(string Title, long DurationMs, Format[] Formats)
{
    internal static bool Allowed(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == "https" &&
        uri.IsDefaultPort && uri.UserInfo == "" && uri.HostNameType == UriHostNameType.Dns &&
        Regex.IsMatch(uri.IdnHost, @"\A(?:[a-z0-9-]+\.)+googlevideo\.com\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static Trailer Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var formats = new List<Format>();
        static string Str(JsonElement f, string key) =>
            f.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        static double Num(JsonElement f, string key) =>
            f.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
        foreach (var f in root.GetProperty("formats").EnumerateArray())
        {
            if (Str(f, "protocol") != "https" || !Uri.TryCreate(Str(f, "url"), UriKind.Absolute, out var uri)
                || !Allowed(uri) || (f.TryGetProperty("has_drm", out var drm) && drm.ValueKind == JsonValueKind.True))
                continue;
            var video = Str(f, "vcodec");
            var audio = Str(f, "acodec");
            var mime = Str(f, "ext") switch
            {
                "m4a" => "audio/mp4",
                "mp4" => video == "none" ? "audio/mp4" : "video/mp4",
                "webm" => video == "none" ? "audio/webm" : "video/webm",
                _ => ""
            };
            if (mime == "" || video == "" || audio == "") continue;
            var expiry = DateTimeOffset.UtcNow.AddMinutes(10);
            if (QueryHelpers.ParseQuery(uri.Query).TryGetValue("expire", out var exp) && long.TryParse(exp, out var seconds))
                expiry = DateTimeOffset.FromUnixTimeSeconds(seconds);
            formats.Add(new(Str(f, "format_id"), uri, mime, video, audio, (int)Num(f, "width"),
                (int)Num(f, "height"), Num(f, "fps"), Math.Max(Num(f, "tbr"), Num(f, "abr")), expiry));
        }
        return new(Str(root, "title"), (long)(1000 * Num(root, "duration")), formats.ToArray());
    }

    static string Family(string codec) => codec.Trim().ToLowerInvariant().Split('.')[0] switch
    {
        "avc1" or "avc" or "h264" or "video/avc" => "h264",
        "vp09" or "vp9" => "vp9",
        "video/x-vnd" when codec.Trim().Equals("video/x-vnd.on2.vp9", StringComparison.OrdinalIgnoreCase) => "vp9",
        "av01" or "av1" or "video/av01" => "av1",
        "mp4a" or "aac" or "audio/mp4a-latm" => "aac",
        "audio/opus" or "opus" => "opus",
        _ => ""
    };

    public (Format Video, Format? Audio)? Select(int height, string codecs)
    {
        var supported = codecs.Split(',').Select(Family).Where(x => x != "").ToHashSet();
        bool AudioOk(Format f) => Family(f.Audio) is "aac" or "opus" && supported.Contains(Family(f.Audio));
        var audio = Formats.Where(f => f.Video == "none" && AudioOk(f)).MaxBy(f => f.Rate);
        var videos = Formats.Where(f => f.Height > 0 && f.Height <= height && f.Width > 0
            && supported.Contains(Family(f.Video))).OrderByDescending(f => f.Height)
            .ThenByDescending(f => f.Fps).ThenByDescending(f => f.Rate);
        if (audio != null && videos.FirstOrDefault(f => f.Audio == "none") is {} separate)
            return (separate, audio);
        return videos.FirstOrDefault(AudioOk) is {} combined ? (combined, null) : null;
    }
}

internal enum Failure { Other, Login, Bot, Age }

/// <summary>A tool failure with a message that is safe to show to administrators.</summary>
internal sealed class ToolException(string message, Failure reason = Failure.Other) : Exception(message)
{
    public Failure Reason { get; } = reason;
}

internal static class Runner
{
    // A warning from a different player client is not the reason extraction failed.
    internal static Failure Classify(string output)
    {
        var line = output.Split('\n').LastOrDefault(x => x.StartsWith("ERROR:", StringComparison.Ordinal));
        if (line == null) return Failure.Other;
        bool Has(string phrase) => line.Contains(phrase, StringComparison.OrdinalIgnoreCase);
        if (Has("private") || Has("removed") || Has("requested format") || Has("unavailable in your country"))
            return Failure.Other;
        if (Has("age-verification") || Has("confirm your age") || Has("age-restricted") || Has("age restricted") || Has("age verification"))
            return Failure.Age;
        if (Has("not a bot") || Has("captcha challenge")) return Failure.Bot;
        return Has("sign in") || Has("login required") || Has("login details are needed") ? Failure.Login : Failure.Other;
    }

    // Links are removed because resolved addresses are private.
    internal static string Reason(string output)
    {
        var line = output.Split('\n').LastOrDefault(x => x.StartsWith("ERROR:", StringComparison.Ordinal))?.Trim() ?? "Trailer extraction failed";
        line = Regex.Replace(line, @"https?://\S+", "[link]");
        return line.Length > 300 ? line[..300] : line;
    }

    public static async Task<string> Run(string path, string[] args, CancellationToken ct, int timeoutMs = 25000)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeoutMs);
        var token = deadline.Token;
        token.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(path)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, WorkingDirectory = Path.GetDirectoryName(path)!
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        info.Environment["DENO_NO_UPDATE_CHECK"] = "1";
        var js = args.FirstOrDefault(x => x.StartsWith("quickjs:") || x.StartsWith("deno:"));
        if (js != null) info.Environment["TMPDIR"] = Path.GetDirectoryName(js[(js.IndexOf(':') + 1)..]);
        using var process = Process.Start(info)!;
        try
        {
            async Task<string> Errors()
            {
                var prefix = new char[16384];
                var count = await process.StandardError.ReadBlockAsync(prefix, token);
                await process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
                return new string(prefix, 0, count);
            }
            var drain = Errors();
            var output = new StringBuilder();
            var buffer = new char[8192];
            while (await process.StandardOutput.ReadAsync(buffer, token) is > 0 and var count)
            {
                if (output.Length + count > 16_777_216) throw new InvalidDataException();
                output.Append(buffer, 0, count);
            }
            await process.WaitForExitAsync(token);
            var message = await drain;
            if (process.ExitCode != 0)
            {
                bool account = args.Contains("--cookies");
                var reason = account && message.Contains("The provided YouTube account cookies are no longer valid")
                    ? Failure.Login : Classify(message);
                throw new ToolException(reason != Failure.Other ?
                    "YouTube requires sign-in" :
                    // Output from a signed-in run could contain private values.
                    account ? "Trailer extraction failed" : Reason(message), reason);
            }
            return output.ToString();
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync();
            }
        }
    }
}

internal sealed class Resolver(Func<string, string?, CancellationToken, Task<Trailer>> fetch, Accounts? accounts, TimeProvider? clock = null)
{
    public Resolver(Func<string, CancellationToken, Task<Trailer>> fetch) : this((id, _, ct) => fetch(id, ct), null) { }

    sealed class Entry
    {
        public CancellationTokenSource Stop { get; } = new();
        public Task<Trailer> Work { get; set; } = null!;
        public DateTimeOffset RetryAfter;
        public int Users;
        public CancellationTokenRegistration Registration;
    }

    readonly Dictionary<(string Id, Account? Account), Entry> entries = new();
    static readonly SemaphoreSlim Slots = new(2);
    // Searches share the limit on concurrent processes.
    public static async Task<T> Limited<T>(Func<Task<T>> work, CancellationToken ct)
    {
        await Slots.WaitAsync(ct);
        try { return await work(); }
        finally { Slots.Release(); }
    }

    public static bool Valid(string id) => Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{11}\z");

    public static async Task<Trailer> Extract(Toolset tools, string id, CancellationToken ct, string? cookies = null)
    {
        if (!Valid(id)) throw new ArgumentException();
        return Trailer.Parse(await Runner.Run(tools.Yt, ["--ignore-config", "--no-plugin-dirs",
            "--no-remote-components", "--no-cache-dir", "--no-playlist", "-J", "--no-js-runtimes",
            "--js-runtimes", tools.Runtime + ":" + tools.Js, "--retries", "0", "--extractor-retries", "0",
            .. cookies == null ? Array.Empty<string>() : new[] { "--cookies", cookies },
            "--", "https://www.youtube.com/watch?v=" + id], ct));
    }

    DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    async Task<Trailer> Load(string id, Account? account, Entry entry)
    {
        var ct = entry.Stop.Token;
        await Slots.WaitAsync(ct);
        try
        {
            return account == null ? await fetch(id, null, ct) :
                await accounts!.Run(account, (file, token) => fetch(id, file, token), ct);
        }
        catch (ToolException e) when (account == null && e.Reason != Failure.Other)
        {
            entry.RetryAfter = Now.AddMinutes(10);
            throw;
        }
        finally { Slots.Release(); }
    }

    public async Task<Trailer> Get(string id, CancellationToken ct, Trailer? stale = null, Account? account = null)
    {
        if (!Valid(id)) throw new ArgumentException();
        ct.ThrowIfCancellationRequested();
        var key = (id, account);
        Entry entry;
        lock (entries)
        {
            account?.Revoked.ThrowIfCancellationRequested();
            if (!entries.TryGetValue(key, out entry!) || entry.Stop.IsCancellationRequested ||
                (entry.Work.IsCompleted && (!entry.Work.IsCompletedSuccessfully ? Now >= entry.RetryAfter :
                 ReferenceEquals(stale, entry.Work.Result) || entry.Work.Result.Formats.Length == 0 ||
                 entry.Work.Result.Formats.Any(f => f.Expires <= DateTimeOffset.UtcNow.AddMinutes(2)))))
            {
                entry?.Registration.Unregister();
                if (entries.Count >= 128)
                {
                    var old = entries.FirstOrDefault(p => p.Value.Work.IsCompleted);
                    if (old.Value == null) throw new InvalidOperationException();
                    old.Value.Registration.Unregister();
                    entries.Remove(old.Key);
                }
                entries[key] = entry = new();
                entry.Work = Load(id, account, entry);
                if (account != null)
                    entry.Registration = account.Revoked.Register(() =>
                    {
                        lock (entries)
                        {
                            if (entries.GetValueOrDefault(key) == entry) entries.Remove(key);
                            entry.Stop.Cancel();
                        }
                    });
            }
            entry.Users++;
        }
        try
        {
            var result = await entry.Work.WaitAsync(ct);
            account?.Revoked.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            bool stopping;
            lock (entries)
            {
                stopping = --entry.Users == 0 && !entry.Work.IsCompleted;
                if (stopping) entry.Stop.Cancel();
            }
            // The last signed-in caller waits for process termination and private file cleanup.
            if (stopping && account != null)
                await ((Task)entry.Work).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
