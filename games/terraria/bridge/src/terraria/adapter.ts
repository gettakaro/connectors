import { logger } from '../logger.js';
import { schemaFallbackForAction, unsupportedActionError } from '../takaro/coverage.js';
import { gameIconResponse, normalizeGameVersion } from '../takaro/gameProfile.js';
import type { GameServerAction } from '../takaro/protocol.js';
import type { CommandResult, TShockBan, TShockPlayer, TShockStatus } from '../tshock/client.js';
import { terrariaIdentity } from './identity.js';
import { listTerrariaItems, resolveTerrariaItemCode, type TerrariaItemCatalogEntry } from './itemCatalog.js';
import { renderDirected, renderGlobal, resolveSenderName } from './serverChat.js';

export type TakaroItem = Omit<TerrariaItemCatalogEntry, 'aliases'>;
export interface PlayerPositionsSnapshot {
  timestamp: string;
  positions: Array<{ gameId: string; position: { x: number; y: number; z: number } }>;
}

export interface TShockApi {
  testToken(): Promise<CommandResult>;
  status(): Promise<TShockStatus>;
  players(): Promise<TShockPlayer[]>;
  broadcast(message: string): Promise<CommandResult>;
  rawCommand(command: string): Promise<CommandResult>;
  createBan(input: { name?: string; ip?: string; reason?: string }): Promise<CommandResult>;
  destroyBan(input: { user: string; type?: 'user' | 'ip' }): Promise<CommandResult>;
  listBans(): Promise<TShockBan[]>;
  shutdown(save?: boolean): Promise<CommandResult>;
}

export interface AdapterOptions {
  commandAllowlistExact: string[];
  commandAllowlistPrefixes: string[];
  enableShutdown: boolean;
  serverChatName?: string;
}

export class TerrariaAdapter {
  private players = new Map<string, TShockPlayer>();
  private gameVersionValue: string | null = null;

  constructor(
    private readonly tshock: TShockApi,
    private options: AdapterOptions,
    /** Called when TShock reports a different game build than before. */
    private readonly onGameVersion: (version: string) => void = () => undefined,
  ) {}

  /** The game build TShock last reported, or null before the first successful status read. */
  gameVersion(): string | null {
    return this.gameVersionValue;
  }

  updateOptions(options: AdapterOptions): void {
    this.options = options;
  }

  async handleAction(action: GameServerAction | undefined, rawArgs: unknown): Promise<unknown> {
    if (!action) return { success: false, error: 'Missing action' };
    const args = parseArgs(rawArgs);

    const schemaFallback = schemaFallbackForAction(action);
    if (schemaFallback !== undefined) return schemaFallback;

    const unsupported = unsupportedActionError(action);
    if (unsupported) return unsupported;

    switch (action) {
      case 'testReachability':
        return this.testReachability();
      case 'getGameIcon':
        return gameIconResponse();
      case 'getPlayers':
        return this.listPlayersForTakaro();
      case 'getPlayer':
        return this.getPlayer(args);
      case 'getPlayerLocation':
        return this.getPlayerLocation(args);
      case 'getPlayerInventory':
        return this.getPlayerInventory(args);
      case 'executeConsoleCommand':
        return this.executeConsoleCommand(args);
      case 'sendMessage':
        return this.sendMessage(args);
      case 'kickPlayer':
        return this.tshock.rawCommand(`/kick ${quote(identifierName(args))}${reasonSuffix(args)}`);
      case 'banPlayer':
        return this.banPlayer(args);
      case 'unbanPlayer':
        return this.unbanPlayer(args);
      case 'listBans':
        return this.listBansForTakaro();
      case 'listItems':
        return listTerrariaItems();
      case 'giveItem':
        return this.giveItem(args);
      case 'teleportPlayer':
        return this.tshock.rawCommand(`/takarotp ${quote(identifierName(args))} ${requireNumber(args, ['x'])} ${requireNumber(args, ['y'])}`);
      case 'shutdown':
        return this.shutdown();
      default:
        return { success: false, error: `Unknown action ${action}` };
    }
  }

