/*
 iniBuilds jetways (the "iniB Jetways" tablet app) for FS Copilot.

 iniBuilds airports with dual jetways run a scenery module that answers on the CommBus:
   JetwayDataRequest  -> JetwayDataResponse {jetway_data:[{index, anim_stage, connected_door_interactive_point, ...}]}
   JetwaySummonRequest {jetway_index, target_index}   moves a jetway to a door, or back when it is connected
   JetwayAnimUpdate   {jetway_index, anim_stage}      sent while a jetway moves (0 idle ... 6 connected)

 This only reports the jetways to the app and moves one when the app asks: it never opens the tablet.
 One instrument instance (the elected leader) does it.

 Bus protocol (type 'jw'), each message fits the 512-byte bus:
   app -> js: {op:'get'} | {op:'summon', i, d}
   js -> app: {op:'hello', v} | {op:'state', j:[[index, stage, door], ...]} | {op:'log', m}

 Coherent GT is Chrome 49: no optional chaining, no ??, no class fields.
*/
const FSC_JW_VERSION = 1;
const FSC_JW_BEAT_MS = 2000;
const FSC_JW_STALE_S = 6;
const FSC_JW_POLL_MS = 5000;

class FscJetways {
    constructor(bus) {
        this.bus = bus;
        this.id = Math.floor(Math.random() * 1000000) + 1;
        this.leader = false;
        this.listener = null;
        this.last = '';
        this.stages = {};
        this.doors = {};
        this.seen = false;      // the airport has iniBuilds jetways

        bus.addEventListener('message', msg => {
            try { this.onMessage(msg); } catch (e) { this.log('message error: ' + e); }
        });
        setInterval(() => {
            try { this.elect(); } catch (e) { console.error('[FsCopilot] [Jetways] elect', e); }
        }, FSC_JW_BEAT_MS);
        setInterval(() => {
            try { if (this.leader) this.request(); } catch (e) { }
        }, FSC_JW_POLL_MS);
    }

    now() { return (Date.now() / 1000) % 100000; }

    elect() {
        const leader = SimVar.GetSimVarValue('L:FSC_JW_LEADER', 'number');
        const beat = SimVar.GetSimVarValue('L:FSC_JW_BEAT', 'number');
        const now = this.now();
        if (leader === this.id) {
            SimVar.SetSimVarValue('L:FSC_JW_BEAT', 'number', now);
            if (!this.leader) this.becomeLeader();
            return;
        }
        this.leader = false;
        if (!leader || now - beat > FSC_JW_STALE_S || now < beat) {
            SimVar.SetSimVarValue('L:FSC_JW_LEADER', 'number', this.id);
            SimVar.SetSimVarValue('L:FSC_JW_BEAT', 'number', now);
        }
    }

    becomeLeader() {
        this.leader = true;
        if (!this.listener) {
            try {
                this.listener = RegisterCommBusListener(() => { });
                this.listener.on('JetwayDataResponse', data => this.onData(data));
                this.listener.on('JetwayAnimUpdate', data => this.onAnim(data));
            } catch (e) {
                this.listener = null;
                this.log('cannot listen to the jetways: ' + e);
            }
        }
        this.last = '';
        this.send({op: 'hello', v: FSC_JW_VERSION});
        this.request();
    }

    request() {
        if (!this.listener) return;
        try { this.listener.callWasm('JetwayDataRequest', ''); } catch (e) { }
    }

    onData(data) {
        if (!this.leader) return;
        let resp;
        try { resp = JSON.parse(data); } catch (e) { return; }
        const list = (resp && resp.jetway_data) || [];
        if (!this.seen) {
            this.seen = true;
            this.log('jetway data: ' + String(data).slice(0, 300));
        }
        for (let k = 0; k < list.length; k++) {
            const jw = list[k];
            if (typeof jw.index === 'undefined' || jw.index === 99) continue;
            this.stages[jw.index] = jw.anim_stage || 0;
            const door = jw.connected_door_interactive_point;
            this.doors[jw.index] = typeof door === 'number' ? door : -1;
        }
        this.report();
    }

    onAnim(data) {
        if (!this.leader) return;
        let resp;
        try { resp = JSON.parse(data); } catch (e) { return; }
        if (!resp || typeof resp.jetway_index === 'undefined') return;
        this.stages[resp.jetway_index] = resp.anim_stage || 0;
        if (typeof this.doors[resp.jetway_index] === 'undefined') this.doors[resp.jetway_index] = -1;
        this.report();
        this.request();     // the door it goes to
    }

    report() {
        const j = [];
        for (const k in this.stages) j.push([Number(k), this.stages[k], this.doors[k]]);
        const text = JSON.stringify(j);
        if (text === this.last) return;
        this.last = text;
        this.send({op: 'state', j: j});
    }

    onMessage(msg) {
        if (!msg || msg.type !== 'jw' || !this.leader) return;
        if (msg.op === 'get') {
            this.last = '';
            this.request();
            this.report();
        } else if (msg.op === 'summon' && this.listener) {
            this.listener.callWasm('JetwaySummonRequest', JSON.stringify({jetway_index: msg.i, target_index: msg.d}));
            this.log('summon jetway ' + msg.i + ' door ' + msg.d);
            setTimeout(() => this.request(), 1000);
        }
    }

    log(m) {
        console.log('[FsCopilot] [Jetways] ' + m);
        this.send({op: 'log', m: String(m).slice(0, 380)});
    }

    send(data) {
        try { this.bus.send(Object.assign({type: 'jw'}, data)); }
        catch (e) { console.error('[FsCopilot] [Jetways] send', e); }
    }
}
