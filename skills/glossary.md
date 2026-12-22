# Glossary

The agreed name for every concept in this plugin. The UI, the docs, messages, and code use these words and no others.

* Use the **Term** in the UI, the docs, and messages.
* The **In Code** column names the type or member that holds it, when the code name differs.
* Never use a word from the **Not** column for the concept.
* Add a term here before it appears anywhere else. Rename it here first when it changes, then everywhere in the same commit.

## Tools

| Term | Meaning | In Code | Not |
| :--- | :--- | :--- | :--- |
| Tool | One entry in the plugin's sidebar, shown in place when selected | `toolList` | Tab, page, screen |
| Dashboard | The first tool, whose cards sum up the channels, the Popular Channel, the sessions, and the encoding | `livechannels_dashboard` | Overview, home, status |
| Status card | One summary on the Dashboard, with a pill and a chart, that opens its tool | `createStatusCardGrid` | Tile, widget |
| Troubleshooting | The tool that holds the stress test and Reset schedule | `livechannels_troubleshooting` | Maintenance, advanced |

## Channels

| Term | Meaning | In Code | Not |
| :--- | :--- | :--- | :--- |
| Channel | A looping virtual TV channel built from the library and served in Live TV | `Channel` | Station, stream, feed |
| Channel number | A channel's place in the guide. 0 is the Popular Channel | `Channel.Number` | Position, slot |
| Enabled, Disabled | Whether a channel is served in Live TV. A disabled channel can be a draft. The count cards in **Channels** and the Dashboard's Channels card total each | `Channel.Enabled` | Active, hidden |
| Popular Channel | The built-in channel 0 that programs itself from what the server watches and adds | `PluginConfiguration.PopularChannel`, `ChannelService.Popular` | Trending channel, default channel |
| Logo | The channel's image in the guide, uploaded through the logo Image Picker or generated | `LogoData`, `DefaultLogoService` | Icon, artwork |
| Generated logo style | How a channel with no upload draws its logo, as **Number** or **Symbol** | `LogoStyle` | Logo type |
| Symbol | A Material Symbols name drawn as a generated logo | `LogoSymbol` | Glyph, emoji |
| Import, Export | Moving every channel between servers as one JSON file | `livechannels-export` | Backup, restore |

## Content

| Term | Meaning | In Code | Not |
| :--- | :--- | :--- | :--- |
| Source | One place a channel takes items from, a **Library** or a **Collection** | `LibrarySource`, `SourceKind` | Feed, input |
| Library source | A source that narrows one library with a Selection | `SourceKind.Library` | Library mapping |
| Collection source | A source that takes every item in one Jellyfin collection | `SourceKind.Collection` | Box set source, playlist |
| Selection | How a library source narrows its library | `SelectionMode` | Mode, filter type |
| All content | Takes everything in the library | `SelectionMode.AllContent` | Everything |
| Genre | Takes items carrying the included genres, less the excluded ones | `SelectionMode.Genre` | Tag |
| Whitelist | Takes only the picked items: shows, movies, episodes, music videos, and home videos | `SelectionMode.Whitelist` | Allow list, include list |
| Blacklist | Takes everything except the picked items | `SelectionMode.Blacklist` | Block list, exclude list |
| Include genres, Exclude genres | A Genre selection's genre fields, offering the genres of every kind of item the library holds | `LibrarySource.Genres`, `ExcludeGenres` | Genre filter, tags |
| Included items, Excluded items | The items a Whitelist or Blacklist picks, searched by name in the source's library | `LibrarySource.ItemIds` | Picks, selections |
| Filters | The channel wide limits on ratings, years, scores, studios, and people | `ChannelService.Filters` | Rules, criteria |
| Review scores | The Minimum community rating and Minimum critic rating sliders | `MinCommunityRating`, `MinCriticRating` | Ratings filter, score cap |
| Content types | Which kinds of item air, such as **Episodes** and **Movies** | `Include*` | Media types |
| Audio language | The audio track a channel requires and plays | `Channel.AudioLanguage` | Dub, track language |
| Default language | The server wide language for audio and subtitles | `DefaultSubtitleLanguage` | Native language |

## Ratings and Placeholders

| Term | Meaning | In Code | Not |
| :--- | :--- | :--- | :--- |
| Rating block | A limit on which age ratings air, all day or in a window of the day | `RatingBlock` | Rating rule, daypart |
| Age ratings | The list of rating blocks on a channel, beside its Placeholder blocks | `Channel.RatingBlocks` | Parental controls |
| Period | When a block applies, **All day** or **Custom** | `RatingBlockPeriod` | Schedule, window type |
| Scheduling buffer | How close to a window change an item must fit both windows | `TransitionWindowMinutes` | Transition window, grace period |
| Placeholder block | A window of the day when the channel is off air and loops a card | `RatingBlock.IsPlaceholder` | Off air block, blackout |
| Placeholder card | The 10 second card a placeholder block loops, with its title and message | `PlaceholderService` | Slate, filler |
| Style | A placeholder card's look, such as **Ocean** or **Custom** | `PlaceholderStyle` | Theme, background |
| Guide name | What the guide calls a placeholder block's window | `PlaceholderName` | Program name |

## The Loop and the Guide