  /**
   * Poller-facing read. This one deliberately propagates TShock failures so the poller can
   * tell "nobody is online" from "the game server is unreachable" and report it to /health.
   */
  async getPlayers(): Promise<TShockPlayer[]> {
    return this.refreshPlayers();
  }

  async getPlayerPositions(): Promise<PlayerPositionsSnapshot> {
    const result = await this.tshock.rawCommand('/takaroposall');
    const payload = result.success ? parseMarker(result.rawResult, 'TAKARO_POSITIONS') : null;
    if (!payload || !Array.isArray(payload.positions) || payload.positions.length > 1000) {
      throw new Error('TShock did not return a valid player positions snapshot');
    }

    const seen = new Set<string>();
    const positions = payload.positions.map((value) => {
      const entry = recordValue(value) ?? {};
      const position = recordValue(entry.position) ?? {};
      const gameId = typeof entry.gameId === 'string' ? entry.gameId.trim() : '';
      const x = finiteNumber(position.x);
      const y = finiteNumber(position.y);
      const z = finiteNumber(position.z);
      if (!gameId || seen.has(gameId) || x === undefined || y === undefined || z === undefined) {
        throw new Error('TShock returned an invalid player position');
      }
      seen.add(gameId);
      return { gameId, position: { x, y, z } };
    });
    return { timestamp: new Date().toISOString(), positions };
  }

  /**
   * Takaro-facing read for the getPlayers action. Takaro validates this action's response
   * against an array schema, so a thrown TShock error must not escape to the request
   * handler: that handler answers with an error envelope ({ message }), and Takaro rejects
   * the object with "Expected array for action getPlayers but got object". An unreachable
   * game server means no observable players, which is the empty array. Reachability is
   * reported through /health and the poller's own logging, not by breaking this schema.
   */
  private async listPlayersForTakaro(): Promise<TShockPlayer[]> {
    try {
      return await this.refreshPlayers();
    } catch (err) {
      logger.warn(`getPlayers falling back to empty list: ${errorMessage(err)}`);
      return [];
    }
  }

  private recordGameVersion(status: TShockStatus): void {
    const version = normalizeGameVersion(status?.serverversion);
    if (!version || version === this.gameVersionValue) return;
    this.gameVersionValue = version;
    this.onGameVersion(version);
  }

  private async testReachability(): Promise<{ connectable: boolean; reason: string | null }> {
    try {
      const token = await this.tshock.testToken();
      const status = await this.tshock.status();
      this.recordGameVersion(status);
      return {
        connectable: token.success && typeof status === 'object',
        reason: token.success ? null : token.rawResult,
      };
    } catch (err) {
      return { connectable: false, reason: errorMessage(err) };
    }
  }

  private async refreshPlayers(): Promise<TShockPlayer[]> {
    const players = await this.tshock.players();
    this.players.clear();
    for (const player of players) {
      this.players.set(player.gameId, player);
      this.players.set(player.name.toLowerCase(), player);
      if (player.platformId) this.players.set(player.platformId, player);
    }
    return players;
  }

  private async getPlayer(args: Record<string, unknown>): Promise<TShockPlayer | null | { success: false; error: string }> {
    if (this.players.size === 0) await this.refreshPlayers();
    const identifier = optionalNestedString(args, ['gameId', 'platformId', 'name', 'playerId']);
    if (!identifier) return { success: false, error: 'Missing player identifier' };
    return this.players.get(identifier) || this.players.get(identifier.toLowerCase()) || null;
  }

  /** The player's position in world pixels, or null when the plugin reports none (offline, unknown, no plugin). */
  private async getPlayerLocation(args: Record<string, unknown>): Promise<{ x: number; y: number; z: number } | null> {
    const result = await this.tshock.rawCommand(`/takaropos ${quote(identifierName(args))}`);
    const marker = result.rawResult.match(/TAKARO_POSITION\s+({[^}]+})/);
    if (!result.success || !marker) return null;

