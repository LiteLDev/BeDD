// WebSocket protocol tests against a running BeDD game (Node 24, no dependencies):
//   node --test tests/ws/
// The game is found through its discovery file, %LOCALAPPDATA%\BeDD\run\<pid>.json (root: env
// BEDD_HOME): env BEDD_PID picks one, else the newest file of a live process. Without a running
// game every test is skipped.
import { describe, it, before } from 'node:test';
import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import fs from 'node:fs';
import net from 'node:net';
import path from 'node:path';

function runDir() {
  const home = process.env.BEDD_HOME || path.join(process.env.LOCALAPPDATA || '', 'BeDD');
  return path.join(home, 'run');
}

function alive(pid) {
  try {
    process.kill(pid, 0);
    return true;
  } catch (e) {
    return e.code === 'EPERM';
  }
}

function findEndpoint() {
  const dir = runDir();
  if (!fs.existsSync(dir)) return null;
  const wanted = process.env.BEDD_PID ? `${process.env.BEDD_PID}.json` : null;
  const files = fs
    .readdirSync(dir)
    .filter((f) => f.endsWith('.json') && (!wanted || f === wanted))
    .map((f) => path.join(dir, f))
    .sort((a, b) => fs.statSync(b).mtimeMs - fs.statSync(a).mtimeMs);
  for (const file of files) {
    try {
      const ep = JSON.parse(fs.readFileSync(file, 'utf8'));
      if (ep.protocol === 2 && alive(ep.pid)) return ep;
    } catch {
      // being written, or not ours
    }
  }
  return null;
}

const ep = findEndpoint();
const skip = ep ? false : 'no running BeDD game (no discovery file of a live process)';
const isClient = ep?.kind === 'client';

// A connection with request/reply by id, and the binary messages it received.
class Client {
  constructor(ws) {
    this.ws = ws;
    this.nextId = 1;
    this.pending = new Map();
    this.binary = [];
    this.binaryWaiters = [];
    ws.binaryType = 'arraybuffer';
    this.closed = new Promise((resolve) => ws.addEventListener('close', (e) => resolve({ code: e.code, reason: e.reason })));
    ws.addEventListener('message', (e) => {
      if (typeof e.data === 'string') {
        const reply = JSON.parse(e.data);
        const p = this.pending.get(reply.id);
        if (p) {
          this.pending.delete(reply.id);
          p(reply);
        }
      } else {
        this.binary.push(Buffer.from(e.data));
        for (const w of this.binaryWaiters.splice(0)) w();
      }
    });
  }

  static open(url = `${ep.url}?token=${ep.token}`) {
    return new Promise((resolve, reject) => {
      const ws = new WebSocket(url);
      const c = new Client(ws);
      ws.addEventListener('open', () => resolve(c), { once: true });
      ws.addEventListener('error', () => reject(new Error('websocket error')), { once: true });
    });
  }

  request(body, timeoutMs = 15000) {
    const id = this.nextId++;
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error(`no reply to ${JSON.stringify(body)}`)), timeoutMs);
      this.pending.set(id, (r) => {
        clearTimeout(timer);
        resolve(r);
      });
      this.ws.send(JSON.stringify({ id, ...body }));
    });
  }

  async nextBinary(timeoutMs = 10000) {
    const deadline = Date.now() + timeoutMs;
    while (this.binary.length === 0) {
      if (Date.now() > deadline) throw new Error('no binary message');
      await new Promise((resolve) => {
        const t = setTimeout(resolve, 200);
        this.binaryWaiters.push(() => {
          clearTimeout(t);
          resolve();
        });
      });
    }
    return this.binary.shift();
  }

  close() {
    this.ws.close();
    return this.closed;
  }
}

