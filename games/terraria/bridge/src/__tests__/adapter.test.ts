import assert from 'node:assert/strict';
import { test } from 'node:test';
import { ActionError, readBanExpiry, TerrariaAdapter, type TShockApi } from '../terraria/adapter.js';
import type { TShockBan } from '../tshock/client.js';

class FakeTShock implements TShockApi {
  rawCommands: string[] = [];
  broadcasts: string[] = [];
  bans: TShockBan[] = [{ name: 'BadPlayer', ip: '10.0.0.1', reason: 'test' }];

  async testToken() {
    return { success: true, rawResult: 'ok' };
  }

  async status() {
    return { name: 'Terraria', port: 7777, playercount: 1 };
  }

  async players() {
    return [
      {
        gameId: 'guide-user',
        name: 'Guide',
        platformId: 'terraria:guide-user',
        ip: '127.0.0.1',
        group: 'default',
        active: true,
        state: 10,
        team: 1,
      },
    ];
  }

  async broadcast(message: string) {
    this.broadcasts.push(message);
    return { success: true, rawResult: message };
  }

  async rawCommand(command: string) {
    this.rawCommands.push(command);
    return { success: true, rawResult: `ran ${command}` };
  }

  async createBan(input: { name?: string; ip?: string; reason?: string }) {
    this.bans.push({ name: input.name || '', ip: input.ip || '', reason: input.reason || '' });
    return { success: true, rawResult: 'ban created' };
  }

  async destroyBan() {
    return { success: true, rawResult: 'ban removed' };
  }

  async listBans() {
    return this.bans;
  }

  async shutdown() {
    return { success: true, rawResult: 'shutdown' };
  }
}

test('maps TShock players to Takaro player DTOs and resolves identities', async () => {
  const tshock = new FakeTShock();
  const adapter = new TerrariaAdapter(tshock, {
    commandAllowlistExact: ['help'],
    commandAllowlistPrefixes: ['say'],
    enableShutdown: false,
  });

  assert.deepEqual(await adapter.handleAction('getPlayers', {}), [
    {
      gameId: 'guide-user',
      name: 'Guide',
      platformId: 'terraria:guide-user',
      ip: '127.0.0.1',
      group: 'default',
      active: true,
      state: 10,
      team: 1,
    },
  ]);
  assert.equal((await adapter.handleAction('getPlayer', { gameId: 'guide-user' }) as { name: string }).name, 'Guide');
  assert.equal(await adapter.handleAction('getPlayer', { gameId: 'missing' }), null);
});

test('returns schema-compatible fallbacks for constrained Terraria gaps', async () => {
  const adapter = new TerrariaAdapter(new FakeTShock(), {
    commandAllowlistExact: ['help'],
    commandAllowlistPrefixes: [],
    enableShutdown: false,
  });

  assert.deepEqual(await adapter.handleAction('listEntities', {}), []);
  assert.deepEqual(await adapter.handleAction('listLocations', {}), []);
  assert.deepEqual(await adapter.handleAction('getMapInfo', {}), {
    enabled: false,
    mapBlockSize: 0,
    maxZoom: 0,
    mapSizeX: 0,
    mapSizeY: 0,
    mapSizeZ: 0,
  });
});

test('reads plugin-backed player location from TShock raw command output', async () => {
  const tshock = new FakeTShock();
  tshock.rawCommand = async (command: string) => {
    tshock.rawCommands.push(command);
    return { success: true, rawResult: 'TAKARO_POSITION {"x":123.5,"y":456.25,"z":0}' };
  };
  const adapter = new TerrariaAdapter(tshock, {
    commandAllowlistExact: [],
    commandAllowlistPrefixes: [],
    enableShutdown: false,
  });

  assert.deepEqual(await adapter.handleAction('getPlayerLocation', { player: { name: 'Guide' } }), {
    x: 123.5,
    y: 456.25,
    z: 0,
  });
  assert.deepEqual(tshock.rawCommands, ['/takaropos "Guide"']);
});

test('reads one complete position snapshot from the TShock plugin', async () => {
  const tshock = new FakeTShock();
  tshock.rawCommand = async (command: string) => {
    tshock.rawCommands.push(command);
    return {
      success: true,
      rawResult: 'TAKARO_POSITIONS {"positions":[{"gameId":"Guide","position":{"x":123.5,"y":456.25,"z":0}}]}',
    };
  };
  const adapter = new TerrariaAdapter(tshock, {
    commandAllowlistExact: [], commandAllowlistPrefixes: [], enableShutdown: false,
  });

  const snapshot = await adapter.getPlayerPositions();
  assert.deepEqual(tshock.rawCommands, ['/takaroposall']);
  assert.deepEqual(snapshot.positions, [{ gameId: 'Guide', position: { x: 123.5, y: 456.25, z: 0 } }]);
  assert.ok(Number.isFinite(Date.parse(snapshot.timestamp)));
});

