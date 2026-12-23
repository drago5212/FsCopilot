/**
 * Remote pilot pointer overlay.
 *
 * Draws where the other pilot is pointing on this screen and pulses on their clicks, so a shared
 * cockpit feels like a real crew looking at the same displays. Positions arrive from the host app
 * (the peer sends {"type":"interact", ... x, y, from}); this class never listens to local input.
 *
 * Kept in hook.js on purpose: VCockpit.js is a copy of the stock simulator file and should stay
 * as close to the original as possible.
 */
class RemotePointer {
    /**
     * @param {HTMLElement} root screen root element the pointer is drawn into
     */
    constructor(root) {
        this._root = root;
        this._el = null;
        this._label = null;
        this._ring = null;
        this._hideTimer = null;
        this._hideDelayMs = 2500;
        this.key = null;        // () => this screen's key: DU_A350_n screens draw the A350's cursors
        this._style = null;
    }

    /* The A350's cursors: the F/O's (a circle around a cross) on the F/O's own screens and the
     * right half of the lower centre screen (the F/O's MFD), the captain's (two chevrons) on all
     * the others. As in the aircraft, a screen shows it only once it has been clicked: until then
     * the other pilot's pointer is a plain arrow. */
    static screenCode(key, x) {
        const m = /^DU_A3([58])0_(\d)$/.exec(String(key || ''));
        if (!m) return 0;
        const n = +m[2];
        // A380: ND captain, ND F/O, SD, MFD captain, MFD F/O, each pilot with a whole MFD.
        if (m[1] === '8') return 800 + n;
        return n === 4 ? (x >= 0.5 ? 42 : 41) : n * 10;
    }

    static sideOf(code) { return code === 20 || code === 60 || code === 42 || code === 802 || code === 805 ? 'fo' : 'cpt'; }

    /* The aircraft gives every click on this PC to this PC's pilot, a replayed one too: the other
     * pilot's click would move this pilot's cursor to their screen and leave it there. The screen of
     * this pilot's own last click is kept, and put back after each replayed click. Only values the
     * aircraft wrote itself are ever written back. */
    static ownVar() {
        let fo = false;
        try { fo = Math.round(SimVar.GetSimVarValue('L:INI_PREFERRED_SEAT', 'number')) === 1; } catch (e) { }
        return fo ? 'L:INI_FO_CURSOR_SCREEN' : 'L:INI_CPT_CURSOR_SCREEN';
    }

    /* The aircraft draws the other pilot's cursor too, frozen where it last was (each PC's own
     * cursors are not shared). FS Copilot draws the other pilot's moving one, so the aircraft's is
     * kept on the other pilot's ND (3, a value the aircraft uses itself), out of the way. */
    static parkOther(a380) {
        if (window.__fscParkTimer) return;
        // A380: 0 hides it altogether (tried 22 Dec 2026); a click on this PC brings it back, so it
        // is looked at more often. A350: 3, the other pilot's ND.
        const park = a380 ? 0 : 3;
        window.__fscParkTimer = setInterval(() => {
            const other = RemotePointer.ownVar() === 'L:INI_CPT_CURSOR_SCREEN' ? 'L:INI_FO_CURSOR_SCREEN' : 'L:INI_CPT_CURSOR_SCREEN';
            if (RemotePointer._get(other) !== park) try { SimVar.SetSimVarValue(other, 'number', park); } catch (e) { }
        }, a380 ? 250 : 3000);
    }

    static _get(name) { try { return Math.round(SimVar.GetSimVarValue(name, 'number')); } catch (e) { return 0; } }

    /* After this pilot's own click: the aircraft moves the cursor a little later, so the value is
     * watched for a second and the last one kept, unless one of the other pilot's clicks came in. */
    static rememberOwn() {
        const name = RemotePointer.ownVar();
        let left = 10;
        const tick = () => {
            const replayed = RemotePointer._get('L:FSC_REPLAY_AT');
            if (replayed > 0 && Date.now() - replayed < 1500) return;
            const v = RemotePointer._get(name);
            if (v > 0) try { SimVar.SetSimVarValue('L:FSC_OWN_CURSOR', 'number', v); } catch (e) { }
            if (--left > 0) setTimeout(tick, 100);
        };
        setTimeout(tick, 100);
    }

    /* After a replayed click: whenever the cursor leaves this pilot's screen in the next 1.5 s,
     * it is put back. */
    static restoreOwn() {
        try { SimVar.SetSimVarValue('L:FSC_REPLAY_AT', 'number', Date.now()); } catch (e) { }
        const name = RemotePointer.ownVar();
        let left = 15;
        const tick = () => {
            const want = RemotePointer._get('L:FSC_OWN_CURSOR');
            if (want > 0 && RemotePointer._get(name) !== want) try { SimVar.SetSimVarValue(name, 'number', want); } catch (e) { }
            if (--left > 0) setTimeout(tick, 100);
        };
        setTimeout(tick, 100);
    }

    /* The other pilot clicked here: this screen (or MFD half) now has their cursor. */
    static select(key, x) {
        const code = RemotePointer.screenCode(key, x);
        if (code) try { SimVar.SetSimVarValue('L:FSC_REMOTE_CURSOR', 'number', code); } catch (e) { }
    }

    /* Any press selects the screen, a drag too (it starts with one). Typed keys do not. */
    static selectBy(key, m) {
        if (m.k === 'press' && !Pointer.isKey(m) && !Pointer.isText(m)) RemotePointer.select(key, m.nx);
        else if (m.k === 'drag' && m.path && m.path.length) RemotePointer.select(key, m.path[0][1]);
    }

    _wantedStyle(x) {
        const key = this.key ? this.key() : '';
        const code = RemotePointer.screenCode(key, x);
        if (!code) return 'arrow';
        let selected = 0;
        try { selected = Math.round(SimVar.GetSimVarValue('L:FSC_REMOTE_CURSOR', 'number')); } catch (e) { }
        if (selected !== code) return 'arrow';
        // The A380's own cursors (two corners) on its displays, the A350's elsewhere.
        return RemotePointer.sideOf(code) + (code >= 800 ? '380' : '');
    }

