// livechannels_placeholder.js
// The tool list and the tool app, the rating and placeholder block editors that the Channels and Popular tools share,
// the card helpers the Channels tool uses for its sources, and the translated text every page gives Stolon's components.

import { VALIDATION_MESSAGES, bindValidation, createFolderPicker, createPreviewFrame, createRepeater, createToolApp, loadTranslations } from './configurationpage?name=livechannels_stolon.js';

// The address each page loads its strings from, for loadTranslations.
export var TRANSLATIONS_URL = 'livechannels/Translations';

// The placeholder card styles, each with the key of its name.
var PLACEHOLDER_STYLES = [
    { value: 'Default', key: 'Default' },
    { value: 'Static', key: 'OptionStyleStatic' },
    { value: 'Error', key: 'HeaderError' },
    { value: 'Ocean', key: 'OptionStyleOcean' },
    { value: 'NightSky', key: 'OptionStyleNightSky' },
    { value: 'LavaLamp', key: 'OptionStyleLavaLamp' },
    { value: 'Rain', key: 'OptionStyleRain' },
    { value: 'Embers', key: 'OptionStyleEmbers' },
    { value: 'Aurora', key: 'OptionStyleAurora' },
    { value: 'Custom', key: 'Custom' }
];

export var DEFAULT_NAME = '-';
var MAX_TEXT = 200;

// PLUGIN_ID
// The plugin's id, which names its configuration.
export var PLUGIN_ID = 'ac6940fb-aac6-4de8-b622-55a662e23658';

// toolList
// Lists the plugin's tools in the order the sidebar shows them, the dashboard first.
//
// Inputs
// t [object]: The translations handle, or nothing before the strings have loaded.
//
// Output
// [object[]]: Each tool's key, name, icon, and the registered page it shows.
export function toolList(t) {
    function name(key, english) { return t ? t.tr(key, english) : english; }
    return [
        { key: 'dashboard', name: name('TabDashboard', 'Dashboard'), icon: 'dashboard', page: 'livechannels_dashboard' },
        { key: 'channels', name: name('Channels', 'Channels'), icon: 'live_tv', page: 'livechannels_channels' },
        { key: 'popular', name: name('TabPopular', 'Popular'), icon: 'trending_up', page: 'livechannels_popular' },
        { key: 'sessions', name: name('HeaderSessions', 'Sessions'), icon: 'groups', page: 'livechannels_sessions' },
        { key: 'settings', name: name('Settings', 'Settings'), icon: 'settings', page: 'livechannels_settings' },
        { key: 'troubleshooting', name: name('HeaderTroubleshooting', 'Troubleshooting'), icon: 'bug_report', page: 'livechannels_troubleshooting' }
    ];
}

// createLiveChannelsApp
// Builds the Live Channels page: Stolon's tool app with every tool, which swaps each tool in place. The app is built at once, so it catches the page's first show, and the sidebar names turn to the viewer's language once the strings arrive.
//
// Inputs
// view [HTMLElement]: The host page the dashboard passes to the controller.
//
// Output
// [object]: The tool app's handle.
export function createLiveChannelsApp(view) {
    var strings = null;
    var app = createToolApp(view, { storageKey: 'livechannels', name: 'Live Channels', tools: function () { return toolList(strings); } });
    loadTranslations(TRANSLATIONS_URL).then(function (t) { strings = t; app.refreshTools(); });
    return app;
}

// saveBarText
// Gives a Save Bar the line it shows after a save, which says Live TV is refreshing.
//
// Inputs
// t [object]: The translations handle.
//
// Output
// [object]: The Save Bar text options.
export function saveBarText(t) {
    return {
        savedText: t.tr('MessageSavedRefreshing')
    };
}

// withText
// Copies a component's options and adds text options to them.
//
// Inputs
// options [object]: The component's own options.
// text [object]: The text options to add.
//
// Output
// [object]: The combined options.
export function withText(options, text) {
    var out = {};
    Object.keys(text).forEach(function (k) { out[k] = text[k]; });
    Object.keys(options).forEach(function (k) { out[k] = options[k]; });
    return out;
}

// readError
// Reads the reason a failed request gives, such as a configuration save the server refused.
//
// Inputs
// err [object]: The failed request.
// fallback [string]: The text when the server gives no reason.
//
// Output
// [Promise<string>]: The reason.
export function readError(err, fallback) {
    var read = (err && err.responseText) ? Promise.resolve(err.responseText) : (err && err.text ? err.text() : Promise.resolve(''));
    return read.then(function (text) { return text ? text.replace(/^"|"$/g, '') : fallback; }, function () { return fallback; });
}