    try {
      const parsed = JSON.parse(marker[1]) as { x?: unknown; y?: unknown; z?: unknown };
      const x = finiteNumber(parsed.x);
      const y = finiteNumber(parsed.y);
      if (x === undefined || y === undefined) return null;
      return { x, y, z: finiteNumber(parsed.z) ?? 0 };
    } catch {
      return null;
    }
  }

  private async getPlayerInventory(args: Record<string, unknown>): Promise<TakaroItem[]> {
    let result: CommandResult;
    try {
      result = await this.tshock.rawCommand(`/takaroinv ${quote(identifierName(args))}`);
    } catch {
      return [];
    }

    if (!result.success) return [];
    const parsed = parseMarker(result.rawResult, 'TAKARO_INVENTORY');
    if (!parsed || !Array.isArray(parsed.items)) return [];
    return parsed.items
      .map((entry) => toTakaroItem(entry))
      .filter((item): item is TakaroItem => item !== null);
  }

  /**
   * Delivers a shop item through the plugin's /takarogive rather than TShock's /give.
   *
   * TShock's /give refuses outright when the player has no completely empty inventory slot,
   * answering "Player does not have free slots!" — which previously left a Takaro shop order
   * marked COMPLETED with the player charged and nothing delivered. /takarogive places items
   * itself: it stacks onto partial stacks, and refuses unless the whole amount fits. Nothing
   * is ever dropped on the ground, and a partial delivery is never attempted, since half an
   * order is still a lost order.
   *
   * A refusal is reported as { error } so Takaro throws rather than completing quietly. Takaro
   * flips shop orders to COMPLETED before delivery and swallows delivery errors, so this does
   * not itself fail the order — but it fires shop-order-delivery-failed carrying the reason
   * and the exact items, which is the record a disputed order is resolved from.
   */
  private async giveItem(args: Record<string, unknown>): Promise<CommandResult | { error: string }> {
    const itemCode = resolveTerrariaItemCode(requireString(args, ['itemCode', 'item', 'code', 'name']));
    const player = identifierName(args);
    const amount = parseAmount(args);

    let result: CommandResult;
    try {
      result = await this.tshock.rawCommand(`/takarogive ${quote(player)} ${quote(itemCode)} ${amount}`);
    } catch (err) {
      return { error: `Failed to give item to ${player}: ${errorMessage(err)}` };
    }

    const parsed = parseMarker(result.rawResult, 'TAKARO_GIVE');

    // No marker means the plugin never ran the give (old plugin build, unknown player, or a
    // rejected command). Fall back to the raw output so the reason stays visible.
    if (!parsed) {
      if (!result.success) return { error: result.rawResult };
      return result;
    }

    if (parsed.success !== true) {
      const reason = typeof parsed.reason === 'string' && parsed.reason.trim()
        ? parsed.reason
        : result.rawResult;
      return { error: `Failed to give item to ${player}: ${reason}` };
    }

    const dropped = parsed.method === 'dropped';
    if (dropped) {
      logger.info(`giveItem: ${player}'s inventory was full, ${amount}x ${itemCode} dropped at their feet`);
    }

    // The success shape stays a CommandResult so existing Takaro handling is unchanged; the
    // delivery method rides along in rawResult so a dropped item is visible in logs.
    return {
      success: true,
      rawResult: dropped
        ? `Gave ${amount}x ${itemCode} to ${player} (inventory full, dropped at their feet)`
        : `Gave ${amount}x ${itemCode} to ${player}`,
    };
  }

  /**
   * Bans through the plugin so the ban is recorded against the player's TShock UUID.
   *
   * TShock only matches an untyped name ban against players who authenticated under that
   * name, so `/bans/create identifier=<name>` records a ban that a player on an
   * unauthenticated server simply reconnects through — the ban reads as applied and does
   * nothing. REST cannot supply the UUID (`/v2/players/list` returns nickname/group/state
   * only), so this has to go through the plugin, which reads TSPlayer.UUID directly.
   *
   * Falls back to the REST name ban when the plugin is not loaded, so an operator running
   * without it keeps the old behaviour rather than losing bans entirely.
   */
  private async banPlayer(args: Record<string, unknown>): Promise<CommandResult | { error: string }> {
    const player = identifierName(args);
    const reason = optionalString(args, ['reason', 'message']) || 'Banned by Takaro';
    // Takaro never lifts a ban itself when it runs out, so the expiry has to reach TShock.
    const expiry = readBanExpiry(args.expiresAt);
    if (expiry === 'past') {
      // To Takaro a ban whose end has passed is valid but no longer in force.
      return { success: true, rawResult: `Ban for ${player} already ended; nothing to apply` };
    }
    const until = expiry ? ` until=${Math.floor(expiry.getTime() / 1000)}` : '';

    let result: CommandResult;
    try {
      result = await this.tshock.rawCommand(`/takaroban ${quote(player)}${until} ${reason}`);
    } catch (err) {
      return { error: `Failed to ban ${player}: ${errorMessage(err)}` };
    }

    const parsed = parseMarker(result.rawResult, 'TAKARO_BAN');
    if (!parsed) {
      // A REST name ban has no end date, so a timed ban there would never lift.
      if (expiry) return { error: `Failed to ban ${player}: a timed ban needs the TakaroTerrariaEvents plugin` };
      logger.info(`banPlayer: plugin marker absent, falling back to a REST name ban for ${player}`);
      return this.tshock.createBan({ name: player, reason });
    }

    if (parsed.success !== true) {
      const detail = typeof parsed.reason === 'string' && parsed.reason.trim() ? parsed.reason : result.rawResult;
      return { error: `Failed to ban ${player}: ${detail}` };
    }

    const identifiers = Array.isArray(parsed.identifiers) ? parsed.identifiers.join(', ') : 'unknown';
    return { success: true, rawResult: `Banned ${player} (${identifiers})` };
  }

  /** Lifts every identifier the player was banned under; see banPlayer for why a name is not enough. */
  private async unbanPlayer(args: Record<string, unknown>): Promise<CommandResult | { error: string }> {
    const player = identifierName(args);

    let result: CommandResult;
    try {
      result = await this.tshock.rawCommand(`/takarounban ${quote(player)}`);
    } catch (err) {
      return { error: `Failed to unban ${player}: ${errorMessage(err)}` };
    }

    const parsed = parseMarker(result.rawResult, 'TAKARO_UNBAN');
    if (!parsed) {
      logger.info(`unbanPlayer: plugin marker absent, falling back to a REST ticket unban for ${player}`);
      return this.tshock.destroyBan({ user: player, type: 'user' });
    }

    if (parsed.success === false) {
      const detail = typeof parsed.reason === 'string' && parsed.reason.trim() ? parsed.reason : result.rawResult;
      return { error: `Failed to unban ${player}: ${detail}` };
    }

    const count = typeof parsed.count === 'number' ? parsed.count : 0;
    // Zero removals is not an error: unbanning someone who is not banned should succeed.
    return { success: true, rawResult: count > 0 ? `Unbanned ${player} (${count} ban(s) lifted)` : `No active ban for ${player}` };
  }

  /**
   * TShock's ban rows in the shape Takaro syncs: one entry per player, `{ player, reason, expiresAt }`.
   *
   * A Takaro ban is stored as one row per identifier (uuid:, ip:) tagged `[takaro:<name>]`, so
   * the player comes from that tag; name: and acc: bans name the player themselves. Rows that
   * name no player (an untagged uuid: or ip: ban) and rows that have run out are left out, since
   * Takaro can attach neither to a player.
   */
  private async listBansForTakaro(): Promise<TakaroBan[]> {
    const now = Date.now();
    const byPlayer = new Map<string, TakaroBan>();
    for (const row of await this.tshock.listBans()) {
      const name = banPlayerName(row);
      if (!name) continue;
      const expires = ticksToDate(row.end_date_ticks);
      if (expires && expires.getTime() <= now) continue;

      const expiresAt = expires && expires.getUTCFullYear() < PERMANENT_BAN_YEAR ? expires.toISOString() : null;
      const reason = (row.reason ?? '').replace(TAKARO_BAN_TAG, '').trim();
      const known = byPlayer.get(name.toLowerCase());
      // Several rows for one player: the one that lasts longest wins, and permanent beats timed.
      if (known && (known.expiresAt === null || (expiresAt !== null && expiresAt <= known.expiresAt))) continue;
      byPlayer.set(name.toLowerCase(), { player: { ...terrariaIdentity(name), name }, reason, expiresAt });
    }
    return [...byPlayer.values()];
  }

  private async executeConsoleCommand(args: Record<string, unknown>): Promise<CommandResult> {
    const command = requireString(args, ['command', 'rawCommand']);
    if (!isAllowlisted(command, this.options)) {
      return { success: false, rawResult: `Command is not allowlisted: ${command}` };
    }
    return this.tshock.rawCommand(command);
  }

  private async sendMessage(args: Record<string, unknown>): Promise<CommandResult> {
    const message = requireString(args, ['message', 'text']);
    // A recipient makes this a private reply (a module answering one player); only that player sees it.
    const recipient = recipientName(args);
    const sender = resolveSenderName(
      optionalNestedString(args, ['senderNameOverride', 'senderName', 'from']),
      this.options.serverChatName,
    );
    if (!sender) {
      return recipient
        ? this.tshock.rawCommand(`/w ${quote(recipient)} ${quote(message)}`)
        : this.tshock.broadcast(message);
    }

    // TShock's /broadcast and /w label the line themselves ("(Server Broadcast)", "<From
    // <REST user>>"), so the plugin delivers the rendered text with nothing in front of it.
    const delivered = recipient
      ? await this.tshock.rawCommand(`/takarotell ${quote(recipient)} ${quote(renderDirected(sender, message))}`)
      : await this.tshock.rawCommand(`/takarosay ${quote(renderGlobal(sender, message))}`);
    if (delivered.success || !PLUGIN_CHAT_UNAVAILABLE.test(delivered.rawResult)) return delivered;

    // A plugin older than the bridge, or a REST user without takaro.admin: TShock's own
    // commands still deliver, under their label.
    return recipient
      ? this.tshock.rawCommand(`/w ${quote(recipient)} ${quote(renderGlobal(sender, message))}`)
      : this.tshock.broadcast(renderGlobal(sender, message));
  }

  private async shutdown(): Promise<CommandResult> {
    if (!this.options.enableShutdown) {
      return { success: false, rawResult: 'Shutdown is disabled; set enableShutdown=true to allow this action' };
    }
    return this.tshock.shutdown(true);
  }
}