test('rejects incomplete, duplicate, or oversized position snapshots', async () => {
  const tshock = new FakeTShock();
  const adapter = new TerrariaAdapter(tshock, {
    commandAllowlistExact: [], commandAllowlistPrefixes: [], enableShutdown: false,
  });
  for (const positions of [
    [{ gameId: 'Guide', position: { x: 1, y: 2 } }],
    [{ gameId: 'Guide', position: { x: 1, y: 2, z: 0 } }, { gameId: 'Guide', position: { x: 3, y: 4, z: 0 } }],
    Array.from({ length: 1001 }, (_, index) => ({ gameId: `p${index}`, position: { x: 1, y: 2, z: 0 } })),
  ]) {
    tshock.rawCommand = async () => ({ success: true, rawResult: `TAKARO_POSITIONS ${JSON.stringify({ positions })}` });
    await assert.rejects(adapter.getPlayerPositions());
  }
});

test('a player the plugin cannot find has no location', async () => {
  const tshock = new FakeTShock();
  tshock.rawCommand = async (command: string) => {
    tshock.rawCommands.push(command);
    return { success: true, rawResult: 'Invalid player!' };
  };
  const adapter = new TerrariaAdapter(tshock, {
    commandAllowlistExact: [],
    commandAllowlistPrefixes: [],
    enableShutdown: false,
  });

  assert.equal(await adapter.handleAction('getPlayerLocation', { player: { name: 'Gone' } }), null);
});

function inventoryAdapter(rawResult: string, success = true) {
  const tshock = new FakeTShock();
  tshock.rawCommand = async (command: string) => {
    tshock.rawCommands.push(command);
    return { success, rawResult };
  };
  const adapter = new TerrariaAdapter(tshock, {
    commandAllowlistExact: [],
    commandAllowlistPrefixes: [],
    enableShutdown: false,
  });
  return { tshock, adapter };
}

test('reads plugin-backed player inventory from TShock raw command output', async () => {
  const { tshock, adapter } = inventoryAdapter(
    'TAKARO_INVENTORY {"items":[{"code":"3506","name":"Copper Coin","amount":42,"quality":""},{"code":"29","name":"Life Crystal","amount":3,"quality":""}]}',
  );

  assert.deepEqual(await adapter.handleAction('getPlayerInventory', { player: { name: 'Guide' } }), [
    { code: '3506', name: 'Copper Coin', amount: 42, quality: '' },
    { code: '29', name: 'Life Crystal', amount: 3, quality: '' },
  ]);
  assert.deepEqual(tshock.rawCommands, ['/takaroinv "Guide"']);
});

test('returns an empty inventory array for an empty, absent, or failed marker', async () => {
  const empty = inventoryAdapter('TAKARO_INVENTORY {"items":[]}');
  assert.deepEqual(await empty.adapter.handleAction('getPlayerInventory', { player: { name: 'Guide' } }), []);

  const absent = inventoryAdapter('Invalid command.');
  assert.deepEqual(await absent.adapter.handleAction('getPlayerInventory', { player: { name: 'Guide' } }), []);

  const notFound = inventoryAdapter("No player found matching 'Ghost'.");
  assert.deepEqual(await notFound.adapter.handleAction('getPlayerInventory', { player: { name: 'Ghost' } }), []);

  const ambiguous = inventoryAdapter("Multiple players found matching 'G'.");
  assert.deepEqual(await ambiguous.adapter.handleAction('getPlayerInventory', { player: { name: 'G' } }), []);

  const failed = inventoryAdapter('TAKARO_INVENTORY {"items":[{"code":"9","name":"Wood","amount":1,"quality":""}]}', false);
  assert.deepEqual(await failed.adapter.handleAction('getPlayerInventory', { player: { name: 'Guide' } }), []);
});

test('keeps parsing the inventory marker when the plugin adds fields alongside items', async () => {
  // The marker payload is allowed to grow; the items array must keep parsing unchanged.
  const { adapter } = inventoryAdapter(
    'TAKARO_INVENTORY {"items":[{"code":"9","name":"Wood","amount":1,"quality":""}],"capacity":{"freeSlots":0,"totalSlots":50}}',
  );

  assert.deepEqual(await adapter.handleAction('getPlayerInventory', { player: { name: 'Guide' } }), [
    { code: '9', name: 'Wood', amount: 1, quality: '' },
  ]);
});

