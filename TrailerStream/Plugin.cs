using Jellyfin.Data.Events.Users;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;

namespace TrailerStream;

public sealed class Settings : BasePluginConfiguration
{
    public bool AllowAccounts { get; set; }
    public bool Enabled { get; set; }
    public string CustomPath { get; set; } = "";
}

public sealed class Plugin : BasePlugin<Settings>, IHasWebPages
{
    internal static Plugin Current { get; private set; } = null!;
    internal Accounts Accounts { get; }
    internal Installer Tools { get; }
    internal Resolver Resolver { get; }
    public Plugin(IApplicationPaths paths, IXmlSerializer serializer) : base(paths, serializer)
    {
        Tools = new(Path.Combine(DataFolderPath, "tools"));
        Accounts = new(DataFolderPath, Configuration.AllowAccounts);
        ConfigurationChanged += (_, config) => Accounts.Enable(((Settings)config).AllowAccounts);
        Resolver = new((id, file, ct) => Resolver.Extract(Tools.Active ?? throw new InvalidOperationException(), id, ct, file), Accounts);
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

public sealed class Services : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost host) =>
        services.AddSingleton<IEventConsumer<UserDeletedEventArgs>, AccountCleanup>();
}

public sealed class AccountCleanup : IEventConsumer<UserDeletedEventArgs>
{
    readonly Accounts accounts;
    public AccountCleanup() : this(Plugin.Current.Accounts) { }
    internal AccountCleanup(Accounts accounts) => this.accounts = accounts;

    public Task OnEvent(UserDeletedEventArgs eventArgs)
    {
        accounts.UserDeleted(eventArgs.Argument.Id);
        return Task.CompletedTask;
    }
}
