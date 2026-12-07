using Jellyfin.Plugin.LiveChannels.Services;
using Jellyfin.Plugin.LiveChannels.Tasks;
using Siphonophore.Stolon;
using MediaBrowser.Controller;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.LiveChannels;

/// <summary>
/// Registers plugin services with the Jellyfin DI container. The Live TV service is registered as an
/// <see cref="ILiveTvService"/> so Jellyfin discovers the virtual channels in-process, with no HTTP endpoints.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<ChannelService>();
        serviceCollection.AddSingleton<EncoderResolver>();
        serviceCollection.AddSingleton<IntroService>();
        serviceCollection.AddSingleton<BumperService>();
        serviceCollection.AddSingleton<BumperLibrary>();
        serviceCollection.AddSingleton<PlaceholderService>();
        serviceCollection.AddSingleton<StreamSessionService>();
        serviceCollection.AddSingleton<StressTestService>();
        serviceCollection.AddSingleton<DefaultLogoService>();
        serviceCollection.AddActivityLogger();
        serviceCollection.AddSingleton<LiveChannelsActivity>();
        serviceCollection.AddSingleton<TimerService>();
        serviceCollection.AddSingleton<RecordingService>();

        // Register the Live TV service as a concrete singleton and alias ILiveTvService to it, so Jellyfin
        // discovers the channels in-process and the cleanup scheduled task shares the exact same instance (and
        // therefore its live-session state and stream directory).
        serviceCollection.AddSingleton<LiveChannelsTvService>();
        serviceCollection.AddSingleton<ILiveTvService>(sp => sp.GetRequiredService<LiveChannelsTvService>());
        serviceCollection.AddSingleton<IScheduledTask, StreamCleanupTask>();
        serviceCollection.AddSingleton<IScheduledTask, GenerateBufferCardsTask>();

        // Keeps the Refresh Guide percentage from going backwards now that there is a second Live TV service.
        serviceCollection.AddHostedService<GuideProgressGuard>();
    }
}
