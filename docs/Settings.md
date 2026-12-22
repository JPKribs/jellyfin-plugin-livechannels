# Settings

Everything the plugin can be told to do, tool by tool. The plugin is one page at **Dashboard > Plugins > Live Channels**. Its sidebar lists six tools, **Dashboard**, **Channels**, **Popular**, **Sessions**, **Settings**, and **Troubleshooting**, and selecting one opens it in place. Every filter is optional and they combine. Leave a filter empty or zero to ignore it.

## Dashboard

Shows how the channels, the sessions, and the encoding stand. It is the tool the plugin opens on. Each card has a pill and a chart, and selecting a card opens its tool. The cards refresh every 10 seconds.

The Dashboard with five channels, every stream in use, and hardware encoding.

![Dashboard](screenshots/Dashboard.png)

| Card | What it shows | Opens |
| --- | --- | --- |
| **Channels** | The number of channels, and a bar split into **Enabled** and **Disabled**. The pill reads **On** while any channel is enabled, and **Off** otherwise. | **Channels** |
| **Popular Channel** | The number of titles in the Popular Channel's loop, and a bar split into **Movies** and **Episodes**. The pill reads **On** or **Off**. | **Popular** |
| **Sessions** | The channels encoding against [Maximum concurrent streams](#session-limits), and a bar split into **In use** and **Free**. The pill reads **Idle**, **Running**, or **Falling behind** when a session encodes under 0.95x. | **Sessions** |
| **Encoding** | The average encode speed across the running sessions, beside the video codec and the hardware accelerator, and a line of the speed since the Dashboard opened, up to the last five minutes. The pill reads **Keeping up**, **Slightly behind**, **Falling behind**, **Waiting**, or **Idle**. | **Settings** |

---

## Channels

### The Channel List

Two count cards at the top show how many channels are **Enabled** (green) and **Disabled** (gray). The **Channel** dropdown below them selects the channel being edited, listed by number, with a disabled one marked as such. **New** creates a channel with the next free number, the **Enabled** button toggles whether it is served (it reads **Disabled** while it is off), and **Delete** removes the selected channel after asking. Disabled channels are absent from Live TV and can be incomplete drafts.

The editor groups a channel's options into six collapsible sections: **Channel**, **Content**, **Filters**, **Scheduling**, **Transitions**, and **Channel settings**. It works on a copy. Nothing changes on the server until **Save**, and switching to another channel with unsaved edits asks before discarding them. Saving triggers a guide refresh, so edits show up in Live TV right away.

The count cards, the channel list, and the editor sections with the Save Bar below.

![Channels](screenshots/Channels.png)

### Channel Identity

| Setting | What it does | Default |
| --- | --- | --- |
| **Name** | The channel's display name in the guide. Required. | empty |
| **Channel number** | The guide position. Required for an enabled channel and must be unique. 0 is reserved for the Popular Channel. | next free number |

The Channel section holds the name, number, and logo, here with a generated Symbol logo.

![Channel Identity](screenshots/Channel%20Identity.png)

### Logo

| Setting | What it does | Default |
| --- | --- | --- |
| **Logo** | An Image Picker. **Upload** picks a custom image, cropped from its center to a square and stored at up to 512 px (2 MB limit). Once an image shows, **Replace** picks another and **Remove** goes back to the generated logo. | none |
| **Generated logo style** | With no upload, the plugin draws a logo: **Number** shows the channel number, **Symbol** shows a Material Symbols icon. | Number |
| **Symbol** | Any [Material Symbols](https://fonts.google.com/icons) name, drawn in the center for the Symbol style. An unknown name falls back to the number. | empty |
| **Show channel name on the generated logo** | Draws the name along the bottom, wrapped to two lines or abbreviated to initials when long. | on |

With no upload, the picker's frame shows the generated logo, drawn in the page with the same colors and layout the server generates, so what you see is what the guide gets. It follows the name, number, style, and symbol as you type.

### Content Sources

A channel plays the union of one or more **sources**. Each source is a card, titled **Library source** or **Collection source**, added with **Add source** and removed with the close button in its corner. Its **Source type** is one of two kinds:

* **Library** picks a **Library** and narrows it with a **Selection**:
  * **All content** takes everything in the library.
  * **Genre** takes items carrying any of the **Include genres** (or every one with **Match all genres** on). **Exclude genres** drops items carrying any of those genres even if they matched. Series level genres apply to their episodes.
  * **Whitelist** takes only the **Included items**. Search the library by name and pick shows, movies, episodes, music videos, or home videos. Picking a show pulls in all of its episodes.
  * **Blacklist** takes everything except the **Excluded items**, picked the same way.
* **Collection** takes every item in the chosen **Collection**, expanding a series to its episodes.

The genre fields offer the genres of every kind of item the library holds: movies, shows, episodes, music videos, and home videos. Click a genre field or type part of a name, and its list opens under the field. A library with no genres offers none, and the list says no genres in the library match. The item field searches the same kinds and lists its matches under the field, and each picked item shows its artwork, year, and kind.

A genre source with its **Include genres** list open, a Whitelist source with music videos and a home video picked, and a Collection source.

![Channel Content](screenshots/Channel%20Content.png)

Changing a source's library clears its included genres and picked items. A card shows only the fields its type and selection use. All channel level filters below still apply on top of every source. Only items with a real media file and a known runtime can be scheduled.

### Filters

The Filters section holds **Review scores** and **Metadata**, here with both review score sliders set.

![Channel Filters](screenshots/Channel%20Filters.png)

#### Review Scores

Each score is a slider with its value beside it.

| Setting | What it does | Default |
| --- | --- | --- |
| **Minimum community rating** | Only content the audience rated at least this, on a 0 to 10 scale in steps of 0.1 (7.5 makes a best-of channel). Content with no community rating is dropped when set. | 0 (off) |
| **Minimum critic rating** | Only content with at least this critic score, on a 0 to 100 scale. Content with no critic rating is dropped when set. | 0 (off) |

#### Metadata

| Setting | What it does | Default |
| --- | --- | --- |
| **Years** | Limit to production years. Enter years and ranges separated by commas, for example `1990-1999` or `1985, 1999, 2003`. Episodes use their own year, so a long-running series contributes only its episodes from those years. | all years |
| **Studios** | Only content from these studios or networks (an HBO channel). Search by name to add one. For shows this also matches the series' studio. | all studios |
| **People** | Only content featuring these actors or directors, matched by person. Search by name to add one. | everyone |

### Scheduling

The Scheduling section holds **Age ratings**, **Placeholder blocks**, and the **Scheduling buffer**. Here it has two time of day rating blocks and an overnight placeholder block.

![Channel Scheduling](screenshots/Channel%20Scheduling.png)

#### Age Ratings

Rating blocks limit which ratings air, optionally by time of day. With no blocks, every rating airs. **Add rating block** adds a card titled **Rating block** and its number, removed with its close button. Each block has:

| Setting | What it does |
| --- | --- |
| **Minimum age rating** | The lowest rating allowed while the block is active, useful for an adults-only channel. |
| **Maximum age rating** | The highest rating allowed, the usual parental cap. It must be at or above the minimum, and the card says so before the channel saves. |
| **Include unrated** | Whether content with no rating may air under this block. |
| **Tag as kids** | Tags the channel's programs as kids content in the guide while the block is active. |
| **Period** | **All day**, or **Custom** with a **Start time** and **End time**, shown once Custom is picked. A custom window may wrap past midnight (22:00 to 06:00 works). |

Where two blocks overlap, the lowest minimum and the lowest maximum win. A channel with any custom (time of day) block schedules itself by the clock, so what airs at 3 PM really is what the daytime block allows.

#### Placeholder Blocks

**Add placeholder block** adds a card titled **Placeholder block** and its number. A placeholder block takes the channel off air for a window of the day. The guide shows one program for the whole window, and the channel loops a 10 second card with a message. Whatever is airing when the window opens is cut there (the rest of it does not air), and when the window ends the channel goes on with the next item in its loop. An item that would air for less than 30 seconds before the window cuts it does not start at all: the window opens then instead (an item that ends before the window is unaffected). Changes you save while a window is on air reach viewers within about ten minutes: a new look or message shows once its card is rendered, and a window you remove, shorten or move ends then, joining whatever the guide now shows at that moment. Placeholder blocks never limit ratings, and two of them may not overlap.

| Setting | What it does | Default |
| --- | --- | --- |
| **Start time** and **End time** | The window. It may wrap past midnight (23:30 to 06:00 works). | 00:00 to 06:00 |
| **Guide name** | What the guide calls the window. It shows no year, episode or rating. Left empty, it saves as `-`. | `-` |
| **Style** | The card's look: **Default** (the warm up card's flowing lines), **Static**, **Error** (color bars), **Ocean**, **Night sky**, **Lava lamp**, **Rain**, **Embers**, **Aurora**, or **Custom**. Every card is silent. | Default |
| **Image, GIF or video** | For **Custom**, a path on the server (required for Custom), shown once Custom is picked. A GIF or video should be exactly 10 seconds long and end where it starts, so it loops cleanly; a shorter one repeats and a longer one is cut at 10 seconds. A file that is missing when the cards render falls back to the Default look. | none |
| **Title** | The large line of the message. Leave it empty to leave it off. | Thank you for watching! |
| **Message** | The smaller line. `{time}` becomes the time the channel resumes and `{contentName}` what it resumes with (an episode by its series name). | We will resume at {time} with {contentName}. |

The cards render with the other buffer cards (**Generate Buffer Cards** in Scheduled Tasks, which runs at startup, after **Reset schedule**, and after you save a channel that has a placeholder block), and only for channels that have one. The message is drawn on while the card plays, so each airing names its own time and content without another render. Until a card is rendered, or if it will not play, its window shows the message over black. Changing only a placeholder's name, style or message keeps every channel's schedule as it is.

#### Scheduling Buffer

| Setting | What it does | Default |
| --- | --- | --- |
| **Scheduling buffer (minutes)** | Items starting this close to a rating window change must satisfy both the current and the upcoming window, so long content stays compliant as it bleeds across the boundary. Set it to your longest content. | 0 (off) |

### Transitions

The **Transitions** section holds the **Warm up** card, **Next up** cards and **Bumpers**. Here Next up cards use the Rain style and play before each bumper, and bumpers play at random from a folder.

![Channel Transitions](screenshots/Channel%20Transitions.png)

#### Warm Up

| Setting | What it does | Default |
| --- | --- | --- |
| **Placement** | **On channel start** plays a 10 second card with the channel's logo, a "Starting in" countdown and a progress bar along the bottom while a cold channel starts, covering the stream's start. **On connection** also plays it for anyone who joins a channel that is already playing: their stream opens on the card and then picks up the channel 10 seconds behind. A player that reconnects mid-watch sees it again only within 30 seconds of first opening the stream. **Disabled** opens straight on the channel's content. | On channel start |
| **Style** | What the card is drawn over: **Default** (the card's own flowing lines), or any placeholder style, **Static**, **Error**, **Ocean**, **Night sky**, **Lava lamp**, **Rain**, **Embers**, **Aurora**, or **Custom**. Busy styles and custom files are darkened so the logo and countdown read. | Default |
| **Image, GIF or video** | For **Custom**, a path on the server, shown once Custom is picked. It fills the background under the logo, countdown and bar. A GIF or video plays for 10 seconds, cut there if it is longer, and its sound is not played. | none |
| **Show the logo and countdown over the file** | For **Custom**. Off plays the file alone, undarkened, with only the tone. | On |
| **Tone** | The sound the card plays: **Chord** (a soft held chord), **Chime** (two bell notes), **Hum** (a low drone) or **Silent**. | Chord |
| **Preview** | A looping GIF of the card in the chosen style and tone, with the channel's logo, or a sample before the channel is saved. | |

The card renders with the other buffer cards, and again in the background the first time someone tunes in after its look changes. Until then a tune-in opens without it.

#### Next Up

| Setting | What it does | Default |
| --- | --- | --- |
| **Placement** | **Between items** plays a 10 second card naming the next scheduled item, once between every two items. With **Bumpers** on, it reads **Before bumpers** or **After bumpers** instead: where the card plays when a bumper comes between two items. It plays once either way. **Disabled** plays none. The card is part of the following slot in the guide (a one hour movie airs in a slot of one hour and ten seconds), so nothing starts late. It always names the next scheduled item, never a bumper. Changing it moves the guide by 10 seconds per card from then on but never moves what is airing. | Between items, or before bumpers |
| **Style** | What the card is drawn over: **Default** (the card's own flowing lines), or any placeholder style, **Static**, **Error**, **Ocean**, **Night sky**, **Lava lamp**, **Rain**, **Embers**, **Aurora**, or **Custom**. Busy styles and custom files are darkened so the card reads. | Default |
| **Image, GIF or video** | For **Custom**, a path on the server, shown once Custom is picked. It fills the background under the card's text, countdown and bar. A GIF or video plays for 10 seconds, cut there if it is longer, and its sound is not played. A file that is missing when the card renders falls back to the Default look. | none |
| **Show the item's details over the file** | For **Custom**. Off plays the file alone, undarkened, with only the tone, and names nothing. | On |
| **Tone** | The sound the card plays: **Chord**, **Chime**, **Hum** or **Silent**, as for the warm up card. | Chord |
| **Preview** | A looping GIF of the card in the chosen style and tone, naming a sample movie, with the channel's logo. | |

The card shows the item's artwork (a movie's poster; for anything else a landscape image, the episode's thumbnail or else the series backdrop, falling back to the series poster; each in a frame shaped like the image with a thin border, or none), its title, season and episode (season 0 shows **Special**, a double episode shows its first number), episode name or tagline, year, genres, runtime and review score, with the parental rating in the top right (an episode shows its series' rating), a countdown with a progress bar along the bottom, and a smaller **Then** line naming what airs after it and when. Cards are made ready while the previous item plays and are cached in the [Stream File Location](#session-limits). A card is deleted once it has played, and a channel keeps at most three, trimmed by **Generate Buffer Cards** and while channels stream. A card that was not ready in time shows black until its item starts. Changing only the style keeps every channel's schedule as it is.

#### Bumpers

| Setting | What it does | Default |
| --- | --- | --- |
| **Placement** | Where a bumper airs: **Between scheduling blocks** (after each block of a series, as set by **Episodes per block**, after each movie or other single item, and where an age rating window starts or ends or a placeholder block ends), **After every item**, **Random** (after about one item in three), or **Disabled**. Never two bumpers in a row. A bumper that would run into a placeholder block is left out. | Disabled |
| **Video or folder** | A video on the server, or a folder of videos (mp4, m4v, mkv, mov, webm, avi, ts, m2ts, mpg, mpeg or wmv, not its subfolders). **Browse** lists files as well as folders. A path with no videos that can be read airs no bumpers and logs a warning. | none |
| **Video order** | **Random** plays every video once in a shuffled order before any repeats, never the same one twice in a row. **In order** plays them by name, starting over after the last. | Random |
| **Show bumpers in guide** | On, each bumper is its own entry in the guide. Off, its time is folded into the end of the item before it (or the start of the item after it, at the start of the guide), so the guide lists only the channel's items. | On |
| **Guide name** | Shown before each bumper's title in the guide, such as **Bumper · Station ID**. The title is the one in the video's own metadata, or else its file name without the extension. Shown while **Show bumpers in guide** is on. | Bumper |

Each bumper plays in full, with its sound, at its real length. A bumper in the guide cannot be recorded. It streams like any other item. Turning bumpers off leaves a channel's schedule exactly as it is without them.

### Channel Settings

The **Channel settings** section covers playback, guide tags, episode grouping, content types, and loop order, here with Shows favored on a shuffled loop.

![Channel Settings](screenshots/Channel%20Settings.png)

| Setting | What it does | Default |
| --- | --- | --- |
| **Subtitle burn in** | Bakes a subtitle track into the picture for every viewer. **Never** burns nothing. **Forced only** burns the forced track, switching to a full track in your [Default language](#playback) when the audio is tagged with another language (untagged audio, including `und`, burns nothing extra). **Always** burns a forced track when there is one, else a track in your Default language, else the default or first track. A forced track in a language you don't read is skipped in favor of one you do. Picture subtitles (PGS, VOBSUB) are scaled to the picture, so a cropped Blu-ray encode keeps its captions on screen. Subtitles come from the same extracted file Jellyfin's own transcodes use, so the track's bold, italic, and color markup carries into the picture and attached fonts are honoured. Appearance is styled once in [Settings](#subtitle-appearance). | Never |
| **Audio language** | Pick one language, or leave it empty for any. Only content with an audio track in this language airs, and that track is the one that plays. Left empty, each item plays its audio in your [Default language](#playback) when it has it. | any language |
| **Category** | Tags the whole channel in the guide as **News** or **Sports**. Kids is set per rating block, and the movie tag applies automatically while a movie is playing, so a channel can carry up to three tags at once. | None |
| **Episodes per block** | Consecutive episodes of one series before moving on. 1 disables grouping. | 1 |
| **Episode order** | Within a series, **Air order** or **Random**. | Air order |
| **Keep multipart episodes together** | Holds every part of a multipart story ("The Trap (1)", "(2)", "(3)", and so on) in the same block so it never splits, even when that runs past the episodes per block. | on |
| **Content types** | What airs: **Episodes** (on), **Movies** (on), **Specials** (season 0, off), **Music videos** (on), **Home videos** (off). | see left |
| **Loop order** | **Shuffle** is deterministic and repeatable, so the guide and the stream always agree, and deals the channel in rounds. Each series airs one block a round and each movie airs once, so nothing dominates. A series goes on with its next block every round and airs all of its episodes before any repeats, and the order changes from round to round. **Alphabetical** plays by name. **Chronological** plays oldest to newest by release date. | Shuffle |
| **Favor content type** | Shown while **Loop order** is **Shuffle**. Weights **Movies**, **Shows**, or **Music videos** more heavily by repeating them toward a target share. | No preference |
| **Favor strength** | How strong that weighting is: **Slight**, **Moderate**, or **Heavy**. Shown once a content type is favored. | Moderate |

### Saving, Import, and Export

The Save Bar sits under the editor: a full width **Save** button with a status line above it. The line shows **Unsaved changes.** while the channel differs from what was loaded, says why a save stopped, such as **Fix the fields marked in red.**, and shows **Saved. Refreshing Live TV…** once the server takes it.

**Export** writes every channel (filters, appearance, loop behavior, and logos) to one JSON file. **Import** merges such a file back: a channel whose number matches an existing one is updated in place, others are added. Library and genre filters carry over when the target server has libraries with matching names, and hand-picked items keep only what exists on the target.

---

## Popular

Channel 0 is a built-in channel that programs itself: a de-duplicated mix of the server's recently played, recently added, and highest rated movies and shows, measured across every user, with rotating seeded picks so it stays fresh. Its number and its content sources are fixed. Everything else is configurable and behaves exactly like the matching setting in **Channels**. The tool has a **Channel** section, a **Scheduling** section, a **Transitions** section and a **Channel settings** section, with its own Save Bar below them.

The Popular tool with its Channel section open.

![Popular](screenshots/Popular.png)

| Setting | Notes | Default |
| --- | --- | --- |
| **Enable the Popular Channel** | The large checkbox at the top turns channel 0 on or off. | on |
| **Name** | The display name. | Popular |
| **Icon** | A Material Symbols name for the generated logo (this channel always uses the Symbol style). | diversity_1 |
| **Show channel name on the generated logo** | As in **Channels**. | on |
| **Subtitle burn in** | As in **Channels**. | Never |
| **Warm up**, **Next up** and **Bumpers** | Placement, style, details, tone, video or folder, video order, guide listing and guide name, as in **Channels**. | Warm up on channel start, Next up between items, bumpers off |
| **Age ratings**, **Placeholder blocks**, and **Scheduling buffer** | As in **Channels**. Rating blocks select the population, so the channel keeps the top titles that are valid for the cap. | none |
| **Category** | News or Sports tag. | None |
| **Episodes per block**, **Episode order**, **Keep multipart episodes together** | As in **Channels**. | 4, Air order, on |
| **Content types** | **Episodes**, **Movies**, and **Specials**. | episodes and movies on |
| **Loop order** | Shuffle, Alphabetical, or Chronological. | Shuffle |

!!! warning "Privacy and parental controls"
    The Popular Channel is built from the watch history of **every user on the server**, and its guide is shared: anyone who can see Live TV sees the same channel 0 lineup, so its recently played picks reveal what other users have been watching. Because the one lineup airs to everyone, a title only goes on it when **every user with Live TV access** may see it in the library: a title outside one user's libraries, or above their parental controls, is left off for all. On a server shared with users who should not see each other's viewing, turn the channel off.

---

## Sessions

Lists every channel currently encoding, one row per encoder (not per viewer), refreshed every five seconds: logo, name and channel number, start time, how long it has streamed, and the live encode speed as a badge. 1.0x and over is green and **Keeping up**, from 0.95x orange and **Slightly behind**, and under that red and **Falling behind**. A session with no reading yet shows a gray **Waiting** badge. A session with no viewers shows an orange **No viewers. Stopping in ~25s** badge counting down until it stops.

![Sessions](screenshots/Sessions.png)

Selecting a session opens its ffmpeg log in a sidecar titled with the channel name: every command the session ran, with each process's output. **Auto scroll** follows new lines, **Clear** empties the view, **Copy all** copies the whole log, **Refresh** reads it again, and **Kill** stops the stream and closes the sidecar.

![Session Log](screenshots/Session%20Log.png)

**Kill** stops the stream and frees its encoder immediately, even if someone is watching. It is the only thing that will: the caps and timers below never close a stream Jellyfin reports as playing.

A session's ffmpeg log goes away with the session. When an encoder fails (produces nothing, stops writing for 15 seconds, or exits with an error), a report is also written to Jellyfin's log folder as `livechannels-failure-<time>-<item>.log`, holding the exact ffmpeg command, what happened, and ffmpeg's error. The newest 25 are kept.

---

## Settings

Output and playback options that apply to every channel, including the Popular one.

Saving here does not move any channel's schedule. Changing the **Default language** rebuilds the schedules (it chooses each item's audio track), and the rebuild continues from the program on air, so nothing jumps. Encoding changes (resolution, codecs, bitrate) apply to streams started after the save: a stream already playing keeps the format its viewers' players set up for.

The Settings tool with every section collapsed. **Save** sits under the five sections and ends the tool.

![Settings](screenshots/Settings.png)

### Encoding

The Encoding section.

![Encoding](screenshots/Encoding.png)

| Setting | What it does | Default |
| --- | --- | --- |
| **Resolution** | Every item is scaled and letterboxed to this one fixed size: **720p**, **1080p**, **1440p**, or **4K**. One constant format is what lets a linear stream play seamlessly across items. | 720p |
| **Video codec** | **H.264** (universal) or **HEVC / H.265** (smaller, less compatible). The concrete encoder follows Jellyfin's hardware acceleration. | H.264 |
| **Audio codec** | **AAC** (universal), **AC3**, or **E-AC3** (Dolby Digital). | AAC |
| **Video bitrate (kbps)** | The target and maximum video bitrate. | 4000 |

### Hardware Acceleration

The **Hardware acceleration** line shows which accelerator channel streams will use, read from Jellyfin's own Playback settings. Encoding follows it for every vendor. Hardware decoding is used with VideoToolbox, QSV, and VA-API (NVENC, AMF, and RKMPP accelerate encoding only). On Linux with Intel hardware the whole pipeline runs on the GPU, including HDR tone mapping and subtitle burn in. RKMPP on Rockchip SoCs (RK3588/3588S) uses Jellyfin's RKMPP configuration.

The **Hardware acceleration** section on a server using Intel QuickSync.

![Hardware Acceleration](screenshots/Hardware%20Acceleration.png)

| Setting | What it does | Default |
| --- | --- | --- |
| **Copy matching video** | Sends an item's video as it is, with no decoding or encoding, when it is already in the **Video codec**, SDR, upright, 4:2:0, and no taller than the **Resolution**. Its audio is still encoded to the **Audio codec**. A copied item keeps its own size, frame rate, and bitrate, so the stream is no longer one fixed format, and a tune-in can open a few seconds early, on the keyframe before the scheduled point. An item with a burned-in subtitle is always encoded. | off |
| **Disable hardware acceleration** | Forces software encoding and decoding, the one path guaranteed to work on any system, codec, and media type. Turn it on if channels fail to play with hardware acceleration. | off |

### Playback

The Playback section.

![Playback](screenshots/Playback.png)

| Setting | What it does | Default |
| --- | --- | --- |
| **Default language** | Pick one from **Search languages**. Your native language. Each item plays its audio in it when it has it (the default track in that language, else the first one, else the item's own default track); a channel's **Audio language** overrides it. A channel set to **Forced only** burns full subtitles when content's audio is in another language, so foreign content stays followable. | English |

### Subtitle Appearance

How burned-in subtitles look, wherever a channel burns them. Leave everything untouched to render each subtitle exactly as it was authored, including its own bold, italic, and color tags.

The **Subtitle appearance** section with a **Custom** text color and the outline left **As authored**.

![Subtitle Appearance](screenshots/Subtitle%20Appearance.png)

| Setting | What it does | Default |
| --- | --- | --- |
| **Font** | A font family installed on the server, such as Arial. Blank uses the subtitle's own font. | blank |
| **Size** | A slider in percent of normal, 50 to 300 in steps of 5. 100 keeps the authored size. | 100 |
| **Text color** | A color field with **As authored** and **Custom** beside it. **As authored** keeps each subtitle's own color and dims the field. **Custom** uses the color picked in the field, saved as `#RRGGBB`. | As authored |
| **Outline color** | The outline color, or the box color with a solid box, with **As authored** and **Custom** like the text color. | As authored |
| **Background** | **As authored**, **Outline**, or **Solid box**. A solid box is the most readable over bright scenes. | As authored |
| **Bold** | Draws the text bold. | off |

### Sessions { #session-limits }

The Sessions section caps how many streams encode and where their files go.

![Session Limits](screenshots/Session%20Limits.png)

| Setting | What it does | Default |
| --- | --- | --- |
| **Maximum concurrent streams** | The most channels that may encode at once. Over the cap, the oldest stream nobody is watching is closed to make room. Streams being watched are never closed for it, so the count can run over while everything is in use. 0 means no limit. The [stress test](#troubleshooting) measures the right value for your server. | 3 |
| **Stream time limit (minutes)** | Closes any stream open longer than this once nobody is watching it, a backstop for clients that never send a stop. 0 turns it off. | 0 |
| **Stream file location** | Where each channel's playlist and rolling stream segments are written while playing, along with everything else the plugin can rebuild (warm up cards, Next up cards, generated logos and fonts), taking effect on restart. Blank uses Jellyfin's cache. Schedules and learned item lengths live in Jellyfin's data folder instead, so clearing the cache never moves what is on air. Pick a new or empty folder: the plugin cleans up old stream files inside its folder automatically, so it refuses a directory that already contains other content. Only a short rolling window of segments is kept per channel, so disk use stays small regardless of watch time. | blank |

---

## Troubleshooting

Measures how many streams the server can encode at once, and rebuilds the channel schedules.

The Troubleshooting tool with the **Stress test** and **Reset** sections.

![Troubleshooting](screenshots/Troubleshooting.png)

### Stress Test

Measures how many concurrent streams the server can sustain, using the real channel pipeline.

The **Stress test** section after a finished run, with a test item picked, each round's result, and the recommendation.

![Stress Test](screenshots/Stress%20Test.png)

Search for one demanding movie or episode in **Test item** (4K or HDR gives the most honest number) and select **Run stress test**. Each round encodes a minute of it with one more simultaneous stream than the last, until a stream drops below 30 fps, the channel's realtime rate. **Cancel test** stops a run. Each round shows a **Passed** or **Failed** badge with its slowest frame rate, and the round in progress a **Running** badge.

The last fully passing round is the recommendation, shown in a green banner, **Recommended maximum concurrent streams**. Its **Apply** button saves that number as [Maximum concurrent streams](#session-limits) right away, and the status line reads "Maximum concurrent streams set to *number*." When even one stream cannot keep up, a warning banner says so and suggests a lower resolution or bitrate.

The test refuses to start while channel streams are active, and a viewer tuning in cancels it, since a real viewer always wins the encoder. The test item and the results are not saved.

### Reset

**Reset schedule.** A row led by a red icon tile, with a **Reset** button. Rebuilds everything from the current settings: it clears the cached schedules and buffer cards, then runs Jellyfin's Refresh Guide task (which rebuilds every schedule and the guide) and the **Generate Buffer Cards** task. The program on air keeps its slot. Use it to clear a stale schedule, like after changing a channel's filters.

**Generate Buffer Cards.** A scheduled task in the Live TV section of **Dashboard > Scheduled Tasks**. For every enabled channel that does not have current ones, it renders the 10 second warm up card (the channel's logo, a "Starting in" countdown and a progress bar over its style, shown while a channel starts) and, on channels with Next up cards, everything those cards share: the animated backdrop, the "Up Next" header, the logo and the tone. The card before each item then only adds the item's text, artwork and ratings. It also deletes old Next up cards and backdrops, keeping each channel's newest three cards and two backdrops. It works from your channel settings rather than the guide. It runs at start-up and after **Reset schedule**, and you can run it by hand after changing a logo or the output settings. A tune-in never waits for a card. A channel without one opens straight on its content, and a missing warm up card renders in the background for the next tune-in.

**Missing media files.** The guide still lists an item whose file was deleted or sits on storage that is offline. When a channel is tuned (or its encoder restarts), it starts on the program the guide shows, steps past a missing item to the next one, and leaves missing files out of the next 24 hours of its playlist. Skipping an item starts the next one early, so the picture can run ahead of the guide by up to the skipped item's length. A file that goes missing more than 24 hours ahead of a viewer who keeps watching can also put the stream out of step until the encoder restarts. A **Reset schedule** after removing or restoring media puts everything back in line.

---

## Recording (DVR)

There are no plugin settings for recording. Timers and series recordings created from the guide work like the built-in DVR: when a program's air window ends, its library file is materialized (hardlinked on the same volume, copied otherwise) into Jellyfin's Live TV recording folders, honoring the recording paths configured at **Dashboard > Live TV > DVR**.

A series recording keeps the show it was created for, even after the channel's schedule changes. Its options follow the built-in DVR: **Record new episodes only** takes only items added to the library in the last 14 days (the ones the guide marks new), and **Keep up to** deletes that series recording's own oldest recordings beyond the limit (only files it produced; the library items themselves are never touched). **Keep until** and **Skip episodes in library** do not apply: every program is already a library item, and recordings stay until deleted or pruned by Keep up to.