test('never throws on malformed inventory payloads and drops malformed entries', async () => {
  const malformed = inventoryAdapter('TAKARO_INVENTORY {"items":[{"code":"9",');
  assert.deepEqual(await malformed.adapter.handleAction('getPlayerInventory', { player: { name: 'Guide' } }), []);

  const notAnArray = inventoryAdapter('TAKARO_INVENTORY {"items":"nope"}');
  assert.deepEqual(await notAnArray.adapter.handleAction('getPlayerInventory', { player: { name: 'Guide' } }), []);

  const mixed = inventoryAdapter(
    'TAKARO_INVENTORY {"items":['
    + '{"code":"9","name":"Wood","amount":1,"quality":""},'
    + '{"code":"1","amount":5,"quality":""},'
    + '{"code":"2","name":"Dirt Block","amount":"lots","quality":""},'
    + 'null,'
    + '"garbage",'
    + '{"code":29,"name":"Life Crystal","amount":"3","quality":""}'
    + ']}',
  );
  assert.deepEqual(await mixed.adapter.handleAction('getPlayerInventory', { player: { name: 'Guide' } }), [
    { code: '9', name: 'Wood', amount: 1, quality: '' },
    { code: '29', name: 'Life Crystal', amount: 3, quality: '' },
  ]);

  const noIdentifier = inventoryAdapter('TAKARO_INVENTORY {"items":[]}');
  assert.deepEqual(await noIdentifier.adapter.handleAction('getPlayerInventory', {}), []);
  assert.deepEqual(noIdentifier.tshock.rawCommands, []);
});

test('returns a Terraria item catalog for Takaro item pickers', async () => {
  const adapter = new TerrariaAdapter(new FakeTShock(), {
    commandAllowlistExact: ['help'],
    commandAllowlistPrefixes: [],
    enableShutdown: false,
  });

  const items = await adapter.handleAction('listItems', {}) as Array<{ code: string; name: string; amount: number; quality: string }>;

  assert.ok(items.length > 1000);
  assert.deepEqual(items.find((item) => item.name === 'Wood'), {
    code: '9',
    name: 'Wood',
    amount: 1,
    quality: '0',
    aliases: [],
  });
  assert.equal(items.find((item) => item.code === '2')?.name, 'Dirt Block');
});

test('executes allowlisted commands, normalizes nested player arguments, and gates shutdown', async () => {
  const tshock = new FakeTShock();
  const adapter = new TerrariaAdapter(tshock, {
    commandAllowlistExact: ['/help'],
    commandAllowlistPrefixes: ['say'],
    enableShutdown: false,
    serverChatName: 'Takaro',
  });

  assert.equal((await adapter.handleAction('executeConsoleCommand', { command: '/help' }) as { success: boolean }).success, true);
  assert.equal((await adapter.handleAction('executeConsoleCommand', { command: 'say hello' }) as { success: boolean }).success, true);
  assert.equal((await adapter.handleAction('executeConsoleCommand', { command: '/say hello' }) as { success: boolean }).success, true);
  assert.equal((await adapter.handleAction('executeConsoleCommand', { command: 'off' }) as { success: false }).success, false);
  assert.equal((await adapter.handleAction('sendMessage', { message: 'hello' }) as { success: boolean }).success, true);
  assert.equal((await adapter.handleAction('sendMessage', { message: 'hello', opts: { senderNameOverride: 'Discord Hendrik' } }) as { success: boolean }).success, true);
  assert.equal((await adapter.handleAction('kickPlayer', { player: { name: 'Guide' }, reason: 'test' }) as { success: boolean }).success, true);
  assert.equal((await adapter.handleAction('banPlayer', { player: { name: 'BadPlayer' }, reason: 'test' }) as { success: boolean }).success, true);
  assert.equal((await adapter.handleAction('unbanPlayer', { player: { name: 'BadPlayer' } }) as { success: boolean }).success, true);
  assert.equal((await adapter.handleAction('shutdown', {}) as { success: false }).success, false);

  assert.deepEqual(tshock.rawCommands.slice(0, 6), [
    '/help',
    'say hello',
    '/say hello',
    '/takarosay "Takaro: hello"',
    '/takarosay "Discord Hendrik: hello"',
    '/kick "Guide" "test"',
  ]);
});

test('supports give item and plugin-backed teleport through guarded raw TShock commands', async () => {
  const tshock = new FakeTShock();
  const adapter = new TerrariaAdapter(tshock, {
    commandAllowlistExact: ['help'],
    commandAllowlistPrefixes: [],
    enableShutdown: true,
  });

  assert.equal((await adapter.handleAction('giveItem', { player: { name: 'Guide' }, itemCode: '29', amount: 3 }) as { success: boolean }).success, true);
  assert.equal((await adapter.handleAction('giveItem', { player: { name: 'Guide' }, name: 'Wood', amount: 1 }) as { success: boolean }).success, true);
  assert.equal((await adapter.handleAction('teleportPlayer', { player: { name: 'Guide' }, x: 10, y: 20 }) as { success: boolean }).success, true);
  assert.equal((await adapter.handleAction('shutdown', {}) as { success: boolean }).success, true);

  // giveItem goes through the plugin's /takarogive, not TShock's /give: /give refuses
  // whenever no inventory slot is completely empty, which silently lost shop purchases.
  assert.ok(tshock.rawCommands.includes('/takarogive "Guide" "29" 3'));
  assert.ok(tshock.rawCommands.includes('/takarogive "Guide" "9" 1'));
  assert.ok(!tshock.rawCommands.some((command) => command.startsWith('/give ')));
  assert.ok(tshock.rawCommands.includes('/takarotp "Guide" 10 20'));
});

