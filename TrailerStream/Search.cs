using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TrailerStream;

/// <summary>Finds other uploads of a trailer, because often only some of them are restricted.</summary>
internal static class Search
{
    public const int MaxName = 200;
    const int Results = 15, Returned = 4;

    static readonly HashSet<string> Unwanted = [
        "reaction", "reactions", "reacts", "react", "review", "fanmade", "fan", "concept", "parody", "spoof", "breakdown",
        "explained", "explanation", "recap", "honest", "gameplay", "game", "remake", "recut", "analysis", "soundtrack", "ost",
        "behind", "interview", "clip", "scene", "modern", "pop", "popup", "credits", "ai", "lego"];

    // Words that may directly follow the name. Anything else suggests a longer, different name.
    static readonly HashSet<string> Following = [
        "official", "main", "trailer", "teaser", "movie", "film", "series", "tv", "show", "season", "final", "first", "new", "theatrical",
        "original", "international", "us", "uk", "hd", "4k", "uhd", "netflix", "hbo", "amazon", "prime", "hulu", "apple", "disney"];

    internal static string[] Words(string text)
    {
        var result = new StringBuilder();
        foreach (var c in text.Replace("&", " and ").Normalize(NormalizationForm.FormD))
        {
            // Names such as "Ocean's" are written with and without the apostrophe.
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark || c is '\'' or '’') continue;
            result.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }
        return result.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    static int IndexOf(string[] words, string[] name)
    {
        for (int i = 0; i + name.Length <= words.Length; i++)
            if (words.AsSpan(i, name.Length).SequenceEqual(name)) return i;
        return -1;
    }

    /// <summary>Lower is better. Null when the video is probably something else.</summary>
    internal static int? Rank(string title, double seconds, string name, int? year, bool series)
    {
        var wanted = Words(name);
        var words = Words(title);
        int start = IndexOf(words, wanted);
        if (wanted.Length == 0 || start < 0 || seconds is < 15 or > 360) return null;
        var rest = words[..start].Concat(words[(start + wanted.Length)..]).ToArray();
        if (!rest.Any(w => w is "trailer" or "teaser") || rest.Any(Unwanted.Contains)) return null;
        bool dated = false;
        foreach (var word in rest)
        {
            if (word.Length != 4 || !int.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out var found) ||
                found is < 1900 or > 2100 || year == null) continue;
            // Later seasons have later years.
            if (found < year - 1 || (!series && found > year + 1)) return null;
            dated = true;
        }
        int next = start + wanted.Length;
        if (!dated && (start != 0 || (next < words.Length && !Following.Contains(words[next])))) return null;
        int rank = dated ? 0 : 1;
        if (!rest.Contains("trailer")) rank += 2;
        // Red band trailers are usually the restricted ones.
        if (rest.Contains("red") || rest.Contains("restricted") || rest.Contains("uncensored")) rank += 4;
        // Trailers for later seasons can contain spoilers.
        int season = Array.IndexOf(rest, "season");
        if (series && season >= 0 && season + 1 < rest.Length && rest[season + 1] is not ("1" or "01" or "one")) rank += 8;
        return rank;
    }

    internal static string[] Pick(string json, string name, int? year, bool series)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array) return [];
        static string Str(JsonElement e, string key) =>
            e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        return entries.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object)
            .Select(e => (Id: Str(e, "id"), Rank: Rank(Str(e, "title"),
                e.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetDouble() : 0, name, year, series)))
            .Where(e => e.Rank != null && Resolver.Valid(e.Id))
            .OrderBy(e => e.Rank).Select(e => e.Id).Distinct().Take(Returned).ToArray();
    }

    public static async Task<string[]> Run(Toolset tools, string name, int? year, bool series, CancellationToken ct)
    {
        var query = string.Join(' ', Words(name)) + (year is { } y ? $" {y}" : "") + (series ? " series" : "") + " official trailer";
        // The prefix makes yt-dlp treat the rest as text, never as an address.
        return Pick(await Runner.Run(tools.Yt, ["--ignore-config", "--no-plugin-dirs", "--no-remote-components", "--no-cache-dir",
            "--flat-playlist", "-J", "--retries", "0", "--extractor-retries", "0", "--", $"ytsearch{Results}:{query}"], ct, 20000),
            name, year, series);
    }
}
