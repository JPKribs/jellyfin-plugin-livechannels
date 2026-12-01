// livechannels.js
// The page the plugin's settings open. It builds Stolon's tool app with every Live Channels tool, the dashboard first.

import { createLiveChannelsApp } from './configurationpage?name=livechannels_placeholder.js';

export default function (view) {
    createLiveChannelsApp(view);
}