/** The plugin's chat commands are missing (older plugin) or not allowed for the REST user. */
const PLUGIN_CHAT_UNAVAILABLE = /invalid command entered|you do not have access to this command|you do not have permission/i;

export function parseArgs(rawArgs: unknown): Record<string, unknown> {
  if (typeof rawArgs === 'string') {
    if (!rawArgs.trim()) return {};
    return JSON.parse(rawArgs) as Record<string, unknown>;
  }
  if (rawArgs && typeof rawArgs === 'object' && !Array.isArray(rawArgs)) return rawArgs as Record<string, unknown>;
  return {};
}

/**
 * Reads a single-line TAKARO_* JSON marker out of TShock command output.
 *
 * The payload can contain nested objects, so this matches to the end of the marker line
 * rather than the single-level {[^}]+} pattern getPlayerLocation can rely on. Returns null
 * when the marker is absent or malformed; callers decide what that means for their action.
 */
function parseMarker(rawResult: string, marker: string): Record<string, unknown> | null {
  const match = rawResult.match(new RegExp(`${marker}\\s+(\\{.*)`));
  if (!match) return null;

  try {
    return recordValue(JSON.parse(match[1]));
  } catch {
    return null;
  }
}

function isAllowlisted(command: string, options: AdapterOptions): boolean {
  const normalized = command.trim();
  return options.commandAllowlistExact.includes(normalized)
    || options.commandAllowlistPrefixes.some((prefix) => matchesPrefix(normalized, prefix));
}

