using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TrailerStream;

internal record Toolset(string Yt, string Runtime, string Js, string Version, string JsVersion);

internal sealed class Installer(string root, HttpClient? transport = null)
{
    static readonly HttpClient DefaultClient = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        MaxResponseContentBufferSize = 128 << 20,
        DefaultRequestHeaders = { { "User-Agent", "TrailerStream/1.0" } }
    };
    readonly HttpClient client = transport ?? DefaultClient;
    readonly SemaphoreSlim gate = new(1);
    string Pointer => Path.Combine(root, "active.json");
    public Toolset? Active => File.Exists(Pointer) ? JsonSerializer.Deserialize<Toolset>(File.ReadAllText(Pointer)) : null;
    public string Status { get; private set; } = "Idle";

    async Task<HttpResponseMessage> Download(string url, CancellationToken ct)
    {
        var uri = new Uri(url);
        for (int i = 0; i < 4; i++)
        {
            if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo != "" ||
                uri.Host is not ("github.com" or "release-assets.githubusercontent.com" or "api.github.com"))
                throw new InvalidDataException();
            var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == HttpStatusCode.OK) return response;
            using (response)
            {
                if ((int)response.StatusCode is < 300 or >= 400 || response.Headers.Location is not {} location)
                    throw new HttpRequestException();
                uri = new Uri(uri, location);
            }
        }
        throw new HttpRequestException();
    }

    async Task<string> Metadata(string url, CancellationToken ct)
    {
        using var response = await Download(url, ct);
        await response.Content.LoadIntoBufferAsync(1 << 20, ct);
        return await response.Content.ReadAsStringAsync(ct);
    }

    // Resolve the latest tag once, so both files come from the same release.
    async Task<(string Version, string Url, string Hash)> Release(string repo, string file, string sums, CancellationToken ct)
    {
        var prefix = $"https://github.com/{repo}/releases/";
        using var response = await client.GetAsync(prefix + "latest/download/" + sums, HttpCompletionOption.ResponseHeadersRead, ct);
        var location = response.Headers.Location?.AbsoluteUri ?? "";
        var match = Regex.Match(location, "^" + Regex.Escape(prefix) + @"download/(v?[0-9.]+)/" + Regex.Escape(sums) + "$");
        if (!match.Success) throw new InvalidDataException();
        var version = match.Groups[1].Value;
        var hash = (await Metadata(location, ct)).Split('\n')
            .Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Single(parts => parts.Length == 2 && parts[1].TrimStart('*') == file)[0];
        return (version, prefix + "download/" + version + "/" + file, hash);
    }

    async Task<(string Version, string Url, string Hash)> QuickJs(string arch, CancellationToken ct)
    {
        const string repo = "quickjs-ng/quickjs";
        using var doc = JsonDocument.Parse(await Metadata($"https://api.github.com/repos/{repo}/releases/latest", ct));
        var name = "qjs-linux-" + arch;
        var asset = doc.RootElement.GetProperty("assets").EnumerateArray().Single(a => a.GetProperty("name").GetString() == name);
        var tag = doc.RootElement.GetProperty("tag_name").GetString()!;
        var digest = asset.GetProperty("digest").GetString()!;
        if (!Regex.IsMatch(tag, @"\Av?[0-9.]+\z") || !digest.StartsWith("sha256:", StringComparison.Ordinal)) throw new InvalidDataException();
        return (tag, $"https://github.com/{repo}/releases/download/{tag}/{name}", digest[7..]);
    }

    internal static async Task Verify(Stream input, string hash, CancellationToken ct)
    {
        if (!Convert.ToHexString(await SHA256.HashDataAsync(input, ct)).Equals(hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Checksum mismatch");
    }

    async Task Fetch(string url, string hash, string path, bool zip, CancellationToken ct)
    {
        using var response = await Download(url, ct);
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using var file = new FileStream(zip ? path + ".zip" : path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        var buffer = new byte[65536];
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            if (file.Length + read > 128 << 20) throw new InvalidDataException();
            await file.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        file.Position = 0;
        await Verify(file, hash, ct);
        if (zip)
        {
            file.Position = 0;
            using var archive = new ZipArchive(file, ZipArchiveMode.Read, true);
            var entry = archive.Entries.Single(e => e.FullName == "deno");
            if (entry.Length > 384 << 20) throw new InvalidDataException();
            await using var output = new FileStream(path, FileMode.CreateNew);
            await using var source = entry.Open();
            await source.CopyToAsync(output, ct);
            File.Delete(path + ".zip");
        }
    }

    // Never remove the previous generation or a recently used generation.
    void Prune(string current, Toolset? previous, string? custom)
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                if (!Guid.TryParseExact(Path.GetFileName(dir), "N", out _) || dir == current ||
                    dir == Path.GetDirectoryName(previous?.Js) || dir == Path.GetDirectoryName(custom) ||
                    dir == Path.GetDirectoryName(previous?.Yt) || File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint) ||
                    Directory.GetLastWriteTimeUtc(dir) > DateTime.UtcNow.AddDays(-1)) continue;
                foreach (var tool in new[] { "yt-dlp", "deno", "qjs" })
                    File.Delete(Path.Combine(dir, tool));
                if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public async Task<Toolset> Update(string? custom, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        ct = deadline.Token;
        await gate.WaitAsync(ct);
        var dir = Path.Combine(root, Guid.NewGuid().ToString("N"));
        try
        {
            Status = "Checking releases";
            var arch = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => "aarch64",
                Architecture.X64 => "x86_64",
                _ => throw new PlatformNotSupportedException()
            };
            bool musl = RuntimeInformation.RuntimeIdentifier.Contains("musl") || File.Exists($"/lib/ld-musl-{arch.Replace('_','-')}.so.1");
            var ytAsset = "yt-dlp_" + (musl ? "musl" : "") + "linux" + (arch == "aarch64" ? "_aarch64" : "");
            var deno = $"deno-{arch}-unknown-linux-gnu.zip";
            var js = musl ? await QuickJs(arch, ct) : await Release("denoland/deno", deno, deno + ".sha256sum", ct);
            var runtime = musl ? "quickjs" : "deno";
            var local = !string.IsNullOrWhiteSpace(custom);
            if (local && !Path.IsPathFullyQualified(custom!)) throw new InvalidDataException();
            var yt = local ? (Version: "custom", Url: "", Hash: "") : await Release("yt-dlp/yt-dlp", ytAsset, "SHA2-256SUMS", ct);
            var previous = Active;
            if (previous != null && (local ? previous.Yt == custom && previous.Version.StartsWith("custom ") : previous.Version == yt.Version)
                && previous.JsVersion == js.Version
                && previous.Runtime == runtime && File.Exists(previous.Yt) && File.Exists(previous.Js))
            {
                if (local)
                    await Runner.Run(previous.Yt, ["--ignore-config", "--no-plugin-dirs", "--version"], ct);
                Status = "Up to date";
                return previous;
            }
            Status = "Downloading and verifying";
            Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var pair = new Toolset(local ? custom! : Path.Combine(dir, "yt-dlp"), runtime,
                Path.Combine(dir, musl ? "qjs" : "deno"), yt.Version, js.Version);
            if (!local) await Fetch(yt.Url, yt.Hash, pair.Yt, false, ct);
            await Fetch(js.Url, js.Hash, pair.Js, !musl, ct);
            const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserExecute;
            File.SetUnixFileMode(pair.Js, mode);
            if (!local) File.SetUnixFileMode(pair.Yt, mode);
            await Runner.Run(pair.Js, [musl ? "--help" : "--version"], ct);
            var version = await Runner.Run(pair.Yt, ["--ignore-config", "--no-plugin-dirs", "--version"], ct);
            if (local) pair = pair with { Version = "custom " + version.Trim() };
            var tmp = Path.Combine(dir, "active.tmp");
            await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(pair), ct);
            File.Move(tmp, Pointer, true);
            Prune(dir, previous, custom);
            Status = "Ready";
            return pair;
        }
        catch
        {
            Status = "Update failed. Check network, platform and file permissions.";
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            throw;
        }
        finally { gate.Release(); }
    }
}