| Term | Meaning | In Code | Not |
| :--- | :--- | :--- | :--- |
| Loop | The ordered list of items a channel plays forever | `ProgramLoop`, `ProgramLoopBuilder` | Playlist, queue |
| Loop order | How the loop is arranged, **Shuffle**, **Alphabetical**, or **Chronological** | `LoopMode` | Sort, order mode |
| Round | One turn of a shuffled loop, where every series airs one block and every movie airs once. Used in code, not the UI | `ProgramEntry.Round` | Pass, cycle |
| Episodes per block | How many episodes of one series play in a row | `EpisodesPerBlock` | Run length, chunk |
| Favor content type | Weights one kind of item more in a shuffled loop | `FavorKind` | Bias, boost |
| Favor strength | How strong that weighting is | `FavorStrength` | Weight |
| Schedule | When each loop item airs, kept so the guide and the stream agree | `StreamSchedule`, `ChannelService.Schedule` | Timeline, EPG data |
| Splice anchor | The point a rebuilt schedule continues from, so the program on air keeps its slot. Used in code, not the UI | Splice anchor | Resume point |
| Guide | Jellyfin's Live TV program guide | `ChannelService.Guide` | EPG, listings |
| Reset schedule | Rebuilds every schedule, the guide, and the buffer cards | `POST livechannels/schedule/reset` | Clear cache, wipe |

## Cards

| Term | Meaning | In Code | Not |
| :--- | :--- | :--- | :--- |
| Warm up card | The 10 second card with the logo, a countdown and a progress bar while a stream starts | `IntroService`, `Channel.WarmUpPlacement` | Tune-in card, intro, splash, start-up card |
| Next up card | The 10 second card naming the next scheduled item, with its artwork, title, and what airs after | `BumperService` | Up Next break, interstitial |
| Lead | The 10 second head of a slot where its Next up card plays, before its item | `ScheduledProgram.Lead` | Pre-roll, break |
| Placement | Where a channel's Next up cards or bumpers air | `NextUpPlacement`, `BumperPlacement` | Mode, when |
| Bumper | A video of the channel's own between scheduled items, its own guide entry at its real length unless folded into the item before it | `BumperLibrary`, `ProgramEntry.IsBumper`, `Channel.BumpersInGuide` | Ident, filler |
| Tone | The sound a warm up or Next up card plays: Chord, Chime, Hum or Silent | `CardTone`, `BreakLook.Tone` | Jingle, sting, audio |
| Layer | What every card of a channel shares: backdrop or scene, header and tone, drawn once and reused | `BumperService.EnsureLayerAsync` | Background, base clip |
| Look | How a warm up or Next up card is drawn: its style or custom file, whether its details show over that file, and its tone | `BreakLook` | Theme, skin |
| Transitions | The channel section holding the warm up card, Next up cards and bumpers | `livechannels_placeholder.js` `bindBreaks` | Breaks, interstitials |
| Standby card | The card a channel that cannot play shows, saying why | Standby | Error screen, offline card |
| Buffer cards | The warm up card and what every Next up card shares, rendered ahead of time | `GenerateBufferCardsTask` | Pre-renders, assets |
| Generate Buffer Cards | The scheduled task that renders buffer cards | `GenerateBufferCardsTask` | Card task |

## Streams and Sessions

| Term | Meaning | In Code | Not |
| :--- | :--- | :--- | :--- |
| Session | One channel encoding on the server, shared by all its viewers | `ActiveSession`, `StreamSessionService` | Viewer, connection |
| Encoder | The ffmpeg process that makes a session's stream | Producer | Transcoder, worker |
| Speed | How fast a session encodes. 1.0x keeps up with realtime | `ActiveSession.Speed` | FPS, rate |
| Kill | Stops a session at once, even with viewers | `DELETE livechannels/sessions/{id}` | End, terminate |
| Session log | A session's ffmpeg log, opened in a sidecar by selecting the session | `GET livechannels/sessions/{id}/log` | Debug log, console |
| Stream file location | Where streams and rebuildable files are written | `StreamDirectory`, `PluginPaths` | Cache folder, temp folder |
| Maximum concurrent streams | The most channels that may encode at once | `MaxConcurrentSessions` | Session cap, max sessions |
| Stream time limit | Closes a stream open longer than this once nobody watches | `SessionTimeoutMinutes` | Timeout, idle limit |
| Stress test | Measures how many streams the server can encode at once | `StressTestService` | Benchmark, load test |
| Test item | The movie or episode a stress test encodes. It is not saved | `POST livechannels/stresstest/{id}` | Sample, benchmark file |
| Recommendation | The stress test's banner naming the last fully passing round, with **Apply** to save it as Maximum concurrent streams | `StressStatus.Recommended` | Suggestion, result |
| Failure report | The log file written when an encoder fails | `FailureReports` | Crash log, dump |
| Subtitle burn in | Bakes a subtitle track into the picture, **Never**, **Forced only**, or **Always** | `SubtitleBurnInMode` | Hardcode, embed |
| As authored, Custom | A subtitle color left as each subtitle has it, or set to one picked color | `SubtitleTextColor`, `SubtitleOutlineColor` | Default, override |
| Hardware acceleration | The accelerator from Jellyfin's Playback settings that encoding follows | `EncoderResolver` | GPU mode, HWA |

## Recording

| Term | Meaning | In Code | Not |
| :--- | :--- | :--- | :--- |
| Recording | A program's library file placed in Jellyfin's recording folders when its air window ends | `RecordingService` | DVR file, capture |
| Timer | A program or series set to record from the guide | `TimerService` | Schedule, reminder |