    /**
     * @param {string} label name of the pilot the pointer belongs to
     * @param {number} x normalized [0..1] position inside the screen
     * @param {number} y normalized [0..1] position inside the screen
     * @param {string} [type] mousemove, mousedown, mouseup (clicks are animated)
     */
    update(label, x, y, type) {
        if (typeof x !== 'number' || typeof y !== 'number') return;

        const style = this._wantedStyle(x);
        if (this._el && (this._style !== style || (style.endsWith('380') && this._k !== RemotePointer.tune('L:FSC_CURSOR_SCALE', 1)))) {
            if (this._el.parentNode) this._el.parentNode.removeChild(this._el);
            this._el = null;
        }
        this._ensure(style);
        if (style === 'cpt380' || style === 'fo380') this._arrive(RemotePointer.screenCode(this.key ? this.key() : '', x));

        const r = this._root.getBoundingClientRect();
        this._el.style.left = Math.round(x * (r.width || 1)) + 'px';
        this._el.style.top = Math.round(y * (r.height || 1)) + 'px';
        this._el.style.display = 'block';

        if (label && this._label.textContent !== label) this._label.textContent = label;

        // The A380's cursor has no click ring: only the arrival circle.
        if ((type === 'mousedown' || type === 'mouseup' || type === 'click') && !style.endsWith('380')) this._pulse();

        if (this._hideTimer) clearTimeout(this._hideTimer);
        this._hideTimer = setTimeout(() => { this._el.style.display = 'none'; }, this._hideDelayMs);
    }

    hide() {
        if (this._hideTimer) clearTimeout(this._hideTimer);
        if (this._el) this._el.style.display = 'none';
    }

    _ensure(wanted) {
        if (this._el) return;

        const el = document.createElement('div');
        el.style.cssText = 'position:absolute;left:0;top:0;width:0;height:0;' +
            'display:none;pointer-events:none;z-index:2147483647;';

        const style = wanted || 'arrow';
        this._style = style;
        const c = 'rgb(239,220,86)';
        if (style === 'cpt') {
            // iniBuilds' captain cursor, its centre on the point
            const d = 'M1 2L48 50L95 2M1 124L48 76L95 124M48 58V68M43 63H53';
            el.innerHTML = '<svg width="96" height="126" viewBox="0 0 96 126" style="position:absolute;left:-48px;top:-63px;">' +
                '<path fill="none" stroke="#000" stroke-width="2.5" d="' + d + '"/>' +
                '<path fill="none" stroke="' + c + '" stroke-width="2" d="' + d + '"/></svg>';
        } else if (style === 'fo') {
            // iniBuilds' F/O cursor: the circle is a bordered div (an SVG <circle> is not drawn
            // on these screens), the cross a path like the captain's chevrons
            const d = 'M56 49V59M51 54H61';
            el.innerHTML = '<div style="position:absolute;left:-55px;top:-55px;width:106px;height:106px;border-radius:50%;' +
                'border:2px solid ' + c + ';box-shadow:0 0 0 1px #000, inset 0 0 0 1px #000;"></div>' +
                '<svg width="111" height="110" viewBox="0 0 111 110" style="position:absolute;left:-56px;top:-54px;">' +
                '<path fill="none" stroke="#000" stroke-width="2.5" d="' + d + '"/>' +
                '<path fill="none" stroke="' + c + '" stroke-width="2" d="' + d + '"/></svg>';
        } else if (style === 'cpt380' || style === 'fo380') {
            // iniBuilds' A380 cursor, measured 22 Dec 2026 from the aircraft's own: two right-angled
            // chevrons pointing at the point from above and below (their tips 0.19 of an arm away),
            // and a small cross on the point. The size can be tuned live (L:FSC_CURSOR_SCALE).
            const k = RemotePointer.tune('L:FSC_CURSOR_SCALE', 1);
            this._k = k;
            const a = 70 * k, t = 0.19 * a, e = 0.707 * a, h = Math.max(3, 0.06 * a);
            const w = Math.ceil(2 * e + 8), hh = Math.ceil(2 * (t + e) + 8), cx = w / 2, cy = hh / 2;
            const f = (n) => n.toFixed(1);
            // F/O: the same turned a quarter (L:FSC_CURSOR_FO_TURN 0 keeps it upright).
            const turn = style === 'fo380' && RemotePointer.tune('L:FSC_CURSOR_FO_TURN', 1) ? 90 : 0;
            const d = 'M' + f(cx - e) + ' ' + f(cy - t - e) + 'L' + f(cx) + ' ' + f(cy - t) + 'L' + f(cx + e) + ' ' + f(cy - t - e) +
                'M' + f(cx - e) + ' ' + f(cy + t + e) + 'L' + f(cx) + ' ' + f(cy + t) + 'L' + f(cx + e) + ' ' + f(cy + t + e) +
                'M' + f(cx - h) + ' ' + f(cy) + 'H' + f(cx + h) + 'M' + f(cx) + ' ' + f(cy - h) + 'V' + f(cy + h);
            el.innerHTML = '<svg width="' + w + '" height="' + hh + '" viewBox="0 0 ' + w + ' ' + hh + '" style="position:absolute;left:' +
                f(-cx) + 'px;top:' + f(-cy) + 'px;transform:rotate(' + turn + 'deg);">' +
                '<path fill="none" stroke="#000" stroke-width="2.5" d="' + d + '"/>' +
                '<path fill="none" stroke="' + c + '" stroke-width="2" d="' + d + '"/></svg>';
        } else
        // cursor arrow: dark outline + bright fill so it stays visible on any display
        el.innerHTML =
            '<svg width="26" height="26" viewBox="0 0 24 24" style="position:absolute;left:-3px;top:-2px;">' +
            '<path d="M4 2 L4 19 L8.6 14.6 L11.6 21.5 L14.2 20.3 L11.2 13.6 L17.4 13.2 Z" ' +
            'fill="#ffd640" stroke="#101010" stroke-width="1.6" stroke-linejoin="round"/>' +
            '</svg>';

        const ring = document.createElement('div');
        ring.style.cssText = 'position:absolute;left:-14px;top:-14px;width:28px;height:28px;' +
            'border-radius:50%;border:2px solid #ffd640;opacity:0;transform:scale(0.3);';

        const label = document.createElement('div');
        label.style.cssText = 'position:absolute;left:16px;top:16px;padding:1px 5px;white-space:nowrap;' +
            'border-radius:3px;background:rgba(0,0,0,0.65);color:#ffd640;font:11px/1.4 sans-serif;';

        el.appendChild(ring);
        el.appendChild(label);

        this._ring = ring;
        this._label = label;
        this._el = el;
        this._root.appendChild(el);
    }