// A hand-made upgrade request: the HTTP status line and headers of the answer.
function rawUpgrade({ target = '/v1', headers = {} } = {}) {
  const { port } = new URL(ep.url);
  return new Promise((resolve, reject) => {
    const sock = net.connect(Number(port), '127.0.0.1');
    let buf = '';
    sock.setEncoding('latin1');
    sock.on('error', reject);
    sock.on('data', (d) => {
      buf += d;
      const end = buf.indexOf('\r\n\r\n');
      if (end < 0) return;
      const [status, ...lines] = buf.slice(0, end).split('\r\n');
      const h = {};
      for (const l of lines) {
        const i = l.indexOf(':');
        h[l.slice(0, i).trim().toLowerCase()] = l.slice(i + 1).trim();
      }
      sock.destroy();
      resolve({ status: Number(status.split(' ')[1]), headers: h });
    });
    const all = {
      Host: `127.0.0.1:${port}`,
      Upgrade: 'websocket',
      Connection: 'Upgrade',
      'Sec-WebSocket-Key': Buffer.from('0123456789abcdef').toString('base64'),
      'Sec-WebSocket-Version': '13',
      ...headers,
    };
    sock.write(`GET ${target} HTTP/1.1\r\n${Object.entries(all).map(([k, v]) => `${k}: ${v}`).join('\r\n')}\r\n\r\n`);
  });
}