test('getPlayers returns an array when TShock is unreachable', async () => {
  // Regression for "Expected array for action getPlayers but got object": an unreachable
  // TShock made refreshPlayers throw, the request handler answered with the error envelope
  // { message }, and Takaro rejected that object against the array schema for getPlayers.
  const unreachable = {
    async players(): Promise<never> {
      const err = new Error('fetch failed');
      (err as Error & { code?: string }).code = 'ECONNREFUSED';
      throw err;
    },
  } as unknown as TShockApi;
  const adapter = new TerrariaAdapter(unreachable, {
    commandAllowlistExact: [],
    commandAllowlistPrefixes: [],
    enableShutdown: false,
  });

  const result = await adapter.handleAction('getPlayers', {});

  assert.ok(Array.isArray(result), `expected an array, got ${typeof result}: ${JSON.stringify(result)}`);
  assert.deepEqual(result, []);
});

test('getPlayers returns an array when TShock status omits the players field', async () => {
  const noPlayersField = {
    async players() {
      return [];
    },
  } as unknown as TShockApi;
  const adapter = new TerrariaAdapter(noPlayersField, {
    commandAllowlistExact: [],
    commandAllowlistPrefixes: [],
    enableShutdown: false,
  });

  const result = await adapter.handleAction('getPlayers', {});

  assert.ok(Array.isArray(result));
  assert.deepEqual(result, []);
});

test('the poller still sees TShock failures after the getPlayers action stops throwing', async () => {
  // getPlayers (the action) swallows to []; getPlayers (the poller read) must not, or the
  // health signal built on poll outcomes would go blind.
  const unreachable = {
    async players(): Promise<never> {
      throw new Error('fetch failed');
    },
  } as unknown as TShockApi;
  const adapter = new TerrariaAdapter(unreachable, {
    commandAllowlistExact: [],
    commandAllowlistPrefixes: [],
    enableShutdown: false,
  });

  await assert.rejects(() => adapter.getPlayers(), /fetch failed/);
});

test('delivers a giveItem into the inventory and reports the unchanged success shape', async () => {
  const tshock = new FakeTShock();
  tshock.rawCommand = async (command: string) => {
    tshock.rawCommands.push(command);
    return {
      success: true,
      rawResult: 'TAKARO_GIVE {"success":true,"delivered":7,"method":"inventory","item":"Gold Bar"}',
    };
  };
  const adapter = new TerrariaAdapter(tshock, {
    commandAllowlistExact: [],
    commandAllowlistPrefixes: [],
    enableShutdown: false,
  });

  assert.deepEqual(await adapter.handleAction('giveItem', { player: { name: 'CodexTest' }, itemCode: '19', amount: 7 }), {
    success: true,
    rawResult: 'Gave 7x 19 to CodexTest',
  });
  assert.deepEqual(tshock.rawCommands, ['/takarogive "CodexTest" "19" 7']);
});

test('reports a giveItem that had to be dropped at the player\'s feet as a visible success', async () => {
  const tshock = new FakeTShock();
  tshock.rawCommand = async (command: string) => {
    tshock.rawCommands.push(command);
    return {
      success: true,
      rawResult: 'TAKARO_GIVE {"success":true,"delivered":7,"method":"dropped","item":"Gold Bar"}',
    };
  };
  const adapter = new TerrariaAdapter(tshock, {
    commandAllowlistExact: [],
    commandAllowlistPrefixes: [],
    enableShutdown: false,
  });

  // A full inventory must not fail the purchase: the plugin drops the item at the player's
  // feet, so the player still receives it. The response says so rather than hiding it.
  const result = await adapter.handleAction('giveItem', { player: { name: 'CodexTest' }, itemCode: '19', amount: 7 }) as { success: boolean; rawResult: string };
  assert.equal(result.success, true);
  assert.match(result.rawResult, /dropped at their feet/);
  assert.deepEqual(tshock.rawCommands, ['/takarogive "CodexTest" "19" 7']);
});

test('returns an error for a giveItem the plugin could not deliver at all', async () => {
  const tshock = new FakeTShock();
  tshock.rawCommand = async (command: string) => {
    tshock.rawCommands.push(command);
    return {
      success: true,
      rawResult: 'TAKARO_GIVE {"success":false,"delivered":0,"method":"none","reason":"Unknown item id \'999999\'."}',
    };
  };
  const adapter = new TerrariaAdapter(tshock, {
    commandAllowlistExact: [],
    commandAllowlistPrefixes: [],
    enableShutdown: false,
  });

  // Takaro's generic connector throws on a response carrying an `error` key, so a genuine
  // delivery failure becomes visible instead of completing quietly.
  assert.deepEqual(await adapter.handleAction('giveItem', { player: { name: 'CodexTest' }, itemCode: '999999', amount: 1 }), {
    error: "Failed to give item to CodexTest: Unknown item id '999999'.",
  });
});

