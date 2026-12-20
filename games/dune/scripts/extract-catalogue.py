#!/usr/bin/env python3
"""Builds the sidecar's bundled item and entity tables from the dedicated server's own files.

    pip install pyooz            # Oodle block decoder, the only dependency
    scripts/extract-catalogue.py --paks <server>/DuneSandbox/Content/Paks --build 27415493

The server's containers are compressed but not encrypted, and its DataTables are cooked with tagged
properties, so the rows can be read without a schema. Run this for every new server build and commit
the result (sidecar/data/items.json and entities.json).
"""
import argparse
import json
import re
import struct
from pathlib import Path

import ooz

OUT = Path(__file__).resolve().parent.parent / "sidecar" / "data"
NONE = 0xFFFFFFFF

# Rows of these tables are unlocks, not things a backpack holds: named for display, never offered.
NOT_GIVEABLE = {"Emotes": "emote", "Customizations": "cosmetic"}
SKIPPED_TABLES = {"FactionReputation", "Gadgets", "ReferenceItem"}


# ── IoStore containers ───────────────────────────────────────────────────────
def read_toc(path):
    """Parses a .utoc into (block size, block entries, chunk offsets, {file name: chunk index})."""
    b = path.read_bytes()
    if b[:16] != b"-==--==--==--==-":
        raise SystemExit(f"{path}: not an IoStore table of contents")
    header, entries, blocks, _, methods, method_len, block_size, dir_size = struct.unpack_from("<8I", b, 20)
    flags = b[80]
    if flags & 2:
        raise SystemExit(f"{path}: encrypted container")
    seeds, = struct.unpack_from("<I", b, 84)
    no_hash, = struct.unpack_from("<I", b, 96)
    o = header + 12 * entries
    offsets = [
        (int.from_bytes(b[o + i * 10:o + i * 10 + 5], "big"), int.from_bytes(b[o + i * 10 + 5:o + i * 10 + 10], "big"))
        for i in range(entries)
    ]
    o += 10 * entries + 4 * (seeds + no_hash)
    block_table = b[o:o + 12 * blocks]
    o += 12 * blocks + methods * method_len
    if flags & 4:  # signed: two signatures and one hash per block
        o += 4 + 2 * struct.unpack_from("<I", b, o)[0] + 20 * blocks
    return block_size, block_table, offsets, read_directory(b[o:o + dir_size])


def read_directory(d):
    if not d:
        return {}
    _, q = fstring(d, 0)

    def table(q, width):
        n, = struct.unpack_from("<I", d, q)
        return [struct.unpack_from(f"<{width}I", d, q + 4 + 4 * width * i) for i in range(n)], q + 4 + 4 * width * n

    dirs, q = table(q, 4)
    files, q = table(q, 3)
    count, = struct.unpack_from("<I", d, q)
    q += 4
    strings = []
    for _ in range(count):
        s, q = fstring(d, q)
        strings.append(s)
    out = {}
    for _, _, _, f in dirs:
        while f != NONE:
            name, following, chunk = files[f]
            out[strings[name]] = chunk
            f = following
    return out


