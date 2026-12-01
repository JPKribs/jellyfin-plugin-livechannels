# Start Here

Read this file before you change anything in this repository. It applies to people and to AI assistants alike.

## The Guides

Each guide in [skills](skills/) covers one kind of work. Read the guide that matches the task before you start it.

| Guide | Read it before you |
| :--- | :--- |
| [skills/glossary.md](skills/glossary.md) | Name anything, in the UI, the docs, or code. |
| [skills/style.md](skills/style.md) | Build or change anything a user sees, including labels, messages, and layout. |
| [skills/code.md](skills/code.md) | Write or change code or comments in any language. |
| [skills/testing.md](skills/testing.md) | Write or run tests, including the ffmpeg integration tests. |
| [skills/profiling.md](skills/profiling.md) | Find or fix slow C#, or change code on a hot path. Profile only for a reported symptom, a hot path change, or a number that grew. |
| [skills/documentation.md](skills/documentation.md) | Write or change the README, the docs site, screenshots, or release notes. |
| [skills/review.md](skills/review.md) | Call any change done. |
| [skills/release.md](skills/release.md) | Cut a release. |
| [skills/branches.md](skills/branches.md) | Pick a branch, sync the two, and promote unstable. |
| [skills/translations.md](skills/translations.md) | Add or change a string a person reads. |
| [skills/logging.md](skills/logging.md) | Write an activity log entry or a server log line. |

A task that touches several areas needs every matching guide. A new channel setting, for example, needs the glossary, style, code, testing, documentation, and review guides.

Read [How It Works](docs/HowItWorks.md) and the summary on `PluginPaths` before changing how the parts connect or where files live.

## Ground Rules

* **Stolon comes first.** Anything reusable lives in [Siphonophore.Stolon](https://github.com/siphonophore-org/stolon). Search it before you build anything, use what it has, and never copy or override it locally.
* **Describe the current release only.** Docs, labels, and comments say what the plugin does today. Release notes are the only place for what changed.
* **Keep it short.** Every label, message, and comment is as brief as it can be while staying clear.
* **One word per concept.** Use the term in the glossary, everywhere.
* **Prove it with a test.** A change is not done until a test shows that its inputs give the right output.

## Verify Before Done

Work is done when it has been checked, not when it has been written.

* Run every check the change needs, and read its output. A check that did not run has not passed, and neither has one that ran before the last change.
* Look at every changed page on a Jellyfin 12.4 test server with the build installed.
* Read the whole diff before reporting, using [skills/review.md](skills/review.md).
* Check every new string against the style checklist and the glossary.
* Check every claim in a doc against the code or the running plugin.
* Report what was checked, what was not, and why. Never call work done while a check fails.

## Stop and Ask

Stop and ask before any of these, even when the task seems to call for it.

* **Stored state.** A change to how schedules, splice anchors, `ScheduleAnchorUtc`, or learned item lengths are stored in `<data>/livechannels`, or anything that resets, moves, or deletes them.
* **Ids Jellyfin keeps.** A change to how channel, program, source, or logo ids and file names are made. The guide, timers, and recordings hold them.
* **The export file.** A change to the `livechannels-export` format that an older export or an older server could misread.
* **Data loss.** Anything that deletes or replaces media, recordings, or files the plugin did not write, including the **Stream file location** clean up, a recording's **Keep up to** limit, or the rule that refuses a folder holding other content.
* **Security.** A change to who may call the `livechannels` routes, the `RequiresElevation` policy, how the session logo is fetched, how user text reaches an ffmpeg argument, or which titles the Popular Channel may air to every Live TV user.
* **Stolon.** Any change to Stolon, since every plugin takes it.
* **Settings.** Renaming, removing, or changing the default of a setting users already have, in `PluginConfiguration` or on a channel.
* **Releases.** Raising the version, publishing, or pushing to `master`.
* **The rules.** Any case where following a guide would make the result worse.

Explain what you would change, why, and what it risks. Wait for an answer before you act.

## The Repository

| Path | What it holds |
| :--- | :--- |
| `Jellyfin.Plugin.LiveChannels/` | The plugin source. |
| `Jellyfin.Plugin.LiveChannels/Api/` | `LiveChannelsController`, the `livechannels` routes the pages call. |
| `Jellyfin.Plugin.LiveChannels/Localization/` | The plugin's own strings, one file per language, with `en-us.json` holding every key. |
| `Jellyfin.Plugin.LiveChannels/Configuration/` | `PluginConfiguration`. |
| `Jellyfin.Plugin.LiveChannels/Web/` | The plugin's page and its tools, as HTML and JS. |
| `Jellyfin.Plugin.LiveChannels/Services/` | The Live TV service, schedules, streams, sessions, cards, and recording. |
| `Jellyfin.Plugin.LiveChannels/Tasks/` | The scheduled tasks. |
| `Jellyfin.Plugin.LiveChannels/Utilities/` | Pure helpers, such as ffmpeg arguments, schedule math, and card layout. |
| `Jellyfin.Plugin.LiveChannels/Models/` | Channel settings, the types they use, and the stress test results. |
| `Jellyfin.Plugin.LiveChannels/Assets/` | The fonts, the Material Symbols font, and the logo the plugin embeds. |
| `Jellyfin.Plugin.LiveChannels.Tests/` | Unit tests and the ffmpeg integration tests. |
| `.github/scripts/test-in-jellyfin.sh` | Runs the whole suite inside the Jellyfin 12.4 image with its jellyfin-ffmpeg. |
| `docs/` | The documentation site, built with MkDocs. |
| `tools/screenshots/` | The screenshot kit for the docs. |
| `build.yaml` | The version, the artifacts, and the release notes. |
| `build.sh` | Builds the plugin zip into `dist/`. |
| `skills/` | The guides. |
| `../Siphonophore/stolon/` | A local checkout of Stolon, when present. Read it, and never change it from work on this plugin. |
