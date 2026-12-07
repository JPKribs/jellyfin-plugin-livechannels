# How It Works

You define **channels** in the plugin configuration. Each channel resolves to an ordered list of items that loops forever on a fixed schedule. The plugin registers directly with Jellyfin's **Live TV**, so the channels, their guide, and their streams are all served by Jellyfin itself. Saving a channel refreshes the guide, so edits show up right away.

The plugin is one page with a sidebar of six tools, **Dashboard**, **Channels**, **Popular**, **Sessions**, **Settings**, and **Troubleshooting**. The Dashboard sums up the channels, the sessions, and the encoding, and each card opens its tool.

![Dashboard](screenshots/Dashboard.png)

The Channels tool picks a channel to edit and groups its options into collapsible sections.

![Channels](screenshots/Channels.png)

* **Content from your library.** A channel pulls from libraries, collections, genres, or hand-picked items, then narrows by ratings, years, studios, people, audio language, and content type. Time of day rating blocks change what may air by the clock, so daytime stays family friendly on its own.
* **A built-in Popular Channel.** Channel 0 programs itself from the server's recently played, recently added, and highest rated movies and shows, measured across every user, and stays fresh with rotating picks. Its guide is shared by every user, so it only airs titles every Live TV user may see. See [Popular](Settings.md#popular).
* **A full guide.** Every program carries its description, genres, ratings, air dates, and episode numbers, plus every artwork shape the content has, with recently added items flagged as new.
* **Native streaming.** Channels are encoded on demand with Jellyfin's own hardware acceleration (fully GPU-resident on Intel), HDR is tone-mapped to SDR with Jellyfin's own tone-mapping settings, pacing is automatic, and an encoder that dies or stalls mid-watch is replaced in place. Every item leaves in one picture format (standard HD color, limited range, correct shape and orientation), whatever its source, so colors stay true from a DVD to a phone recording held upright. Optional subtitle burn-in bakes a track into the picture, styled once for every channel.
* **Warm up card.** While a stream starts, a 10 second card shows the channel's logo, a countdown and a progress bar along the bottom, over the card's own flowing lines, any placeholder style, or a custom image, GIF or video. Each channel plays it when the channel starts, for everyone who tunes in, or never.
* **Next up cards.** A 10 second card naming the next scheduled item, with its artwork, title, episode, details and review score, its parental rating in the corner, a countdown to the start with a progress bar along the bottom, and what airs after it, over a soft chord. A channel shows it once between every two items, before or after a bumper that comes between them, or never. The card is part of the following item's slot in the guide (a one hour movie airs in a slot of one hour and ten seconds), so it never pushes the item later: tune in partway through a card and the screen stays black until the item starts on time. The animated backdrop each channel's cards share is rendered ahead of time by the Generate Buffer Cards task; the item's text, artwork and ratings are added in the background while the previous item plays, only on channels someone is watching. A card can be drawn over any placeholder style or a custom image, GIF or video, and the channel editor shows a still of it.
* **Bumpers.** A channel can air videos of its own between scheduled items: between blocks of content and where its time windows change, after every item, or after about one item in three. A bumper is a video or one picked from a folder, plays in full at its real length, and is its own entry in the guide under a name the channel sets.
* **Standby that recovers.** A channel that cannot play (its storage is unreachable, or its items keep failing) shows a standby card saying why, then tries its schedule again after a minute, backing off to five minutes while the problem lasts, so it comes back on its own when the problem clears. A network share that stops answering reaches standby within seconds instead of freezing the picture, and an item whose encoder fails partway resumes where it stopped, in software.
* **Recording.** A program or a whole series can be recorded from the guide. Recordings are materialized from the library files into Jellyfin's Live TV recording folders, just like the built-in DVR.
* **Sessions.** Every active encoder is listed with its live speed and full ffmpeg log, and caps, time limits, and idle cleanup keep CPU and disk bounded on their own.
* **Stress test.** The Troubleshooting tool measures how many streams the server can encode at once and **Apply** saves the result as **Maximum concurrent streams**.
* **Import and export.** Every channel (filters, appearance, loop behavior, and logos) moves between servers as one JSON file.

Every tool is covered in [Settings](Settings.md), with defaults and valid ranges.