    /* The A380's cursor plays its arrival only when it comes from another screen, not on every click.
     * The screen it last arrived on is kept in an L: variable: every display has its own page. */
    _arrive(code) {
        if (!code || RemotePointer._get('L:FSC_CURSOR_ARRIVED') === code) return;
        try { SimVar.SetSimVarValue('L:FSC_CURSOR_ARRIVED', 'number', code); } catch (e) { }
        const el = this._el, svg = el && el.firstChild;
        if (!svg || !svg.style) return;
        // As in the aircraft: a circle shrinks onto the point, then the cursor appears at once.
        // Sizes (in arms of the cursor) and time can be tuned live.
        const a = 70 * RemotePointer.tune('L:FSC_CURSOR_SCALE', 1);
        const from = a * RemotePointer.tune('L:FSC_CURSOR_RING_FROM', 4);
        const to = a * RemotePointer.tune('L:FSC_CURSOR_RING_TO', 0.5);
        const ms = RemotePointer.tune('L:FSC_CURSOR_RING_MS', 700);
        if (this._ringArrive && this._ringArrive.parentNode) this._ringArrive.parentNode.removeChild(this._ringArrive);
        const ring = document.createElement('div');
        const size = (d) => 'left:' + (-d / 2) + 'px;top:' + (-d / 2) + 'px;width:' + d + 'px;height:' + d + 'px;';
        ring.style.cssText = 'position:absolute;' + size(from) + 'border-radius:50%;border:2px solid rgb(239,220,86);' +
            'box-sizing:border-box;pointer-events:none;';
        el.appendChild(ring);
        this._ringArrive = ring;
        svg.style.display = 'none';
        const start = Date.now();
        const step = () => {
            const q = Math.min(1, (Date.now() - start) / Math.max(1, ms));
            const d = from + (to - from) * q;
            ring.style.left = (-d / 2) + 'px'; ring.style.top = (-d / 2) + 'px';
            ring.style.width = d + 'px'; ring.style.height = d + 'px';
            if (q < 1) { setTimeout(step, 16); return; }
            if (ring.parentNode) ring.parentNode.removeChild(ring);
            svg.style.display = '';
        };
        setTimeout(step, 16);
    }

    /* A live setting: an L: variable FS Copilot (or a test) can write; 0 or unset gives the default. */
    static tune(name, dflt) {
        const v = (() => { try { return SimVar.GetSimVarValue(name, 'number'); } catch (e) { return 0; } })();
        if (name === 'L:FSC_CURSOR_FO_TURN') return v === 2 ? 0 : 1;   // 0 unset: turned; 2: upright
        return v > 0 ? v : dflt;
    }

    /** Short click feedback: an expanding ring around the pointer. */
    _pulse() {
        const ring = this._ring;
        ring.style.transition = 'none';
        ring.style.transform = 'scale(0.3)';
        ring.style.opacity = '0.95';

        setTimeout(() => {
            ring.style.transition = 'transform 260ms ease-out, opacity 260ms ease-out';
            ring.style.transform = 'scale(1.6)';
            ring.style.opacity = '0';
        }, 16);
    }
}

