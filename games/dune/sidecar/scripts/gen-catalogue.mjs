#!/usr/bin/env node
/**
 * gen-catalogue.mjs — fetches the optional wiki additions to the bundled item table.
 *
 * `data/items.json` ships with the connector and holds the game's own names (`scripts/extract-catalogue.py`). This
 * writes `data/wiki-items.json` beside it, which the sidecar merges in at start: item descriptions, and items that a
 * newer game build introduced. Nothing depends on it, so a wiki outage costs descriptions and nothing else.
 *
 *   code → `items.template_id` in Postgres, and what `AddItemToInventory.ItemName` expects
 *   name → the display name; a row with an asset id for a name is dropped
 *
 * Source: the Dune: Awakening Community Wiki's public read-only API (https://api.awakening.wiki/items), whose
 * `item_id` field is the game's template id. **It is CC BY-NC-SA 4.0**, so the output is never committed or released;
 * see `data/ATTRIBUTION.md`.
 *
 * Usage:
 *   node gen-catalogue.mjs                       # fetch and write into the sidecar's data/
 *   node gen-catalogue.mjs --out DIR             # write somewhere else
 *   node gen-catalogue.mjs --input items.json    # use a saved API response instead of the network
 *   node gen-catalogue.mjs --dry-run             # report only, write nothing
 *   node gen-catalogue.mjs --licence             # print the attribution block and exit
 */

import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const DEFAULT_OUT = path.resolve(HERE, '..', 'data');

const SOURCE = {
  name: 'Dune: Awakening Community Wiki API',
  url: 'https://api.awakening.wiki/items',
  site: 'https://awakening.wiki',
  licence: 'CC-BY-NC-SA-4.0',
  licenceName: 'Creative Commons Attribution-NonCommercial-ShareAlike 4.0 International',
  licenceUrl: 'https://creativecommons.org/licenses/by-nc-sa/4.0/',
  note: 'Dune: Awakening game content and materials © Funcom Oslo AS.',
};

const PAGE_SIZE = 200;
const PAGE_TIMEOUT_MS = 20_000;

// ---------------------------------------------------------------------------
// Name quality — the whole point of the generator
// ---------------------------------------------------------------------------

/**
 * A "dev name" is anything that looks like an asset id rather than English. The wiki is hand-written, so most rows
 * are fine, but a few are stubs where an editor pasted the asset name into the title field — those are exactly the
 * rows that must not reach Takaro.
 */
export function isDevName(name, code) {
  if (!name) return true;
  const n = name.trim();
  if (!n) return true;
  if (/_/.test(n)) return true; // Snake_Case / Asset_Names
  if (/^(BP|DT|SK|SM|T|D|UI|WBP|ABP)_/.test(n)) return true; // UE asset prefixes
  if (/[a-z][A-Z]/.test(n)) return true; // a CamelCaseRun anywhere
  if (!/[a-z]/.test(n)) return true; // ALLCAPS ids
  // `Thing07` — but ONLY as a single token: "Albatross Wing Module Mk4" and "Artisan Disruptor M11" are real
  // in-game names and must survive.
  if (!/\s/.test(n) && /^[A-Za-z]+\d+$/.test(n)) return true;
  // `name === code` is NOT by itself a dev name: a single plain English word can legitimately be its own id
  // ("Kindjal", "Literjon", "Corpse"). It is only suspicious once it also looks like an asset id, which the rules
  // above already cover — so anything reaching here is accepted.
  return false;
}

// Windows-1252 characters for bytes 0x80-0x9F, which Latin-1 leaves as control codes.
const CP1252 = new Map(
  [...'\u20ac\u0081\u201a\u0192\u201e\u2026\u2020\u2021\u02c6\u2030\u0160\u2039\u0152\u008d\u017d\u008f\u0090\u2018\u2019\u201c\u201d\u2022\u2013\u2014\u02dc\u2122\u0161\u203a\u0153\u009d\u017e\u0178'].map((ch, i) => [ch, 0x80 + i]),
);

