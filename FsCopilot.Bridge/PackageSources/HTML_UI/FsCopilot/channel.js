/*
 * A WebSocket from the panel document to the FS Copilot app, bypassing the
 * CommBus and its 512-byte slot. The app binds the first free port in PORTS;
 * this side tries each in turn, and reconnects on its own.
 *
 * Coherent GT is Chrome 49: no optional chaining, no ??, no class fields.
 */
class Channel extends Emitter {
    constructor() {
        super();

        this._ws = null;
        this._queue = [];      // {text, at}; bounded and age-capped, since stale input is worse than none
        this._hellos = [];     // re-sent on every reconnect
        this._attempt = 0;
        this._portIndex = 0;
        this._timer = null;
        this._confirmTimer = null;
        this._confirmed = false;
        this._deliberate = false;  // the app said goodbye; the next close is not a fault
        this._stats = {sent: 0, received: 0, dropped: 0, reconnects: 0};

        this._connect();
    }

    /* extra is merged into the hello, e.g. the instrument rect. */
    /* One hello per name: a re-announcement replaces it, so a reconnect replays the
     * latest rect and not the pre-layout one. */
    hello(name, extra) {
        const msg = Object.assign({t: 'hello', name: name, url: location.href}, extra || {});
        let replaced = false;
        for (let i = 0; i < this._hellos.length; i++) {
            if (this._hellos[i].name !== name) continue;
            this._hellos[i] = msg;
            replaced = true;
            break;
        }
        if (!replaced) this._hellos.push(msg);
        if (this._ws && this._ws.readyState === 1) this._rawSend(JSON.stringify(msg));
    }

    send(data) {
        let text;
        try { text = JSON.stringify(data); } catch (e) { return; }
        this._stats.sent++;
        if (this._ws && this._ws.readyState === 1) {
            this._rawSend(text);
            return;
        }
        this._queue.push({text: text, at: Date.now()});
        while (this._queue.length > Channel.MAX_QUEUE) {
            this._queue.shift();
            this._stats.dropped++;
        }
    }

    state() { return this._ws && this._ws.readyState === 1 ? 'open' : 'connecting'; }

    stats() {
        const s = Object.assign({}, this._stats);
        s.queued = this._queue.length;
        s.state = this.state();
        return s;
    }

    _connect() {
        const port = Channel.PORTS[this._portIndex % Channel.PORTS.length];
        let ws;
        try {
            ws = new WebSocket('ws://127.0.0.1:' + port + '/');
        } catch (e) {
            this._schedule();
            return;
        }
        this._ws = ws;

        ws.onopen = () => {
            console.log('[FsCopilot] [Channel] Connected on port ' + port);
            this._attempt = 0;
            for (let i = 0; i < this._hellos.length; i++) {
                this._rawSend(JSON.stringify(this._hellos[i]));
            }
            this._flush();
            // Another server on the port could accept and never answer. The app answers
            // every hello immediately, so silence means the wrong server: move on.
            this._confirmed = false;
            this._confirmTimer = setTimeout(() => {
                if (this._confirmed) return;
                console.warn('[FsCopilot] [Channel] No reply on port ' + port + '; rotating');
                try { ws.close(); } catch (e) { /* already gone */ }
            }, Channel.CONFIRM_MS);
        };

        ws.onmessage = (ev) => {
            this._confirmed = true;
            let msg;
            try { msg = JSON.parse(String(ev.data)); } catch (e) { return; }
            this._stats.received++;
            // bye sets the flag and any later message clears it, so an old goodbye
            // cannot hide a real break.
            this._deliberate = !!msg && msg.t === 'bye';
            if (this._deliberate) console.log('[FsCopilot] [Channel] App announced shutdown');
            this.dispatchEvent('message', msg);
        };

        ws.onerror = () => { /* onclose always follows */ };

        ws.onclose = () => {
            this._ws = null;
            if (this._confirmTimer) { clearTimeout(this._confirmTimer); this._confirmTimer = null; }
            this.dispatchEvent('close', {deliberate: this._deliberate});
            this._portIndex++;
            this._schedule();
        };
    }

    _schedule() {
        if (this._timer) return;
        // The backoff tier advances once per lap of the ports, not per attempt, or a
        // restarted app would take over a minute to be found again.
        const backoff = Channel.BACKOFF;
        const tier = Math.floor(this._attempt / Channel.PORTS.length);
        const wait = backoff[tier < backoff.length ? tier : backoff.length - 1];
        this._attempt++;
        if (this._attempt > 1) this._stats.reconnects++;
        this._timer = setTimeout(() => { this._timer = null; this._connect(); }, wait);
    }