test('returns an error carrying the reason when the give command itself fails', async () => {
  const tshock = new FakeTShock();
  tshock.rawCommand = async (command: string) => {
    tshock.rawCommands.push(command);
    return { success: false, rawResult: "No player found matching 'Ghost'." };
  };
  const adapter = new TerrariaAdapter(tshock, {
    commandAllowlistExact: [],
    commandAllowlistPrefixes: [],
    enableShutdown: false,
  });

  assert.deepEqual(await adapter.handleAction('giveItem', { player: { name: 'Ghost' }, itemCode: '19', amount: 7 }), {
    error: "No player found matching 'Ghost'.",
  });

  // The other rawCommand-backed actions still carry the reason through as a CommandResult.
  for (const [action, args] of [
    ['teleportPlayer', { player: { name: 'Ghost' }, x: 10, y: 20 }],
    ['kickPlayer', { player: { name: 'Ghost' } }],
  ] as const) {
    const result = await adapter.handleAction(action, args) as { success: boolean; rawResult: string };
    assert.equal(result.success, false, `expected ${action} to report failure`);
    assert.equal(result.rawResult, "No player found matching 'Ghost'.");
  }
});

test('surfaces a thrown giveItem transport failure as an error', async () => {
  const tshock = new FakeTShock();
  tshock.rawCommand = async () => {
    throw new Error('fetch failed');
  };
  const adapter = new TerrariaAdapter(tshock, {
    commandAllowlistExact: [],
    commandAllowlistPrefixes: [],
    enableShutdown: false,
  });

  assert.deepEqual(await adapter.handleAction('giveItem', { player: { name: 'CodexTest' }, itemCode: '19', amount: 1 }), {
    error: 'Failed to give item to CodexTest: fetch failed',
  });
});

/** A TShock whose plugin answers ban/unban with the TAKARO_BAN / TAKARO_UNBAN markers. */
class PluginBanTShock extends FakeTShock {
  override async rawCommand(command: string) {
    this.rawCommands.push(command);
    if (command.startsWith('/takaroban ')) {
      return {
        success: true,
        rawResult: 'TAKARO_BAN {"success":true,"player":"BadPlayer","identifiers":["uuid:ABC123","ip:10.0.0.1"],"reason":"test"}',
      };
    }
    if (command.startsWith('/takarounban ')) {
      return {
        success: true,
        rawResult: 'TAKARO_UNBAN {"success":true,"player":"BadPlayer","removed":["#7 uuid:ABC123"],"count":1}',
      };
    }
    return { success: true, rawResult: `ran ${command}` };
  }
}

test('banPlayer goes through the plugin so the ban is recorded against the UUID', async () => {
  // A bare-name ban is recorded by TShock but not enforced against an unauthenticated
  // player, who reconnects straight through it.
  const tshock = new PluginBanTShock();
  const adapter = new TerrariaAdapter(tshock, { commandAllowlistExact: ['help'], commandAllowlistPrefixes: ['say'], enableShutdown: false });

  const result = await adapter.handleAction('banPlayer', { player: { name: 'BadPlayer' }, reason: 'test' }) as { success: boolean; rawResult: string };

  assert.equal(result.success, true);
  assert.match(result.rawResult, /uuid:ABC123/);
  assert.ok(tshock.rawCommands.some((c) => c.startsWith('/takaroban "BadPlayer"')));
  // The REST name-ban path must not also fire, or the player collects a useless second ban.
  assert.equal(tshock.bans.length, 1);
});

test('banPlayer surfaces a plugin refusal as an error instead of reporting success', async () => {
  const tshock = new PluginBanTShock();
  tshock.rawCommand = async (command: string) => {
    tshock.rawCommands.push(command);
    return { success: true, rawResult: 'TAKARO_BAN {"success":false,"reason":"No player found matching \'Ghost\'."}' };
  };
  const adapter = new TerrariaAdapter(tshock, { commandAllowlistExact: ['help'], commandAllowlistPrefixes: ['say'], enableShutdown: false });

  const result = await adapter.handleAction('banPlayer', { player: { name: 'Ghost' } }) as { error: string };

  assert.match(result.error, /No player found matching/);
});