// pad2
// Pads a number under 10 with a leading zero.
//
// Inputs
// n [number]: The number to pad.
//
// Output
// [string]: The padded number.
function pad2(n) { return (n < 10 ? '0' : '') + n; }

// minutesToTime
// Turns minutes after midnight into the HH:MM a time input takes.
//
// Inputs
// m [number]: Minutes after midnight, wrapped to one day.
//
// Output
// [string]: The time as HH:MM.
export function minutesToTime(m) {
    m = ((m % 1440) + 1440) % 1440;
    return pad2(Math.floor(m / 60)) + ':' + pad2(m % 60);
}

// timeToMinutes
// Turns the HH:MM a time input gives into minutes after midnight.
//
// Inputs
// text [string]: The time as HH:MM.
//
// Output
// [number]: Minutes after midnight.
export function timeToMinutes(text) {
    var parts = (text || '').split(':');
    var mins = ((parseInt(parts[0], 10) || 0) * 60) + (parseInt(parts[1], 10) || 0);
    return ((mins % 1440) + 1440) % 1440;
}

// migrateRatingBlocks
// Shows a channel's single stored rating band as one all day block, so it stays visible and editable.
//
// Inputs
// owner [object]: The channel or Popular Channel settings.
//
// Output
// [object[]]: The blocks to edit.
export function migrateRatingBlocks(owner) {
    var blocks = owner.RatingBlocks || [];
    if (blocks.some(function (b) { return !b.IsPlaceholder; })) return blocks;
    if (owner.MinOfficialRating || owner.MaxOfficialRating || owner.IncludeUnrated === false) {
        return [{ MinOfficialRating: owner.MinOfficialRating || '', MaxOfficialRating: owner.MaxOfficialRating || '', IncludeUnrated: owner.IncludeUnrated !== false, Period: 'AllDay', StartMinutes: 0, EndMinutes: 0 }].concat(blocks);
    }
    return blocks;
}

// loadRatings
// Reads the server's parental ratings, sorted from lowest to highest score.
//
// Output
// [Promise<object>]: { choices, valueOf }, where choices are { value, label } pairs and valueOf maps a name to its score.
export function loadRatings() {
    return ApiClient.getJSON(ApiClient.getUrl('Localization/ParentalRatings')).then(function (list) {
        var seen = {};
        var ratings = [];
        (list || []).forEach(function (r) {
            var score = r.Value;
            if (score === undefined && r.RatingScore) score = r.RatingScore.Score;
            if (r && r.Name && !seen[r.Name]) { seen[r.Name] = true; ratings.push({ Name: r.Name, Value: score || 0 }); }
        });
        ratings.sort(function (a, b) { return a.Value - b.Value; });
        return ratingInfo(ratings);
    }).catch(function () {
        return ratingInfo([]);
    });
}

// ratingInfo
// Wraps a sorted rating list as select choices and a score lookup.
//
// Inputs
// ratings [object[]]: { Name, Value } pairs.
//
// Output
// [object]: { choices, valueOf }.
export function ratingInfo(ratings) {
    return {
        choices: ratings.map(function (r) { return { value: r.Name, label: r.Name }; }),
        valueOf: function (name) {
            if (!name) return null;
            for (var i = 0; i < ratings.length; i++) { if (ratings[i].Name === name) return ratings[i].Value; }
            return null;
        }
    };
}

// textLimit
// Builds the check of a text field against the longest text the server keeps.
//
// Inputs
// t [object]: The translations handle.
//
// Output
// [function]: Checks a value and gives the error sentence, or nothing when it fits.
function textLimit(t) {
    return function (value) {
        return (value || '').length > MAX_TEXT ? t.format('ErrorTextTooLong', MAX_TEXT) : '';
    };
}

