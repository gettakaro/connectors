# Item and entity tables

| File | Contents | Source |
|---|---|---|
| `items.json` | Every item of the game build it names, with the in-game English name. | The dedicated server's own data tables, read by `scripts/extract-catalogue.py`. |
| `entities.json` | Every NPC with an in-game name, plus the sandworm. | Same. |
| `wiki-items.json` | Optional, not in this repository or in a release: item descriptions, and items newer than `items.json`. | [Dune: Awakening Community Wiki](https://awakening.wiki), written by `npm run catalogue`. |

The connector works fully without `wiki-items.json`. The Docker image tries to fetch it while it builds and carries on
when the wiki is unreachable. The game's names always win over the wiki's.

Rows marked `deprecated` (retired by the game) and rows with a `category` (emotes, cosmetics) keep a readable name in
inventories but are not offered as items to give.

## Rights

Dune: Awakening game content and materials © Funcom Oslo AS.

`wiki-items.json` holds item names and descriptions from the Dune: Awakening Community Wiki, licensed **CC BY-NC-SA
4.0** (<https://creativecommons.org/licenses/by-nc-sa/4.0/>): non-commercial and share-alike. An operator fetching it
for their own server is within that licence; redistributing it in a connector build is not clearly so, which is why the
repository and the release leave it out. The file carries its source and licence in its header.