test('banPlayer falls back to the REST name ban when the plugin is not loaded', async () => {
  // Operators running without the optional plugin keep the old behaviour rather than
  // silently losing bans entirely.
  const tshock = new FakeTShock();
  const adapter = new TerrariaAdapter(tshock, { commandAllowlistExact: ['help'], commandAllowlistPrefixes: ['say'], enableShutdown: false });

  const result = await adapter.handleAction('banPlayer', { player: { name: 'BadPlayer' }, reason: 'test' }) as { success: boolean };

  assert.equal(result.success, true);
  assert.equal(tshock.bans.length, 2);
});

test('unbanPlayer lifts every identifier through the plugin', async () => {
  const tshock = new PluginBanTShock();
  const adapter = new TerrariaAdapter(tshock, { commandAllowlistExact: ['help'], commandAllowlistPrefixes: ['say'], enableShutdown: false });

  const result = await adapter.handleAction('unbanPlayer', { player: { name: 'BadPlayer' } }) as { success: boolean; rawResult: string };

  assert.equal(result.success, true);
  assert.match(result.rawResult, /1 ban\(s\) lifted/);
  assert.ok(tshock.rawCommands.some((c) => c.startsWith('/takarounban "BadPlayer"')));
});

test('unbanPlayer succeeds when the player has no active ban', async () => {
  // Unbanning someone who is not banned is a no-op, not a failure.
  const tshock = new PluginBanTShock();
  tshock.rawCommand = async (command: string) => {
    tshock.rawCommands.push(command);
    return { success: true, rawResult: 'TAKARO_UNBAN {"success":true,"player":"Clean","removed":[],"count":0}' };
  };
  const adapter = new TerrariaAdapter(tshock, { commandAllowlistExact: ['help'], commandAllowlistPrefixes: ['say'], enableShutdown: false });

  const result = await adapter.handleAction('unbanPlayer', { player: { name: 'Clean' } }) as { success: boolean; rawResult: string };

  assert.equal(result.success, true);
  assert.match(result.rawResult, /No active ban/);
});

test('a message with a recipient is whispered to that player, not broadcast', async () => {
  const tshock = new FakeTShock();
  const adapter = new TerrariaAdapter(tshock, {
    commandAllowlistExact: [],
    commandAllowlistPrefixes: [],
    enableShutdown: false,
    serverChatName: 'Takaro',
  });

  const result = await adapter.handleAction('sendMessage', {
    message: 'Teleport "home" set.',
    opts: { recipient: { gameId: 'Bob the Builder' } },
  }) as { success: boolean };

  assert.equal(result.success, true);
  assert.deepEqual(tshock.broadcasts, []);
  assert.deepEqual(tshock.rawCommands, ['/takarotell "Bob the Builder" "<From Takaro> Teleport \\"home\\" set."']);
});

function chatAdapter(serverChatName?: string, tshock = new FakeTShock()) {
  return {
    tshock,
    adapter: new TerrariaAdapter(tshock, { commandAllowlistExact: [], commandAllowlistPrefixes: [], enableShutdown: false, serverChatName }),
  };
}

test('sendMessage shows Takaro\'s chat name, else the configured one, else the plain message', async () => {
  const send = async (serverChatName: string | undefined, opts: Record<string, unknown>) => {
    const { adapter, tshock } = chatAdapter(serverChatName);
    await adapter.handleAction('sendMessage', { message: 'hi', opts });
    return [...tshock.rawCommands, ...tshock.broadcasts.map((text) => `broadcast ${text}`)];
  };

  // The override wins over the config value, trimmed.
  assert.deepEqual(await send('Config', { senderNameOverride: '  Override ' }), ['/takarosay "Override: hi"']);
  // No override, or a blank one: the config value.
  assert.deepEqual(await send('Config', {}), ['/takarosay "Config: hi"']);
  assert.deepEqual(await send('Config', { senderNameOverride: '   ' }), ['/takarosay "Config: hi"']);
  assert.deepEqual(await send(' Config ', { senderNameOverride: '' }), ['/takarosay "Config: hi"']);
  // Neither: exactly what the bridge sent before there was a name.
  assert.deepEqual(await send(undefined, {}), ['broadcast hi']);
  assert.deepEqual(await send('  ', { senderNameOverride: ' ' }), ['broadcast hi']);

  const recipient = { gameId: 'terraria:Bob' };
  assert.deepEqual(await send('Config', { recipient, senderNameOverride: 'Override' }), ['/takarotell "Bob" "<From Override> hi"']);
  assert.deepEqual(await send('Config', { recipient }), ['/takarotell "Bob" "<From Config> hi"']);
  assert.deepEqual(await send('', { recipient }), ['/w "Bob" "hi"']);
});