/**
 * Some wiki rows were saved as UTF-8 read back as Windows-1252 ("â€”" for "—"). Undo that when the text decodes
 * cleanly as UTF-8; anything else is returned unchanged.
 */
export function fixMojibake(value) {
  if (typeof value !== 'string' || !/[\u00c2-\u00f4][\u0080-\u00bf\u0152-\u2122]/.test(value)) return value;
  const bytes = [];
  for (const ch of value) {
    const code = ch.codePointAt(0);
    if (code <= 0xff && !(code >= 0x80 && code <= 0x9f)) bytes.push(code);
    else if (CP1252.has(ch)) bytes.push(CP1252.get(ch));
    else return value;
  }
  try {
    return new TextDecoder('utf-8', { fatal: true }).decode(Uint8Array.from(bytes));
  } catch {
    return value;
  }
}

/** Wiki text carries MediaWiki link markup; Takaro shows it raw, so it is flattened here. */
export function cleanText(value) {
  if (typeof value !== 'string') return undefined;
  const out = fixMojibake(value)
    .replace(/\[\[:?(?:[^\]|]*\|)?([^\]|]+)\]\]/g, '$1') // [[Category:Unique|Unique]] → Unique
    .replace(/'{2,}/g, '')
    .replace(/<[^>]+>/g, '')
    .replace(/\s+/g, ' ')
    .trim();
  return out || undefined;
}

// ---------------------------------------------------------------------------
// Fetch
// ---------------------------------------------------------------------------

async function fetchAllItems() {
  const rows = [];
  for (let page = 1; ; page += 1) {
    const url = `${SOURCE.url}?limit=${PAGE_SIZE}&page=${page}`;
    const response = await fetch(url, { headers: { accept: 'application/json' }, signal: AbortSignal.timeout(PAGE_TIMEOUT_MS) });
    if (!response.ok) throw new Error(`${url} answered HTTP ${response.status}`);
    const body = await response.json();
    const list = Array.isArray(body?.list) ? body.list : [];
    rows.push(...list);
    process.stderr.write(`  page ${page}: ${list.length} row(s), ${rows.length}/${body?.pageInfo?.totalRows ?? '?'}\n`);
    if (body?.pageInfo?.isLastPage || list.length === 0) break;
    if (page > 200) throw new Error('refusing to page forever; the API never reported a last page');
  }
  return rows;
}

// ---------------------------------------------------------------------------
// Build
// ---------------------------------------------------------------------------

export function buildItems(raw) {
  const rows = [];
  const byCode = new Map();
  const dropped = { noCode: 0, noName: 0, devName: 0, duplicate: 0 };
  const droppedExamples = [];

  for (const entry of raw) {
    const code = typeof entry?.item_id === 'string' ? entry.item_id.trim() : '';
    if (!code) {
      dropped.noCode += 1;
      continue;
    }
    const name = typeof entry?.name === 'string' ? fixMojibake(entry.name).trim() : '';
    if (!name) {
      dropped.noName += 1;
      if (droppedExamples.length < 20) droppedExamples.push({ code, name, why: 'no name' });
      continue;
    }
    if (isDevName(name, code)) {
      dropped.devName += 1;
      if (droppedExamples.length < 20) droppedExamples.push({ code, name, why: 'dev-style name' });
      continue;
    }
    if (byCode.has(code)) {
      dropped.duplicate += 1;
      continue;
    }
    const row = { code, name };
    const description = cleanText(entry.short_description) ?? cleanText(entry.long_description);
    if (description) row.description = description.length > 400 ? `${description.slice(0, 397)}…` : description;
    byCode.set(code, row);
    rows.push(row);
  }

  rows.sort((a, b) => a.name.localeCompare(b.name, 'en'));
  return { rows, dropped, droppedExamples };
}

// ---------------------------------------------------------------------------
// Validate — the generator refuses to write a catalogue it would not defend
// ---------------------------------------------------------------------------