function matchesPrefix(command: string, prefix: string): boolean {
  const normalizedPrefix = prefix.trim();
  if (!normalizedPrefix) return false;
  if (command === normalizedPrefix || command.startsWith(`${normalizedPrefix} `)) return true;
  if (!normalizedPrefix.startsWith('/')) {
    const slashPrefix = `/${normalizedPrefix}`;
    return command === slashPrefix || command.startsWith(`${slashPrefix} `);
  }
  return false;
}

function identifierName(args: Record<string, unknown>): string {
  const nestedValue = nestedRecords(args)
    .slice(1)
    .map((record) => optionalString(record, ['name', 'playerName', 'gameId', 'playerId', 'platformId']))
    .find((value): value is string => Boolean(value));
  const value = nestedValue || optionalString(args, ['playerName', 'gameId', 'playerId', 'platformId', 'name']);
  if (!value) throw new Error('Missing player identifier');
  return value.startsWith('terraria:') ? value.slice('terraria:'.length) : value;
}

function optionalNestedString(args: Record<string, unknown>, keys: string[]): string | null {
  for (const record of nestedRecords(args)) {
    const value = optionalString(record, keys);
    if (value) return value;
  }
  return null;
}

function recipientName(args: Record<string, unknown>): string | null {
  const recipient = recordValue(args.recipient) || recordValue(recordValue(args.opts)?.recipient);
  const value = recipient && optionalString(recipient, ['gameId', 'name']);
  if (!value) return null;
  return value.startsWith('terraria:') ? value.slice('terraria:'.length) : value;
}

