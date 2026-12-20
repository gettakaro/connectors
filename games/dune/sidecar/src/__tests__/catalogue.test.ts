import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';
import { Catalogue } from '../dune/catalogue.js';
import { loadConfig } from '../dune/config.js';
// The generator is plain ESM with no dependencies, so the test suite imports its real predicates rather than
// re-implementing them — the rule that decides what ships is the rule that is tested.
import { buildItems, cleanText, fixMojibake, isDevName, validate } from '../../scripts/gen-catalogue.mjs';
import { FIXTURE_ENTITIES, FIXTURE_ITEMS, harness } from './helpers.js';
import type { TakaroItem } from '../dune/types.js';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const DATA_DIR = path.resolve(HERE, '..', '..', 'data');

describe('name quality gate', () => {
  it('rejects the asset-id shapes that have burned a previous campaign', () => {
    for (const bad of [
      'BP_Zombie_C',
      'DT_VehicleTemplates',
      'Power_Pack',
      'PowerPack2',
      'ArrakeenFormals Schematic',
      'D_Neut_Statues_Patent',
      'ITEM',
      'Thing07',
      '',
      '   ',
    ]) {
      expect(isDevName(bad, 'code'), bad).toBe(true);
    }
  });

  it('keeps real display names, including the awkward ones', () => {
    for (const good of [
      'Power Pack Mk2',
      'A Dart for Every Man',
      "Abulurd's Rapture",
      'Albatross Wing Module Mk4',
      'Artisan Disruptor M11',
      'Sandworm',
      // A single plain English word that happens to be its own template id is NOT a dev name.
      'Kindjal',
      'Literjon',
      'Corpse',
    ]) {
      expect(isDevName(good, good), good).toBe(false);
    }
  });

  it('flattens MediaWiki markup, which Takaro would otherwise render raw', () => {
    expect(cleanText('A [[Unique]] disruptor')).toBe('A Unique disruptor');
    expect(cleanText('This [[:Category:Unique|Unique]] blade')).toBe('This Unique blade');
    expect(cleanText("''italics'' and <b>tags</b>")).toBe('italics and tags');
    expect(cleanText('  spaced \n out  ')).toBe('spaced out');
    expect(cleanText(undefined)).toBeUndefined();
    expect(cleanText('   ')).toBeUndefined();
  });
});

describe('generator', () => {
  const api = [
    { item_id: 'PowerPack2', name: 'Power Pack Mk2', short_description: 'Provides power to [[equipment]].' },
    { item_id: 'Literjon', name: 'Literjon', long_description: 'Portable container.' },
    // dropped: no code
    { item_id: null, name: 'Nameless' },
    // dropped: dev-style name
    { item_id: 'D_ChoamSet', name: 'D_ChoamSet' },
    // dropped: duplicate code, first wins
    { item_id: 'PowerPack2', name: 'Power Pack Mk2 (dupe)' },
  ];

  it('drops exactly what it cannot ship, and says why', () => {
    const { rows, dropped } = buildItems(api);
    expect(rows.map((r) => r.code)).toEqual(['Literjon', 'PowerPack2']); // sorted by name
    expect(dropped).toEqual({ noCode: 1, noName: 0, devName: 1, duplicate: 1 });
    expect(rows.find((r) => r.code === 'PowerPack2')?.description).toBe('Provides power to equipment.');
  });

  it('sorts by display name, because that is the order a human browses', () => {
    const { rows } = buildItems([
      { item_id: 'z', name: 'Aaa' },
      { item_id: 'a', name: 'Zzz' },
    ]);
    expect(rows.map((r) => r.name)).toEqual(['Aaa', 'Zzz']);
  });

  it('its own validator passes on its own output', () => {
    const { rows } = buildItems(api);
    expect(validate(rows, 'items')).toEqual([]);
  });

  it('the validator is what would stop a bad catalogue being written', () => {
    expect(validate([{ code: 'BP_X', name: 'BP_X_C' }], 'items')).toHaveLength(1);
    expect(validate([{ code: 'A', name: 'Alpha' }, { code: 'a', name: 'Alpha again' }], 'items')).toContain('items: duplicate code a');
  });
});

describe('the loader reports the catalogue honestly', () => {
  it('echoes the source so /health can tell a generated catalogue from a stub', () => {
    const catalogue = new Catalogue({ itemsFile: FIXTURE_ITEMS, entitiesFile: FIXTURE_ENTITIES });
    catalogue.load();
    expect(catalogue.status()).toMatchObject({ items: 3, itemsSource: 'test fixture', entities: 2 });
  });

  it('an absent catalogue is an empty list plus a warning, never a crash', () => {
    const catalogue = new Catalogue({ itemsFile: path.join(DATA_DIR, 'does-not-exist.json'), entitiesFile: '' });
    catalogue.load();
    expect(catalogue.listItems()).toEqual([]);
    expect(catalogue.status()).toMatchObject({ items: 0, itemsSource: 'none' });
  });

  it('listItems never returns a code as a name', async () => {
    const h = await harness();
    const items = (await h.adapter.handleAction('listItems', {})) as TakaroItem[];
    expect(items.length).toBeGreaterThan(0);
    for (const item of items) expect(isDevName(item.name, item.code)).toBe(false);
  });
});