test('sendMessage falls back to TShock\'s /broadcast and /w when the plugin is older than the bridge', async () => {
  const tshock = new FakeTShock();
  tshock.rawCommand = async (command: string) => {
    tshock.rawCommands.push(command);
    return command.startsWith('/takaro')
      ? { success: false, rawResult: 'Invalid command entered. Type /help for a list of valid commands.' }
      : { success: true, rawResult: '' };
  };
  const { adapter } = chatAdapter('Takaro', tshock);

  assert.equal((await adapter.handleAction('sendMessage', { message: 'hi' }) as { success: boolean }).success, true);
  assert.equal((await adapter.handleAction('sendMessage', { message: 'hi', opts: { recipient: { gameId: 'Bob' } } }) as { success: boolean }).success, true);
  assert.deepEqual(tshock.broadcasts, ['Takaro: hi']);
  assert.deepEqual(tshock.rawCommands, ['/takarosay "Takaro: hi"', '/takarotell "Bob" "<From Takaro> hi"', '/w "Bob" "Takaro: hi"']);
});

test('sendMessage falls back when the REST user may not run the plugin\'s commands', async () => {
  const tshock = new FakeTShock();
  tshock.rawCommand = async (command: string) => {
    tshock.rawCommands.push(command);
    return command.startsWith('/takaro')
      ? { success: false, rawResult: 'You do not have access to this command.' }
      : { success: true, rawResult: '' };
  };
  const { adapter } = chatAdapter('Takaro', tshock);

  assert.equal((await adapter.handleAction('sendMessage', { message: 'hi' }) as { success: boolean }).success, true);
  assert.deepEqual(tshock.broadcasts, ['Takaro: hi']);

  tshock.rawCommand = async (command: string) => {
    tshock.rawCommands.push(command);
    return command.startsWith('/takaro')
      ? { success: false, rawResult: 'You do not have permission to use this command.' }
      : { success: true, rawResult: '' };
  };
  assert.equal((await adapter.handleAction('sendMessage', { message: 'hey' }) as { success: boolean }).success, true);
  assert.deepEqual(tshock.broadcasts, ['Takaro: hi', 'Takaro: hey']);
});

test('a directed message to a player who is not online fails instead of falling back', async () => {
  const tshock = new FakeTShock();
  tshock.rawCommand = async (command: string) => {
    tshock.rawCommands.push(command);
    return { success: false, rawResult: "No player found matching 'Bob'." };
  };
  const { adapter } = chatAdapter('Takaro', tshock);

  const result = await adapter.handleAction('sendMessage', { message: 'hi', opts: { recipient: { gameId: 'Bob' } } }) as { success: boolean };
  assert.equal(result.success, false);
  assert.deepEqual(tshock.rawCommands, ['/takarotell "Bob" "<From Takaro> hi"']);
});

test('banPlayer passes a timed ban to the plugin as until=<unix seconds>', async () => {
  // Takaro never lifts a ban when it runs out, so without the expiry a timed ban is permanent.
  const tshock = new PluginBanTShock();
  const adapter = new TerrariaAdapter(tshock, { commandAllowlistExact: ['help'], commandAllowlistPrefixes: ['say'], enableShutdown: false });
  const expiresAt = new Date(Date.now() + 3_600_000);

  await adapter.handleAction('banPlayer', { player: { name: 'Bad Player' }, reason: 'one hour', expiresAt: expiresAt.toISOString() });

  assert.equal(tshock.rawCommands.at(-1), `/takaroban "Bad Player" until=${Math.floor(expiresAt.getTime() / 1000)} one hour`);
});

test('banPlayer stays permanent without an expiry and with Takaro\'s far-future permanent date', async () => {
  const tshock = new PluginBanTShock();
  const adapter = new TerrariaAdapter(tshock, { commandAllowlistExact: ['help'], commandAllowlistPrefixes: ['say'], enableShutdown: false });

  for (const expiresAt of [undefined, null, '3021-01-01T00:00:00.000Z']) {
    await adapter.handleAction('banPlayer', { player: { name: 'BadPlayer' }, reason: 'forever', expiresAt });
    assert.equal(tshock.rawCommands.at(-1), '/takaroban "BadPlayer" forever');
  }
});

test('banPlayer refuses an expiry it cannot read instead of banning for good', async () => {
  const tshock = new PluginBanTShock();
  const adapter = new TerrariaAdapter(tshock, { commandAllowlistExact: ['help'], commandAllowlistPrefixes: ['say'], enableShutdown: false });

  for (const expiresAt of ['not a date', '', '2027-13-45T00:00:00Z', '2027-02-30T00:00:00Z', 'Jan 5 2027', 1893456000, 1893456000000, {}]) {
    await assert.rejects(
      async () => adapter.handleAction('banPlayer', { player: { name: 'BadPlayer' }, reason: 'bad', expiresAt }),
      (err: unknown) => err instanceof ActionError && err.code === 'invalid_args',
      `expiresAt ${JSON.stringify(expiresAt)}`,
    );
  }
  assert.deepEqual(tshock.rawCommands, []);
});

