using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using TrailerStream;
using Xunit;

public sealed class SearchChecks
{
    [Theory]
    [InlineData("Prisoners (2013) Official Trailer", "Prisoners", 2013)]
    [InlineData("Official Trailer: Prisoners (2013)", "Prisoners", 2013)]
    [InlineData("Heat - Trailer", "Heat", 1995)]
    [InlineData("Oceans Eleven (2001) Official Trailer", "Ocean's Eleven", 2001)]
    [InlineData("Léon: The Professional (1994) Trailer #1", "Leon: The Professional", 1994)]
    [InlineData("Fast and Furious | Trailer", "Fast & Furious", 2009)]
    [InlineData("1917 - Official Trailer [HD]", "1917", 2019)]
    [InlineData("Blade Runner 2049 Official Trailer", "Blade Runner 2049", 2017)]
    public void Accepts(string title, string name, int year) => Assert.NotNull(Search.Rank(title, 140, name, year, false));

    [Theory]
    [InlineData("The Heat Official Trailer", "Heat", 1995)]
    [InlineData("Drive My Car - Official Trailer", "Drive", 2011)]
    [InlineData("Drive My Car (2021) Trailer", "Drive", 2011)]
    [InlineData("Heat (2013) Trailer", "Heat", 1995)]
    [InlineData("Prisoners (2013) Trailer Reaction", "Prisoners", 2013)]
    [InlineData("Heat 2 (2026) Fan Made Trailer", "Heat", 1995)]
    [InlineData("Prisoners (2013) Ending", "Prisoners", 2013)]
    [InlineData("Prisoners (2013) | Modern Trailer", "Prisoners", 2013)]
    [InlineData("Another film (2013) Trailer", "Prisoners", 2013)]
    public void Rejects(string title, string name, int year) => Assert.Null(Search.Rank(title, 140, name, year, false));

    [Fact]
    public void LengthYearsAndOrder()
    {
        Assert.Null(Search.Rank("Heat (1995) Trailer", 9000, "Heat", 1995, false));
        Assert.Null(Search.Rank("Heat (1995) Trailer", 0, "Heat", 1995, false));
        Assert.NotNull(Search.Rank("Narcos Season 3 Trailer (2017)", 100, "Narcos", 2015, true));
        Assert.True(Search.Rank("Narcos Season 3 Trailer (2017)", 100, "Narcos", 2015, true) >
            Search.Rank("Narcos - Main Trailer", 100, "Narcos", 2015, true));
        Assert.Null(Search.Rank("Narcos: Mexico Season 1 Trailer", 100, "Narcos", 2015, true));
        Assert.Null(Search.Rank("Narcos Trailer (2017)", 100, "Narcos", 2015, false));
        var json = """
            {"entries":[null,{"id":"redbandaaaa","title":"Heat (1995) Red Band Trailer","duration":100},
            {"id":"teaseraaaaa","title":"Heat (1995) Teaser","duration":40},{"id":"bad","title":"Heat (1995) Trailer","duration":100},
            {"id":"undatedaaaa","title":"Heat Trailer","duration":100},{"id":"nolengthaaa","title":"Heat (1995) Trailer","duration":null},
            {"id":"bestaaaaaaa","title":"Heat (1995) Trailer","duration":100},{"id":"bestaaaaaaa","title":"Heat (1995) Trailer","duration":100}]}
            """;
        Assert.Equal(["bestaaaaaaa", "undatedaaaa", "teaseraaaaa", "redbandaaaa"], Search.Pick(json, "Heat", 1995, false));
        Assert.Empty(Search.Pick("{}", "Heat", 1995, false));
    }

    [Fact]
    public async Task ToolReceivesPlainTextOnly()
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var tool = Path.Combine(directory, "tool");
            File.WriteAllText(tool, "#!/bin/sh\nfor a do last=\"$a\"; done\nprintf %s \"$last\" > seen\necho '{\"entries\":[]}'\n");
            File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            await Search.Run(new(tool, "deno", tool, "", ""), "https://evil.test/ --exec rm $(id)", 2001, false, default);
            Assert.Equal("ytsearch15:https evil test exec rm id 2001 official trailer", File.ReadAllText(Path.Combine(directory, "seen")));
        }
        finally { Directory.Delete(directory, true); }
    }

    static TrailerStreamController Controller(Func<Task<string[]>> find, Exception? failure = null, bool enabled = true, bool user = true)
    {
        var context = new DefaultHttpContext();
        if (user) context.User = new(new ClaimsIdentity([new Claim("Jellyfin-UserId", Guid.NewGuid().ToString("N"))], "fake"));
        return new(new Accounts(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), false),
            new Resolver((_, _) => Task.FromException<Trailer>(failure ?? new InvalidDataException())), () => enabled)
            { Find = (_, _, _, _) => find(), ControllerContext = new ControllerContext { HttpContext = context } };
    }

    static int? Status(IActionResult result) => (result as StatusCodeResult)?.StatusCode;

    [Fact]
    public async Task Endpoint()
    {
        var ok = Assert.IsType<JsonResult>(await Controller(() => Task.FromResult(new[] { "abcdefghijk" })).OtherCopies("Heat", 1995, false, default));
        Assert.Equal("""{"ids":["abcdefghijk"]}""", System.Text.Json.JsonSerializer.Serialize(ok.Value));
        Func<Task<string[]>> none = () => Task.FromResult(Array.Empty<string>());
        Assert.IsType<ForbidResult>(await Controller(none, user: false).OtherCopies("Heat", 1995, false, default));
        Assert.IsType<BadRequestResult>(await Controller(none).OtherCopies(" ", 1995, false, default));
        Assert.IsType<BadRequestResult>(await Controller(none).OtherCopies(new string('x', 201), null, false, default));
        Assert.Equal(503, Status(await Controller(none, enabled: false).OtherCopies("Heat", null, false, default)));
        Assert.Equal(502, Status(await Controller(() => throw new ToolException("x")).OtherCopies("Heat", null, false, default)));
        Assert.Equal(504, Status(await Controller(() => throw new OperationCanceledException()).OtherCopies("Heat", null, false, default)));
    }

    [Fact]
    public async Task StatusTellsWhetherAnotherCopyCanHelp()
    {
        Func<Task<string[]>> none = () => Task.FromResult(Array.Empty<string>());
        foreach (var (failure, expected) in new (Exception, int)[] {
            (new ToolException("x", Failure.Age), 502), (new ToolException("x", Failure.Login), 502), (new ToolException("x"), 502),
            (new ToolException("x", Failure.Bot), 503), (new InvalidOperationException(), 503) })
            Assert.Equal(expected, Status(await Controller(none, failure).Resolve("abcdefghijk", 1080, "h264,aac", default)));
    }
}
