# Testing

How to test this plugin, from a single method to the real ffmpeg pipeline. A change is done when the tests for every layer it touches pass.

## The Rule

Every change has a test, and every test proves that given inputs produce the expected output. A bug fix starts with a test that fails without the fix.

## Layers

Test each behavior at the lowest layer that can prove it. Go up a layer only for what the lower one cannot reach.

| Layer | Proves | Runs | Time |
| :--- | :--- | :--- | :--- |
| Unit | One class or function gives the right output for each input | `dotnet test` | Seconds |
| Service | A service with Jellyfin's interfaces stood in, such as the guide, sessions, and timers | `dotnet test` | Seconds |
| ffmpeg integration | A real argument list run through jellyfin-ffmpeg gives the right picture, sound, and timing | `dotnet test`, with jellyfin-ffmpeg found | Minutes |
| Jellyfin image | The whole suite against the jellyfin-ffmpeg of the Jellyfin release the plugin targets | `.github/scripts/test-in-jellyfin.sh` | Minutes |
| Config pages | Each page loads, draws, and saves | The screenshot harness, then by hand on a test server | Minutes |

| A change to | Needs |
| :--- | :--- |
| A utility, model, or schedule math | Unit |
| How a loop is ordered, rebuilt, or spliced | Unit, and `ShuffleRebuildTests`, which rebuilds a channel daily for weeks and checks that the guide holds |
| A service, a scheduled task, or the controller | Service |
| An ffmpeg argument list, a filter chain, a card, or the stream pipeline | ffmpeg integration |
| Anything that depends on the jellyfin-ffmpeg build | Jellyfin image |
| A config page script or its HTML | Config pages |

The repository has no JavaScript test runner. Check every page script with `node --check` on a copy named `.mjs`, and confirm every name it imports from Stolon exists in `assets/stolon.d.ts`, as [review.md](review.md) says.

## Layout

Tests sit flat in `Jellyfin.Plugin.LiveChannels.Tests/`, one file per behavior or subject, named after it.

| Subject | Test |
| :--- | :--- |
| `Utilities/ScheduleCalculator.cs` | `ScheduleCalculatorTests.cs` |
| How Next up cards render | `BumperRenderTests.cs` |
| Encoders that stall | `StallWatchdogTests.cs` |

* `FfmpegHarness.cs` finds jellyfin-ffmpeg and measures what a real run produces.
* A small fake that only one test file needs, such as `FakeGuideManager`, sits in that file.

## C# Tests

Tests use xUnit with plain `Assert`, and NSubstitute to stand in for Jellyfin's interfaces.

```csharp
[Fact]
public void CurrentProgram_PicksItemAndOffsetWithinCycle()
{
    var programs = ThreeHourLoop();
    var now = Epoch.AddMinutes(90);

    var (index, offset) = ScheduleCalculator.CurrentProgram(programs, now, Epoch);

    Assert.Equal(1, index);
    Assert.Equal(TimeSpan.FromMinutes(30), offset);
}
```

### Naming and Comments

* Name the class `<Subject>Tests` and each method `Method_Scenario_Expectation`, or a sentence of words joined by underscores when it reads better, such as `TornDownSession_RefusesANewConsumer`.
* Give the class a one sentence summary of what its subject must guarantee.
* Give a test a summary when its name does not say what failing would cause.

### Writing a Test

* Arrange, act, and assert, separated by blank lines.
* Assert one behavior per test. Several asserts are fine when they check one outcome.
* Use `[Theory]` with `[InlineData]` for one rule over several inputs.
* Test the edges. Null, empty, the largest value, a cancelled token, a missing file, and an ffmpeg that fails or stalls.
* Never sleep where a clock can be passed in. Pass the time or a `TimeProvider`, and move it from the test.
* A test that fails once in many runs has found a race. Fix the source or the test, and never run it again until it passes.
* A test never reaches the network.
* Write files only under a temp folder the test deletes in `Dispose`.

```bash
dotnet test
```

## ffmpeg Integration Tests

These tests run the plugin's real argument lists through jellyfin-ffmpeg and measure the output, such as its size, scan type, color, audio layout, and timestamps. They use `FfmpegHarness.Instance`.