// createBlockEditors
// Builds the Age ratings and Placeholder blocks card lists for one channel. Both lists save into the one
// RatingBlocks array, rating blocks first.
//
// Inputs
// options [object]: { ratings, t, onChange }, where ratings comes from loadRatings and t is the translations handle.
//
// Output
// [object]: { ratingElement, placeholderElement, setValue(blocks), getValue(), isValid() }.
export function createBlockEditors(options) {
    var ratings = options.ratings;
    var t = options.t;
    var defaultTitle = t.tr('PlaceholderDefaultTitle');
    var defaultBody = t.tr('PlaceholderDefaultMessage');
    var limit = textLimit(t);

    function changed() {
        if (options.onChange) options.onChange();
    }

    function customPeriod(item) { return item.Period === 'Custom'; }

    var ratingList = createRepeater({
        layout: 'card',
        titleText: t.format('TitleRatingBlock', '{index}'),
        addText: t.tr('ButtonAddRatingBlock'),
        emptyText: t.tr('EmptyRatingBlocks'),
        fields: [
            { key: 'MinOfficialRating', label: t.tr('LabelMinAgeRating'), type: 'select', options: [{ value: '', label: t.tr('OptionNoMinimum') }].concat(ratings.choices) },
            {
                key: 'MaxOfficialRating', label: t.tr('LabelMaxAgeRating'), type: 'select', options: [{ value: '', label: t.tr('OptionNoLimit') }].concat(ratings.choices),
                validate: function (value, item) {
                    var mn = ratings.valueOf(item.MinOfficialRating), mx = ratings.valueOf(value);
                    return mn !== null && mx !== null && mn > mx ? t.tr('ErrorMaxBelowMin') : '';
                }
            },
            { key: 'IncludeUnrated', label: t.tr('LabelIncludeUnrated'), type: 'toggle' },
            { key: 'IsKids', label: t.tr('LabelTagAsKids'), type: 'toggle' },
            { key: 'Period', label: t.tr('LabelPeriod'), type: 'select', options: [{ value: 'AllDay', label: t.tr('OptionAllDay') }, { value: 'Custom', label: t.tr('Custom') }] },
            { key: 'StartMinutes', label: t.tr('LabelAccessStart'), type: 'time', visible: customPeriod },
            { key: 'EndMinutes', label: t.tr('LabelAccessEnd'), type: 'time', visible: customPeriod }
        ],
        newItem: function () { return toRatingItem({}); },
        onChange: changed
    });

    var placeholderList = createRepeater({
        layout: 'card',
        titleText: t.format('TitlePlaceholderBlock', '{index}'),
        addText: t.tr('ButtonAddPlaceholderBlock'),
        emptyText: t.tr('EmptyPlaceholderBlocks'),
        fields: [
            { key: 'StartMinutes', label: t.tr('LabelAccessStart'), type: 'time' },
            { key: 'EndMinutes', label: t.tr('LabelAccessEnd'), type: 'time' },
            { key: 'PlaceholderName', label: t.tr('LabelGuideName'), placeholder: DEFAULT_NAME, validate: limit },
            { key: 'PlaceholderStyle', label: t.tr('LabelStyle'), type: 'select', options: PLACEHOLDER_STYLES.map(function (o) { return { value: o.value, label: t.tr(o.key) }; }) },
            {
                key: 'PlaceholderMediaPath', label: t.tr('LabelPlaceholderMedia'), placeholder: '/path/on/the/server/card.mp4',
                visible: function (item) { return item.PlaceholderStyle === 'Custom'; }
            },
            { key: 'PlaceholderTitle', label: t.tr('LabelTitle'), validate: limit },
            { key: 'PlaceholderBody', label: t.tr('LabelMessage'), validate: limit }
        ],
        newItem: function () { return toPlaceholderItem({}); },
        onChange: changed
    });

    function toRatingItem(b) {
        return {
            MinOfficialRating: b.MinOfficialRating || '',
            MaxOfficialRating: b.MaxOfficialRating || '',
            IncludeUnrated: b.IncludeUnrated !== false,
            IsKids: b.IsKids === true,
            Period: b.Period || 'AllDay',
            StartMinutes: minutesToTime(b.StartMinutes || 0),
            EndMinutes: minutesToTime(b.EndMinutes || 0)
        };
    }

    function toPlaceholderItem(b) {
        return {
            StartMinutes: minutesToTime(b.StartMinutes || 0),
            EndMinutes: minutesToTime(b.EndMinutes === undefined ? 360 : b.EndMinutes),
            PlaceholderName: b.PlaceholderName == null ? DEFAULT_NAME : b.PlaceholderName,
            PlaceholderStyle: b.PlaceholderStyle || 'Default',
            PlaceholderMediaPath: b.PlaceholderMediaPath || '',
            PlaceholderTitle: b.PlaceholderTitle == null ? defaultTitle : b.PlaceholderTitle,
            PlaceholderBody: b.PlaceholderBody == null ? defaultBody : b.PlaceholderBody
        };
    }

    return {
        ratingElement: ratingList.element,
        placeholderElement: placeholderList.element,
        setValue: function (blocks) {
            blocks = blocks || [];
            ratingList.setValue(blocks.filter(function (b) { return !b.IsPlaceholder; }).map(toRatingItem));
            placeholderList.setValue(blocks.filter(function (b) { return b.IsPlaceholder; }).map(toPlaceholderItem));
        },
        getValue: function () {
            var rating = ratingList.getValue().map(function (i) {
                return {
                    MinOfficialRating: i.MinOfficialRating || '',
                    MaxOfficialRating: i.MaxOfficialRating || '',
                    IncludeUnrated: !!i.IncludeUnrated,
                    IsKids: !!i.IsKids,
                    Period: i.Period || 'AllDay',
                    StartMinutes: timeToMinutes(i.StartMinutes),
                    EndMinutes: timeToMinutes(i.EndMinutes)
                };
            });
            var placeholder = placeholderList.getValue().map(function (i) {
                return {
                    IsPlaceholder: true,
                    MinOfficialRating: '',
                    MaxOfficialRating: '',
                    IncludeUnrated: true,
                    IsKids: false,
                    Period: 'Custom',
                    StartMinutes: timeToMinutes(i.StartMinutes),
                    EndMinutes: timeToMinutes(i.EndMinutes),
                    PlaceholderName: (i.PlaceholderName || '').trim() ? i.PlaceholderName : DEFAULT_NAME,
                    PlaceholderStyle: i.PlaceholderStyle || 'Default',
                    PlaceholderTitle: i.PlaceholderTitle || '',
                    PlaceholderBody: i.PlaceholderBody || '',
                    PlaceholderMediaPath: (i.PlaceholderMediaPath || '').trim()
                };
            });
            return rating.concat(placeholder);
        },
        isValid: function () { return ratingList.isValid() && placeholderList.isValid(); }
    };
}

