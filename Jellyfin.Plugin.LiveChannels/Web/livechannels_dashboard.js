// livechannels_dashboard.js
// Drives the Dashboard tool: one status card each for the channels, the Popular Channel's titles, the sessions, and the encoding. Each card charts what it counts and opens the tool it sums up. The page only reads, and reads again every 10 seconds.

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
    return Object.assign(card, { value: '-', status: t.tr('HeaderError'), statusColor: 'red', segments: [] });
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
        status: enabled.length ? t.tr('StatusOn') : t.tr('Off'),
        statusColor: enabled.length ? 'green' : 'gray',
        legend: true,
        segments: [
            { label: t.tr('Enabled'), value: enabled.length, color: 'green' },
            { label: t.tr('Disabled'), value: channels.length - enabled.length, color: 'gray' }
        ]
    });
}

// popularCard
// Sums up the Popular Channel: how many titles its loop holds, as one bar split into movies and episodes.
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
        status: on ? t.tr('StatusOn') : t.tr('Off'),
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
        { label: t.tr('LabelInUse'), value: sessions.length, color: behind ? 'red' : 'purple' },
        { label: t.tr('LabelFree'), value: Math.max(0, max - sessions.length), color: 'gray' }
    ];
    if (behind) return Object.assign(card, { status: t.tr('StatusFallingBehind'), statusColor: 'red' });
    if (sessions.length) return Object.assign(card, { status: t.tr('StatusRunning'), statusColor: 'purple' });
    return Object.assign(card, { status: t.tr('StatusIdle'), statusColor: 'gray' });
}

// averageSpeed
// Averages the encode speed of the sessions that have a reading.
//
// Inputs
// sessions [object[]]: The encoding sessions.
//
// Output
// [number]: The average speed, 0 when nothing encodes, or null when no session has a reading yet.
export function averageSpeed(sessions) {
    if (!sessions.length) return 0;
    var speeds = sessions.map(function (s) { return s.Speed; }).filter(function (speed) { return typeof speed === 'number' && speed > 0; });
    if (!speeds.length) return null;
    return speeds.reduce(function (sum, speed) { return sum + speed; }, 0) / speeds.length;
}

// encodingCard
// Sums up the encoding: the average encode speed across the running sessions, as a line of its recent readings.
//
// Inputs
// t [object]: The translations handle.
// config [object]: The plugin's configuration, or null when it could not be read.
// encoders [object]: The server's encoder report, or null when it could not be read.
// sessions [object[]]: The encoding sessions, or null when they could not be read.
// history [number[]]: The recent average speeds, oldest first.
//
// Output
// [object]: The status card's options.
export function encodingCard(t, config, encoders, sessions, history) {
    var card = { icon: 'tune', title: t.tr('HeaderEncoding'), tool: 'settings' };
    if (!config || !sessions) return failedCard(t, card);
    var codec = String(config.VideoCodec || 'H264').toUpperCase();
    card.valueLabel = encoders && encoders.hardware ? codec + ', ' + encoders.acceleration : codec;
    card.sparkline = history;
    var speed = averageSpeed(sessions);
    if (!sessions.length) return Object.assign(card, { value: '-', status: t.tr('StatusIdle'), statusColor: 'gray', sparklineColor: 'gray' });
    if (speed === null) return Object.assign(card, { value: '-', status: t.tr('StatusWaiting'), statusColor: 'gray', sparklineColor: 'gray' });
    card.value = t.format('ValueSpeed', speed.toFixed(2));
    if (speed >= 1.0) return Object.assign(card, { status: t.tr('StatusKeepingUp'), statusColor: 'green', sparklineColor: 'green' });
    if (speed >= 0.95) return Object.assign(card, { status: t.tr('StatusSlightlyBehind'), statusColor: 'orange', sparklineColor: 'orange' });
    return Object.assign(card, { status: t.tr('StatusFallingBehind'), statusColor: 'red', sparklineColor: 'red' });
}

export default function (view) {
    'use strict';

    // The page's strings, empty until load reads them, so the markup keeps its English until then.
    var t = createTranslations({});
    var grid = null;
    // The average encode speed at each read, oldest first, for the Encoding card's line. Five minutes of readings.
    var speeds = [];
    // The reads made once per visit: the Popular Channel's titles, then the encoder report.
    var slow = [];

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
                // The Popular Channel's titles and the encoder change with a guide refresh or a setting, so one read per visit is enough.
                slow = [
                    quiet(ApiClient.getJSON(ApiClient.getUrl('livechannels/popular'))),
                    quiet(ApiClient.getJSON(ApiClient.getUrl('livechannels/encoders', { language: t.language })))
                ];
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
            slow[0],
            slow[1]
        ]).then(function (results) {
            var config = results[0];
            var sessions = results[1];
            var speed = sessions ? averageSpeed(sessions) : null;
            if (speed !== null) {
                // The first reading is drawn twice, so the line shows from the first read.
                if (!speeds.length) speeds.push(speed);
                speeds.push(speed);
                if (speeds.length > 30) speeds.shift();
            }
            var cards = [
                channelsCard(t, config),
                popularCard(t, config, results[2]),
                sessionsCard(t, sessions, config),
                encodingCard(t, config, results[3], sessions, speeds.slice())
            ].map(function (card) {
                var key = card.tool;
                card.onClick = function () { openTool(view, key); };
                return card;
            });
            grid.setCards(cards);
        });
    }
}