* The harness looks for `LIVECHANNELS_TEST_FFMPEG`, then `/usr/lib/jellyfin-ffmpeg/ffmpeg`, `/usr/share/jellyfin-ffmpeg/ffmpeg`, and `/Applications/Jellyfin.app/Contents/MacOS/ffmpeg`, with `ffprobe` beside it.
* Only jellyfin-ffmpeg counts, since the production chains use its filters. A plain ffmpeg on the `PATH` is never used.
* A test returns early when no jellyfin-ffmpeg is found, so it passes without checking anything. Set `LIVECHANNELS_REQUIRE_FFMPEG=1` to make a missing ffmpeg fail every one of them instead.

```bash
LIVECHANNELS_REQUIRE_FFMPEG=1 dotnet test
```

```bash
LIVECHANNELS_TEST_FFMPEG=/usr/lib/jellyfin-ffmpeg/ffmpeg dotnet test --filter "FullyQualifiedName~AvSync"
```

* Report whether jellyfin-ffmpeg was found. A run without it proves nothing about the pipeline.
* Keep each clip short, a few seconds, so the suite stays in minutes.
* A test that waits on a background render allows four minutes. The suite renders in parallel, so on a two-core CI runner a card that takes ten seconds alone can take over a minute.

## The Jellyfin Image

`.github/scripts/test-in-jellyfin.sh` runs the whole suite inside the Jellyfin server image, as an unprivileged user, with `LIVECHANNELS_REQUIRE_FFMPEG=1`. CI runs it on every push and pull request to `master`. Docker must be running.

```bash
.github/scripts/test-in-jellyfin.sh jellyfin/jellyfin:12.4
```

Run it before a release, and after any change to a filter chain, an encoder choice, or hardware acceleration.

The container restores Stolon from GitHub Packages, so `GITHUB_ACTOR` and `GITHUB_TOKEN` must be set, and the token needs the `read:packages` scope. A `gh auth token` without that scope fails the restore with a 403. Then run the same steps by hand with the cached `.nupkg` from `~/.nuget/packages/siphonophore.stolon/<version>/` mounted into the container, and point the private copy's `nuget.config` at it. Never change the repository's `nuget.config` for this.

## Config Pages

A page is checked twice: in the harness, then on a real server. The harness alone never makes a page done.

### The Harness

`tools/screenshots/` serves the plugin's page and its six tools with Stolon and generic sample data, as [documentation.md](documentation.md#screenshots) describes. It loads Jellyfin's real stylesheets in order and mimics the classes Jellyfin's `emby-*` elements add on upgrade. Stolon's CSS alone hides real bugs, such as a field Jellyfin widens or a list Jellyfin's `.card` rule hides.

Click through like a user.

* Open every tool from the sidebar with `harness.html?tool=<key>&chrome=1`, then every collapsible and every dialog.
* Select every card on the Dashboard and check that it opens its tool.
* Type real keystrokes into every picker. Type part of a real name and check that the list opens under the field.
* Look at each page at 1280 and 375 px wide, and look at every screenshot taken.

### A Real Server

1. Build the zip with `./build.sh`.
2. Install it on a Jellyfin 12.4 test server, never on a server people use, and restart it.
3. Open each changed tool under **Dashboard > Plugins > Live Channels** and hard reload it, since the dashboard caches scripts.
4. Use every control the change touched.
5. Check the page at 375 px wide.

## Checklist

* [ ] Every change has tests, and a bug fix has a test that fails without it.
* [ ] Edges are covered, including null, empty, cancelled, and a failing ffmpeg.
* [ ] `dotnet test` passes, and the report says whether jellyfin-ffmpeg was found.
* [ ] `.github/scripts/test-in-jellyfin.sh` passes for a change to the pipeline, and before a release.
* [ ] Every changed page script passes `node --check`, and its Stolon imports exist.
* [ ] Every changed page was clicked through in the harness at 1280 and 375 px, with real keystrokes in every picker.
* [ ] Every changed page was opened on a test server after a hard reload.