export function validate(rows, label) {
  const problems = [];
  const seen = new Set();
  for (const row of rows) {
    if (!row.code) problems.push(`${label}: a row has no code`);
    if (!row.name) problems.push(`${label}: ${row.code} has no name`);
    if (seen.has(row.code.toLowerCase())) problems.push(`${label}: duplicate code ${row.code}`);
    seen.add(row.code.toLowerCase());
    if (isDevName(row.name, row.code)) problems.push(`${label}: ${row.code} has a dev-style name '${row.name}'`);
  }
  return problems;
}

// ---------------------------------------------------------------------------
// Main
// ---------------------------------------------------------------------------

function parseArgs(argv) {
  const args = { out: DEFAULT_OUT, input: null, dryRun: false, licence: false };
  for (let i = 0; i < argv.length; i += 1) {
    const arg = argv[i];
    if (arg === '--out') args.out = path.resolve(argv[++i] ?? '');
    else if (arg === '--input') args.input = path.resolve(argv[++i] ?? '');
    else if (arg === '--dry-run') args.dryRun = true;
    else if (arg === '--licence' || arg === '--license') args.licence = true;
    else if (arg === '--help' || arg === '-h') args.help = true;
    else throw new Error(`Unknown argument '${arg}'`);
  }
  return args;
}

async function main() {
  const args = parseArgs(process.argv.slice(2));
  if (args.help) {
    process.stdout.write(fs.readFileSync(fileURLToPath(import.meta.url), 'utf8').split('*/')[0].replace(/^\/\*\*?/, ''));
    return;
  }
  if (args.licence) {
    process.stdout.write(`${SOURCE.name} <${SOURCE.site}> — ${SOURCE.licenceName} (${SOURCE.licence}, ${SOURCE.licenceUrl})\n${SOURCE.note}\n`);
    return;
  }

  let raw;
  if (args.input) {
    process.stderr.write(`Reading ${args.input}\n`);
    const parsed = JSON.parse(fs.readFileSync(args.input, 'utf8'));
    raw = Array.isArray(parsed) ? parsed : (parsed.list ?? []);
  } else {
    process.stderr.write(`Fetching ${SOURCE.url}\n`);
    raw = await fetchAllItems();
  }

  const generatedAt = new Date().toISOString();
  const { rows: items, dropped, droppedExamples } = buildItems(raw);

  const problems = validate(items, 'items');
  if (problems.length) {
    process.stderr.write(`\nREFUSING TO WRITE — ${problems.length} problem(s):\n${problems.slice(0, 20).map((p) => `  ${p}`).join('\n')}\n`);
    process.exitCode = 1;
    return;
  }

  process.stderr.write(
    `\n${raw.length} API row(s) → ${items.length} item(s).\n` +
      `Dropped: ${dropped.noCode} without a code, ${dropped.noName} without a name, ${dropped.devName} with a dev-style name, ${dropped.duplicate} duplicate.\n`,
  );
  if (droppedExamples.length) {
    process.stderr.write(`Dropped examples:\n${droppedExamples.map((d) => `  ${d.code} → '${d.name}' (${d.why})`).join('\n')}\n`);
  }
  process.stderr.write(`\nSample:\n${items.slice(0, 10).map((r) => `  ${r.code.padEnd(40)} ${r.name}`).join('\n')}\n`);

  if (args.dryRun) {
    process.stderr.write('\n--dry-run: nothing written.\n');
    return;
  }

  fs.mkdirSync(args.out, { recursive: true });
  const meta = { source: SOURCE.name, sourceUrl: SOURCE.url, license: SOURCE.licence, licenseUrl: SOURCE.licenceUrl, generatedAt };
  const file = path.join(args.out, 'wiki-items.json');
  fs.writeFileSync(file, `${JSON.stringify({ ...meta, rows: items }, null, 1)}\n`);
  process.stderr.write(`\nWrote ${file}\n`);
}

if (process.argv[1] && fileURLToPath(import.meta.url) === path.resolve(process.argv[1])) {
  main().catch((err) => {
    process.stderr.write(`${err.message}\n`);
    process.exitCode = 1;
  });
}