class Paks:
    def __init__(self, folder):
        self.tocs = {p: read_toc(p) for p in sorted(folder.glob("*.utoc"))}

    def find(self, pattern):
        return sorted({f for toc in self.tocs.values() for f in toc[3] if re.fullmatch(pattern, f)})

    def read(self, name):
        for path, (size, blocks, offsets, files) in self.tocs.items():
            if name not in files:
                continue
            offset, length = offsets[files[name]]
            data = b""
            with path.with_suffix(".ucas").open("rb") as fh:
                for i in range(offset // size, (offset + length + size - 1) // size):
                    e = blocks[i * 12:i * 12 + 12]
                    fh.seek(int.from_bytes(e[:5], "little"))
                    raw = fh.read(int.from_bytes(e[5:8], "little"))
                    data += ooz.decompress(raw, int.from_bytes(e[8:11], "little")) if e[11] else raw
            return data[offset % size:offset % size + length]
        raise SystemExit(f"{name} is not in these paks")


# ── cooked packages ──────────────────────────────────────────────────────────
def fstring(b, q):
    n, = struct.unpack_from("<i", b, q)
    q += 4
    if n < 0:
        return b[q:q - 2 * n - 2].decode("utf-16le"), q - 2 * n
    return b[q:q + max(n - 1, 0)].decode("latin1"), q + n


class Package:
    def __init__(self, data):
        self.b = data
        self.header, = struct.unpack_from("<I", data, 4)
        self.names = self._names()

    def _names(self):
        b = self.b
        for o in range(40, 80, 4):  # the summary's size differs between engine versions
            count, _, algorithm = struct.unpack_from("<IIQ", b, o)
            if 0 < count < 1_000_000 and algorithm == 0xC1640000:
                break
        else:
            raise SystemExit("no name table in the package")
        h = o + 16 + 8 * count
        q = h + 2 * count
        names = []
        for i in range(count):
            hi, lo = b[h + 2 * i], b[h + 2 * i + 1]
            length = (hi & 0x7F) << 8 | lo
            if hi & 0x80:
                q += q & 1
                names.append(b[q:q + 2 * length].decode("utf-16le"))
                q += 2 * length
            else:
                names.append(b[q:q + length].decode("latin1"))
                q += length
        return names

    def name(self, q):
        i, number = struct.unpack_from("<II", self.b, q)
        return self.names[i] + (f"_{number - 1}" if number else ""), q + 8

    def properties(self, q):
        """Reads tagged properties up to `None`. Only the types this script uses are decoded."""
        out = {}
        while True:
            key, q = self.name(q)
            if key == "None":
                return out, q
            kind, q = self.name(q)
            size, _ = struct.unpack_from("<ii", self.b, q)
            q += 8
            value = None
            if kind == "StructProperty":
                struct_name, q = self.name(q)
                q += 16
            elif kind == "BoolProperty":
                value = bool(self.b[q])
                q += 1
            elif kind in ("ByteProperty", "EnumProperty", "ArrayProperty", "SetProperty"):
                q += 8
            elif kind == "MapProperty":
                q += 16
            q += 1 + 16 * self.b[q]
            if kind == "TextProperty":
                value = self.text(q)
            elif kind == "NameProperty":
                value = self.name(q)[0]
            elif kind == "StrProperty":
                value = fstring(self.b, q)[0]
            elif kind == "StructProperty" and struct_name == "GameItemStaticData":
                value = self.properties(q)[0]
            out[key] = value
            q += size

    def text(self, q):
        """(string table, key) for a localised text, (None, text) for an inline one."""
        history = self.b[q + 4]
        if history == 11:
            table, p = self.name(q + 5)
            return table.split(".")[-1], fstring(self.b, p)[0]
        if history == 0:
            _, p = fstring(self.b, q + 5)
            _, p = fstring(self.b, p)
            return None, fstring(self.b, p)[0]
        return None

    def rows(self):
        """A DataTable's rows; every byte must be accounted for, so a layout change fails loudly."""
        for start in range(self.header, self.header + 80):
            try:
                _, q = self.properties(start)
                count, = struct.unpack_from("<i", self.b, q + 4)
                q += 8
                rows = {}
                for _ in range(count):
                    key, q = self.name(q)
                    rows[key], q = self.properties(q)
            except (struct.error, IndexError, UnicodeDecodeError):
                continue
            if rows and q == len(self.b):
                return rows
        raise SystemExit("the DataTable layout changed")

    def strings(self):
        for start in range(self.header, self.header + 64):
            try:
                namespace, q = fstring(self.b, start)
                count, = struct.unpack_from("<i", self.b, q)
                if not namespace or not 0 < count < 1_000_000:
                    continue
                q += 4
                out = {}
                for _ in range(count):
                    key, q = fstring(self.b, q)
                    out[key], q = fstring(self.b, q)
                return out
            except (struct.error, IndexError, UnicodeDecodeError):
                continue
        raise SystemExit("the StringTable layout changed")


# ── catalogue ────────────────────────────────────────────────────────────────
def display(text):
    return " ".join(text.split()) if text else None


def is_human(name):
    return bool(name) and "_" not in name and bool(re.search(r"[A-Za-z]{2}", name)) and not re.search(r"\b(test|debug|dummy)\b", name, re.I)


def build(paks):
    tables = {}

    def resolve(text):
        if not text:
            return None
        table, key = text
        if table:
            if table not in tables:
                tables[table] = Package(paks.read(f"{table}.uasset")).strings()
            key = tables[table].get(key)
        return key.strip() if key else None

    items = {}
    for file in paks.find(r"DT_BaseItems_\w+\.uasset"):
        kind = file[len("DT_BaseItems_"):-len(".uasset")]
        if kind in SKIPPED_TABLES:
            continue
        for code, row in Package(paks.read(file)).rows().items():
            name = display(resolve((row.get("StaticData") or {}).get("Name")))
            if not is_human(name) or code.endswith("NPC"):
                continue
            if kind == "Schematics" and not name.lower().endswith("schematic"):
                name += " Schematic"  # the game gives a schematic the name of what it makes
            item = {"code": code, "name": name}
            if kind in NOT_GIVEABLE:
                item["category"] = NOT_GIVEABLE[kind]
                if kind == "Emotes":
                    item["name"] = f"Emote: {name}"
            if row.get("bIsDeprecated"):
                item["deprecated"] = True
            items.setdefault(code.lower(), item)

    entities = {}
    for row in Package(paks.read("CDT_NPCConfigs.uasset")).rows().values():
        name = resolve(row.get("m_DisplayName"))
        internal = row.get("m_InternalName") or ""
        if not is_human(name) or internal.startswith("Deb"):
            continue
        # The internal name of everything made to be fought starts with its tier: T5_Atre_Surv1_...
        hostile = bool(re.match(r"T\d", internal))
        if entities.get(name) != "hostile":
            entities[name] = "hostile" if hostile else "neutral"
    entity_rows = [{"code": n, "name": display(n), "type": t} for n, t in entities.items()]
    entity_rows.append({"code": "ASandwormPawn", "name": "Sandworm", "type": "hostile"})
    return sorted(items.values(), key=lambda r: (r["name"], r["code"])), sorted(entity_rows, key=lambda r: r["name"])


def write(path, build_id, rows):
    head = {"source": f"Dune: Awakening dedicated server files, Steam build {build_id}", "gameBuild": build_id}
    body = ",\n".join("  " + json.dumps(r, ensure_ascii=False) for r in rows)
    path.write_text(json.dumps(head, indent=1)[:-2] + ',\n "rows": [\n' + body + "\n ]\n}\n", encoding="utf-8")
    print(f"{path}: {len(rows)} rows")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--paks", type=Path, required=True)
    parser.add_argument("--build", required=True, help="Steam build id of the server the paks came from")
    parser.add_argument("--out", type=Path, default=OUT)
    args = parser.parse_args()
    items, entities = build(Paks(args.paks))
    write(args.out / "items.json", args.build, items)
    write(args.out / "entities.json", args.build, entities)


if __name__ == "__main__":
    main()
