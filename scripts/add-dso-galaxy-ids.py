#!/usr/bin/env python3
"""
Add the PGC, UGC, UGCA, MCG and ESO names from OpenNGC's Identifiers column
to an existing dso.db, without rebuilding it.

build-dso-catalog.py writes these aliases itself. This script brings a
catalogue built before that change up to the same state, so the bundled
dso.db does not have to be regenerated from every source (the star and
"Notable" rows come from other builders).

Rows changed, matching the build script:
  - the NGC/IC row and the addendum row whose name is the OpenNGC display name;
  - the M and C rows whose first alias is that display name.

Usage:
    python scripts/add-dso-galaxy-ids.py [--db PATH] [--cache DIR]
Reads OpenNGC.csv and OpenNGC-addendum.csv from scripts/.dso-cache (the
build script's download cache). Running it twice changes nothing.
"""
import argparse
import csv
import importlib.util
import re
import sqlite3
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
spec = importlib.util.spec_from_file_location(
    "build_dso", ROOT / "scripts" / "build-dso-catalog.py")
build = importlib.util.module_from_spec(spec)
spec.loader.exec_module(build)


def display_names(cache: Path) -> dict:
    """OpenNGC display name -> identifier aliases."""
    out = {}
    with (cache / "OpenNGC.csv").open(encoding="utf-8", errors="replace") as f:
        for row in csv.DictReader(f, delimiter=";"):
            m = re.match(r"^(NGC|IC)(\d+)$", (row.get("Name") or "").strip())
            if not m or (row.get("Type") or "").strip() in ("Dup", "NonEx"):
                continue
            ids = build.openngc_identifier_aliases(row)
            if ids:
                out[f"{m.group(1)} {m.group(2).lstrip('0') or '0'}"] = ids
    with (cache / "OpenNGC-addendum.csv").open(encoding="utf-8", errors="replace") as f:
        for row in csv.DictReader(f, delimiter=";"):
            m = re.match(r"^([A-Za-z]+)([0-9][\w-]*)$", (row.get("Name") or "").strip())
            if not m or (row.get("Type") or "").strip() in ("Dup", "NonEx"):
                continue
            cat, cat_id = m.group(1), m.group(2)
            cat_id = cat_id.lstrip("0") or "0" if cat_id.isdigit() else cat_id
            display = f"{cat}{cat_id}" if cat in ("M", "C") else f"{cat} {cat_id}"
            ids = [a for a in build.openngc_identifier_aliases(row) if a != display]
            if ids:
                out[display] = ids
    return out


def main() -> int:
    p = argparse.ArgumentParser()
    p.add_argument("--db", type=Path, default=build.default_output(ROOT))
    p.add_argument("--cache", type=Path, default=ROOT / "scripts" / ".dso-cache")
    a = p.parse_args()

    ids = display_names(a.cache)
    con = sqlite3.connect(a.db)
    changed = 0
    for rowid, cat, name, aliases in con.execute(
            "SELECT id, catalog, name, aliases FROM objects").fetchall():
        tokens = [t for t in (aliases or "").split("|") if t]
        if cat in ("M", "C") and tokens:
            key = tokens[0]
        else:
            key = name
        extra = [x for x in ids.get(key, []) if x not in tokens and x != name]
        if not extra:
            continue
        con.execute("UPDATE objects SET aliases = ? WHERE id = ?",
                    ("|".join(tokens + extra), rowid))
        changed += 1
    con.commit()
    con.execute("VACUUM")
    con.close()
    print(f"{len(ids)} OpenNGC objects carry galaxy ids; {changed} rows updated in {a.db}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