class Hook {
    constructor(instrument) {
        const hookId = Math.floor(Math.random() * 100000);
        const id = instrument.instrumentIdentifier;
        // document.title = 'FS Copilot Hook - ' + id;
        SimVar.SetSimVarValue('L:FSC_HOOK', 'number', hookId);

        const bus = new Bus();

        // FS Copilot: per page identity. The aircraft uses the very same instrument identifier
        // ("WasmInstrument") for every display panel, so the panel name has to be part of the
        // address, otherwise DU2/DU4/DU6/DU7/DU8 cannot be told apart nor targeted individually.
        const panel = (typeof globalPanelData !== 'undefined' && globalPanelData && globalPanelData.sName)
            ? String(globalPanelData.sName)
            : String(document.title || '').split(' - ')[0];

        // Wasm displays carry their gauge name in the instrument url, e.g.
        // html_ui/Pages/VCockpit/Instruments/WasmInstrument/WasmInstrument.html
        //     ?wasm_module=SimObjects\Airplanes\inibuilds-a380\common\panel\inibuilds-A380.wasm&wasm_gauge=RUD
        const url = String(instrument.getAttribute('Url') || '');
        const gauge = String((url.match(/wasm_gauge=([^&]+)/i) || [])[1] || '');
        const module = String((url.match(/wasm_module=([^&]+)/i) || [])[1] || '').split(/[\\/]/).pop();
        // The A380's displays are called just DU, a name another aircraft could use too.
        const family = gauge === 'DU' && /^inibuilds-a380\.wasm$/i.test(module) ? 'DU_A380' : gauge;
        const guid = String(instrument.getAttribute('Guid') || '');

        // Creation time: panel names (VCockpit53) are not stable across reloads or add-ons, so the
        // host app derives the display order from this timestamp instead (same clock for every page).
        const created = Date.now();

        // e.g. "VCockpit92:WasmInstrument:RUD"
        const screen = [panel, id, gauge].filter(p => !!p).join(':');

        // Accepts an exact screen address, a bare instrument identifier, the gauge name, or "*".
        const matches = (target) => !target || target === '*' || target === screen || target === id ||
            (!!gauge && target === gauge);

        // Screens whose pointer is shared session wide (pushed by the host app once the aircraft
        // profile is loaded): {"type":"screens","list":["VCockpit53", ...],"clicks":false}.
        const config = window.fscScreens || (window.fscScreens = {keys: [], clicks: false});

        const isShared = () => {
            if (!config.keys || !config.keys.length) return false;

            const address = screen.toLowerCase();
            for (let i = 0; i < config.keys.length; i++) {
                const key = String(config.keys[i] || '').toLowerCase();
                if (key && address.indexOf(key) >= 0) return true;
            }
            return false;
        };

        // The comm bus payload is carried through a fixed 512 byte WASM buffer (str_msg),
        // anything longer is dropped on the way to the host app.
        const send = (msg) => {
            if (JSON.stringify(msg).length < 500) {
                bus.send(msg);
                return;
            }

            msg.detail = String(msg.detail || '').slice(0, 120);
            msg.title = String(msg.title || '').slice(0, 24);
            if (JSON.stringify(msg).length < 500) {
                bus.send(msg);
                return;
            }

            msg.detail = String(msg.detail).slice(0, 64);
            msg.title = String(msg.title).slice(0, 12);
            bus.send(msg);
        };

        // One channel per document, shared by every hook in it.
        if (!window.fscChannel) window.fscChannel = new Channel();
        const channel = window.fscChannel;
        this.key = Channel.keyFor(instrument);
        if (/^iniEfbA350(V2_|\|)/.test(this.key)) Hook.catchEfb();
        // A380 tablets and OIS: typing and pages only, its failures are not shared yet.
        if (/^iniEfbA380(Ext|Int)_/.test(this.key)) Hook.catchEfb(true);
        this._announce(instrument, channel);

        this._pointerMode = false;
        this._pointerOwner = false;
        channel.addEventListener('message', (msg) => {
            if (!msg) return;
            if (msg.t === 'config') {
                if (msg.seat === 'cpt' || msg.seat === 'fo') window.__fscSeat = msg.seat;
                window.__fscLoopback = msg.loopback === true;
                this._configure(msg.pointer || [], instrument, channel);
                if (msg.seat && /^iniEfbA350V2_/.test(this.key)) this._setSeat(instrument, channel, msg.seat);
                if (/^iniEfbA350V2_/.test(this.key)) this._syncFailures(instrument, channel);
            } else if (msg.t === 'state') {
                this._sync = msg.sync;
                this._role = msg.role;
                window.__fscSync = msg.sync;
                window.__fscRole = msg.role;
                if (this._pointerOwner && window.fscPointer) window.fscPointer.updateState(msg.sync, msg.role);
            } else if (msg.t === 'failure') {
                if (this._onPeerFailure) this._onPeerFailure(msg);
            } else if (msg.t === 'efbpage') {
                if (this._onPeerPage && msg.key === this.key) this._onPeerPage(msg.page, !!msg.beat);
            } else if (msg.t === 'pointer') {
                if (this._pointerOwner && window.fscPointer && msg.msg) window.fscPointer.replay(msg.msg);
            }
        });
        channel.addEventListener('close', (info) => {
            if (this._pointerOwner && window.fscPointer) {
                window.fscPointer.linkClosed(!!info && info.deliberate === true);
            }
        });

        if (!window.fscStatsTimer) {
            window.fscStatsTimer = setInterval(() => {
                const report = {t: 'stats', link: channel.stats()};
                if (window.fscPointer) {
                    report.key = window.fscPointer.key;
                    report.pointer = window.fscPointer.stats();
                }
                channel.send(report);
            }, 60000);
        }

        const interact = instrument.onInteractionEvent;
        instrument.onInteractionEvent = (_args) => {
            interact.call(instrument, _args);
            if (SimVar.GetSimVarValue('L:FSC_HOOK', 'number') != hookId) return;
            bus.send({type: 'hevent', name: _args[0]});
        }

        /* FS Copilot: pointer (mousemove/mousedown/mouseup) bridge for DU style screens.
           Unlike the original implementation this runs for non-interactive instruments too,
           because displays like e.g. WasmInstrument panels never set isInteractive. */
        const events = new HtmlEvents(instrument, screen);
        events.capturePointer = isShared();

        const pointer = new RemotePointer(instrument);
        pointer.key = () => this.key;
        this._glass = !!gauge;
        if (this._glass && /^DU_A350/.test(String(gauge))) RemotePointer.parkOther(false);
        if (this._glass && family === 'DU_A380') RemotePointer.parkOther(true);
        this._remote = pointer;
        this._logNo = 0;

        /* Click queue test: once the app's list is complete this display gets its own key. */
        const numberKey = (list) => {
            const key = Channel.numberedKey(family, screen, list);
            if (!key || key === this.key) return;
            if (this._pointerMode) this._configure([], instrument, channel);
            this.key = key;
            console.log('[FsCopilot] [Hook] ' + screen + ' is ' + key);
            this._announce(instrument, channel);
        };

        events.addEventListener('emit', ev => {
            // On a queued display only the moving arrow still uses the old path.
            if (this._pointerMode && !(this._glass && ev.type === 'mousemove')) return;
            bus.send({
                type: 'interact',
                instrument: screen,
                event: ev.type,
                id: ev.id,
                value: ev.value,
                x: ev.x,
                y: ev.y
            });
        });

        // Discovery mode: report what this instrument/page looks like, so the host app can
        // address the right screen (DU2, DU4, ...) and know its size/origin.
        const info = () => {
            const d = events.describe();
            const r = d.rect;

            // Fields the simulator exposes for this panel: helps to find a stable display id.
            const keys = (typeof globalPanelData !== 'undefined' && globalPanelData)
                ? Object.keys(globalPanelData).join(',')
                : '';

            const cfg = (typeof globalPanelData !== 'undefined' && globalPanelData && globalPanelData.sConfigFile)
                ? String(globalPanelData.sConfigFile).split('\\').pop()
                : '';

            send({
                type: 'screen',
                action: 'info',
                instrument: screen,
                title: String(document.title || ''),
                gauge: gauge,
                wasm: module,
                guid: guid,
                t: created,
                w: r[2],
                h: r[3],
                elements: d.elements,
                interactive: !!instrument.isInteractive,
                detail: ('page=' + d.page[0] + 'x' + d.page[1] + (cfg ? ' cfg=' + cfg : '')).slice(0, 120),
                keys: keys.slice(0, 96)
            });
        };

        // the panel is not laid out right after the instrument has been created
        setTimeout(info, 3000);

        // Hovering a display in the cockpit tells the host app which screen the pilot is pointing at
        // (the simulator dispatches mouseenter on the instrument, see OnMouseEnter in VCockpit.js):
        // that is how a display can be labelled without trusting the panel number.
        instrument.addEventListener('mouseenter', () => send({
            type: 'screen',
            action: 'focus',
            instrument: screen,
            title: String(document.title || ''),
            t: created
        }));

        bus.addEventListener('message', msg => {
            if (msg.type === 'screens') {
                config.keys = Array.isArray(msg.list) ? msg.list : [];
                config.clicks = msg.clicks === true;
                events.capturePointer = isShared();
                numberKey(config.keys);
                return;
            }

            if (msg.type === 'interact') {
                // An instrument opted in to pointer sync is off the element-name path both ways.
                if (this._pointerMode) {
                    // Draw the arrow only: a stray move must not reach a display mid-press.
                    if (this._glass && msg.event === 'mousemove' && matches(msg.instrument)) {
                        pointer.update(msg.from || 'Co-pilot', msg.x, msg.y, msg.event);
                    }
                    return;
                }
                if (!matches(msg.instrument)) return;

                // Glass displays (a Wasm gauge) never accept a replayed click: the simulator
                // generates mouseup/click itself from the shared press. Guarded here as well so an
                // older peer build cannot inject them either.
                const glass = !!gauge;
                if (glass && !config.clicks && (msg.event === 'mouseup' || msg.event === 'click')) {
                    console.log(`[FsCopilot] [Hook] ${msg.event} ignored for glass display ${screen}`);
                    return;
                }

                const byPoint = typeof msg.x === 'number' && typeof msg.y === 'number' &&
                    (msg.event === 'mousemove' || msg.event === 'mousedown' || msg.event === 'mouseup' || msg.event === 'click');

                if (byPoint) {
                    pointer.update(msg.from || 'Co-pilot', msg.x, msg.y, msg.event);
                    events.dispatchAt(msg.event, msg.x, msg.y);
                }
                else events.dispatch(msg.event, msg.id, msg.value);
                return;
            }

            if (msg.type !== 'screen') return;
            if (!matches(msg.instrument)) return;

            switch (msg.action) {
                case 'info':
                    info();
                    break;

                case 'probe': {
                    const hit = events.hitTest(msg.x, msg.y);
                    send({
                        type: 'screen',
                        action: 'hit',
                        instrument: screen,
                        x: hit.x,
                        y: hit.y,
                        detail: hit.tag +
                            (hit.cls ? '.' + String(hit.cls).slice(0, 40) : '') +
                            ' px=' + hit.px + ',' + hit.py +
                            ' rect=' + hit.rect.join(',') +
                            (hit.text ? ' text="' + hit.text + '"' : '')
                    });
                    break;
                }

                case 'move':
                case 'click': {
                    const el = events.dispatchAt(msg.action === 'click' ? 'mouseup' : 'mousemove', msg.x, msg.y);
                    const hit = events.hitTest(msg.x, msg.y);
                    send({
                        type: 'screen',
                        action: msg.action === 'click' ? 'clicked' : 'moved',
                        instrument: screen,
                        x: hit.x,
                        y: hit.y,
                        detail: el.tagName + ' px=' + hit.px + ',' + hit.py + ' rect=' + hit.rect.join(',')
                    });
                    break;
                }
            }
        });
    }