describe('the bundled tables', () => {
  const bundled = { itemsFile: path.join(DATA_DIR, 'items.json'), entitiesFile: path.join(DATA_DIR, 'entities.json') };
  const load = (wikiItemsFile?: string) => {
    const catalogue = new Catalogue({ ...bundled, wikiItemsFile });
    catalogue.load();
    return catalogue;
  };
  const wikiFile = (content: string) => {
    const file = path.join(fs.mkdtempSync(path.join(os.tmpdir(), 'dune-wiki-')), 'wiki-items.json');
    fs.writeFileSync(file, content);
    return file;
  };

  it('are what a default configuration loads, with no network and no generator run', () => {
    const config = loadConfig({ DUNE_PG_URL: 'postgres://u:p@h/db', TAKARO_DATA_DIR: '/somewhere/else' });
    expect(config).toMatchObject(bundled);
    const catalogue = load(path.join(DATA_DIR, 'no-such-wiki-file.json'));
    expect(catalogue.listItems().length).toBeGreaterThan(2000);
    expect(catalogue.listEntities().length).toBeGreaterThan(300);
    expect(catalogue.displayName('Ammo')).toBe('Light Darts');
    expect(catalogue.displayName('SolarisCoin')).toBe('Solari');
  });

  it('hold readable names and unique codes', () => {
    for (const file of Object.values(bundled)) {
      const { rows } = JSON.parse(fs.readFileSync(file, 'utf8')) as { rows: { code: string; name: string }[] };
      expect(new Set(rows.map((r) => r.code)).size).toBe(rows.length);
      expect(rows.filter((r) => /_/.test(r.name) || r.name !== r.name.trim() || !/[a-z]{2}/i.test(r.name))).toEqual([]);
    }
  });

  it('tell hostile NPCs from neutral ones', () => {
    const type = (code: string) => load().listEntities().find((e) => e.code === code)?.type;
    expect(type('Atreides Hoplite')).toBe('hostile');
    expect(type('Banker')).toBe('neutral');
  });

  it('keep a name for emotes and deprecated items but do not offer them', () => {
    const catalogue = load();
    const offered = new Set(catalogue.listItems().map((i) => i.code));
    for (const code of ['Emote_Bow_01', 'D_KindjalSchematic']) {
      expect(catalogue.displayName(code)).toBeTruthy();
      expect(offered.has(code)).toBe(false);
    }
  });

  it('take descriptions and new items from the wiki, but keep the game names', () => {
    const before = load().listItems().length;
    const catalogue = load(
      wikiFile(
        JSON.stringify({
          rows: [
            { code: 'Ammo', name: 'Wrong Name', description: 'Small darts.' },
            { code: 'BrandNewThing', name: 'Brand New Thing' },
            { code: 'D_RetiredThing', name: 'Retired Thing' },
          ],
        }),
      ),
    );
    expect(catalogue.listItems('Ammo').find((i) => i.code === 'Ammo')).toEqual({ code: 'Ammo', name: 'Light Darts', description: 'Small darts.' });
    expect(catalogue.listItems('BrandNewThing')).toHaveLength(1);
    expect(catalogue.listItems('D_RetiredThing')).toEqual([]);
    expect(catalogue.listItems()).toHaveLength(before + 1);
  });

  it('survive a broken wiki file', () => {
    expect(load(wikiFile('<html>502 Bad Gateway</html>')).listItems()).toEqual(load().listItems());
  });
});

describe('fixMojibake', () => {
  it('repairs UTF-8 read back as Windows-1252, as one wiki item name was', () => {
    expect(fixMojibake('Cultivating Hufuf Vines in Artificial Environments \u00e2\u20ac\u201d E. Goetha')).toBe(
      'Cultivating Hufuf Vines in Artificial Environments \u2014 E. Goetha',
    );
    expect(fixMojibake('Caf\u00c3\u00a9')).toBe('Caf\u00e9');
  });
  it('leaves correct text alone', () => {
    for (const ok of ['A Dart for Every Man', 'Fila\u2019s Regret', 'Faufreluches \u2014 a dart', 'Caf\u00e9 \u00c2ge']) expect(fixMojibake(ok)).toBe(ok);
  });
});
