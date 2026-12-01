# Style

How every page, dialog, sidecar, label, and message in this plugin looks and reads. It is drawn from Stolon and from all the JPKribs plugins, so the same rules carry to each of them.

Stolon is [Siphonophore.Stolon](https://github.com/siphonophore-org/stolon). Its README documents each component's options. This guide says which component to use, when, and what to write in it.

## Principles

1. **One component per concept.** When Stolon has it, use it. Look before you build, per [Find the Component](#find-the-component). When Stolon lacks it and a second plugin needs it, add it to Stolon. Never build a second version.
2. **Short beats complete.** A label is a few words. A description is one sentence. A message is one sentence.
3. **The page explains itself.** A reader understands a setting from its label and its one line description, without the docs.
4. **The same thing has the same name everywhere.** The label, the docs, the message, and the activity log use one word for one concept.
5. **Follow Jellyfin.** Use Jellyfin's own markup and theme, so the plugin looks like part of the dashboard.

## Writing

### The Rules

These rules apply to every string a user can see. That includes HTML, JS, C# messages the API returns, and activity log entries.

* **No em dashes or en dashes as punctuation.** Split the sentence, or join it with a comma and "and". An en dash in a numeric range, such as `22–6`, is fine.
* **No semicolons.** Split the sentence.
* **Avoid colons.** Never end a label with one. In a sentence, rewrite it. "How fast files move: downloads and uploads." becomes "Sets how fast files move in each direction."
* **One sentence.** Two only when the second gives the fix or the consequence.
* **End every sentence with a period.** Labels, buttons, titles, tool names, and table cells are not sentences and take no period.
* **No "please", "successfully", "simply", or "just".**
* **No exclamation marks.**
* **No ALL CAPS for emphasis.** Say why it matters instead.
* **No "(s)".** Write the right plural for the count.
* **No contractions.** Write "cannot", not "can't".
* **No "e.g." or "i.e.".** Write "such as".
* **American spelling.** Color, behavior, favorite, center.
* **Use the reader's words.** "Encoder" and "loop", not "producer" and "program loop builder", unless the text is for developers.

### Casing

Every string is in sentence case, mirroring Jellyfin, such as "Allow media playback". Only the first word and proper nouns take a capital.

| Text | Example |
| :--- | :--- |
| Tool name | Channels |
| Section and collapsible title | Channel settings |
| Field label | Episodes per block |
| Checkbox label | Show Up Next cards |
| Button, verb first | Add source |
| Dialog title | Delete channel |
| Badge and status chip | Keeping up |
| Column header | Started |
| Activity log name | Channel stopped |
| Description, message, placeholder sentence | Plays a 10 second card before each item. |

* Write product names, features with a proper name, formats, and acronyms as they are written, such as "Live TV", "Popular Channel", "Up Next", "ffmpeg", "GIF", and "kbps". Each one is in `Localization/casing.json`. See [translations.md](translations.md#casing).
* A Jellyfin string keeps Jellyfin's casing. Add `Case="sentence"` only when it reads wrong beside its neighbors.
* Scheduled task names follow Jellyfin's own tasks, which are in title case, such as **Generate Buffer Cards**.

### Words to Use

Pick the word on the left every time.

| Use | Not | When |
| :--- | :--- | :--- |
| Remove | Delete | Takes an entry out of a list or the config, and nothing on disk is lost |
| Delete | Remove | Destroys data, files, or history that cannot come back |
| Clear | Empty, Reset | Removes every entry in a list or log |
| Reset | Restore | Puts settings back to their defaults |
| Save | Apply, Update | Writes changes to the config |
| Done | OK, Close | Closes an editor and keeps its changes |
| Cancel | Close, No | Closes without keeping changes |
| Add | New, Create | Puts a new entry into a list on the page |
| New | Add, Create | Starts a new record in a record picker |
| Run now | Start, Trigger | Starts a scheduled task right away |
| Kill | Stop, End | Stops a session at once, even with viewers |
| Select | Pick, Choose, Tick, Click | Any instruction to make a choice |
| Turn on, Turn off | Enable, Disable, Tick, Untick | An instruction about a checkbox or toggle |
| Leave blank | Leave empty | An empty field means the default |
| Could not | Failed to, Unable to | An error message |

The control names its own result. **Remove** on a source takes it out of the channel and leaves the library alone, so it is Remove. **Delete** on a channel destroys its settings, so it is Delete.

### Labels

* Two to four words. Name the thing the field holds, not the action.
* Put a unit at the end in lowercase parentheses, such as **Transition window (minutes)** or **Video bitrate (kbps)**. Use symbols for standard units, such as `MB` and `kbps`.
* No colons, periods, or question marks.
* A checkbox label names the feature it turns on, never "Enable X". Write **Show Up Next cards**, not **Enable Up Next cards**. The one exception is the master switch at the top of a page, which reads **Enable** followed by its name, such as **Enable the Popular Channel**.

### Descriptions

A `fieldDescription` sits under every field that is not obvious from its label.

* One sentence that says what the setting does, starting with a verb. "Keeps two part episodes together across a block boundary."
* Add a second sentence only for the default or a consequence. "0 turns it off."
* Describe the current behavior only. Never "now" or "no longer".
* Never repeat the label.
* Put units, ranges, and what blank means here, never in the label or the placeholder.

| Bad | Good |
| :--- | :--- |
| Bakes subtitles in; Forced only burns the forced track. | Bakes subtitles into the picture for everyone. |
| Even one stream could not hold realtime; consider lowering resolution. | Even one stream could not hold realtime. Lower the resolution or bitrate. |
| Set to 3 — remember to Save. | Set to 3. Select Save to keep it. |
| This setting enables the generation of Up Next cards. | Plays a 10 second card before each item. |

A section intro is one `fieldDescription` right under the section title. It says what the section is for in one sentence.

### Placeholders

A placeholder shows an example of a valid value. It is never the only place an instruction lives, since it disappears once the reader types.

* Show a realistic example with no prefix. `diversity_1`, not `e.g. diversity_1`.
* Use `example.com` addresses and generic names only.
* For an override that falls back to a default, show the value it falls back to. When that value is not known, write `Default`.
* For a search box, write "Search" and the noun, with no ellipsis. `Search studios`.
* Never put a sentence in a placeholder. Move it to the description.

### Buttons

* A verb, or a verb and a noun. **Save**, **Add source**, **Run now**.
* Name the object when the page has more than one of that action. **Add rating block** and **Add placeholder block** share the Filters section.
* A Save is always **Save**, with no noun.
* An icon only button carries a `title` of one to three words, such as `Remove`, `Move up`, or `Retry`. Never a sentence.
* A button that runs for a while shows progress in place. See [Progress](#progress).

### Messages

A message reports what happened in one sentence that ends with a period.

| Kind | Pattern | Example |
| :--- | :--- | :--- |
| Saved | `<Thing> saved.` or `Saved.` | Saved. |
| Done | `<Thing> <past verb>.` | Deleted. |
| Copied | `<Thing> copied.` | Copied. |
| Working | `<Verb>ing…` | Stopping… |
| Could not | `Could not <verb> the <thing>.` | Could not save the channel. |
| Could not, with a fix | Add one sentence with the fix | Could not load the channels. Reload the page to try again. |
| Missing input | `Enter <the thing>.` or `Select <the thing>.` | Select a test item. |
| Nothing to do | `No <things> to <verb>.` | No channels to import. |

* Use the ellipsis character `…`, never three dots, and only for work in progress.
* When the server gave a reason, show it. A config save shows the `ConfigurationValidator` sentence the server returns.
* Name the count with a correct plural. "Exported 3 channels." and "Exported 1 channel."
* Never say "error occurred". Say what could not happen.

### Confirm Dialogs

A confirm asks one question and states the consequence.

```js
confirmDialog('Delete channel "News"? This cannot be undone.', {
    title: 'Delete channel',
    confirmText: 'Delete',
    destructive: true
});
```

* The message is a question, then one sentence on the consequence. "Delete 3 items? This cannot be undone."
* The title is the action in sentence case, such as **Delete channel**. Never leave the default **Confirm**.
* The confirm button repeats the action verb, such as **Remove** or **Delete**. Never **OK** or **Yes**.
* Set `destructive: true` for anything that loses data.
* Never "Are you sure you want to". Ask the question directly.
* Never use `window.confirm` or `Dashboard.confirm`.

### Empty States

| Where | Pattern | Example |
| :--- | :--- | :--- |
| Record picker | `No <things> yet. Select New to add one.` | No channels yet. Select New to add one. |
| List in a form | `No <things> yet. Add one below.` | No sources yet. Add one below. |
| Live list | `No <things> right now.` | No channels are streaming right now. |
| Filtered list | `No <things> match.` | No items match. |
| Feature off | `<Feature> is off. Turn it on above to <result>.` | The Popular Channel is off. Turn it on above to serve it. |

Use `shared.emptySection(text)` for a region and `shared.emptySection(text, { inline: true })` for a list.

### Activity Log

Write entries through `LiveChannelsActivity`, which uses `ActivityLogger`, `ActivitySummary`, and `ActivityText` from Stolon.

* Follow [logging.md](logging.md#activity-log) for the name and the overview.
* Use the same verb the UI uses for the action.

### Messages From C#

The API returns text that the page shows as is, so it follows the same rules.

* A full sentence that starts with a capital and ends with a period, as `ConfigurationValidator` writes them.
* Say what is wrong and, when it helps, what to do.
* Never return an exception message, a stack trace, or a type name.

## Color

### Tokens

Use Stolon tokens. They follow the dashboard's theme, light themes included. Never write a hex value for something these cover.

| Token | Use |
| :--- | :--- |
| `--stolon-accent` | Links, focus rings, primary buttons, progress |
| `--stolon-accent-hover` | Hover on accent elements |
| `--stolon-fg` | Washes on elements that fade their own text |
| `--stolon-surface` | Panel and dialog backgrounds |
| `--stolon-border` | Every border and divider |
| `--stolon-gap-wide` | Space between components, such as one field row and the next |
| `--stolon-gap-narrow` | Space inside a component, such as between a label and its field |
| `--stolon-mono` | Code, ids, paths, and raw errors |
| `--stolon-success`, `--stolon-warning`, `--stolon-error` | Solid status colors |
| `--stolon-<color>-bg`, `--stolon-<color>-fg` | Tinted badge and card backgrounds and text, for green, red, orange, purple, blue, and gray |

### Meaning

A color means the same thing on every page and in every plugin.

| Color | Means | States |
| :--- | :--- | :--- |
| Green | Done and healthy | Enabled, Keeping up |
| Red | Failed, or about to lose data | Falling behind, Failed |
| Orange | Waiting, or needs attention soon | Slightly behind, Stopping |
| Purple | Working right now | Running |
| Blue | Informational | Info |
| Gray | Off or not applicable | Disabled, Waiting for a reading |

* Map a status to a color through `BADGE_STATES`. Never keep a second map in the plugin.
* Disabled is gray when it means off. Red is only for failure.
* Use "orange" for the warning color in class names, never "amber", "yellow", or "warning".
* Never use color alone. A badge always has a word, and a dot always has a `title`.

## Page Structure

### Shell

Every tool's page uses Jellyfin's page shell. The tool app takes the page's view out of its markup and shows it beside the sidebar, and draws the heading that names it.

```html
<div data-role="page" class="page type-interior pluginConfigurationPage"
     data-require="emby-input,emby-button,emby-select,emby-checkbox"
     data-controller="__plugin/livechannels_sessions.js">
    <div data-role="content">
        <div class="content-primary">
            <div class="verticalSection">
                <div class="fieldDescription">Every channel encoding on the server.</div>
            </div>
        </div>
    </div>
    <link rel="stylesheet" href="configurationpage?name=livechannels_stolon.css">
</div>
```

* A tool opens with one intro line, a `fieldDescription` of one or two sentences. It has no `h1` and no title of its own, since the tool app draws the heading.
* List `data-require` in the order `emby-input,emby-button,emby-select,emby-checkbox`, dropping any the page does not use.
* Use no inline `style` attributes. Add a class to the plugin CSS, or to Stolon when it is reusable.

### Sidebar

* Live Channels is one menu page, `livechannels`, built by `createLiveChannelsApp` with Stolon's tool app, `createToolApp`. Each sidebar entry is a tool, with its own registered page and script, wired with `createConfigPage`, and swapped in place. A tool sets no Jellyfin tabs.
* The Dashboard is the first entry. Its cards sum up the channels, the Popular Channel, the sessions, and the encoding. A card opens the tool behind it with `openTool`.
* Entry names are one word, each with a Material icon. No two entries share an icon.
* Keep the list in one place, `toolList` in `livechannels_placeholder.js`, never copied into each page.
* Order entries from what is used most to what is set once. Live Channels is **Dashboard**, **Channels**, **Popular**, **Sessions**, **Settings**, **Troubleshooting**.
* **Settings** holds what a Save Bar saves and ends with it. **Troubleshooting** holds what acts at once, the **Stress test** and the **Reset** rows.
* Say "tool" for a sidebar entry, never "tab".

### Dashboard

* The cards come from `createStatusCardGrid`, one card for each thing the Dashboard sums up.
* Every card has a pill and a chart, never an icon and a number alone. The pill is `status` with `statusColor`, and the chart is `segments` for a bar or `dots` for states.
* The pill's color follows [Meaning](#meaning).
* A card's `detail` is one line, such as the names of the channels it counts.
* A card whose read failed says so on that card, and the other cards still draw.
* The Dashboard only reads. It reads again every 10 seconds through the page's poller.

### Sections

| Need | Component |
| :--- | :--- |
| A page with several independent groups of settings | `stolon-collapsible-section`, one per group |
| A group that is always open | `stolon-collapsible-section fixed`, whose header is a `div` with no icon, so it matches the collapsible sections around it |
| A heading inside a section | `stolon-subsection-title` |
| An ordered setup | `stolon-collapsible-section numbered`, which Stolon numbers in order |
| Settings that only matter when a checkbox is on | `stolon-indent` under the checkbox, shown with `shared.bindReveal` |

* A collapsible header is a `button.stolon-collapsible-header` holding `stolon-collapsible-title` and `stolon-collapsible-icon`. Stolon replaces the icon with `expand_more`.
* Start collapsibles closed, except the first one on a page someone opens to act on.
* Give every top level group on one page the same header. A chart or a summary takes the `fixed` section, never a bare `stolon-subsection-title`.
* Hide a whole section while its feature is off or it has nothing to show. Never show an empty section.
* Put anything that depends on a picker under that picker, and redraw it when the pick changes.

### Saving

Every save looks the same.

* Every save is Stolon's `createSaveBar` with `fill: true`, and its button reads **Save**.
* One Save Bar per thing that saves. A page with one save has one bar at the bottom of what it saves, and a section that saves on its own has one bar at the bottom of its content.
* The Save Bar is the last element of what it saves. Nothing sits beside it or below it in that section.
* Other actions that belong with the save, such as Reset to defaults, Clear, Test, Run now, or Refresh, go in one `stolon-button-row` directly above the Save Bar. A select that belongs with them stays a normal select in that row. Stolon spaces that row. Its buttons have no margin of their own, so their edges line up with the Save Bar's, the row sits one `--stolon-gap-narrow` above the Save Bar, and its buttons use the same font weight as Save. A plugin adds no margin, gap, or weight of its own. The Save Bar's element goes directly after the row, never inside a wrapper, since Stolon spaces them as siblings.
* The Save Bar shows the outcome. Never add a status span or a hand placed Save button beside it, and never position a Save Bar with plugin CSS.
* No divider line sits above a Save Bar.
* Wire `setDirty` from the page's change tracking, and have `onSave` return the save promise. The channel editor tracks changes with `createChangeTracker` and asks before discarding edits.
* An editor sidecar closes with **Save** in `openEditorSidecar`.
* Read the config fresh before a save, change only what the page owns, and save it, so another tool's settings survive. The Channels page also refuses a save when the stored channels changed since it loaded.

## Components

Every component below is in Stolon. Use it as Stolon ships it. When it does not fit, change Stolon.

### Find the Component

Before writing markup for a list, a row editor, a chart, or a picker, look for it in Stolon.

```bash
grep -o "export function create[A-Za-z]*" ~/.nuget/packages/siphonophore.stolon/<version>/assets/stolon.d.ts
```

* The typings in that file document every option of every component. Read the component's block before using it.
* Rows of fields with Add and Remove are a `createRepeater`. A list of checkboxes is a `createCheckboxList`. Values picked from a long list are a `createChipSelect`. Library items are a `createMediaPicker`. A log is a `createLogViewer`.
* A hand built version of any of these is a defect, even when it looks the same.
* A Stolon component used wrong is worse than none. Read its typings, use it the way they describe, and look at the result on a real server, not only in the code.
* When a Stolon component lacks one thing the page needs, use the component and report the gap to Stolon. Never fall back to building it by hand.
* Moving UI onto a Stolon component is UI work. Only stored data, routes, authentication, and secret handling are [stop and ask](../starthere.md#stop-and-ask) items, wherever the UI sits.

### Fields

| Need | Use |
| :--- | :--- |
| Text, number, or URL | `inputContainer` with `<label for>`, `<input is="emby-input">`, and a `fieldDescription` |
| Choice from a short list | `selectContainer` with `label.selectLabel` and `<select is="emby-select">` |
| On or off | `checkboxContainer checkboxContainer-withDescription` with `emby-checkbox` and `fieldDescription checkboxFieldDescription` |
| A mode that needs a sentence per option | `createChoiceGroup` with `stolon-choice` cards |
| Several on or off options in a row | `stolon-toggle-group` with `stolon-toggle` pills |
| Many checkboxes | `stolon-check-grid` |
| Many items from a long or searchable list | `createCheckboxList`, with `renderRow` giving each row a `label`, a `sublabel`, and an `image` loader |
| Rows of several fields that are added and removed | `createRepeater` |
| Pairs of a name and a value | `createKeyValueEditor` |
| A list of plain text values | `createStringList` or `createTagInput` |
| Typeahead with removable chips | `createChipSelect`, with `single: true` for one choice |
| One user | `createUserSelector` |
| Several users | `createUserMultiSelector` |
| Several fields side by side | `stolon-field-row` with `stolon-field` |
| A secret | `bindSecretField`, `readSecretField`, and `clearSecretField` |
| A template with `{name}` tokens | `placeholderHint` and `bindPlaceholders` |
| One number on a range, such as a score or a size in percent | `createSliderField` |
| A color | `createColorPicker`, inside `createInheritField` when it can also follow the authored value, such as **As authored** and **Custom** |
| A code, path, or link to copy | `createCopyField` |
| An image upload, such as a logo | `createImagePicker` |
| Code or JSON, read only | `stolon-code-block` |

* Use `emby-select`, never `stolon-selector-dropdown`, for a field. `stolon-selector-dropdown` is only for the record picker.
* Every input has a `<label for>`.
* Never hand roll a slider, a color field, or a copy field. Each has a Stolon component.
* Mount a Stolon component that holds inputs, such as a Chip Select or a Slider, in a host inside a `selectContainer`, never inside an `inputContainer`. Jellyfin's dashboard widens every input inside an `inputContainer`, so only a component whose typings say so goes there.
* A lookup field must look up. Type part of a real name and check that the list opens under the field with matches.

### Buttons

| Need | Class |
| :--- | :--- |
| Primary action | `raised stolon-button stolon-primary` |
| Destructive action | `raised stolon-button stolon-destructive` |
| Secondary action | `raised stolon-button stolon-secondary` |
| Save | `createSaveBar` with `fill: true`. See [Saving](#saving) |
| Action in the row above a Save Bar | `raised stolon-button stolon-secondary stolon-fill`, or `raised stolon-button stolon-destructive stolon-fill` for one that deletes or resets data, in one `stolon-button-row` |
| Compact action in a section | add `stolon-small`, never in the row above a Save Bar |
| Icon and label in a toolbar | `raised stolon-button` holding a `material-icons` span and a label |
| Icon only in a row | `stolon-row-btn`, with `.stolon-dirty` for unsaved and `.stolon-success` after saving |

* Every button is `<button is="emby-button" type="button">`.
* Never build a Save button by hand.
* Icons are `<span class="material-icons" aria-hidden="true">name</span>`.
* A sidecar's close button is a `stolon-row-btn stolon-dialog-close` holding the `close` icon, at the end of its header. Never "✕", `&times;`, or another glyph. A confirmation dialog has no close button.
* Every collapsible section header leads with an icon tile, `<span class="stolon-collapsible-tile" aria-hidden="true"><span class="material-icons">icon</span></span>` before the title. No two sections on a tool share an icon. A reset row holds the same tile before its `stolon-reset-info`, and the tile takes `stolon-red`.

| Action | Icon |
| :--- | :--- |
| Add | `add` |
| Edit | `edit` |
| Remove or delete | `delete` |
| Copy | `content_copy` |
| Move up and down | `keyboard_arrow_up`, `keyboard_arrow_down` |
| Drag | `drag_indicator` |
| Expand | `expand_more` |
| Retry | `refresh` |
| Open | `chevron_right` |
| Import and export | `upload`, `download` |
| Show | `visibility` |

### Records

| Need | Use |
| :--- | :--- |
| One record at a time from a list | `stolon-selector` with New, Rename, and Remove |
| Records in priority order | `createSortableCardList` |
| A plain list of records | `stolon-card-list` with `stolon-card-item-*` |
| Edit one record in a sidecar | `openEditorSidecar` |
| A large searchable list | `createPaginatedTable` |
| Edit table rows in place | `stolon-bulk-edit-bar` and `stolon-edit-row` |
| Uploaded files | `stolon-asset-list` |
| Records of grouped fields, such as sources or rating blocks | `createRepeater` with `layout: 'card'`, and `custom` fields for any other Stolon control |
| A thumbnail in a table row | A column `image(item)` loader with `imageShape`, one shape for each column |
| A mark on a table row, such as picked | The table's `rowClass(item, index)` |

* A record picker's actions read **New**, **Rename**, **Remove**, then **Import** and **Export**, in that order.
* Use `createPaginatedTable` for any list that can grow past one screen. Rows open with `actions.onRowClick`. Give a list that can grow past one screen `height: 'fill'`, so it ends at the window bottom and scrolls inside.
* A source card's genre fields and item field cover every kind of item a channel plays: movies, shows, episodes, music videos, and home videos (`Movie,Series,Episode,MusicVideo,Video`). A genre lookup that leaves out a kind offers nothing for a library of that kind.
* An empty genre list means the library has no genres. The field then says no genres in the library match, and nothing else is wrong.

### Status

| Need | Use |
| :--- | :--- |
| The state of one item | `shared.statusBadge(text, state)` |
| A label on an item | `shared.badge(color, label)` |
| Counts at the top of a page | `shared.renderCards` with `stolon-cards`, and `stolon-compact` for many counts on a phone |
| Label and value pairs | `createDefinitionList` |
| A notice in the page | `stolon-info`, `stolon-success`, `stolon-warn`, `stolon-error`, `stolon-neutral` |
| Raw failure text | `stolon-error-message` |
| The result of an action | `shared.setStatus` |
| A row of reset actions | `stolon-reset-group` with `stolon-reset-row`, led by a red icon tile |
| What a tool holds, on the Dashboard | `createStatusCardGrid`, one card per subject, with `onClick` opening its tool through `openTool` |

* Count cards in one row each take their own color, and no two neighbours match.
* Never use `Dashboard.alert` for a result. It blocks the page. Use `setStatus`.
* A notice holds one sentence. Use a callout for something the reader must know before acting, not for a result.

### Charts

| Need | Use |
| :--- | :--- |
| Parts of a whole | `createPieChart`, with `donut` and the total in `centerText` |
| How much of a limit is used | `createUsageMeter`, with `bytes: true` for sizes |
| Values compared across names | `createBarChart` |
| A value over time | `createLineChart` or `createSparkline` |
| One number with a label | `createStatCard` |

* Pick the chart by the question it answers. A single used of total bar is a Usage Meter, never a Bar Chart.
* Name each slice with a glossary term in sentence case.
* Take colors from Stolon's series colors. Set a color only when it carries a [meaning](#meaning).
* Give every chart a `label`, and an `emptyText` sentence for when it has nothing to draw.
* Scope a chart to what the page shows. A chart beside the channel picker counts that channel only.

### Progress

* A task started from a button shows progress in that button with `shared.pollTaskProgress`.
* Progress inside a row uses `stolon-progress` and `stolon-progress-bar`.
* Never block the page with `Dashboard.showLoadingMsg`.

### Dialogs and Sidecars

A dialog is for a confirmation. It has no close button. Everything else, inputs, an editor, and the details of a selected item, is a sidecar that slides in from the trailing edge.

| Need | Use |
| :--- | :--- |
| A yes or no question | `confirmDialog` |
| A few values | `promptSidecar` |
| A record editor | `openEditorSidecar` |
| Inputs or the details of a row, such as the ffmpeg log | `openSidecar`, with `size: 'large'` for a wide one |
| A sidecar already in the page markup | `bindSidecar` |

* Build sidecars in JS with `promptSidecar` and `openSidecar`. Use `bindSidecar` only when the markup is large and static.
* A dialog or sidecar title is in sentence case and names what it does.
* Buttons read, from left to right, the destructive action, then **Cancel**, then the primary action.

## Layout

* Use Stolon's breakpoints, 768 px for tablet and 600 px for phone. Dialogs and sidecars size themselves.
* Test every page at 375 px wide. Nothing scrolls sideways except a table.
* Look at every changed page on a test server before calling it done. Reload the page after installing a build, since the dashboard caches scripts.
* Spacing comes from `--stolon-gap-wide` and `--stolon-gap-narrow`. Never add margins between fields.
* Never set a width in pixels on a field. Let it fill its container.
* Rows are visibly separate, and every control says what it does next to it. A lone toggle word at the far edge of a row, such as "Override", is a defect.

## Accessibility

* Every input has a label, and every icon only button has a `title` and an `aria-label`.
* Every icon span has `aria-hidden="true"`.
* Rows that open on click also open with Enter and Space. Stolon's table and card list do this already.
* Never rely on color alone.

## CSS in This Plugin

* Plugin classes use the `lc-` prefix in kebab case. `stolon-` is reserved for Stolon.
* Plugin CSS lives in a `<style>` block at the end of each page's HTML, with the three line comment from [code.md](code.md#css) above each component.
* Keep plugin CSS for layout that only this plugin has. A component another plugin could use goes to Stolon.
* Never override a `stolon-` class. Change Stolon instead.
* When Stolon has a defect that breaks a page, report it and add one marked stopgap rule under a comment that names the defect. Delete the rule in the commit that moves to the Stolon version with the fix.
* Watch for class collisions with Jellyfin's own CSS. A bare class a component carries, such as `card`, picks up Jellyfin's rules for it.
* A Stolon component that draws fixed popups, such as a Chip Select or a Media Picker, must not sit inside an element with `contain`, `transform`, or `filter`. Each one moves the popup off screen.
* Size a column in `rem` or `fr`. An `em` width changes with the font size of each row, so a smaller heading row falls out of line with its columns.
* Never define a color token. Use Stolon's.

## Hand Built Pieces

Every control on the pages is a Stolon component, with nothing built around one. Never put a stand-in where a Stolon option exists. When a page needs something Stolon lacks, name the missing option here, report it to the Stolon owner, and wait for it. Never keep a Stolon gap silently, and never step around a component in the plugin.

* A card field that shows only for some values uses the Repeater field's `visible(item)`, and a label that follows the card uses `labelFor(item)`.
* A new card's starting values come from the Repeater's `newItem()`.
* The generated logo is the Image Picker's `fallback`, swapped with `setFallback`.
* A save rejects with an Error, and the Save Bar shows its message.
* A button that belongs to a Banner is one of its `actions`.
* A Status Card that opens a tool is a button, whose title and detail grow as wide as their text. The Dashboard's page holds both to the card's width, so a long line ends in an ellipsis. Stolon lacks this on the card itself.

## Checklist

Run every new or changed string through this list.

* [ ] No em dashes, en dashes as punctuation, or semicolons.
* [ ] No colon at the end of a label, and none in a sentence unless it introduces a list.
* [ ] One sentence, or two when the second is the fix or the consequence.
* [ ] Sentences end with a period. Labels, buttons, and titles do not.
* [ ] Sentence case for every string, with the words in `casing.json` kept as written.
* [ ] No "please", "successfully", exclamation marks, ALL CAPS, "(s)", or contractions.
* [ ] The word matches [Words to Use](#words-to-use).
* [ ] Stolon's typings were searched before any markup was built by hand.
* [ ] The component comes from Stolon, unchanged.
* [ ] Colors come from Stolon tokens and mean what [Meaning](#meaning) says.
* [ ] The docs use the same label.
