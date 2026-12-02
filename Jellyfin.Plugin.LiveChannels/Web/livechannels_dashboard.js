// livechannels_dashboard.js
// Drives the Dashboard tool: one status card each for the channels, the Popular channel's titles, the sessions, and the encoding. Each card charts what it counts and opens the tool it sums up. The page only reads, and reads again every 10 seconds.

import { createConfigPage, createStatusCardGrid, createTranslations, loadTranslations, openTool } from './configurationpage?name=livechannels_stolon.js';
import { PLUGIN_ID, TRANSLATIONS_URL } from './configurationpage?name=livechannels_placeholder.js';

// failedCard
// Marks a card whose read failed, with an empty chart so it keeps the shape of the cards beside it.
//
// Inputs
// t [object]: The translations handle.
// card [object]: The card's icon, title, and tool.
//
// Output
// [object]: The status card's options.
function failedCard(t, card) {
    return Object.assign(card, { value: '—', status: t.tr('HeaderError'), statusColor: 'red', segments: [] });
}

// channelsCard
// Sums up the channels: how many there are, as one bar split into enabled and disabled.
//
// Inputs
// t [object]: The translations handle.
// config [object]: The plugin's configuration, or null when it could not be read.
//
// Output
// [object]: The status card's options.
export function channelsCard(t, config) {
    var card = { icon: 'live_tv', title: t.tr('Channels'), tool: 'channels' };
    if (!config) return failedCard(t, card);
    var channels = config.Channels || [];
    var enabled = channels.filter(function (ch) { return ch.Enabled !== false; });
    return Object.assign(card, {
        value: channels.length,
        status: enabled.length ? t.tr('StatusOn') : t.tr('StatusOff'),
        statusColor: enabled.length ? 'green' : 'gray',
        legend: true,
        segments: [
            { label: t.tr('Enabled'), value: enabled.length, color: 'green' },
            { label: t.tr('Disabled'), value: channels.length - enabled.length, color: 'gray' }
        ]
    });
}

// popularCard
// Sums up the Popular channel: how many titles its loop holds, as one bar split into movies and episodes.
//
// Inputs
// t [object]: The translations handle.
// config [object]: The plugin's configuration, or null when it could not be read.
// counts [object]: The loop's movies and episodes, or null when they could not be read.
//
// Output
// [object]: The status card's options.
export function popularCard(t, config, counts) {
    var card = { icon: 'trending_up', title: t.tr('HeaderPopularChannel'), tool: 'popular' };
    if (!config || !counts) return failedCard(t, card);
    var on = (config.PopularChannel || {}).Enabled !== false;
    var movies = counts.movies || 0;
    var episodes = counts.episodes || 0;
    return Object.assign(card, {
        value: movies + episodes,
        status: on ? t.tr('StatusOn') : t.tr('StatusOff'),
        statusColor: on ? 'green' : 'gray',
        legend: true,
        segments: [
            { label: t.tr('Movies'), value: movies, color: 'blue' },
            { label: t.tr('Episodes'), value: episodes, color: 'purple' }
        ]
    });
}

// sessionsCard
// Sums up the sessions: how many channels are encoding, as one bar split into the streams in use and the ones free.
//
// Inputs
// t [object]: The translations handle.
// sessions [object[]]: The encoding sessions, or null when they could not be read.
// config [object]: The plugin's configuration, or null when it could not be read.
//
// Output
// [object]: The status card's options.
export function sessionsCard(t, sessions, config) {
    var card = { icon: 'groups', title: t.tr('HeaderSessions'), tool: 'sessions' };
    if (!sessions) return failedCard(t, card);
    var max = config && typeof config.MaxConcurrentSessions === 'number' ? config.MaxConcurrentSessions : 0;
    var behind = sessions.filter(function (s) { return typeof s.Speed === 'number' && s.Speed > 0 && s.Speed < 0.95; }).length;
    card.value = sessions.length;
    if (max) card.valueLabel = t.format('DashboardOfTotal', max);
    card.legend = true;
    card.segments = [
        { label: t.tr('LabelInUse'), value: sessions.length, color: behind ? 'red' : 'blue' },
        { label: t.tr('LabelFree'), value: Math.max(0, max - sessions.length), color: 'gray' }
    ];
    if (behind) return Object.assign(card, { status: t.tr('StatusFallingBehind'), statusColor: 'red' });
    if (sessions.length) return Object.assign(card, { status: t.tr('StatusRunning'), statusColor: 'blue' });
    return Object.assign(card, { status: t.tr('StatusIdle'), statusColor: 'gray' });
}

// encodingCard
// Sums up the encoding: the video codec and the accelerator, as one bar split into the video and audio bitrates.
//
// Inputs
// t [object]: The translations handle.
// config [object]: The plugin's configuration, or null when it could not be read.
// encoders [object]: The server's encoder report, or null when it could not be read.
//
// Output
// [object]: The status card's options.
export function encodingCard(t, config, encoders) {
    var card = { icon: 'tune', title: t.tr('HeaderEncoding'), tool: 'settings' };
    if (!config || !encoders) return failedCard(t, card);
    var hardware = !!encoders.hardware;
    return Object.assign(card, {
        value: String(config.VideoCodec || 'H264').toUpperCase(),
        valueLabel: hardware ? encoders.acceleration : '',
        status: hardware ? t.tr('StatusHardware') : t.tr('StatusSoftware'),
        statusColor: hardware ? 'green' : 'gray',
        legend: true,
        segments: [
            { label: t.tr('LabelVideoKbps'), value: config.TranscodeVideoBitrateKbps || 4000, color: 'blue' },
            { label: t.tr('LabelAudioKbps'), value: encoders.audioBitrateKbps || 0, color: 'teal' }
        ]
    });
}

export default function (view) {
    'use strict';

    // The page's strings, empty until load reads them, so the markup keeps its English until then.
    var t = createTranslations({});
    var grid = null;

    var page = createConfigPage(view, {
        pluginId: PLUGIN_ID,
        load: function () {
            return loadTranslations(TRANSLATIONS_URL).then(function (loaded) {
                t = loaded;
                t.apply(view);
                if (!grid) {
                    grid = createStatusCardGrid({ cards: [] });
                    view.querySelector('#dashboardCards').appendChild(grid.element);
                }
                // A fresh poller per show: the page stops it on viewhide.
                page.createPoller(render, 10000).start();
            });
        }
    });
    var Shared = page.shared;

    // quiet
    // Turns a failed read into null, so one card says it failed and the rest still draw.
    function quiet(promise) {
        return Promise.resolve(promise).then(function (value) { return value; }, function () { return null; });
    }

    // render
    // Reads everything the cards show and draws them.
    function render() {
        return Promise.all([
            quiet(Shared.getConfig()),
            quiet(ApiClient.getJSON(ApiClient.getUrl('livechannels/sessions'))),
            quiet(ApiClient.getJSON(ApiClient.getUrl('livechannels/popular'))),
            quiet(ApiClient.getJSON(ApiClient.getUrl('livechannels/encoders', { language: t.language })))
        ]).then(function (results) {
            var config = results[0];
            var cards = [
                channelsCard(t, config),
                popularCard(t, config, results[2]),
                sessionsCard(t, results[1], config),
                encodingCard(t, config, results[3])
            ].map(function (card) {
                var key = card.tool;
                card.onClick = function () { openTool(view, key); };
                return card;
            });
            grid.setCards(cards);
        });
    }
}
