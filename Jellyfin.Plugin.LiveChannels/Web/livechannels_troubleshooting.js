// livechannels_troubleshooting.js
// Drives the Troubleshooting tool: the stress test that finds how many streams the server encodes at once, and the reset that rebuilds every channel's schedule.

import { createBanner, createConfigPage, createDefinitionList, createMediaPicker, createTranslations, loadTranslations } from './configurationpage?name=livechannels_stolon.js';
import { PLUGIN_ID, TRANSLATIONS_URL, readError } from './configurationpage?name=livechannels_placeholder.js';

export default function (view) {
    'use strict';

    // The page's strings, empty until load reads them, so the markup keeps its English until then.
    var t = createTranslations({});

    var page = createConfigPage(view, {
        pluginId: PLUGIN_ID,
        bind: bind,
        load: load
    });
    var Shared = page.shared;

    var stressRounds = null;   // the stress test rounds Definition List
    var stressSummary = null;

    function el(id) { return view.querySelector('#' + id); }

    // Resets every channel from scratch: the plugin clears the cached schedules and tune-in cards, then starts
    // Jellyfin's Refresh Guide task and its own Generate Buffer Cards task, so a stale schedule (for example one
    // still showing a now-excluded genre) and stale cards are both recreated fresh.
    function resetSchedule() {
        Shared.setStatus('resetStatus', t.tr('MessageRebuilding'), false);
        ApiClient.ajax({ type: 'POST', url: ApiClient.getUrl('livechannels/schedule/reset') }).then(function () {
            Shared.setStatus('resetStatus', t.tr('MessageRebuildStarted'), false);
        }).catch(function () {
            Shared.setStatus('resetStatus', t.tr('ErrorCouldNotRebuild'), true);
        });
    }

    // --- Stress test: measures how many concurrent streams the encoder sustains, using the production pipeline.

    var _stressPoller = null;

    // The stress test item picker, a single Media Picker over movies and episodes. Nothing here is saved.
    var stressPicker = null;

    // ensureStressPicker
    // Creates the stress test Media Picker once and mounts it in the Stress test section.
    function ensureStressPicker() {
        if (stressPicker) { return; }
        stressPicker = createMediaPicker({
            single: true,
            itemTypes: ['Movie', 'Episode'],
            typeLabels: { Movie: t.tr('Movie'), Episode: t.tr('Episode') },
            placeholder: t.tr('PlaceholderSearchMoviesEpisodes'),
            emptyText: t.tr('EmptyTestItem')
        });
        el('stressItemHost').appendChild(stressPicker.element);
    }

    // renderStress
    // Shows each stress test round as a definition with a pass or fail badge, and the recommendation as a Banner.
    //
    // Inputs
    // s [object]: The stress test status from the server.
    function renderStress(s) {
        var items = (s.Rounds || []).map(function (r) {
            return {
                label: streamCount(r.Streams),
                value: { text: t.format('ValueSlowestFps', r.MinFps), badge: r.Passed ? { label: t.tr('StatusPassed'), color: 'green' } : { label: t.tr('LabelFailed'), color: 'red' } }
            };
        });
        if (s.Running && s.CurrentStreams > 0) {
            items.push({ label: streamCount(s.CurrentStreams), value: { text: t.tr('MessageTesting'), badge: { label: t.tr('StatusRunning'), color: 'purple' } } });
        }
        stressRounds.setItems(items);
        Shared.setVisible(stressRounds.element, items.length > 0);

        if (stressSummary) { stressSummary.destroy(); stressSummary = null; }
        el('stressSummary').innerHTML = '';
        var finished = !s.Running && typeof s.Recommended === 'number' && (s.Rounds || []).length;
        if (finished || s.Error) {
            var good = finished && s.Recommended > 0;
            stressSummary = createBanner({
                kind: s.Error ? 'error' : (good ? 'success' : 'warn'),
                title: finished ? (good ? t.format('MessageRecommendedStreams', s.Recommended) : t.tr('MessageNoStreamKeepsUp')) : '',
                text: s.Error ? s.Error : (good ? '' : t.tr('MessageLowerResolution')),
                dismissible: false,
                actions: good ? [{
                    text: t.tr('ButtonApply'),
                    onClick: function () {
                        Shared.saveConfigWith(function (config) { config.MaxConcurrentSessions = s.Recommended; }).then(function () {
                            Shared.setStatus('stressStatus', t.format('MessageMaxStreamsSaved', s.Recommended), false);
                        }, function () {
                            Shared.setStatus('stressStatus', t.tr('ErrorCouldNotSaveSettings'), true);
                        });
                    }
                }] : null
            });
            el('stressSummary').appendChild(stressSummary.element);
        }
        Shared.setVisible('stressCancel', s.Running);
        el('stressRun').disabled = !!s.Running;
    }

    // streamCount
    // Names a stress test round by its number of streams.
    //
    // Inputs
    // count [number]: How many streams the round runs.
    //
    // Output
    // [string]: The label, such as 3 Streams.
    function streamCount(count) {
        return count === 1 ? t.tr('LabelOneStream') : t.format('LabelStreams', count);
    }

    function pollStress() {
        return ApiClient.getJSON(ApiClient.getUrl('livechannels/stresstest', { language: t.language })).then(function (s) {
            renderStress(s);
            if (!s.Running) { stopStressPolling(); }
        }).catch(function () { /* transient; keep polling */ });
    }

    // The page stops the poller on viewhide.
    function startStressPolling() {
        stopStressPolling();
        _stressPoller = page.createPoller(pollStress, 3000);
        _stressPoller.start();
    }

    function stopStressPolling() {
        if (_stressPoller) { _stressPoller.stop(); _stressPoller = null; }
    }

    function stressRun() {
        var picked = stressPicker ? stressPicker.getValue() : [];
        var id = picked.length ? picked[0].Id : '';
        if (!id) { Shared.setStatus('stressStatus', t.tr('ErrorSelectTestItem'), true); return; }
        Shared.setStatus('stressStatus', t.tr('MessageStarting'), false);
        stressRounds.setItems([]);
        Shared.setVisible(stressRounds.element, false);
        el('stressSummary').innerHTML = '';
        ApiClient.ajax({ type: 'POST', url: ApiClient.getUrl('livechannels/stresstest/' + encodeURIComponent(id), { language: t.language }) }).then(function () {
            Shared.setStatus('stressStatus', '', false);
            startStressPolling();
        }).catch(function (err) {
            readError(err, t.tr('ErrorCouldNotStartTest')).then(function (message) {
                Shared.setStatus('stressStatus', message, true);
            });
        });
    }

    function stressCancel() {
        ApiClient.ajax({ type: 'DELETE', url: ApiClient.getUrl('livechannels/stresstest') }).then(pollStress).catch(function () {
            Shared.setStatus('stressStatus', t.tr('ErrorCouldNotCancelTest'), true);
        });
    }

    function bind() {
        el('btnResetSchedule').addEventListener('click', resetSchedule);
        el('stressRun').addEventListener('click', stressRun);
        el('stressCancel').addEventListener('click', stressCancel);
    }

    function load() {
        loadTranslations(TRANSLATIONS_URL).then(function (loaded) {
            t = loaded;
            t.apply(view);
            if (!stressRounds) {
                stressRounds = createDefinitionList({ items: [] });
                el('stressRounds').appendChild(stressRounds.element);
                Shared.setVisible(stressRounds.element, false);
            }
            // A stress test may already be running (started earlier, page revisited): resume its display. The
            // poll stops itself on the first response when no test is running.
            ensureStressPicker();
            startStressPolling();
        });
    }
}
