using System.Net;
using System.Text.Json;
using TrailerStream;

public class UpdateChecks
{
    sealed class BadRelease : HttpMessageHandler
    {
        public bool SentExecutable;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.AbsoluteUri;
            Assert.StartsWith("https://github.com/", url);
            if (url.Contains("/latest/download/"))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri(url.Replace("/latest/download/", "/download/1.0/"));
                return Task.FromResult(redirect);
            }
            var name = Path.GetFileName(url);
            string data;
            if (name.EndsWith(".sha256sum"))
                data = new string('0', 64) + "  " + name.Replace(".sha256sum", "");
            else if (name == "SHA2-256SUMS")
                data = new string('0', 64) + "  yt-dlp_linux";
            else
            {
                SentExecutable = true;
                data = "Bad file";
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(data) });
        }
    }

    [Fact]
    public async Task InvalidDownloadCannotReplaceActiveTools()
    {
        if (System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier != "linux-x64") return;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var old = new Toolset("existing", "deno", "runtime", "0", "0");
            File.WriteAllText(Path.Combine(root.FullName, "active.json"), JsonSerializer.Serialize(old));
            var release = new BadRelease();
            var installer = new Installer(root.FullName, new HttpClient(release));
            var failure = await Assert.ThrowsAsync<InvalidDataException>(() => installer.Update(null, default));
            Assert.Equal("Checksum mismatch", failure.Message);
            Assert.True(release.SentExecutable);
            Assert.Equal(old, installer.Active);
            Assert.Empty(root.GetDirectories());
        }
        finally { root.Delete(true); }
    }
}