    /* An instrument not laid out yet measures as zero, so retry until it answers. */
    _announce(instrument, channel) {
        const measure = () => {
            try {
                const r = instrument.getBoundingClientRect();
                if (r && r.width > 0) return [Math.round(r.width), Math.round(r.height)];
            } catch (e) { /* not laid out */ }
            return null;
        };

        const rect = measure();
        channel.hello(this.key, rect ? {rect: rect} : null);
        if (rect) return;

        let tries = 0;
        const timer = setInterval(() => {
            const late = measure();
            if (late) {
                channel.hello(this.key, {rect: late});
                console.log('[FsCopilot] [Hook] ' + this.key + ' measured late: ' +
                    late[0] + 'x' + late[1] + ' after ' + (tries + 1) + 's');
            }
            if (late || ++tries >= 60) clearInterval(timer);
        }, 1000);
    }

    /* Stats messages are written to the app's log as they are, which makes it the click record:
     * the 'sent' lines of one pilot must match the 'replayed' lines of the other. */
    _logClick(channel, what, m) {
        const p = m.k === 'drag' ? m.path[0] : null;
        const e = m.k === 'drag' ? m.path[m.path.length - 1] : null;
        channel.send({t: 'stats', click: what, n: ++this._logNo, key: m.key, k: m.k,
            at: p ? [p[1], p[2]] : [m.nx, m.ny], to: e ? [e[1], e[2]] : [m.ux, m.uy],
            hold: m.hold, x: m.x || '', time: new Date().toISOString()});
    }

    /* Tablet: tells A350Keys whether a text field has the focus, so typed keys are shared only
     * while the pilot types into the tablet, and logs it, so both pilots' logs can be compared. */
    _watchFields(channel) {
        let on = null;
        const check = () => {
            const el = Pointer.textField(document.activeElement);
            const now = !!el;
            if (now === on) return;
            on = now;
            if (this._keyLink) this._keyLink.field(now);
            channel.send({t: 'stats', efbField: now ? 'focused' : 'none', key: this.key,
                tag: el ? el.tagName + ':' + (el.type || '') : '', time: new Date().toISOString()});
        };
        // focusout fires before the next element has the focus: look once things have settled.
        const later = () => setTimeout(check, 0);
        document.addEventListener('focusin', later, true);
        document.addEventListener('focusout', later, true);
        const timer = setInterval(check, 500);   // a field closed by the page itself sends no event
        this._unwatch = () => {
            document.removeEventListener('focusin', later, true);
            document.removeEventListener('focusout', later, true);
            clearInterval(timer);
        };
    }