describe('BeDD WebSocket protocol', { skip }, () => {
  before(() => {
    assert.match(ep.url, /^ws:\/\/127\.0\.0\.1:\d+\/v1$/);
    assert.match(ep.token, /^[0-9a-f]{64}$/);
  });

  it('discovery file has the contract fields', () => {
    for (const k of ['protocol', 'kind', 'pid', 'url', 'token', 'instance', 'instanceDir', 'label', 'modVersion', 'startedAt'])
      assert.ok(k in ep, `missing ${k}`);
    assert.ok(['client', 'server'].includes(ep.kind));
  });

  it('upgrades with the token in the query', async () => {
    const r = await rawUpgrade({ target: `/v1?token=${ep.token}` });
    assert.equal(r.status, 101);
    const key = Buffer.from('0123456789abcdef').toString('base64');
    const accept = crypto.createHash('sha1').update(key + '258EAFA5-E914-47DA-95CA-C5AB0DC85B11').digest('base64');
    assert.equal(r.headers['sec-websocket-accept'], accept);
  });

  it('upgrades with the token in an Authorization header', async () => {
    const r = await rawUpgrade({ headers: { Authorization: `Bearer ${ep.token}` } });
    assert.equal(r.status, 101);
  });

  it('answers 401 without a token or with a wrong one', async () => {
    assert.equal((await rawUpgrade()).status, 401);
    assert.equal((await rawUpgrade({ target: `/v1?token=${'0'.repeat(64)}` })).status, 401);
    assert.equal((await rawUpgrade({ headers: { Authorization: 'Bearer nope' } })).status, 401);
  });

  it('answers 403 to a request with an Origin header', async () => {
    const r = await rawUpgrade({ target: `/v1?token=${ep.token}`, headers: { Origin: 'http://example.com' } });
    assert.equal(r.status, 403);
  });

  it('answers 404 off /v1', async () => {
    assert.equal((await rawUpgrade({ target: `/v2?token=${ep.token}` })).status, 404);
  });

  it('ping: protocol 2 and the modes', async () => {
    const c = await Client.open();
    try {
      const r = await c.request({ op: 'ping' });
      assert.equal(r.ok, true);
      assert.equal(r.id, 1);
      assert.equal(r.protocol, 2);
      assert.equal(r.pid, ep.pid);
      if (isClient) {
        assert.equal(r.defaultMode, 'bedboo');
        assert.deepEqual(r.modes.bedboo, ['world', 'look', 'input', 'slot', 'action', 'button', 'settings', 'send', 'stack', 'timescale', 'join', 'tap', 'dig']);
        assert.deepEqual(r.modes.input, ['key', 'text', 'mouse', 'raw', 'release', 'flush', 'focus', 'window', 'screenshot']);
        assert.deepEqual(r.modes.ui, ['ui', 'oreui']);
        assert.ok('hwnd' in r);
      }
    } finally {
      await c.close();
    }
  });

  it('screenshot: compact defaults to a single copy of the image', { skip: !isClient }, async () => {
    const c = await Client.open();
    try {
      for (const compact of [undefined, true, false]) {
        const r = await c.request({ op: 'screenshot', maxWidth: 64, compact });
        assert.equal(r.ok, true, r.error);
        assert.ok(r.data.length > 0);
        assert.equal(Buffer.from(r.data, 'base64').length, r.bytes);
        if (compact === false) assert.equal(r.base64, r.data);
        else assert.ok(!('base64' in r));
      }
    } finally {
      await c.close();
    }
  });

  it('errors keep the envelope', async () => {
    const c = await Client.open();
    try {
      const r = await c.request({ op: 'no-such-op' });
      assert.equal(r.ok, false);
      assert.equal(r.id, 1);
      assert.match(r.error, /unknown op/);
      c.ws.send('not json');
      // Not JSON: an error reply without an id; the connection stays usable.
      const next = await c.request({ op: 'ping' });
      assert.equal(next.ok, true);
    } finally {
      await c.close();
    }
  });

  it('serves several connections at once, each in order', async () => {
    const clients = await Promise.all([1, 2, 3, 4].map(() => Client.open()));
    try {
      const replies = await Promise.all(clients.flatMap((c) => [c.request({ op: 'ping' }), c.request({ op: 'state' })]));
      for (const r of replies) assert.equal(r.ok, true);
      const state = await clients[0].request({ op: 'state' });
      assert.ok(state.clients >= 4, `clients ${state.clients}`);
    } finally {
      await Promise.all(clients.map((c) => c.close()));
    }
  });

  it('refuses an oversize message (close 1009)', async () => {
    const c = await Client.open();
    c.ws.send('x'.repeat(16 * 1024 * 1024 + 1));
    const { code } = await c.closed;
    assert.equal(code, 1009);
  });

  it('tap: subscribe gives binary frames starting with HELLO', { skip: !isClient }, async () => {
    const c = await Client.open();
    try {
      const status = await c.request({ op: 'tap' });
      if (!status.ok) {
        assert.equal(status.code, 'disabled');
        assert.equal(status.key, 'tap');
        return;
      }
      const r = await c.request({ op: 'tap', action: 'subscribe' });
      assert.equal(r.ok, true, JSON.stringify(r));
      const second = await Client.open();
      try {
        const busy = await second.request({ op: 'tap', action: 'subscribe' });
        assert.equal(busy.code, 'busy');
      } finally {
        await second.close();
      }
      const frame = await c.nextBinary();
      const len = frame.readUInt32LE(0);
      assert.equal(len, frame.length - 4);
      assert.equal(frame[4], 4); // MARKER
      const hello = JSON.parse(frame.subarray(24).toString('utf8'));
      assert.equal(hello.m, 'HELLO');
      assert.equal(hello.pid, ep.pid);
      const begin = JSON.parse((await c.nextBinary()).subarray(24).toString('utf8'));
      assert.equal(begin.m, 'REPLAY_BEGIN');
      // Requests still work on the subscribed connection.
      assert.equal((await c.request({ op: 'ping' })).ok, true);
    } finally {
      await c.close();
    }
    // The tap is free again.
    const again = await Client.open();
    try {
      let r;
      for (let i = 0; i < 20; i++) {
        r = await again.request({ op: 'tap' });
        if (!r.subscribed) break;
        await new Promise((res) => setTimeout(res, 100));
      }
      assert.equal(r.subscribed, false);
    } finally {
      await again.close();
    }
  });

  it('key: rejects out-of-range, non-integer, and mouse-button vks', { skip: !isClient }, async () => {
    const c = await Client.open();
    try {
      for (const vk of [0, -1, 255, 256, 4294967361, 1, 2, 4, 5, 6]) {
        const r = await c.request({ op: 'key', vk });
        assert.equal(r.ok, false, JSON.stringify(r));
        assert.match(r.error, /bad vk/);
      }
      const nonInt = await c.request({ op: 'key', vk: 'E' });
      assert.equal(nonInt.ok, false, JSON.stringify(nonInt));
      assert.match(nonInt.error, /integer/);
    } finally {
      await c.close();
    }
  });

  it('a closed connection releases the keys it held', { skip: !isClient }, async () => {
    const vk = 0x4a; // J: does nothing on the title screen or in a world
    const a = await Client.open();
    const down = await a.request({ op: 'key', key: 'J', action: 'down' });
    assert.equal(down.ok, true, JSON.stringify(down));
    const watcher = await Client.open();
    try {
      let s = await watcher.request({ op: 'state' });
      const held = s.held.find((h) => h.vk === vk);
      assert.ok(held, `J not held: ${JSON.stringify(s.held)}`);
      await a.close();
      for (let i = 0; i < 30; i++) {
        s = await watcher.request({ op: 'state' });
        if (!s.held.some((h) => h.vk === vk)) break;
        await new Promise((res) => setTimeout(res, 100));
      }
      assert.ok(!s.held.some((h) => h.vk === vk), `J still held: ${JSON.stringify(s.held)}`);
    } finally {
      await watcher.close();
    }
  });
  it('ui: a text view whose refs work from another connection', { skip: !isClient }, async () => {
    const a = await Client.open();
    let view;
    try {
      const r = await a.request({ op: 'ui' });
      assert.equal(r.ok, true, JSON.stringify(r));
      assert.equal(typeof r.view, 'string');
      assert.match(r.view, /^screen \S+/);
      view = r.view;
    } finally {
      await a.close();
    }
    const ref = view.match(/\[(e\d+)\]/)?.[1];
    const b = await Client.open();
    try {
      if (ref) {
        // Read-only: the ref, from a connection that never read the view.
        const r = await b.request({ op: 'ui', ref, detail: true });
        assert.equal(r.ok, true, JSON.stringify(r));
        assert.equal(r.node.ref, ref);
      }
      const stale = await b.request({ op: 'ui', action: 'click', ref: 'e999999' });
      assert.equal(stale.ok, false);
      assert.equal(stale.code, 'stale_ref');
      const json = await b.request({ op: 'ui', format: 'json', maxNodes: 5 });
      assert.equal(json.ok, true, JSON.stringify(json));
      assert.equal(typeof json.nodes, 'object');
    } finally {
      await b.close();
    }
  });
  it('ui: format json honours find, keeping the ancestors of each match', { skip: !isClient }, async () => {
    const c = await Client.open();
    try {
      const none = await c.request({ op: 'ui', format: 'json', find: 'no control is called this 9f1c' });
      assert.equal(none.ok, true, JSON.stringify(none));
      assert.deepEqual(none.roots, []);
      assert.equal(Object.keys(none.nodes).length, 0);
      const all = await c.request({ op: 'ui', format: 'json' });
      const named = Object.values(all.nodes).find((n) => n.text && n.text.length > 2);
      if (!named) return;
      const found = await c.request({ op: 'ui', format: 'json', find: named.text });
      assert.equal(found.ok, true, JSON.stringify(found));
      const nodes = Object.values(found.nodes);
      assert.ok(nodes.length <= Object.keys(all.nodes).length);
      assert.ok(nodes.some((n) => n.text === named.text));
      for (const n of nodes) if (n.parent) assert.ok(found.nodes[n.parent], `parent ${n.parent} of ${n.ref} kept`);
    } finally {
      await c.close();
    }
  });
  it('ui: revisions and since answer only what changed', { skip: !isClient }, async () => {
    const c = await Client.open();
    try {
      const first = await c.request({ op: 'ui' });
      assert.equal(first.ok, true, JSON.stringify(first));
      assert.match(first.revision, /^r\d+$/);
      const same = await c.request({ op: 'ui', since: first.revision });
      assert.equal(same.ok, true, JSON.stringify(same));
      assert.equal(same.full, false);
      assert.match(same.revision, /^r\d+$/);
      assert.notEqual(same.revision, first.revision);
      if (same.changed) assert.match(same.diff, /^[+~-] /m);
      else assert.equal(same.diff, undefined);
      const latest = await c.request({ op: 'ui', since: 'latest' });
      assert.equal(latest.full, false, JSON.stringify(latest));
      const gone = await c.request({ op: 'ui', since: 'r0' });
      assert.equal(gone.full, true);
      assert.equal(typeof gone.view, 'string');
      const bad = await c.request({ op: 'ui', since: 12 });
      assert.equal(bad.code, 'bad_args');
    } finally {
      await c.close();
    }
  });
  it('ui: zero observation leaves a targeted mouse move unverified', { skip: !isClient }, async (t) => {
    const c = await Client.open();
    try {
      const tree = await c.request({ op: 'ui', format: 'json' });
      assert.equal(tree.ok, true, JSON.stringify(tree));
      const target = Object.values(tree.nodes).find(({ source, state, bounds: b }) =>
        source.kind !== 'oreui' && state.visible && b.w > 0 && b.h > 0 &&
        b.x + b.w / 2 >= 1 && b.x + b.w / 2 < tree.client.w - 1 &&
        b.y + b.h / 2 >= 1 && b.y + b.h / 2 < tree.client.h - 1);
      if (!target) return t.skip('no visible control in the window');
      const r = await c.request({ op: 'mouse', action: 'move', ref: target.ref, observeMs: 0 });
      assert.equal(r.ok, true, JSON.stringify(r));
      assert.equal(r.ref, target.ref);
      assert.equal(r.outcome, 'unverified');
      assert.equal(r.changed, false);
      assert.equal(r.target, null);
      for (const field of ['screen', 'revision', 'view', 'diff']) assert.equal(r[field], undefined);
    } finally {
      await c.close();
    }
  });
  it('ping lists features; world takes fields', { skip: !isClient }, async () => {
    const c = await Client.open();
    try {
      const p = await c.request({ op: 'ping' });
      for (const f of ['steps', 'wait', 'uiSince', 'uiFind', 'worldFields', 'worldTarget', 'inputUntil', 'dig']) assert.ok(p.features.includes(f), f);
      const w = await c.request({ op: 'world', fields: ['inLevel', 'topScreen', 'player.eye'] });
      if (w.code === 'disabled') return;
      assert.equal(w.ok, true, JSON.stringify(w));
      // player is null outside a world, else only its eye.
      assert.deepEqual(Object.keys(w).filter((k) => k !== 'id').sort(), ['inLevel', 'ok', 'player', 'topScreen']);
      if (w.player) assert.deepEqual(Object.keys(w.player), ['eye']);
      const bad = await c.request({ op: 'world', fields: ['nope'] });
      assert.equal(bad.code, 'bad_args');
    } finally {
      await c.close();
    }
  });
  it('steps: checks every step first, runs in order, stops at a failure, observes', { skip: !isClient }, async () => {
    const c = await Client.open();
    try {
      const nothing = await c.request({ op: 'steps', steps: [{ op: 'flush' }, { op: 'world' }] });
      assert.equal(nothing.ok, false);
      assert.equal(nothing.code, 'bad_args');
      assert.equal(nothing.failedStep, 1);
      assert.equal(nothing.executed, 0);
      const nested = await c.request({ op: 'steps', steps: [{ op: 'steps', steps: [{ op: 'flush' }] }] });
      assert.equal(nested.code, 'bad_args');
      const two = await c.request({ op: 'steps', steps: [{ op: 'flush' }, { op: 'wait', until: { ms: 30 } }], observe: { ui: {} } });
      assert.equal(two.ok, true, JSON.stringify(two));
      assert.equal(two.executed, 2);
      assert.equal(two.results.length, 2);
      assert.ok(two.results[1].waitedMs >= 30);
      assert.equal(typeof two.observation.ui, 'object');
      const stop = await c.request({
        op: 'steps',
        steps: [{ op: 'ui', action: 'click', find: 'no control is called this 9f1c' }, { op: 'flush' }],
      });
      assert.equal(stop.ok, false);
      assert.equal(stop.code, 'not_found');
      assert.equal(stop.failedStep, 0);
      assert.equal(stop.executed, 1);
    } finally {
      await c.close();
    }
  });
  it('wait: holds until the conditions hold, or times out with what it saw', { skip: !isClient }, async () => {
    const c = await Client.open();
    try {
      const t0 = Date.now();
      const slept = await c.request({ op: 'wait', until: { ms: 100 } });
      assert.equal(slept.ok, true, JSON.stringify(slept));
      assert.ok(Date.now() - t0 >= 90);
      const never = await c.request({ op: 'wait', until: { ui: { find: 'no control is called this 9f1c' } }, timeoutMs: 300 });
      assert.equal(never.ok, false);
      assert.equal(never.code, 'timeout');
      assert.equal(typeof never.last, 'object');
      const absent = await c.request({ op: 'wait', until: { ui: { find: 'no control is called this 9f1c', present: false } }, timeoutMs: 3000 });
      assert.equal(absent.ok, true, JSON.stringify(absent));
      const unknown = await c.request({ op: 'wait', until: { soon: true } });
      assert.equal(unknown.code, 'bad_args');
    } finally {
      await c.close();
    }
  });
  it('world: the player carries what it holds and what the crosshair is on', { skip: !isClient }, async () => {
    const c = await Client.open();
    try {
      const w = await c.request({ op: 'world' });
      if (w.code === 'disabled' || !w.player) return;
      assert.ok('heldItem' in w.player && 'target' in w.player, JSON.stringify(w.player));
      if (w.player.heldItem) assert.equal(typeof w.player.heldItem.name, 'string');
      if (w.player.target) assert.ok(['block', 'entity'].includes(w.player.target.type));
    } finally {
      await c.close();
    }
  });
  it('input until and dig: checked arguments, and a short walk that stops by itself', { skip: !isClient }, async () => {
    const c = await Client.open();
    try {
      const both = await c.request({ op: 'input', move: { z: 1 }, until: { ticks: 2 }, ttlMs: 100 });
      assert.ok(['bad_args', 'disabled'].includes(both.code), JSON.stringify(both));
      const badUntil = await c.request({ op: 'input', move: { z: 1 }, until: { soon: 1 } });
      assert.ok(['bad_args', 'disabled'].includes(badUntil.code), JSON.stringify(badUntil));
      const badBlock = await c.request({ op: 'dig', block: { x: 1.5, y: 2, z: 3 } });
      assert.ok(['bad_args', 'disabled'].includes(badBlock.code), JSON.stringify(badBlock));
      const w = await c.request({ op: 'world' });
      if (!w.player || w.showingMenu || !w.mouseGrabbed) return; // a walk needs the world in front
      const walk = await c.request({ op: 'input', until: { ticks: 4 }, timeoutMs: 3000 });
      assert.equal(walk.ok, true, JSON.stringify(walk));
      assert.equal(walk.reached, true);
      assert.ok(walk.ticks >= 4);
      const after = await c.request({ op: 'input' });
      assert.equal(after.active, false);
    } finally {
      await c.close();
    }
  });
  it('ui: an action by find names its target, or refuses', { skip: !isClient }, async () => {
    const c = await Client.open();
    try {
      const none = await c.request({ op: 'ui', action: 'click', find: 'no control is called this 9f1c' });
      assert.equal(none.ok, false);
      assert.equal(none.code, 'not_found');
      const empty = await c.request({ op: 'ui', action: 'scroll', find: '' });
      assert.equal(empty.code, 'bad_args');
      const neither = await c.request({ op: 'ui', action: 'click' });
      assert.equal(neither.code, 'bad_request');
    } finally {
      await c.close();
    }
  });
});