function nestedRecords(args: Record<string, unknown>): Record<string, unknown>[] {
  const records = [args];
  for (const key of ['player', 'recipient', 'opts']) {
    const record = recordValue(args[key]);
    if (record) {
      records.push(record);
      const nestedPlayer = recordValue(record.player);
      if (nestedPlayer) records.push(nestedPlayer);
      const recipient = recordValue(record.recipient);
      if (recipient) records.push(recipient);
    }
  }
  return records;
}

function recordValue(value: unknown): Record<string, unknown> | null {
  return value && typeof value === 'object' && !Array.isArray(value) ? value as Record<string, unknown> : null;
}

function optionalString(args: Record<string, unknown>, keys: string[]): string | null {
  for (const key of keys) {
    const value = args[key];
    if (typeof value === 'string' && value.trim()) return value.trim();
    if (typeof value === 'number' && Number.isFinite(value)) return String(value);
  }
  return null;
}

function requireString(args: Record<string, unknown>, keys: string[]): string {
  const value = optionalString(args, keys);
  if (!value) throw new Error(`Missing required argument: ${keys.join(' or ')}`);
  return value;
}

function requireNumber(args: Record<string, unknown>, keys: string[]): number {
  for (const key of keys) {
    const value = args[key];
    if (typeof value === 'number' && Number.isFinite(value)) return value;
    if (typeof value === 'string' && value.trim() && Number.isFinite(Number(value))) return Number(value);
  }
  throw new Error(`Missing required number argument: ${keys.join(' or ')}`);
}

function parseAmount(args: Record<string, unknown>): number {
  const amount = optionalString(args, ['amount', 'quantity']);
  if (!amount) return 1;
  const parsed = Number.parseInt(amount, 10);
  return Number.isFinite(parsed) && parsed > 0 ? parsed : 1;
}

function toTakaroItem(entry: unknown): TakaroItem | null {
  const record = recordValue(entry);
  if (!record) return null;

  const code = itemString(record.code);
  const name = itemString(record.name);
  const amount = finiteNumber(record.amount);
  if (!code || !name || amount === undefined) return null;

  return { code, name, amount, quality: itemString(record.quality) ?? '' };
}

function itemString(value: unknown): string | null {
  if (typeof value === 'string') return value;
  if (typeof value === 'number' && Number.isFinite(value)) return String(value);
  return null;
}

function finiteNumber(value: unknown): number | undefined {
  if (typeof value === 'number' && Number.isFinite(value)) return value;
  if (typeof value === 'string' && value.trim() && Number.isFinite(Number(value))) return Number(value);
  return undefined;
}