    /* Tablet pages: each tablet tells the other PC which page it shows. When the other pilot's
     * tablet went to another page and this one did not follow (a lost click), this one goes there
     * too, once clicks have settled, so a click still on its way never lands on a different page.
     * The pilot in control also repeats its page every 10 s, which settles a tie. */
    _followPages(instrument, channel) {
        const QUIET = 1500, OWN = 3000, BEAT = 10000;
        const log = (what, extra) => channel.send(Object.assign({t: 'stats', efbPage: what, key: this.key,
            time: new Date().toISOString()}, extra || {}));
        // Tablets: the object with navigateTo and its page. OIS: an object whose page holds one of
        // the EFB's page names and can be set.
        const pages = () => typeof EEfbPages !== 'undefined' && EEfbPages ? Object.values(EEfbPages) : [];
        const find = () => Hook.caught('efb') || Hook.search(instrument, (o) => {
            const p = o.page;
            if (!p || typeof p !== 'object' || typeof p.get !== 'function' || typeof p.sub !== 'function') return false;
            if (typeof o.navigateTo === 'function') return true;
            return typeof p.set === 'function' && pages().indexOf(p.get()) >= 0;
        });
        const go = (page) => typeof efb.navigateTo === 'function' ? efb.navigateTo(page)
            : typeof efb.setPage === 'function' ? efb.setPage(page) : efb.page.set(page);

        // Settings only exists on the tablet of the pilot's own preferred seat: never followed,
        // never announced, and a tablet showing it is left there.
        const own = (page) => typeof EEfbPages !== 'undefined' && !!EEfbPages && page === EEfbPages.SETTINGS;
        let efb = null, peer = null, peerAt = 0, localAt = 0, applying = null, timer = null;
        const apply = () => {
            timer = null;
            if (!efb || peer === null) return;
            const now = Date.now();
            const wait = Math.max(QUIET - (now - (this._pointerAt || 0)), OWN - (now - localAt));
            if (wait > 0) { timer = setTimeout(apply, wait + 50); return; }
            if (localAt > peerAt) return;            // this pilot moved since: theirs goes across
            const cur = efb.page.get();
            if (cur === peer || own(cur) || own(peer)) return;
            applying = peer;
            try { go(peer); } catch (e) { applying = null; log('failed', {error: String(e)}); return; }
            log('followed', {from: cur, to: peer});
        };
        this._onPeerPage = (page, beat) => {
            if (typeof page !== 'string' || !page || own(page)) return;
            if (beat && this._role === 'master') return;
            peer = page;
            peerAt = Date.now();
            if (!timer) timer = setTimeout(apply, QUIET);
        };
        const start = () => {
            efb.page.sub((v) => {
                if (v === applying) { applying = null; return; }
                localAt = Date.now();
                if (!own(v)) channel.send({t: 'efbpage', key: this.key, page: v});
            });
            setInterval(() => {
                if (this._sync === 'live' && this._role === 'master' && !own(efb.page.get()))
                    channel.send({t: 'efbpage', key: this.key, page: efb.page.get(), beat: true});
            }, BEAT);
            log('found', {page: efb.page.get(), how: typeof efb.navigateTo === 'function' ? 'navigateTo'
                : typeof efb.setPage === 'function' ? 'setPage' : 'page.set', settingsPage: typeof EEfbPages !== 'undefined' && EEfbPages ? EEfbPages.SETTINGS : null});
        };
        let tries = 0;
        const look = setInterval(() => {
            try { efb = find(); } catch (e) { efb = null; }
            if (efb) { clearInterval(look); start(); }
            else if (++tries === 60) log('not found yet, waiting for a click on this tablet');
        }, 1000);
    }

    /* The EFB renders its parts and keeps no reference to them, so they cannot be searched for.
     * Instead some of their methods, ones the EFB calls by name, are wrapped: the first call tells
     * which object it is. Wrapped once per window, as early as the hook starts. */
    static catchEfb(pagesOnly) {
        if (window.__fscCatch) return;
        const caught = window.__fscCatch = {};
        const grab = (get, slot, methods, getters) => {
            let cls = null;
            try { cls = get(); } catch (e) { cls = null; }
            if (!cls || !cls.prototype) return;
            const proto = cls.prototype;
            for (const m of methods) {
                const f = proto[m];
                if (typeof f !== 'function' || f.__fsc) continue;
                const w = function () { if (!caught[slot]) caught[slot] = this; return f.apply(this, arguments); };
                w.__fsc = true;
                proto[m] = w;
            }
            for (const g of getters || []) {
                const d = Object.getOwnPropertyDescriptor(proto, g);
                if (!d || typeof d.get !== 'function' || d.get.__fsc) continue;
                const get0 = d.get;
                const w = function () { if (!caught[slot]) caught[slot] = this; return get0.call(this); };
                w.__fsc = true;
                Object.defineProperty(proto, g, Object.assign({}, d, {get: w}));
            }
        };
        // Tablets: navigateTo, goBack. OIS: setPage, getPageName. Both read side.
        grab(() => EFB, 'efb', ['navigateTo', 'goBack', 'updateInputsVirtualKeyboard', 'closeVirtualKeyboard',
            'setPage', 'getPageName', 'hideOSK'], ['side']);
        if (pagesOnly) return;
        // Random failures: drawn only on the pilot in control's aircraft while in a session.
        try {
            const proto = FailureManagerController.prototype, draw = proto.startRandomDynamicFailure;
            if (typeof draw === 'function' && !draw.__fscDraw) {
                const w = function () {
                    if (window.__fscSync === 'live' && window.__fscRole !== 'master') return;
                    return draw.apply(this, arguments);
                };
                w.__fscDraw = true;
                proto.startRandomDynamicFailure = w;
            }
        } catch (e) { /* no failure manager in this EFB */ }
        grab(() => FailureManagerController, 'failures',
            ['sendToWasm', 'start', 'reset', 'isActive', 'getMode', 'getCanBeStarted', 'getArmedIds', 'startRandomDynamicFailure', 'hasList']);
        grab(() => EFBSettings, 'settings', ['getPreferredSeat', 'setPreferredSeat', 'updateAutoBrightness']);
    }

