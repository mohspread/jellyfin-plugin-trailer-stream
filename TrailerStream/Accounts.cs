using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace TrailerStream;

internal static class CookieFile
{
    public const string MissingLogin = "No signed-in YouTube cookies found. Export again while signed in.";
    public const int Limit = 256 * 1024;
    static readonly UTF8Encoding Utf8 = new(false, true);

    const string Header = "# Netscape HTTP Cookie File\n";
    // Canonicalization may add a header and a final newline to a full-size upload.
    public static int StoredLimit => Limit + Header.Length + 1;

    public static byte[] Filter(ReadOnlySpan<byte> bytes, bool stored = false)
    {
        if (bytes.Length > (stored ? StoredLimit : Limit)) throw new InvalidDataException();
        string text;
        try { text = Utf8.GetString(bytes); }
        catch (DecoderFallbackException) { throw new InvalidDataException(); }
        var output = new StringBuilder(Header);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool loginInfo = false, apiSid = false;
        foreach (var line in text.TrimStart('\uFEFF').Replace("\r\n", "\n").Split('\n'))
        {
            if (line.Any(c => char.IsControl(c) && c != '\t')) throw new InvalidDataException();
            bool http = line.StartsWith("#HttpOnly_", StringComparison.Ordinal);
            if (line == "" || (!http && line.StartsWith('#'))) continue;
            var fields = (http ? line[10..] : line).Split('\t');
            var domain = fields[0].ToLowerInvariant();
            bool dotted = domain.StartsWith('.');
            var host = dotted ? domain[1..] : domain;
            // Full-browser exports contain other sites. Drop those without judging their values.
            if (fields.Length == 7 && host != "youtube.com" && !host.EndsWith(".youtube.com", StringComparison.Ordinal)) continue;
            if (fields.Length != 7 || fields[0].Any(c => !char.IsAscii(c)) || host.Length > 253 ||
                host.Split('.').Any(s => s.Length is 0 or > 63 || s.StartsWith('-') || s.EndsWith('-') ||
                    s.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')) ||
                fields[1] != (dotted ? "TRUE" : "FALSE") ||
                !fields[2].StartsWith('/') || fields[2].Any(c => c > '~' || c == ';') ||
                fields[3] is not ("TRUE" or "FALSE") ||
                !long.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out var expiry) ||
                !Regex.IsMatch(fields[5], @"\A[a-zA-Z0-9!#$%&'*+.^_`|~-]+\z") ||
                fields[6].Any(c => c < '!' || c > '~' || c is '"' or ',' or ';' or '\\'))
                throw new InvalidDataException();
            if (expiry <= now || fields[6] == "") continue;
            fields[0] = domain;
            if (http) output.Append("#HttpOnly_");
            output.AppendJoin('\t', fields).Append('\n');
            // yt-dlp checks both cookies at https://www.youtube.com/ (_has_auth_cookies).
            if (fields[2] == "/" && host is "youtube.com" or "www.youtube.com")
            {
                loginInfo |= fields[5] == "LOGIN_INFO";
                apiSid |= fields[5] is "SAPISID" or "__Secure-1PAPISID" or "__Secure-3PAPISID";
            }
        }
        if (!loginInfo || !apiSid) throw new InvalidDataException(MissingLogin);
        if (output.Length > StoredLimit) throw new InvalidDataException();
        return Utf8.GetBytes(output.ToString());
    }
}

// A new identity for every upload, even when the bytes are identical.
internal sealed class Account(Guid user)
{
    public Guid User { get; } = user;
    readonly CancellationTokenSource revoked = new();
    public CancellationToken Revoked => revoked.Token;
    public void Revoke() => _ = revoked.CancelAsync();
}

internal sealed class Accounts
{
    const UnixFileMode FileModeBits = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    const UnixFileMode DirectoryBits = FileModeBits | UnixFileMode.UserExecute;
    readonly string root;
    readonly Dictionary<Guid, Account> active = new();
    readonly Dictionary<Guid, string> results = new();

