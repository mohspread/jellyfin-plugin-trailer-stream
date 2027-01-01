# Trailer Stream for Jellyfin 10.11 and 12

Trailer Stream lets a compatible client play a YouTube trailer through your Jellyfin server. The server resolves the video and forwards small chunks as the player reads or seeks. It saves no media file and makes no playback or watch-history updates. This repository contains the server plugin only.

**[YouTube’s terms](https://www.youtube.com/static?template=terms) do not permit this kind of automated access without prior permission.** Streaming starts disabled. Every signed-in Jellyfin user can request any valid YouTube video ID. The plugin cannot tell whether it is a trailer or enforce library age ratings on it. YouTube sees your server’s IP address. Consider this before enabling it.

## Install

1. In the Jellyfin dashboard, open **Plugins → Repositories**, add **Trailer Stream**, and save this URL.

   `https://raw.githubusercontent.com/mohspread/jellyfin-plugin-trailer-stream/main/manifest.json`

2. Open the plugin catalog, select **Trailer Stream**, install it, and restart Jellyfin.
3. Open the plugin settings. Click **Update now** and wait for both installed versions to appear. Then check **Enable streaming** and **Save**.
4. Use a client that implements the trailer endpoints below. Installing the plugin does not add playback controls to Jellyfin Web.

Jellyfin offers the right version by itself: 0.9.x for Jellyfin 10.11 and 1.x for Jellyfin 12. Jellyfin 10.10 and older are not supported.

Alternatively, extract the matching ZIP into a new `Trailer Stream_<version>` directory under Jellyfin’s plugins directory and restart.

## Server requirements and downloads

The target is Linux x64 or arm64, including the official Jellyfin and LinuxServer Docker images. No package installation inside the container is required. Jellyfin needs outbound HTTPS and a persistent, writable plugins volume that allows execution. Keep that volume private to the Jellyfin service and trusted administrators.

**Update now** runs immediately, even when streaming is disabled. The scheduled task checks weekly while enabled. Programs run with Jellyfin’s privileges. Managed downloads come from official GitHub releases.

* [yt-dlp](https://github.com/yt-dlp/yt-dlp#release-files) supplies the standalone glibc or musl program with the EJS solver included. The installer checks the exact asset against `SHA2-256SUMS`.
* On glibc, [Deno](https://github.com/denoland/deno/releases) supplies the Linux GNU ZIP. The installer checks its `.sha256sum` before unpacking only the `deno` entry.
* Deno’s GNU binaries require glibc. On musl the plugin uses [QuickJS-NG](https://github.com/quickjs-ng/quickjs/releases), a [supported yt-dlp runtime](https://github.com/yt-dlp/yt-dlp/wiki/EJS). The installer requires GitHub’s [SHA-256 release asset digest](https://docs.github.com/en/rest/releases/assets). Temporary scripts use the private tools directory.

Downloads and checksums rely on HTTPS and the upstream release accounts. They do not provide independent publisher signature verification. Files are staged under the plugin data folder in `tools`. The installer verifies hashes before granting execute permission, runs version checks, then atomically switches `active.json`. A failed update leaves the previous selection in place.

To supply your own yt-dlp, enter an absolute path **inside the server**, save, then click **Update now**. This grants execution of that file as Jellyfin. You must secure it, verify it, keep it updated and provide a compatible EJS bundle. The JavaScript runtime remains managed. Clear the path, save and update to return to managed yt-dlp.

## Client API

Send Jellyfin authentication headers to the server on every request. Append returned paths to the server’s configured base URL, retaining any reverse-proxy prefix. Treat the paths as private and avoid logging them.

* `GET /TrailerStream/{id}?maxHeight=1080&codecs=h264,vp9,av1,aac,opus` accepts an 11-character ID and comma-separated supported video **and** audio codecs. Supply the real display height. A response has the shape below. The example token is abbreviated.

```json
{
  "title": "Example",
  "durationMs": 90000,
  "video": {
    "path": "/TrailerStream/abcdefghijk/video/TOKEN",
    "mimeType": "video/mp4",
    "codec": "avc1.640028",
    "width": 1920,
    "height": 1080
  },
  "audio": {
    "path": "/TrailerStream/abcdefghijk/audio/TOKEN",
    "mimeType": "audio/mp4",
    "codec": "mp4a.40.2"
  }
}
```

* Fetch each path with `GET`. Merge separate audio and video on the client. A combined file has `"audio": null`. Handles are random, user- and ID-bound, held in memory for up to 15 minutes, and lost on restart.
* The proxy accepts a single byte range (including suffix and open-ended ranges). It requests at most 4 MiB per upstream range, copies through a 64 KiB buffer, rejects redirects, and accepts HTTPS subdomains of `googlevideo.com` only. It never forwards Jellyfin credentials. An expired upstream URL can be refreshed once per request.
* The resolver runs at most two yt-dlp processes concurrently, shares work by ID, limits each run to 25 seconds and caches results until shortly before expiry.
* Administrator endpoints are `GET /TrailerStream/admin/status` and `POST /TrailerStream/admin/update`. Settings use Jellyfin’s administrator plugin configuration API.

## Troubleshooting

* **Missing plugin or 404** — Check the repository URL, Jellyfin version and server base path. Restart after installation.
* **Update failure** — Check GitHub access, free space, executable mount permissions and architecture. Never bypass certificate or checksum verification. On musl, also check GitHub API rate limits.
* **401 or 403** — Use a signed-in user session for both resolution and playback. Settings and updates require an administrator.
* **410 or 416** — Resolve again for a fresh handle, or send a valid single range.
* **422** — No compatible pair or combined format was available. Check the height limit and include supported audio codecs.
* **Trailers fall back to YouTube** — Open the plugin settings. “Last trailer” shows why the most recent one failed.
* **503** — Check that streaming is enabled. **502 or 504** — Check installed versions and network access. YouTube may block the server or require sign-in. Stop and use the client’s fallback. The plugin supplies no cookies or account credentials.

## Build and publish

Use .NET 10, Bash and Python 3. The project builds for Jellyfin 10.11 (.NET 9) and Jellyfin 12 (.NET 10) from the same source. Running the .NET 9 tests needs the .NET 9 runtime, or `DOTNET_ROLL_FORWARD=Major`.

```sh
dotnet build -c Release
dotnet test -c Release --filter 'Category!=Live'
./package.sh
```

The optional `Category=Live` test requires a fresh private directory in `TRAILER_LIVE_DIR`. It installs tools there, resolves one Inception trailer and requests 1 KiB only on success. Run it only with permission. Stop on sign-in or bot checks.

The ZIP contains the plugin DLL with embedded settings and the license. The script adds new versions to `manifest.json`, never replacing a published one, with the MD5 checksum [required by Jellyfin](https://github.com/jellyfin/jellyfin/blob/6c073e19ddf604b2369c638716164fdab4c952dc/Emby.Server.Implementations/Updates/InstallationManager.cs). Commit the ZIPs and manifest together on the main branch, which is where `sourceUrl` points. In a fork, change the owner and repository in `package.sh` first.

## License

[GPL-3.0-or-later](LICENSE). Separately downloaded tools retain their own licenses.