    static caught(slot) { return (window.__fscCatch && window.__fscCatch[slot]) || null; }

    /* Looks through the instrument's objects (not the page's elements) for the first that passes. */
    static search(root, test) {
        const seen = new Set();
        const queue = [[root, 0]];
        while (queue.length && seen.size < 30000) {
            const [o, d] = queue.shift();
            if (!o || typeof o !== 'object' || seen.has(o)) continue;
            seen.add(o);
            if (typeof Node !== 'undefined' && o instanceof Node) continue;
            try { if (test(o)) return o; } catch (e) { /* a getter that throws */ }
            if (d >= 8) continue;
            let keys;
            try { keys = Object.keys(o); } catch (e) { continue; }
            for (const k of keys) {
                let v;
                try { v = o[k]; } catch (e) { continue; }
                if (v && typeof v === 'object') queue.push([v, d + 1]);
            }
        }
        return null;
    }

    /* A350 EFB: the pilot's seat (chosen in the app) set on the EFB's own preferred-seat option,
     * the way its settings page does it. */
    _setSeat(instrument, channel, seat) {
        if (seat !== 'cpt' && seat !== 'fo') return;
        this._seatWanted = seat;
        if (this._seatTimer) { if (this._seatAttempt) this._seatAttempt(); return; }
        const log = (what, extra) => channel.send(Object.assign({t: 'stats', efbSeat: what, key: this.key,
            seat: this._seatWanted, time: new Date().toISOString()}, extra || {}));
        const shared = () => typeof SharedSettings !== 'undefined' && typeof ESharedSettingKey !== 'undefined';
        let tries = 0, steady = false;
        const attempt = () => {
            const want = this._seatWanted;
            // The settings component when caught (it also updates what its page shows), else the
            // setting itself, which is all its setter writes besides.
            const opts = Hook.caught('settings');
            let cur;
            try {
                cur = opts && typeof opts.getPreferredSeat === 'function' ? opts.getPreferredSeat()
                    : shared() ? SharedSettings.get(ESharedSettingKey.PREFERRED_SEAT) : undefined;
            } catch (e) { cur = undefined; }
            if (cur === undefined) {
                if (++tries >= 30) { clearInterval(this._seatTimer); this._seatTimer = null; log('not found'); }
                return;
            }
            if (!steady) {
                // Found: keep checking every 5 s, so a seat changed in the EFB is put back.
                steady = true;
                clearInterval(this._seatTimer);
                this._seatTimer = setInterval(attempt, 5000);
            }
            if ((want === 'fo') === (cur === 'fo')) {
                if (this._seatLogged !== want) { this._seatLogged = want; log('already set', {current: cur}); }
                return;
            }
            this._seatLogged = want;
            const value = want === 'fo' ? 'fo'
                : (typeof SEAT_VALUES !== 'undefined' && SEAT_VALUES && SEAT_VALUES.cpt) || 'cpt';
            try {
                if (opts && typeof opts.setPreferredSeat === 'function') {
                    opts.setPreferredSeat(value);
                } else {
                    if (shared()) SharedSettings.set(ESharedSettingKey.PREFERRED_SEAT, value);
                    SimVar.SetSimVarValue('L:INI_PREFERRED_SEAT', 'Number', want === 'fo' ? 1 : 0);
                }
                log('set', {from: cur, to: value, how: opts ? 'settings' : 'shared setting'});
            } catch (e) { log('failed', {error: String(e)}); }
        };
        this._seatAttempt = attempt;
        this._seatTimer = setInterval(attempt, 2000);
        attempt();
    }