    public string? Result(Guid user)
    {
        lock (active) return results.GetValueOrDefault(user);
    }

    public void Record(Guid user, Account? account, string message)
    {
        lock (active)
        {
            if (!deleted.Contains(user) && active.GetValueOrDefault(user) == account)
                results[user] = message;
        }
    }

    readonly HashSet<Guid> deleted = new();
    bool allowed;

    public Accounts(string data, bool enabled)
    {
        root = Path.Combine(data, "accounts");
        allowed = enabled;
        if (!OperatingSystem.IsLinux() || !Directory.Exists(root)) return;
        using var directory = OpenDirectory();
        foreach (var file in Directory.EnumerateFiles(Pinned(directory), ".tmp-*")) File.Delete(file);
    }

    // Pin the private directory across awaits, including cleanup if the directory is renamed.
    static string Pinned(SafeFileHandle handle) => $"/proc/self/fd/{handle.DangerousGetHandle()}";

    SafeFileHandle OpenDirectory()
    {
        if (!OperatingSystem.IsLinux()) throw new IOException();
        var data = Path.GetDirectoryName(root)!;
        Directory.CreateDirectory(data, DirectoryBits);
        using var parent = OpenPrivate(data, directory: true);
        var path = Path.Combine(Pinned(parent), "accounts");
        Directory.CreateDirectory(path, DirectoryBits);
        var handle = OpenPrivate(path, directory: true);
        if (File.GetUnixFileMode(handle) == DirectoryBits) return handle;
        handle.Dispose();
        throw new IOException();
    }

    static string Stored(SafeFileHandle directory, Guid user) => Path.Combine(Pinned(directory), user.ToString("N"));
    static string Temporary(SafeFileHandle directory) => Path.Combine(Pinned(directory), ".tmp-" + Guid.NewGuid().ToString("N"));

    // The parent is private to the service. Never open an existing file for writing.
    static void Create(string path, byte[] bytes)
    {
        if (!OperatingSystem.IsLinux()) throw new IOException();
        using var stream = new FileStream(path, new FileStreamOptions {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = FileModeBits });
        stream.Write(bytes);
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    static extern int Open(string path, int flags);

    static SafeFileHandle OpenPrivate(string path, bool directory)
    {
        // O_CLOEXEC | O_NONBLOCK | O_NOFOLLOW, plus O_DIRECTORY for directories.
        int flags = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => 0x20000 | (directory ? 0x10000 : 0),
            Architecture.Arm64 => 0x8000 | (directory ? 0x4000 : 0),
            _ => throw new IOException()
        };
        int fd = Open(path, 0x80800 | flags);
        if (fd < 0) throw new IOException();
        return new SafeFileHandle((IntPtr)fd, true);
    }

    static byte[] Read(string path)
    {
        if (!OperatingSystem.IsLinux()) throw new IOException();
        using var handle = OpenPrivate(path, directory: false);
        if (File.GetUnixFileMode(handle) != FileModeBits) throw new IOException();
        using var stream = new FileStream(handle, FileAccess.Read);
        if (stream.Length > CookieFile.StoredLimit) throw new InvalidDataException();
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return CookieFile.Filter(bytes, stored: true);
    }

    static void Save(SafeFileHandle directory, Guid user, byte[] bytes)
    {
        var temp = Temporary(directory);
        try
        {
            Create(temp, bytes);
            File.Move(temp, Stored(directory, user), true);
        }
        finally { File.Delete(temp); }
    }

    public bool Allowed { get { lock (active) return allowed; } }

    public void Enable(bool value)
    {
        lock (active)
        {
            allowed = value;
            if (value) return;
            foreach (var account in active.Values) account.Revoke();
            active.Clear();
        }
    }

    public (bool Allowed, bool Connected) Status(Guid user)
    {
        lock (active)
        {
            if (!Directory.Exists(root)) return (allowed, false);
            using var directory = OpenDirectory();
            return (allowed, new FileInfo(Stored(directory, user)) is { LinkTarget: null, Exists: true });
        }
    }