test('banPlayer with an expiry that has passed bans no one', async () => {
  const tshock = new PluginBanTShock();
  const adapter = new TerrariaAdapter(tshock, { commandAllowlistExact: ['help'], commandAllowlistPrefixes: ['say'], enableShutdown: false });

  const result = await adapter.handleAction('banPlayer', { player: { name: 'BadPlayer' }, expiresAt: '2001-01-01T00:00:00.000Z' }) as { success: boolean; rawResult: string };

  assert.equal(result.success, true);
  assert.match(result.rawResult, /already ended/);
  assert.deepEqual(tshock.rawCommands, []);
});

test('readBanExpiry honours UTC offsets and reads a time without one as UTC', () => {
  const now = Date.parse('2026-06-01T00:00:00Z');
  assert.equal((readBanExpiry('2027-01-01T12:00:00+02:00', now) as Date).toISOString(), '2027-01-01T10:00:00.000Z');
  assert.equal((readBanExpiry('2027-01-01T12:00:00-0130', now) as Date).toISOString(), '2027-01-01T13:30:00.000Z');
  assert.equal((readBanExpiry('2027-01-01T12:00:00', now) as Date).toISOString(), '2027-01-01T12:00:00.000Z');
  assert.equal((readBanExpiry('2027-01-01 12:00:00.250Z', now) as Date).toISOString(), '2027-01-01T12:00:00.250Z');
  assert.equal((readBanExpiry('2027-01-01', now) as Date).toISOString(), '2027-01-01T00:00:00.000Z');
  assert.equal(readBanExpiry('2026-05-31T23:59:59Z', now), 'past');
  assert.equal(readBanExpiry('3021-01-01T00:00:00.000Z', now), null);
});

test('banPlayer refuses a timed ban when only the REST name ban is available', async () => {
  // A REST name ban has no end date: the player would stay banned for good.
  const tshock = new FakeTShock();
  const adapter = new TerrariaAdapter(tshock, { commandAllowlistExact: ['help'], commandAllowlistPrefixes: ['say'], enableShutdown: false });

  const result = await adapter.handleAction('banPlayer', { player: { name: 'BadPlayer' }, expiresAt: new Date(Date.now() + 3_600_000).toISOString() }) as { error: string };

  assert.match(result.error, /timed ban needs the TakaroTerrariaEvents plugin/);
  assert.equal(tshock.bans.length, 1);
});

test('unbanPlayer reports a ban the plugin could not lift as an error', async () => {
  const tshock = new PluginBanTShock();
  tshock.rawCommand = async (command: string) => {
    tshock.rawCommands.push(command);
    return { success: true, rawResult: 'TAKARO_UNBAN {"success":false,"player":"BadPlayer","removed":[],"reason":"Could not lift database is locked"}' };
  };
  const adapter = new TerrariaAdapter(tshock, { commandAllowlistExact: ['help'], commandAllowlistPrefixes: ['say'], enableShutdown: false });

  const result = await adapter.handleAction('unbanPlayer', { player: { name: 'BadPlayer' } }) as { error: string };

  assert.match(result.error, /database is locked/);
});

const TICKS_AT_UNIX_EPOCH = 621355968000000000n;
const ticks = (date: Date) => (TICKS_AT_UNIX_EPOCH + BigInt(date.getTime()) * 10000n).toString();

test('listBans answers one Takaro ban per player, named from the Takaro tag or a name ban', async () => {
  const tshock = new FakeTShock();
  const inAnHour = new Date(Math.floor((Date.now() + 3_600_000) / 1000) * 1000);
  const anHourAgo = new Date(Date.now() - 3_600_000);
  tshock.bans = [
    { identifier: 'uuid:ABC', reason: 'griefing [takaro:Bob J. Test]', end_date_ticks: ticks(inAnHour) },
    { identifier: 'ip:10.0.0.9', reason: 'griefing [takaro:Bob J. Test]', end_date_ticks: ticks(inAnHour) },
    { identifier: 'name:Spammer', reason: 'spam', end_date_ticks: 3155378975999999999 },
    { identifier: 'uuid:DEF', reason: 'old [takaro:Gone]', end_date_ticks: ticks(anHourAgo) },
    { identifier: 'ip:10.0.0.7', reason: 'no player named', end_date_ticks: 3155378975999999999 },
  ];
  const adapter = new TerrariaAdapter(tshock, { commandAllowlistExact: ['help'], commandAllowlistPrefixes: ['say'], enableShutdown: false });

  assert.deepEqual(await adapter.handleAction('listBans', {}), [
    {
      player: { gameId: 'Bob J. Test', name: 'Bob J. Test', platformId: 'terraria:Bob_J__Test-6c2b12d5' },
      reason: 'griefing',
      expiresAt: inAnHour.toISOString(),
    },
    {
      player: { gameId: 'Spammer', name: 'Spammer', platformId: 'terraria:Spammer' },
      reason: 'spam',
      expiresAt: null,
    },
  ]);
});