function reasonSuffix(args: Record<string, unknown>): string {
  const reason = optionalString(args, ['reason', 'message']);
  return reason ? ` ${quote(reason)}` : '';
}

interface TakaroBan {
  player: { gameId: string; name: string; platformId: string };
  reason: string;
  expiresAt: string | null;
}

const TICKS_AT_UNIX_EPOCH = 621355968000000000n;
// Takaro sends a permanent ban as a far-future date (3021), and TShock stores one as year 9999.
const PERMANENT_BAN_YEAR = 3000;
const TAKARO_BAN_TAG = /\s*\[takaro:([^\]]+)\]/;

const ISO_8601 = /^(\d{4})-(\d{2})-(\d{2})(?:[T ](\d{2}):(\d{2})(?::(\d{2})(?:\.\d+)?)?(Z|[+-]\d{2}:?\d{2})?)?$/i;

/**
 * banPlayer's expiresAt: null when absent or null (a permanent ban) or when it lies so far
 * ahead that it means permanent, 'past' when it has already passed, else the moment the
 * ban ends. Anything else is invalid_args, never a permanent ban. A time without an offset
 * is UTC, as Takaro sends it.
 */
export function readBanExpiry(value: unknown, now = Date.now()): Date | 'past' | null {
  if (value === undefined || value === null) return null;
  const text = typeof value === 'string' ? value.trim() : '';
  const match = ISO_8601.exec(text);
  if (!match) throw new ActionError('invalid_args', `expiresAt is not an ISO 8601 date: ${JSON.stringify(value)}`);
  const [, year, month, day, hour = '00', minute = '00', second = '00', zone] = match;
  const offset = !zone || zone.toUpperCase() === 'Z' ? 'Z' : `${zone.slice(0, 3)}:${zone.slice(-2)}`;
  const date = new Date(`${year}-${month}-${day}T${hour}:${minute}:${second}${text.match(/\.\d+/)?.[0] ?? ''}${offset}`);
  // Date also rolls 2027-02-30 over into March; only a real calendar day is accepted.
  const calendar = new Date(Date.UTC(Number(year), Number(month) - 1, Number(day)));
  if (Number.isNaN(date.getTime()) || calendar.getUTCMonth() !== Number(month) - 1 || calendar.getUTCDate() !== Number(day)
    || Number(hour) > 23 || Number(minute) > 59 || Number(second) > 59) {
    throw new ActionError('invalid_args', `expiresAt is not a valid date: ${JSON.stringify(value)}`);
  }
  if (date.getTime() <= now) return 'past';
  return date.getUTCFullYear() < PERMANENT_BAN_YEAR ? date : null;
}

/** A failed action whose protocol error code is not the default game_error. */
export class ActionError extends Error {
  constructor(readonly code: 'invalid_args' | 'not_found' | 'game_error', message: string) {
    super(message);
  }
}

function ticksToDate(ticks: unknown): Date | undefined {
  if (typeof ticks !== 'number' && typeof ticks !== 'string') return undefined;
  let value: bigint;
  try {
    value = BigInt(typeof ticks === 'number' ? Math.trunc(ticks) : ticks.trim());
  } catch {
    return undefined;
  }
  return new Date(Number((value - TICKS_AT_UNIX_EPOCH) / 10000n));
}

function banPlayerName(row: TShockBan): string | null {
  const tag = TAKARO_BAN_TAG.exec(row.reason ?? '');
  if (tag?.[1]?.trim()) return tag[1].trim();
  const identifier = (row.identifier ?? row.name ?? '').trim();
  const prefixed = /^(?:name|acc):(.+)$/i.exec(identifier);
  if (prefixed?.[1]?.trim()) return prefixed[1].trim();
  // Bans from before TShock's typed identifiers are a bare name.
  return identifier && !identifier.includes(':') ? identifier : null;
}

function quote(value: string): string {
  return `"${value.replace(/\\/g, '\\\\').replace(/"/g, '\\"')}"`;
}

function errorMessage(err: unknown): string {
  return err instanceof Error ? err.message : String(err);
}