    public Account? Current(Guid user)
    {
        lock (active)
        {
            if (!allowed || user == Guid.Empty || deleted.Contains(user)) return null;
            if (active.TryGetValue(user, out var account)) return account;
            if (!Status(user).Connected) return null;
            return active[user] = new(user);
        }
    }

    public bool Put(Guid user, ReadOnlySpan<byte> input)
    {
        lock (active)
        {
            if (!allowed || user == Guid.Empty || deleted.Contains(user)) return false;
            var bytes = CookieFile.Filter(input);
            using var directory = OpenDirectory();
            Save(directory, user, bytes);
            results.Remove(user);
            if (active.Remove(user, out var old)) old.Revoke();
            return true;
        }
    }

    public void UserDeleted(Guid user)
    {
        lock (active)
        {
            // A request authenticated before deletion may still be uploading.
            deleted.Add(user);
            Remove(user);
        }
    }

    public void Remove(Guid user)
    {
        lock (active)
        {
            results.Remove(user);
            if (active.Remove(user, out var old)) old.Revoke();
            if (Directory.Exists(root))
            {
                using var directory = OpenDirectory();
                File.Delete(Stored(directory, user));
            }
        }
    }

    // Never pass a reflected credential through the contract or into a proxy URL.
    static void CheckOutput(Trailer trailer, byte[] jar)
    {
        var values = SearchValues.Create(Encoding.UTF8.GetString(jar).Split('\n')
            .Where(line => line.Contains('\t')).Select(line => line[(line.LastIndexOf('\t') + 1)..])
            .Where(value => value.Length >= 16).ToArray(), StringComparison.Ordinal);
        void Check(string field)
        {
            if (field.AsSpan().ContainsAny(values)) throw new InvalidDataException();
        }
        Check(trailer.Title);
        foreach (var format in trailer.Formats)
        {
            Check(format.Video);
            Check(format.Audio);
            Check(format.Url.OriginalString);
            Check(Uri.UnescapeDataString(format.Url.AbsoluteUri));
        }
    }

    public async Task<Trailer> Run(Account account, Func<string, CancellationToken, Task<Trailer>> extract, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, account.Revoked);
        using var directory = OpenDirectory();
        var temp = Temporary(directory);
        try
        {
            byte[] original;
            lock (active)
            {
                stop.Token.ThrowIfCancellationRequested();
                if (Current(account.User) != account) throw new OperationCanceledException();
                original = Read(Stored(directory, account.User));
                Create(temp, original);
            }
            // The child does not inherit our descriptor. Give it only the random private path.
            var trailer = await extract(Path.Combine(root, Path.GetFileName(temp)), stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            var refreshed = Read(temp);
            CheckOutput(trailer, original);
            bool changed = !original.AsSpan().SequenceEqual(refreshed);
            if (changed) CheckOutput(trailer, refreshed);
            lock (active)
            {
                // Linked cancellation callbacks can still be queued after revocation.
                if (active.GetValueOrDefault(account.User) != account) throw new OperationCanceledException();
                ct.ThrowIfCancellationRequested();
                if (changed && trailer.Formats.Length > 0 && original.AsSpan().SequenceEqual(Read(Stored(directory, account.User))))
                    Save(directory, account.User, refreshed);
            }
            return trailer;
        }
        catch (OperationCanceledException) { throw new OperationCanceledException(); }
        catch (InvalidDataException e) when (e.Message == CookieFile.MissingLogin)
        {
            throw new ToolException("The saved sign-in expired. Reconnect the account.", Failure.Login);
        }
        catch (ToolException e) when (e.Reason != Failure.Other)
        {
            throw new ToolException(e.Reason == Failure.Age
                ? "This account cannot view 18+ videos."
                : "YouTube refused the account. Reconnect it.", e.Reason);
        }
        catch (Exception) { throw new ToolException("Trailer extraction failed"); }
        finally { File.Delete(temp); }
    }
}
