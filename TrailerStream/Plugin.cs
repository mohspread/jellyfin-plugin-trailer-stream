using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;

namespace TrailerStream;

public sealed class Settings : BasePluginConfiguration
{
    public bool Enabled { get; set; }
    public string CustomPath { get; set; } = "";
}

public sealed class Plugin : BasePlugin<Settings>, IHasWebPages
{
    internal static Plugin Current { get; private set; } = null!;
    internal Installer Tools { get; }
    internal Resolver Resolver { get; }
    public Plugin(IApplicationPaths paths, IXmlSerializer serializer) : base(paths, serializer)
    {
        Tools = new(Path.Combine(DataFolderPath, "tools"));
        Resolver = new((id, ct) => Resolver.Extract(Tools.Active ?? throw new InvalidOperationException(), id, ct));
        Current = this;
    }
    public override Guid Id => new("e0f6240d-8016-4183-9aaa-18826419106a");
    public override string Name => "Trailer Stream";
    public override string Description => "Resolve and stream YouTube trailers through Jellyfin.";
    public IEnumerable<PluginPageInfo> GetPages() =>
        [
            new() { Name = "trailerstream", EmbeddedResourcePath = "TrailerStream.settings.html" },
            new() { Name = "trailerstreamjs", EmbeddedResourcePath = "TrailerStream.settings.js" }
        ];
}

public sealed class UpdateTask : IScheduledTask
{
    public string Name => "Update Trailer Stream tools";
    public string Key => "TrailerStreamUpdate";
    public string Description => "Check for verified yt-dlp and JavaScript runtime releases.";
    public string Category => "Trailer Stream";
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
        [new() { Type = TaskTriggerInfoType.WeeklyTrigger, DayOfWeek = DayOfWeek.Sunday, TimeOfDayTicks = TimeSpan.FromHours(4).Ticks }];
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var plugin = Plugin.Current;
        if (plugin.Configuration.Enabled)
            await plugin.Tools.Update(plugin.Configuration.CustomPath, cancellationToken);
    }
}
