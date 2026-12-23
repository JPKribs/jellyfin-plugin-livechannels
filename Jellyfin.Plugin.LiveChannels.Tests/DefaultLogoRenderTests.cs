using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.LiveChannels.Models;
using Jellyfin.Plugin.LiveChannels.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.LiveChannels.Tests;

/// <summary>
/// A generated logo is drawn once, however many callers want it. A shell script stands in for ffmpeg and counts its runs.
/// </summary>
public sealed class DefaultLogoRenderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lc-logo-" + Guid.NewGuid().ToString("N"));

    public DefaultLogoRenderTests() => Directory.CreateDirectory(_dir);

    private string Runs => Path.Combine(_dir, "runs");

    private int RunCount => File.Exists(Runs) ? File.ReadAllLines(Runs).Length : 0;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task CallersAtTheSameTime_ShareOneRender()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var logos = Service("sleep 1\nprintf image");

        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Get(logos, "Movie Night", CancellationToken.None)));

        Assert.All(answers, a => Assert.Equal("image"u8.ToArray(), a));
        Assert.Equal(1, RunCount);
    }

    [Fact]
    public async Task DrawnLogo_IsKept()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var logos = Service("printf image");

        await Get(logos, "Movie Night", CancellationToken.None);
        await Get(logos, "Movie Night", CancellationToken.None);
        Assert.Equal(1, RunCount);

        await Get(logos, "Saturday Cartoons", CancellationToken.None);
        Assert.Equal(2, RunCount);
    }

    [Fact]
    public async Task CallerThatGivesUp_DoesNotEndTheRenderForTheOthers()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var logos = Service("sleep 1\nprintf image");
        using var leaving = new CancellationTokenSource();

        var first = Get(logos, "Movie Night", leaving.Token);
        var second = Get(logos, "Movie Night", CancellationToken.None);
        await leaving.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Equal("image"u8.ToArray(), await second);
        Assert.Equal(1, RunCount);
    }

    [Fact]
    public async Task FailedRender_IsTriedAgain()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var logos = Service("exit 1");

        Assert.Null(await Get(logos, "Movie Night", CancellationToken.None));
        Assert.Null(await Get(logos, "Movie Night", CancellationToken.None));
        Assert.Equal(2, RunCount);
    }

    private static Task<byte[]?> Get(DefaultLogoService logos, string name, CancellationToken cancellationToken)
        => logos.GetAsync(7, name, LogoStyle.Number, string.Empty, true, cancellationToken);

    private DefaultLogoService Service(string script)
    {
        var ffmpeg = Path.Combine(_dir, "ffmpeg");
        File.WriteAllText(ffmpeg, "#!/bin/sh\necho run >> '" + Runs + "'\n" + script + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(ffmpeg, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var encoder = Substitute.For<IMediaEncoder>();
        encoder.EncoderPath.Returns(ffmpeg);
        var paths = Substitute.For<IApplicationPaths>();
        paths.CachePath.Returns(Path.Combine(_dir, "cache"));
        paths.DataPath.Returns(Path.Combine(_dir, "data"));
        return new DefaultLogoService(encoder, paths, NullLogger<DefaultLogoService>.Instance);
    }
}
