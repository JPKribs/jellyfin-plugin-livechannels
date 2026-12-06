using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.LiveChannels.Models;
using Jellyfin.Plugin.LiveChannels.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.LiveChannels.Tests;

/// <summary>
/// Tests that a card, bumper or placeholder render ends its ffmpeg when its task is cancelled or the plugin stops,
/// instead of running on for as long as its ten minute limit.
/// </summary>
public sealed class RenderShutdownTests : IDisposable
{
    private static readonly TimeSpan Prompt = TimeSpan.FromSeconds(10);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lc-render-stop-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
            // Nothing was written.
        }
    }

    [Fact]
    public async Task RunProcess_Cancelled_KillsTheProcessAndThrows()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/bin/sh"))
        {
            return;
        }

        var ffmpeg = HangingFfmpeg();
        using var cts = new CancellationTokenSource();

        var run = IntroService.RunProcessAsync(ffmpeg, ["-y"], captureOutput: false, TimeSpan.FromMinutes(10), background: true, cts.Token);
        var pid = await StartedPidAsync();
        await cts.CancelAsync();

        Assert.True(await Task.WhenAny(run, Task.Delay(Prompt)) == run, "the cancelled run kept waiting on its process");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.False(IsRunning(pid));
    }

    [Fact]
    public async Task BlackFiller_PluginStops_EndsTheRender()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/bin/sh"))
        {
            return;
        }

        var service = new BumperService(Encoder(HangingFfmpeg()), Paths(), NullLogger<BumperService>.Instance);

        var render = service.EnsureBlackAsync(1280, CancellationToken.None);
        var pid = await StartedPidAsync();
        service.Dispose();

        Assert.True(await Task.WhenAny(render, Task.Delay(Prompt)) == render, "the render outlived the plugin");
        await Assert.ThrowsAnyAsync<Exception>(() => render);
        Assert.False(IsRunning(pid));
    }

    [Fact]
    public async Task TuneInCard_TaskCancelled_EndsTheRender()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/bin/sh"))
        {
            return;
        }

        var config = Substitute.For<IServerConfigurationManager>();
        config.GetConfiguration(Arg.Any<string>()).Returns(new EncodingOptions());
        using var intros = new IntroService(Encoder(HangingFfmpeg()), new EncoderResolver(config, NullLogger<EncoderResolver>.Instance), Paths(), NullLogger<IntroService>.Instance);
        var channel = new Channel { Id = "c1", Name = "Card", Number = 12 };
        using var cts = new CancellationTokenSource();

        var render = intros.EnsureAsync(channel, null, cts.Token);
        var pid = await StartedPidAsync();
        await cts.CancelAsync();

        Assert.True(await Task.WhenAny(render, Task.Delay(Prompt)) == render, "the cancelled render kept going");
        await render;
        Assert.False(IsRunning(pid));
        Assert.Null(intros.TryGetCached(channel));
    }

    [Fact]
    public async Task PlaceholderCard_PluginStops_EndsTheRender()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/bin/sh"))
        {
            return;
        }

        var service = new PlaceholderService(Encoder(HangingFfmpeg()), Paths(), NullLogger<PlaceholderService>.Instance);
        var block = new RatingBlock { IsPlaceholder = true, Period = RatingBlockPeriod.Custom, StartMinutes = 60, EndMinutes = 120, PlaceholderStyle = PlaceholderStyle.Default };
        var channel = new Channel { Id = "c", Name = "Card", Number = 9, RatingBlocks = { block } };

        var render = service.EnsureAsync(channel, 640, null, CancellationToken.None);
        var pid = await StartedPidAsync();
        service.Dispose();

        Assert.True(await Task.WhenAny(render, Task.Delay(Prompt)) == render, "the render outlived the plugin");
        await Assert.ThrowsAnyAsync<Exception>(() => render);
        Assert.False(IsRunning(pid));
    }

    // A stand-in ffmpeg that records its process id and then hangs, like a render stuck on a busy server.
    [UnsupportedOSPlatform("windows")]
    private string HangingFfmpeg()
    {
        Directory.CreateDirectory(_dir);
        var script = Path.Combine(_dir, "ffmpeg");
        File.WriteAllText(script, "#!/bin/sh\necho $$ > \"" + PidFile + "\"\nexec sleep 60\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    private string PidFile => Path.Combine(_dir, "ffmpeg.pid");

    // Waits for the stand-in to start and returns its process id.
    private async Task<int> StartedPidAsync()
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Prompt)
        {
            if (File.Exists(PidFile) && int.TryParse(File.ReadAllText(PidFile).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
            {
                return pid;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("the render never started its ffmpeg");
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static IMediaEncoder Encoder(string ffmpeg)
    {
        var encoder = Substitute.For<IMediaEncoder>();
        encoder.EncoderPath.Returns(ffmpeg);
        return encoder;
    }

    private IApplicationPaths Paths()
    {
        var paths = Substitute.For<IApplicationPaths>();
        paths.CachePath.Returns(Path.Combine(_dir, "cache"));
        paths.DataPath.Returns(Path.Combine(_dir, "data"));
        return paths;
    }
}