// bindBreaks
// Wires a channel's Warm up, Next up and Bumpers fields: the card styles, which fields show, the card previews, the
// bumper path picker and the fields that must be filled in.
//
// Inputs
// page [Element]: The page.
// prefix [string]: The fields' id prefix, '' on the channel editor and 'popular' on the Popular page.
// t [Object]: The page's translations.
// channelId [Function]: Returns the id of the channel being edited, or '' for one not saved yet.
//
// Output
// [Object]: setValue(channel) shows a channel's settings, apply(channel) writes them back, and isValid() checks them.
export function bindBreaks(page, prefix, t, channelId) {
    function field(name) { return page.querySelector('#' + (prefix ? prefix + name : name.charAt(0).toLowerCase() + name.slice(1))); }

    function needed(input) {
        return bindValidation(input, {
            validate: function (value) {
                return !input.closest('.stolon-hidden') && !String(value || '').trim() ? VALIDATION_MESSAGES.required : '';
            }
        });
    }

    // card
    // Wires one card's Placement, Style, custom file, details, Tone and Preview, which Warm up and Next up share.
    //
    // Inputs
    // name [string]: The card's field and setting name, 'WarmUp' or 'NextUp'.
    // fallback [string]: The placement a channel without one has.
    // endpoint [string]: The preview route.
    // bumpersOn [Function]: Optional. Reports whether bumpers are on: then Placement offers Before bumpers and
    // After bumpers, else Between items, which keeps the side last chosen.
    //
    // Output
    // [Object]: setValue(channel), apply(channel), offer() and check.
    function card(name, fallback, endpoint, bumpersOn) {
        var placement = field(name + 'Placement');
        var options = Array.prototype.slice.call(placement.options);
        var side = fallback;
        var style = field(name + 'Style');
        var media = field(name + 'Media');
        var details = field(name + 'Details');
        var tone = field(name + 'Tone');
        if (!style.options.length) {
            PLACEHOLDER_STYLES.forEach(function (o) {
                var option = document.createElement('option');
                option.value = o.value;
                option.textContent = t.tr(o.key);
                style.appendChild(option);
            });
        }

        var preview = createPreviewFrame({ label: t.tr('Preview'), delay: 400, backgrounds: false, render: render });
        field(name + 'PreviewHost').appendChild(preview.element);

        // render
        // Asks the server for a looping GIF of the card in the chosen style and tone.
        //
        // Output
        // [Promise<Blob|null>]: The GIF, or null while there is nothing to show.
        function render() {
            var custom = style.value === 'Custom';
            if (placement.value === 'Disabled' || (custom && !media.value.trim())) return Promise.resolve(null);
            var query = { channelId: channelId() || '', style: style.value, tone: tone.value, language: t.language };
            if (custom) {
                query.mediaPath = media.value.trim();
                query.showDetails = details.checked;
            }

            return ApiClient.ajax({ type: 'GET', url: ApiClient.getUrl(endpoint, query) }).then(function (response) {
                return response.blob();
            });
        }

        // chosen
        // The placement the select stands for: Between items is the side last chosen.
        //
        // Output
        // [string]: The setting's value.
        function chosen() {
            return placement.value === 'BetweenItems' ? side : placement.value;
        }

        // offer
        // Lists the placements that fit whether bumpers are on, keeping the choice.
        //
        // Inputs
        // value [string]: The setting's value to show.
        function offer(value) {
            if (!bumpersOn) {
                placement.value = value;
                return;
            }

            var on = bumpersOn();
            placement.innerHTML = '';
            options.forEach(function (option) {
                if (option.value === 'Disabled' || (option.value === 'BetweenItems') !== on) placement.appendChild(option);
            });
            placement.value = value === 'Disabled' ? 'Disabled' : on ? side : 'BetweenItems';
        }

        function sync() {
            field(name + 'Fields').classList.toggle('stolon-hidden', placement.value === 'Disabled');
            field(name + 'MediaRow').classList.toggle('stolon-hidden', style.value !== 'Custom');
            field(name + 'DetailsRow').classList.toggle('stolon-hidden', style.value !== 'Custom');
        }

        placement.addEventListener('change', function () {
            if (placement.value === 'BeforeBumpers' || placement.value === 'AfterBumpers') side = placement.value;
            sync();
            preview.update();
        });
        style.addEventListener('change', function () { sync(); preview.update(); });
        media.addEventListener('input', function () { preview.update(); });
        details.addEventListener('change', function () { preview.update(); });
        tone.addEventListener('change', function () { preview.update(); });

        return {
            check: needed(media),
            offer: function () {
                offer(chosen());
                sync();
            },
            setValue: function (channel) {
                var look = channel[name + 'Look'] || {};
                var value = channel[name + 'Placement'] || fallback;
                if (bumpersOn) side = value === 'Disabled' ? fallback : value;
                offer(value);
                style.value = look.Style || 'Default';
                media.value = look.MediaPath || '';
                details.checked = look.ShowDetails !== false;
                tone.value = look.Tone || 'Chord';
                sync();
                preview.update();
            },
            apply: function (channel) {
                channel[name + 'Placement'] = chosen();
                channel[name + 'Look'] = { Style: style.value, MediaPath: media.value.trim(), ShowDetails: details.checked, Tone: tone.value };
            }
        };
    }

    var bumpers = field('BumperPlacement');
    var warmUp = card('WarmUp', 'OnChannelStart', 'livechannels/WarmUpPreview');
    var nextUp = card('NextUp', 'BeforeBumpers', 'livechannels/NextUpPreview', function () { return bumpers.value !== 'Disabled'; });
    var path = createFolderPicker({
        label: t.tr('LabelBumperPath'),
        placeholder: '/path/on/the/server/bumpers',
        includeFiles: true,
        onChange: function () { path.element.dispatchEvent(new Event('change', { bubbles: true })); }
    });
    field('BumperPathHost').appendChild(path.element);

    var inGuide = field('BumpersInGuide');

    function syncBumpers() {
        field('BumperFields').classList.toggle('stolon-hidden', bumpers.value === 'Disabled');
        field('BumperNameRow').classList.toggle('stolon-hidden', !inGuide.checked);
        nextUp.offer();
    }

    bumpers.addEventListener('change', syncBumpers);
    inGuide.addEventListener('change', syncBumpers);
    var checks = [warmUp.check, nextUp.check, needed(path.input)];

    return {
        setValue: function (channel) {
            warmUp.setValue(channel);
            bumpers.value = channel.BumperPlacement || 'Disabled';
            nextUp.setValue(channel);
            path.setValue(channel.BumperPath || '');
            field('BumperOrder').value = channel.BumperOrder || 'Random';
            field('BumperName').value = channel.BumperName || 'Bumper';
            inGuide.checked = channel.BumpersInGuide !== false;
            syncBumpers();
        },
        apply: function (channel) {
            warmUp.apply(channel);
            nextUp.apply(channel);
            channel.BumperPlacement = bumpers.value;
            channel.BumperPath = String(path.getValue() || '').trim();
            channel.BumperOrder = field('BumperOrder').value;
            channel.BumperName = field('BumperName').value.trim() || 'Bumper';
            channel.BumpersInGuide = inGuide.checked;
            delete channel.ShowBumpers;
            delete channel.ShowTransitions;
            delete channel.UpNextLook;
            delete channel.TransitionLook;
        },
        isValid: function () {
            return checks.map(function (check) { return check.check(); }).every(Boolean);
        }
    };
}