    /* A350 failures. The tablet's failure manager starts and resets every failure (by hand, instant
     * or drawn at random) with one call to the aircraft: FAILURE_MANAGER_TOGGLE_FAILURE {id,
     * shouldFail}. That call goes to the other PC, which makes the same call. The pilot in control
     * also sends its active failures every 10 s, so a pilot who joins catches up; that list only
     * adds, a reset travels as its own call. Random failures are drawn only on the pilot in
     * control's aircraft, or each PC would draw its own. */
    _syncFailures(instrument, channel) {
        if (this._failStarted) return;
        this._failStarted = true;
        const EVENT = 'FAILURE_MANAGER_TOGGLE_FAILURE';
        const log = (what, extra) => channel.send(Object.assign({t: 'stats', efbFailure: what, key: this.key,
            time: new Date().toISOString()}, extra || {}));
        const C = window.Coherent;
        if (!C || typeof C.call !== 'function') { log('no coherent'); return; }

        // One wrapper per window; each hook in it listens.
        if (!C.call.__fscOriginal) {
            const original = C.call;
            const wrapped = function (method, event, payload) {
                if (event === EVENT && typeof payload === 'string') {
                    window.__fscWasmMethod = method;
                    if (!window.__fscFailApplying) {
                        try {
                            const p = JSON.parse(payload);
                            if (p && p.id !== undefined)
                                (window.__fscFailOut || []).forEach(fn => { try { fn(p.id, !!p.shouldFail); } catch (e) {} });
                        } catch (e) {}
                    }
                }
                return original.apply(this, arguments);
            };
            wrapped.__fscOriginal = original;
            C.call = wrapped;
        }
        window.__fscFailOut = window.__fscFailOut || [];
        window.__fscFailOut.push((id, fail) => {
            this._failLocalAt = Date.now();
            const live = this._sync === 'live';
            if (live) channel.send({t: 'failure', id: JSON.stringify(id), fail: fail});
            log((fail ? 'started here' : 'reset here') + (live ? ', sent' : ', no session'), {id: id});
        });

        let ctl = null;
        const find = () => {
            if (ctl) return ctl;
            const c = Hook.caught('failures');
            if (c && typeof c.sendToWasm === 'function' && c.active instanceof Map) ctl = c;
            if (ctl && !ctl.__fscFound) { ctl.__fscFound = true; log('found'); }
            return ctl;
        };

        const apply = (id, fail) => {
            const c = find();
            if (c) {
                const active = c.isActive(id);
                if (!!active.get() === fail) return false;
                window.__fscFailApplying = true;
                try { c.sendToWasm(EVENT, {id: id, shouldFail: fail}); }
                finally { window.__fscFailApplying = false; }
                active.set(fail);
                if (!fail && typeof EFailureMode !== 'undefined') c.getMode(id).set(EFailureMode.DISABLED);
                return true;
            }
            // No failure manager found: the same call, straight to the aircraft.
            const method = window.__fscWasmMethod
                || (typeof ECoherentMethods !== 'undefined' && ECoherentMethods.COMM_BUS_WASM_CALLBACK);
            if (!method) { log('cannot apply', {id: id}); return false; }
            this._failApplied = this._failApplied || new Set();
            const k = JSON.stringify(id);
            if (this._failApplied.has(k) === fail) return false;
            if (fail) this._failApplied.add(k); else this._failApplied.delete(k);
            window.__fscFailApplying = true;
            try { C.call.__fscOriginal.call(C, method, EVENT, JSON.stringify({id: id, shouldFail: fail})); }
            finally { window.__fscFailApplying = false; }
            return true;
        };

        const parse = (v) => { try { return JSON.parse(v); } catch (e) { return undefined; } };
        this._onPeerFailure = (msg) => {
            if (typeof msg.id === 'string') {
                const id = parse(msg.id);
                if (id === undefined) return;
                if (apply(id, !!msg.fail)) log(msg.fail ? 'started from the other pilot' : 'reset from the other pilot', {id: id});
            } else if (Array.isArray(msg.list)) {
                // A change made here a moment ago may not have reached the other PC yet.
                if (Date.now() - (this._failLocalAt || 0) < 5000) return;
                for (const v of msg.list) {
                    const id = parse(v);
                    if (id !== undefined && apply(id, true)) log('started to match the pilot in control', {id: id});
                }
            }
        };

        let tries = 0;
        const timer = setInterval(() => {
            const c = find();
            if (!c && ++tries === 60) log('failure manager not caught yet: failures go straight to the aircraft');
            if (!c || this._sync !== 'live' || this._role !== 'master') return;
            const list = [];
            for (const [id, subject] of c.active) if (subject && subject.get()) list.push(JSON.stringify(id));
            if (list.length) channel.send({t: 'failure', list: list});
        }, 10000);
        find();
    }

    /* The app filters the same way, or a panel captures gestures the app then drops. */
    _configure(pointerKeys, instrument, channel) {
        const id = this.key.split('|')[0];
        const want = pointerKeys.indexOf(this.key) >= 0 || pointerKeys.indexOf(id) >= 0;
        if (want && !this._pointerMode) {
            if (window.fscPointer && window.fscPointer.key !== this.key) {
                // One pointer instrument per document: the first to opt in wins.
                console.warn('[FsCopilot] [Hook] Pointer already owned by ' + window.fscPointer.key +
                    '; ' + this.key + ' stays in events mode');
                return;
            }
            if (!window.fscPointer) {
                window.fscPointer = new Pointer(instrument, this.key, this._glass);
                window.fscPointer.onCapture((m) => {
                    this._pointerAt = Date.now();
                    if (this._glass && m.k === 'press' && !Pointer.isKey(m)) RemotePointer.rememberOwn();
                    // Test mode only: this PC's own MFD click selects the screen for the mirrored cursor.
                    // A380: each pilot has a whole MFD, so the replay (on the other MFD) selects it; selecting
                    // here too would move the cursor away and back with every click.
                    if (window.__fscLoopback && this._glass && !/^DU_A380/.test(String(this.key))) RemotePointer.selectBy(this.key, m);
                    channel.send({t: 'pointer', msg: m});
                    this._logClick(channel, 'sent', m);
                });
                window.fscPointer.onReplay((m) => {
                    this._pointerAt = Date.now();
                    this._logClick(channel, 'replayed', m);
                    if (this._glass) RemotePointer.selectBy(this.key, m);
                    if (this._glass && (m.k === 'press' || m.k === 'drag') && !Pointer.isKey(m)) RemotePointer.restoreOwn();
                    if (this._glass && this._remote && m.k === 'press' && !Pointer.isKey(m)) {
                        this._remote.update('', m.nx, m.ny, 'mousedown');
                    }
                });
                // The tablets (iniEfbA350V2_*) and the OIS screens (iniEfbA350|cpt, |fo) are web
                // pages with their own text fields: their keys travel as text and are typed into the
                // field at the same place on the other side, never pressed on the cockpit keyboard.
                const tablet = /^iniEfbA350(V2_|\|)|^iniEfbA380(Ext|Int)_/.test(this.key);
                if (this._glass || tablet) {
                    this._keyLink = new KeyLink(this.key, (side, key) => {
                        if (!window.fscPointer) return;
                        if (tablet) window.fscPointer.captureText(key);
                        else window.fscPointer.captureKey(side, key);
                    });
                    window.fscPointer.useKeys(this._keyLink);
                    if (tablet) this._watchFields(channel);
                    if (tablet) this._followPages(instrument, channel);
                }
                this._pointerOwner = true;
            }
            this._pointerMode = true;
            console.log('[FsCopilot] [Hook] Pointer mode on for ' + this.key);
        } else if (!want && this._pointerMode) {
            this._pointerMode = false;
            if (this._pointerOwner && window.fscPointer) {
                window.fscPointer.stop();
                window.fscPointer = null;
                if (this._keyLink) { this._keyLink.stop(); this._keyLink = null; }
                if (this._unwatch) { this._unwatch(); this._unwatch = null; }
                this._pointerOwner = false;
            }
            console.log('[FsCopilot] [Hook] Pointer mode off for ' + this.key + '; events mode restored');
        }
    }
}
