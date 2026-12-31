import fs from 'node:fs';
import path from 'node:path';
import { createHash } from 'node:crypto';
import { logger } from '../logger.js';

export interface PendingBan {
  gameId: string;
  /** ISO timestamp at which the connector must stop enforcing the ban; '' = permanent. */
  expiresAt: string;
  reason?: string;
}

/**
 * Dune has no native ban at all, and Takaro never sends `unbanPlayer` when a timed ban expires: it expects the
 * connector to lift it. So the whole ban list — permanent and timed alike — is persisted here next to the event
 * cursor and swept by `bans.ts`. `expiresAt: ''` means permanent.
 */
export interface BanStore {
  load(): PendingBan[];
  save(bans: PendingBan[]): void;
  /**
   * A copy of a ban file that could not be fully read, still waiting for an operator to restore or delete it. While
   * one exists the stored list is known to be incomplete, so `listBans` must fail (Takaro would prune the missing bans).
   */
  unrestoredCopy?(): string | null;
}

/**
 * The connector's own ban file. A file that cannot be read at all THROWS (nothing may be written over it). A file
 * that can be read but not parsed, or holds entries that cannot be read, is first copied aside to
 * `<file>.unreadable-<hash>.json`; the entries that could be read are returned and enforced, and `unrestoredCopy`
 * names the copy until an operator restores or deletes it.
 */
export class FileBanStore implements BanStore {
  constructor(private readonly file: string) {}

  load(): PendingBan[] {
    let raw: Buffer;
    try {
      raw = fs.readFileSync(this.file);
    } catch (err) {
      if ((err as NodeJS.ErrnoException).code === 'ENOENT') return [];
      throw new Error(`Cannot read ban store ${this.file}: ${(err as Error).message}`);
    }
    const text = raw.toString('utf8');
    if (!text.trim()) return [];
    let parsed: unknown;
    try {
      parsed = JSON.parse(text) as unknown;
    } catch (err) {
      this.keepCopy(raw, `is corrupt (${(err as Error).message})`);
      return [];
    }
    if (!Array.isArray(parsed)) {
      this.keepCopy(raw, 'is not a JSON array');
      return [];
    }
    const bans: PendingBan[] = [];
    let unreadable = 0;
    for (const entry of parsed) {
      const ban = readEntry(entry);
      if (ban) bans.push(ban);
      else unreadable += 1;
    }
    if (unreadable) this.keepCopy(raw, `has ${unreadable} entr${unreadable === 1 ? 'y' : 'ies'} that could not be read`);
    return bans;
  }

  /** Writes atomically; throws on any IO error so the caller can undo the change and answer an error. */
  save(bans: PendingBan[]): void {
    fs.mkdirSync(path.dirname(path.resolve(this.file)), { recursive: true });
    const tmp = `${this.file}.tmp`;
    fs.writeFileSync(tmp, JSON.stringify(bans));
    fs.renameSync(tmp, this.file);
  }

  unrestoredCopy(): string | null {
    const dir = path.dirname(path.resolve(this.file));
    const prefix = `${path.basename(this.file)}.unreadable-`;
    let names: string[];
    try {
      names = fs.readdirSync(dir);
    } catch {
      return null;
    }
    const copy = names.find((n) => n.startsWith(prefix) && n.endsWith('.json'));
    return copy ? path.join(dir, copy) : null;
  }

  /** Copies the file aside (once per content). Throws when the copy cannot be made, so nothing overwrites the file. */
  private keepCopy(raw: Buffer, problem: string): void {
    const hash = createHash('sha256').update(raw).digest('hex').slice(0, 12);
    const copy = `${this.file}.unreadable-${hash}.json`;
    if (fs.existsSync(copy)) return;
    try {
      fs.writeFileSync(copy, raw, { flag: 'wx' });
    } catch (err) {
      throw new Error(`Ban store ${this.file} ${problem}, and it could not be copied aside: ${(err as Error).message}`);
    }
    logger.warn(
      `Ban store ${this.file} ${problem}. The original is kept in ${copy}; those bans are not enforced and listBans fails ` +
        'until an operator restores them into the ban file and deletes the copy.',
    );
  }
}

/** One stored ban. `expiresAt` null/absent is permanent (an operator may write it that way by hand). */
function readEntry(entry: unknown): PendingBan | null {
  if (!entry || typeof entry !== 'object') return null;
  const b = entry as Record<string, unknown>;
  if (typeof b.gameId !== 'string' || !b.gameId.trim()) return null;
  let expiresAt: string;
  if (b.expiresAt === undefined || b.expiresAt === null || b.expiresAt === '') expiresAt = '';
  else if (typeof b.expiresAt === 'string' && Number.isFinite(Date.parse(b.expiresAt))) expiresAt = b.expiresAt;
  else return null;
  return { ...(b as unknown as PendingBan), expiresAt };
}

export class MemoryBanStore implements BanStore {
  constructor(public bans: PendingBan[] = []) {}
  load(): PendingBan[] {
    return this.bans.map((b) => ({ ...b }));
  }
  save(bans: PendingBan[]): void {
    this.bans = bans.map((b) => ({ ...b }));
  }
}
