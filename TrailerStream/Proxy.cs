using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http;

namespace TrailerStream;

internal sealed class Proxy(HttpClient client)
{
    public static readonly Proxy Shared = new(new HttpClient(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None
    }));

    internal static bool Parse(string header, out RangeItemHeaderValue range)
    {
        range = new(0, null);
        if (header == "") return true;
        if (!RangeHeaderValue.TryParse(header, out var parsed) ||
            !parsed.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) || parsed.Ranges.Count != 1) return false;
        range = parsed.Ranges.Single();
        return range.From != null || range.To > 0;
    }

    const int Chunk = 4 * 1024 * 1024;
    public async Task Stream(HttpContext context, Format format, Func<Task<Format>> refresh, CancellationToken? cancellation = null)
    {
        var ct = cancellation ?? context.RequestAborted;
        var output = context.Response;
        var header = context.Request.Headers.Range.ToString();
        output.Headers.AcceptRanges = "bytes";
        if (!Parse(header, out var range))
        {
            output.StatusCode = 416;
            return;
        }

        bool retried = false;
        async Task Renew()
        {
            if (retried) throw new InvalidDataException();
            retried = true;
            var next = await refresh();
            if (next.Id != format.Id || next.Mime != format.Mime || next.Video != format.Video || next.Audio != format.Audio)
                throw new InvalidDataException();
            format = next;
        }

        long? total = null;
        long start = range.From ?? 0;
        long end = range.From == null ? 0 : range.To ?? long.MaxValue;
        var buffer = new byte[65536];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (format.Expires <= DateTimeOffset.UtcNow) await Renew();
            if (!Trailer.Allowed(format.Url)) throw new InvalidDataException();
            using var request = new HttpRequestMessage(HttpMethod.Get, format.Url);
            var last = start + Math.Min(end - start, Chunk - 1);
            request.Headers.Range = new(start, last);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone)
            {
                response.Dispose();
                await Renew();
                continue;
            }
            var headers = response.Content.Headers;
            var cr = headers.ContentRange;
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && total == null)
            {
                output.StatusCode = 416;
                if (cr?.Length is long length) output.Headers.ContentRange = $"bytes */{length}";
                return;
            }
            if (response.StatusCode != HttpStatusCode.PartialContent || cr?.Unit != "bytes" ||
                cr.Length is not long size || size <= start || cr.From != start || cr.To != Math.Min(last, size - 1)
                || total != null && size != total || headers.ContentEncoding.Count != 0)
                throw new InvalidDataException();

            if (total == null)
            {
                total = size;
                if (range.From == null)
                {
                    // A one-byte probe established the length for a suffix range.
                    start = Math.Max(0, size - range.To!.Value);
                    end = size - 1;
                }
                end = Math.Min(end, size - 1);
                output.ContentType = format.Mime;
                output.ContentLength = end - start + 1;
                if (header != "")
                {
                    output.StatusCode = 206;
                    output.Headers.ContentRange = $"bytes {start}-{end}/{size}";
                }
                if (range.From == null) continue;
            }
            using var body = await response.Content.ReadAsStreamAsync(ct);
            while (start <= cr.To)
            {
                var count = await body.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, cr.To.Value - start + 1)), ct);
                if (count == 0) throw new EndOfStreamException();
                await output.Body.WriteAsync(buffer.AsMemory(0, count), ct);
                start += count;
            }
            if (start > end) return;
        }
    }
}