    _flush() {
        const now = Date.now();
        while (this._queue.length && this._ws && this._ws.readyState === 1) {
            const item = this._queue.shift();
            if (now - item.at > Channel.MAX_QUEUE_AGE_MS) { this._stats.dropped++; continue; }
            this._rawSend(item.text);
        }
    }

    _rawSend(text) {
        try { this._ws.send(text); } catch (e) { /* the socket may be mid-close */ }
    }
}

/*
 * Click queue test. Every display of a gauge listed here reports the same key, so each one is named
 * gauge_N instead, N being its place in the app's screens list (screens.yaml). The list is used only
 * once complete: while displays are still registering, the places are not final.
 */
// A380: ND captain, ND F/O, SD, MFD captain, MFD F/O.
Channel.NUMBERED = {DU_A350: 6, DU_A380: 5};
Channel.numberedKey = function (gauge, screen, list) {
    const count = Channel.NUMBERED[gauge];
    if (!count || !list || list.length !== count) return null;
    const i = list.indexOf(screen);
    return i < 0 ? null : gauge + '_' + (i + 1);
};

/*
 * Link from a display page to the A350Keys helper. Typed keys come in from it and join this page's
 * click queue; the other pilot's keys go out to it to be pressed in the aircraft.
 */
class KeyLink {
    constructor(key, onKey) {
        this._key = key;
        this._onKey = onKey;
        this._ws = null;
        this._open = false;
        this._stopped = false;
        this._field = false;
        this._waiting = {};
        this._id = 0;
        this._connect();
    }

    setKey(key) { this._key = key; this._send({t: 'page', key: key}); }

    /* The pilot pressed the mouse on this display: typed keys belong to it from now on. */
    focus() { this._send({t: 'focus'}); }

    /* Tablet only: whether one of its text fields has the focus. Sent again after a reconnect. */
    field(on) { this._field = !!on; this._send({t: 'field', on: this._field}); }

    /* done(true) once the aircraft had the key pressed and released. */
    press(side, key, done) {
        if (!this._open) { done(false); return; }
        const id = ++this._id;
        this._waiting[id] = done;
        this._send({t: 'press', side: side, key: key, id: id});
    }

    stop() {
        this._stopped = true;
        if (this._ws) { try { this._ws.close(); } catch (e) { /* already gone */ } }
    }

    _send(o) { if (this._open) { try { this._ws.send(JSON.stringify(o)); } catch (e) { /* closing */ } } }

    _connect() {
        if (this._stopped) return;
        let ws;
        try { ws = new WebSocket('ws://127.0.0.1:' + KeyLink.PORT + '/'); }
        catch (e) { setTimeout(() => this._connect(), KeyLink.RETRY_MS); return; }
        this._ws = ws;
        ws.onopen = () => { this._open = true; this.setKey(this._key); if (this._field) this.field(true); };
        ws.onmessage = (ev) => {
            let m;
            try { m = JSON.parse(String(ev.data)); } catch (e) { return; }
            if (m.t === 'key') this._onKey(m.side, m.key);
            else if (m.t === 'done' && this._waiting[m.id]) {
                const done = this._waiting[m.id];
                delete this._waiting[m.id];
                done(m.ok === true);
            }
        };
        ws.onclose = () => {
            this._open = false;
            const w = this._waiting;
            this._waiting = {};
            Object.keys(w).forEach((id) => w[id](false));
            setTimeout(() => this._connect(), KeyLink.RETRY_MS);
        };
    }
}
KeyLink.PORT = 9040;
KeyLink.RETRY_MS = 3000;

Channel.PORTS = [9020, 9021, 9022, 9023, 9024];
Channel.BACKOFF = [500, 1000, 2000, 4000]; // per lap of PORTS; see _schedule

Channel.MAX_QUEUE = 200;
Channel.MAX_QUEUE_AGE_MS = 30000;
Channel.CONFIRM_MS = 10000;

/*
 * instrumentIdentifier alone is not unique: the A220 reports 'CTP' for both CTPs.
 * The side is only in the instrument url's query (from panel.cfg), so it is appended.
 */
Channel.keyFor = function (instrument) {
    const id = instrument.instrumentIdentifier || instrument.tagName.toLowerCase();
    const url = instrument.getAttribute('url') || instrument.getAttribute('Url') || '';
    const q = url.indexOf('?');
    // Only name=value settings: a bare part, like the livery the A350 tablets carry, would stop
    // two pilots with different liveries from finding each other's screens.
    const query = q < 0 ? '' : url.substring(q + 1).split('&').filter((p) => p.indexOf('=') > 0).join('&');
    // Click queue test: both A350 OIS pages share one identifier and one query; only the file differs.
    const side = /ini-efb-a350-(cpt|fo)\.html/i.exec(url);
    if (side) return id + '|' + side[1].toLowerCase() + (query ? '&' + query : '');
    return query ? id + '|' + query : id;
};
