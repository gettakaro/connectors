import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { describe, expect, it } from 'vitest';
import { Bridge, type TakaroSink } from '../bridge.js';
import { BanManager } from '../dune/bans.js';
import { FileBanStore } from '../dune/banStore.js';
import type { GameEventType, WsMessage } from '../takaro/protocol.js';
import { harness } from './helpers.js';

function tmpFile(content?: string): string {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'dune-bans-'));
  const file = path.join(dir, 'bans.json');
  if (content !== undefined) fs.writeFileSync(file, content);
  return file;
}

function manager(file: string): BanManager {
  return new BanManager({ store: new FileBanStore(file), kick: async () => true });
}

describe('events and the Takaro account', () => {
  function sink(state: { configured: boolean; identified: boolean }, wire: [GameEventType, unknown][]): TakaroSink {
    return {
      send: () => state.identified,
      sendGameEvent: (type, data) => (state.identified ? (wire.push([type, data]), true) : false),
      identified: () => state.identified,
      configured: () => state.configured,
    };
  }

  it('drops events while no registration token is set, so a later token does not receive them', async () => {
    const h = await harness();
    const state = { configured: false, identified: false };
    const wire: [GameEventType, unknown][] = [];
    const bridge = new Bridge({ adapter: h.adapter, takaro: sink(state, wire) });
    bridge.emit('chat-message', { player: { gameId: 'A', name: 'A' }, msg: 'before-token' });
    expect(bridge.pending()).toHaveLength(0);

    state.configured = true;
    state.identified = true;
    await bridge.onTakaroUp();
    expect(wire).toEqual([]);
    expect(bridge.outage().droppedUnconfigured).toBe(1);
  });

  it('a changed account drops the queue and the online set; a plain reconnect keeps them', async () => {
    const h = await harness();
    const state = { configured: true, identified: true };
    const wire: [GameEventType, unknown][] = [];
    const player = { gameId: 'A', name: 'A' };
    const bridge = new Bridge({ adapter: h.adapter, takaro: sink(state, wire), currentOnline: () => [player] });
    bridge.emit('player-connected', { player });
    expect(bridge.onlinePlayers()).toHaveLength(1);

    // Plain outage: the queued chat line reaches the same account afterwards.
    state.identified = false;
    bridge.onTakaroDown();
    bridge.emit('chat-message', { player, msg: 'same-account' });
    state.identified = true;
    await bridge.onTakaroUp();
    expect(wire.map(([t, d]) => (t === 'chat-message' ? (d as { msg: string }).msg : t))).toContain('same-account');

    // Account change during an outage: the queued line is gone and the new account is told who is online.
    state.identified = false;
    bridge.onTakaroDown();
    bridge.emit('chat-message', { player, msg: 'for-old-account' });
    wire.length = 0;
    bridge.resetAccount();
    expect(bridge.pending()).toHaveLength(0);
    expect(bridge.onlinePlayers()).toHaveLength(0);
    state.identified = true;
    await bridge.onTakaroUp();
    expect(wire.some(([t, d]) => t === 'chat-message' && (d as { msg: string }).msg === 'for-old-account')).toBe(false);
    expect(wire.filter(([t]) => t === 'player-connected')).toHaveLength(1);
  });
});

describe('ban dates on the wire', () => {
  async function request(action: string, args: Record<string, unknown>) {
    const h = await harness({ players: [] });
    const sent: WsMessage[] = [];
    const bridge = new Bridge({ adapter: h.adapter, takaro: { send: (m) => (sent.push(m), true), sendGameEvent: () => true } });
    const reply = await bridge.handleRequest({ type: 'request', requestId: 'r1', payload: { action, args: JSON.stringify(args) } } as WsMessage);
    return { reply, h };
  }

  it('an unparseable expiresAt answers invalid_args and bans nobody', async () => {
    const { reply, h } = await request('banPlayer', { gameId: 'X1', reason: null, expiresAt: 'garbage' });
    expect(JSON.stringify(reply)).toMatch(/invalid_args|not a date/);
    expect(h.bans.all()).toEqual([]);
  });

  it('a past expiresAt bans nobody; year 3021 still bans', async () => {
    const past = await request('banPlayer', { gameId: 'X2', expiresAt: '2020-01-01T00:00:00Z' });
    expect(past.h.bans.all()).toEqual([]);
    const far = await request('banPlayer', { gameId: 'X3', expiresAt: '3021-01-01T00:00:00.000Z' });
    expect(far.h.bans.all()).toMatchObject([{ gameId: 'X3', expiresAt: '3021-01-01T00:00:00.000Z' }]);
  });
});

describe('the ban file', () => {
  it('a corrupt file is copied aside, never lost, and listBans fails until it is restored', () => {
    const original = '[{"gameId":"A","expiresAt":""},';
    const file = tmpFile(original);
    const bans = manager(file);
    bans.add('B', null, null);
    const copies = fs.readdirSync(path.dirname(file)).filter((n) => n.includes('.unreadable-'));
    expect(copies).toHaveLength(1);
    expect(fs.readFileSync(path.join(path.dirname(file), copies[0]), 'utf8')).toBe(original);
    expect(() => bans.list()).toThrow(/could not be read/);

    fs.writeFileSync(file, JSON.stringify([{ gameId: 'A', expiresAt: '' }, { gameId: 'B', expiresAt: '' }]));
    fs.unlinkSync(path.join(path.dirname(file), copies[0]));
    expect(bans.list().map((b) => b.player.gameId)).toEqual(['A', 'B']);
  });

  it('an entry written by hand with expiresAt null is a permanent ban, not dropped', () => {
    const file = tmpFile(JSON.stringify([{ gameId: 'A', expiresAt: null }]));
    const bans = manager(file);
    expect(bans.list()).toMatchObject([{ player: { gameId: 'A' }, expiresAt: null }]);
    bans.add('B', null, null);
    expect(JSON.parse(fs.readFileSync(file, 'utf8')).map((b: { gameId: string }) => b.gameId)).toEqual(['A', 'B']);
  });

  it('a failed save answers an error and leaves the list unchanged', async () => {
    const h = await harness({ players: [] });
    const failing = new BanManager({
      store: { load: () => [], save: () => { throw new Error('EROFS: read-only file system'); } },
      kick: async () => true,
    });
    (h.adapter as unknown as { options: { bans: BanManager } }).options.bans = failing;
    await expect(h.adapter.handleAction('banPlayer', { gameId: 'X4', expiresAt: null })).rejects.toThrow(/could not be saved/);
    expect(failing.all()).toEqual([]);
  });

  it('an unreadable file refuses ban and unban instead of writing the stale list over it', () => {
    let fail = false;
    let saved = 0;
    const bans = new BanManager({
      store: {
        load: () => {
          if (fail) throw new Error('EACCES');
          return [{ gameId: 'A', expiresAt: '' }];
        },
        save: () => { saved += 1; },
      },
      kick: async () => true,
    });
    fail = true;
    expect(() => bans.add('B', null, null)).toThrow(/could not be read/);
    expect(() => bans.remove('A')).toThrow(/could not be read/);
    expect(saved).toBe(0);
  });
});
