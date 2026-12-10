#!/usr/bin/env python3
"""
Nebula and cluster catalogues that OpenNGC does not carry, added to dso.db:

  B     Barnard dark nebulae            VizieR VII/220A (Barnard 1927)
  vdB   van den Bergh reflection nebulae VizieR VII/21 (1966), positions from SIMBAD
  Ced   Cederblad bright nebulae        VizieR VII/231 (1946)
  RCW   southern H-alpha regions        VizieR VII/216 (Rodgers+ 1960)
  Gum   southern HII regions            SIMBAD through Sesame (Gum 1955)
  CG    cometary globules               SIMBAD through Sesame (Zealey+ 1983)
  PN    galactic planetary nebulae      VizieR V/84 (Strasbourg-ESO, Acker+ 1992)
  OCl   open clusters                   VizieR B/ocl (Dias+ 2002-2015)

When the source names an object the catalogue already has (Ced 55d is NGC
1976, RCW 1 is NGC 2327, Gum 4 is NGC 2359), the existing row gets the new
designation as an alias and no second row is written. A reflection nebula is
merged the same way when an NGC, IC or Sh2 nebula lies within a few arcminutes
of its star. Notable rows (build-named-objects.py) are never edited here
except for the spelling pass at the end; when one already carries a
designation, that object is skipped.

Run order for a full rebuild:
    build-dso-catalog.py, build-star-catalog.py, build-named-objects.py,
    add-dso-galaxy-ids.py, then this script.
Running it again replaces the rows it wrote the last time (their ids are
kept in the table build_extra_rows).

The input files sit in scripts/.dso-cache (vizier/ and sesame/). They are not
downloaded here: fetch them as described in that folder's ReadMe files.

    python scripts/build-extra-catalogs.py [--db PATH] [--cache DIR]
"""
import argparse
from collections import Counter
import math
import re
import sqlite3
import sys
from pathlib import Path

import numpy as np
from astropy import units as u
from astropy.coordinates import FK4, FK5, SkyCoord, get_constellation

ROOT = Path(__file__).resolve().parent.parent
DEFAULT_DB = ROOT / "src" / "NINA.Polaris" / "wwwroot" / "catalogs" / "dso" / "dso.db"
DEFAULT_CACHE = ROOT / "scripts" / ".dso-cache"

OWNED = "build_extra_rows"
# The aliases a row had before this script added to it, so a rerun starts
# from the same catalogue instead of piling onto its own earlier output.
TOUCHED = "build_extra_aliases"


# ---------------------------------------------------------------------
# Designation spelling: a copy of NINA.Polaris.Services.Sky.DesignationQuery,
# so that every row stores the form a typed query is rewritten to.
# ---------------------------------------------------------------------

_RULES = [
    (r"^(M|C)\s*0*(\d+)$", lambda m: m[1].upper() + m[2]),
    (r"^(NGC|IC)\s*0*(\d+)\s*([A-Za-z]?)$", lambda m: f"{m[1].upper()} {m[2]}{m[3].upper()}"),
    (r"^(PGC|LEDA)\s*0*(\d+)$", lambda m: f"PGC {m[2]}"),
    (r"^(UGCA|UGC)\s*0*(\d+)$", lambda m: f"{m[1].upper()} {m[2]}"),
    (r"^MCG\s*([+-]?)\s*(\d+)\s*-\s*(\d+)\s*-\s*(\d+)$",
     lambda m: f"MCG {m[1] or '+'}{int(m[2]):02d}-{int(m[3]):02d}-{int(m[4]):03d}"),
    (r"^ESO\s*(\d+)\s*-\s*(\w+)$", lambda m: f"ESO {int(m[1]):03d}-{m[2].upper()}"),
    (r"^(?:Sh\s*2|Sharpless)\s*-?\s*0*(\d+)$", lambda m: f"Sh2 {m[1]}"),
    (r"^(?:B|Barnard)\s*0*(\d+)([a-z]?)$", lambda m: f"B {m[1]}{m[2].lower()}"),
    (r"^(?:vdB|van\s+den\s+Bergh)\s*0*(\d+)$", lambda m: f"vdB {m[1]}"),
    (r"^(?:Ced|Cederblad)\s*0*(\d+)([a-z]?)$", lambda m: f"Ced {m[1]}{m[2].lower()}"),
    (r"^(Cr|Collinder|Mel|Melotte|Tr|Trumpler)\s*0*(\d+)$",
     lambda m: {"CR": "Cr", "COLLINDER": "Cr", "MEL": "Mel", "MELOTTE": "Mel"}.get(m[1].upper(), "Tr") + " " + m[2]),
    (r"^(LDN|LBN|RCW|Gum|CG|Abell)\s*0*(\d+)([a-z]?)$",
     lambda m: {"GUM": "Gum", "ABELL": "Abell"}.get(m[1].upper(), m[1].upper()) + f" {m[2]}{m[3].lower()}"),
]
_RULES = [(re.compile(p, re.IGNORECASE), f) for p, f in _RULES]


def canon(s: str) -> str:
    q = re.sub(r"\s+", " ", (s or "").strip())
    for rx, f in _RULES:
        m = rx.match(q)
        if m:
            return f(m)
    return q


# ---------------------------------------------------------------------
# Sky helpers
# ---------------------------------------------------------------------

def to_j2000(ra_deg, dec_deg, equinox):
    """FK4 position at a Besselian equinox -> J2000 (hours, degrees)."""
    c = SkyCoord(ra=ra_deg * u.deg, dec=dec_deg * u.deg, frame=FK4(equinox=equinox))
    j = c.transform_to(FK5(equinox="J2000"))
    return j.ra.hour, j.dec.deg


def sep_arcmin(ra1h, de1, ra2h, de2):
    a1, d1, a2, d2 = map(math.radians, (ra1h * 15, de1, ra2h * 15, de2))
    c = math.sin(d1) * math.sin(d2) + math.cos(d1) * math.cos(d2) * math.cos(a1 - a2)
    return math.degrees(math.acos(max(-1.0, min(1.0, c)))) * 60


def num(s):
    s = (s or "").strip()
    try:
        return float(s)
    except ValueError:
        return None


# ---------------------------------------------------------------------
# The catalogue as it stands, with an index of every name and alias
# ---------------------------------------------------------------------

class Catalogue:
    def __init__(self, con):
        self.con = con
        self.rows = {}          # id -> dict
        self.index = {}         # canonical lower -> set(id)
        self.pending = []       # rows to insert
        for rid, cat, name, common, typ, ra, dec, size, aliases in con.execute(
                "SELECT id, catalog, name, common_name, type, ra_hours, dec_deg, size_arcmin, aliases FROM objects"):
            self._load(rid, dict(catalog=cat, name=name, common=common, type=typ, ra=ra, dec=dec,
                                 size=size, aliases=[a for a in (aliases or "").split("|") if a],
                                 orig=aliases))
        self.next_id = -1
        self.added_aliases = 0
        self.merged_by_position = []

    def _load(self, rid, row):
        self.rows[rid] = row
        for t in [row["name"]] + row["aliases"]:
            self.index.setdefault(canon(t).lower(), set()).add(rid)

    def find(self, designation):
        return [self.rows[i] | {"id": i} for i in self.index.get(canon(designation).lower(), ())]

    def near(self, ra, dec, radius_arcmin, catalogs, type_words):
        out = []
        for rid, r in self.rows.items():
            if r["catalog"] not in catalogs:
                continue
            if abs(r["dec"] - dec) * 60 > radius_arcmin + 120:
                continue
            if not any(w in (r["type"] or "") for w in type_words):
                continue
            # A fixed radius, not the old row's size: vdB 142 (the Elephant's
            # Trunk) sits inside IC 1396 and is a target of its own.
            d = sep_arcmin(ra, dec, r["ra"], r["dec"])
            if d <= radius_arcmin:
                out.append((d, r | {"id": rid}))
        return [r for _, r in sorted(out, key=lambda x: x[0])]

    def same_object(self, typ, ra, dec):
        """An existing row of the same kind within 1': the same cloud, cluster
        or nebula under another catalogue's name (B 100 is LDN 443, Abell 50
        is NGC 6742, Melotte 25 is the Hyades)."""
        mine = families(typ)
        for rid, r in self.rows.items():
            if rid < 0 or abs(r["dec"] - dec) > 0.02 or r["catalog"] in ("HR", "Star", "WR"):
                continue
            if mine & families(r["type"]) and sep_arcmin(ra, dec, r["ra"], r["dec"]) <= 1.0:
                return r | {"id": rid}
        return None

    def add_alias(self, rid, alias):
        r = self.rows[rid]
        if r["catalog"] == "Notable":
            return
        have = {a.lower() for a in r["aliases"]} | {r["name"].lower()}
        if alias.lower() in have:
            return
        r["aliases"].append(alias)
        r["dirty"] = True
        self.index.setdefault(canon(alias).lower(), set()).add(rid)
        self.added_aliases += 1

    def add_row(self, catalog, cat_id, name, common, typ, ra, dec, size, aliases, mag=None):
        aliases = list(dict.fromkeys(a for a in aliases if a and a != name))
        twin = self.same_object(typ, ra % 24, dec)
        if twin is not None:
            self.merged_by_position.append((name, twin["name"]))
            for r in [twin] + [x for x in self.find(twin["name"]) if x["id"] != twin["id"]]:
                for a in [name] + aliases:
                    self.add_alias(r["id"], a)
            return None
        row = dict(catalog=catalog, cat_id=cat_id, name=name, common=common, type=typ,
                   ra=ra % 24, dec=dec, size=size, mag=mag, aliases=aliases, new=True)
        self._load(self.next_id, row)
        self.next_id -= 1
        return row


def families(typ):
    t = typ or ""
    if "Planetary" in t:
        return {"pn"}
    if "Dark" in t:
        return {"dark"}
    out = set()
    if "Cluster" in t and "Galax" not in t and "Globular" not in t:
        out.add("ocl")
    if "Nebula" in t or "HII" in t or "Supernova" in t:
        out.add("neb")
    return out


def close(rows, ra, dec, limit_arcmin):
    """The rows that really are at this position: a cross-identification
    that lands far away names some other object with the same label."""
    return [r for r in rows if sep_arcmin(r["ra"], r["dec"], ra, dec) <= max(limit_arcmin, 0.5 * (r["size"] or 0))]


def known(cat, *designations):
    """Rows that already carry one of these designations."""
    for d in designations:
        hit = cat.find(d)
        if hit:
            return hit
    return []


# ---------------------------------------------------------------------
# Sources
# ---------------------------------------------------------------------

def sesame(path: Path):
    """Parse a Sesame -oI answer: position, SIMBAD type, main id, names."""
    if not path.exists():
        return None
    ra = dec = otype = main = None
    names, ids = [], []
    for line in path.read_text(encoding="utf-8", errors="replace").splitlines():
        if line.startswith("%J ") and ra is None:
            p = line[3:].split()
            ra, dec = float(p[0]) / 15, float(p[1])
        elif line.startswith("%C.0 "):
            otype = line[5:].strip()
        elif line.startswith("%I.0 "):
            main = " ".join(line[5:].split())
        elif line.startswith("%I "):
            t = " ".join(line[3:].split())
            if t.startswith("NAME "):
                names.append(t[5:])
            else:
                ids.append(t)
    if ra is None or otype is None:
        return None
    return dict(ra=ra, dec=dec, otype=otype, main=main, names=names, ids=ids)


SIMBAD_TYPE = {
    "HII": "HII Region", "RNe": "Reflection Nebula", "DNe": "Dark Nebula", "CGb": "Dark Nebula",
    "MoC": "Dark Nebula", "PN": "Planetary Nebula", "OpC": "Open Cluster", "Cl*": "Open Cluster",
    "SNR": "Supernova Remnant", "bub": "Nebula", "ISM": "Nebula",
}


def barnard(cat, cache):
    added = 0
    for line in (cache / "vizier" / "VII_220A_barnard.dat").read_text().splitlines():
        line = line.ljust(44)
        n = line[1:5].strip()
        if not n:
            continue
        name = f"B {n}"
        if known(cat, name):
            for r in cat.find(name):
                cat.add_alias(r["id"], f"Barnard {n}")
            continue
        ra = int(line[22:24]) + int(line[25:27]) / 60 + (num(line[28:30]) or 0) / 3600
        dec = int(line[33:35]) + int(line[36:38]) / 60
        if line[32] == "-":
            dec = -dec
        cat.add_row("B", n, name, None, "Dark Nebula", ra, dec, num(line[39:44]), [f"Barnard {n}"])
        added += 1
    return added


def van_den_bergh(cat, cache):
    added = merged = 0
    for line in (cache / "vizier" / "VII_21_catalog.dat").read_text().splitlines():
        line = line.ljust(82)
        n = line[1:4].strip()
        name = f"vdB {n}"
        spellings = [f"VdB {n}", f"van den Bergh {n}"]
        if known(cat, name):
            for r in cat.find(name):
                for s in spellings:
                    cat.add_alias(r["id"], s)
            continue
        s = sesame(cache / "sesame" / f"vdB_{n}.txt")
        if s is None:
            print(f"  vdB {n}: SIMBAD position missing, skipped")
            continue
        radii = [v for v in (num(line[70:75]), num(line[76:81])) if v]
        size = 2 * max(radii) if radii else None
        hit = cat.near(s["ra"], s["dec"], 4.0, ("NGC", "IC", "M", "C", "Sh2"), ("Nebula", "HII"))
        if hit:
            for r in [hit[0]] + [x for x in cat.find(hit[0]["name"]) if x["id"] != hit[0]["id"]]:
                cat.add_alias(r["id"], name)
                for sp in spellings:
                    cat.add_alias(r["id"], sp)
            merged += 1
            continue
        common = s["names"][0] if s["names"] else None
        star = s["main"] if s["main"] and not s["main"].upper().startswith("VDB") else None
        cat.add_row("vdB", n, name, common, "Reflection Nebula", s["ra"], s["dec"], size,
                    spellings + ([star] if star else []))
        added += 1
    return added, merged


def cederblad(cat, cache):
    added = merged = 0
    for line in (cache / "vizier" / "VII_231_catalog.dat").read_text().splitlines():
        line = line.ljust(148)
        n = line[0:3].strip() + line[3].strip()
        name = f"Ced {n}"
        other = " ".join(line[5:16].split())
        if not line[16:18].strip():
            continue
        ra = int(line[16:18]) + float(line[19:23]) / 60
        dec = int(line[25:27]) + (num(line[28:30]) or 0) / 60
        if line[24] == "-":
            dec = -dec
        ra, dec = to_j2000(ra * 15, dec, "B1900")
        m = re.match(r"^(NGC|IC)\s*(\d+)", other)
        target = close(known(cat, f"{m[1]} {m[2]}"), ra, dec, 20) if m else []
        if not target:
            target = known(cat, name)
        if target:
            for r in target:
                cat.add_alias(r["id"], name)
                cat.add_alias(r["id"], f"Cederblad {n}")
            merged += 1
            continue
        neb = line[86:89].strip()
        typ = ("Emission Nebula" if neb[:1] in ("E", "e")
               else "Reflection Nebula" if neb[:1] in ("C", "c") else "Nebula")
        dims = [v for v in (num(line[95:100]), num(line[101:106])) if v]
        common = other if re.match(r"^[A-Za-z][A-Za-z .']+$", other) and other not in ("Anon", "Cl") else None
        cat.add_row("Ced", n, name, common, typ, ra, dec, max(dims) if dims else None, [f"Cederblad {n}"])
        added += 1
    return added, merged


def rcw(cat, cache):
    added = merged = 0
    for line in (cache / "vizier" / "VII_216_rcw.dat").read_text().splitlines():
        line = line.ljust(80)
        n = line[0:3].strip()
        name = f"RCW {n}"
        ids = line[47:79]
        gums = []
        for g in re.findall(r"\bG\s*([\d,\s]+)", ids):
            gums += [f"Gum {x}" for x in re.findall(r"\d+", g)]
        cross = [f"{a} {b}" for a, b in re.findall(r"(?<!\()\b(NGC|IC)\s*(\d+)", ids)]
        ra = int(line[19:21]) + float(line[22:26]) / 60
        dec = int(line[28:30]) + int(line[31:33]) / 60
        if line[27] == "-":
            dec = -dec
        ra, dec = to_j2000(ra * 15, dec, "B1950")
        target = known(cat, name) or next(
            (t for t in (close(known(cat, c), ra, dec, 20) for c in cross) if t), [])
        if target:
            for r in target:
                for a in [name] + gums:
                    cat.add_alias(r["id"], a)
            merged += 1
            continue
        size = max(num(line[35:38]) or 0, num(line[39:42]) or 0) or None
        cat.add_row("RCW", n, name, None, "HII Region", ra, dec, size, gums)
        added += 1
    return added, merged


def gum(cat, cache):
    added = merged = 0
    for n in range(1, 86):
        name = f"Gum {n}"
        if known(cat, name):
            continue
        s = sesame(cache / "sesame" / f"Gum_{n}.txt")
        if s is None:
            print(f"  {name}: SIMBAD does not resolve it, skipped")
            continue
        main = s["main"] or ""
        mm = re.match(r"^(?:NGC|IC|SH|RCW|VdBH)\s", main)
        target = [r for r in cat.find(main.replace("SH  2-", "Sh2 ").replace("SH 2-", "Sh2 "))
                  if sep_arcmin(r["ra"], r["dec"], s["ra"], s["dec"]) < 30] if mm else []
        if target:
            for r in target:
                cat.add_alias(r["id"], name)
            merged += 1
            continue
        common = s["names"][0] if s["names"] else None
        star = main if main and not main.upper().startswith("GUM") else None
        typ = SIMBAD_TYPE.get(s["otype"], "HII Region")
        cat.add_row("Gum", str(n), name, common, typ, s["ra"], s["dec"], None, [star] if star else [])
        added += 1
    return added, merged


def cometary_globules(cat, cache):
    added = 0
    nick = {"4": ("God's Hand", ["Hand of God"])}
    for f in sorted((cache / "sesame").glob("CG_*.txt"), key=lambda p: (len(p.stem), p.stem)):
        n = f.stem[3:]
        name = f"CG {n}"
        s = sesame(f)
        if s is None or known(cat, name):
            continue
        common, extra = nick.get(n, (s["names"][0] if s["names"] else None, []))
        ids = [i for i in s["ids"] if not i.startswith("[") and canon(i) != name][:5]
        cat.add_row("CG", n, name, common, "Dark Nebula", s["ra"], s["dec"], None, extra + ids)
        added += 1
    return added


def planetary_nebulae(cat, cache):
    diam = {}
    for line in (cache / "vizier" / "V_84_diam.dat").read_text().splitlines():
        line = line.ljust(66)
        d = num(line[13:19])
        if d:
            diam[line[0:10]] = d / 60
    added = merged = 0
    for line in (cache / "vizier" / "V_84_main.dat").read_text(encoding="latin-1").splitlines():
        line = line.ljust(224)
        png = line[0:10]
        acker = " ".join(line[45:58].split())
        pk = " ".join(line[59:68].split())
        idents = [" ".join(t.split()) for t in line[114:224].split(",") if t.strip() and "'" not in t]
        display = re.sub(r"^A (\d+)$", r"Abell \1", acker)
        names = [f"PN G{png}"] + ([f"PK {pk}"] if pk else [])
        if display != acker:
            names.append(acker)
        ra = int(line[12:14]) + int(line[15:17]) / 60 + (num(line[18:23]) or 0) / 3600
        dec = int(line[24:26]) + int(line[27:29]) / 60 + (num(line[30:34]) or 0) / 3600
        if line[23] == "-":
            dec = -dec
        ra, dec = to_j2000(ra * 15, dec, "B1950")
        target = []
        for c in [display] + idents:
            # "M 2-9" is Minkowski, not Messier: only a bare number is.
            if re.match(r"^M\s*\d+-", c):
                continue
            target = close(known(cat, c), ra, dec, 10)
            if target:
                break
        if target:
            for r in target:
                for a in names + ([display] if canon(display) != canon(r["name"]) else []):
                    cat.add_alias(r["id"], a)
            merged += 1
            continue
        cat.add_row("PN", png.strip(), display, None, "Planetary Nebula", ra, dec,
                    diam.get(png), names + idents)
        added += 1
    return added, merged


OCL_PREFIX = {"Collinder": "Cr", "Melotte": "Mel", "Trumpler": "Tr"}


def open_clusters(cat, cache):
    added = merged = 0
    for line in (cache / "vizier" / "B_ocl_clusters.dat").read_text().splitlines():
        line = line.ljust(152)
        raw = " ".join(line[0:17].split())
        if re.match(r"^(NGC|IC)\s", raw):
            continue
        m = re.match(r"^([A-Za-z]+) (\d+)$", raw)
        spellings = [raw]
        name = canon(raw)
        if m and m[1] in OCL_PREFIX:
            name = f"{OCL_PREFIX[m[1]]} {m[2]}"
        elif m and m[1] == "Berkeley":
            spellings.append(f"Be {m[2]}")
        target = known(cat, name, *spellings)
        if target:
            for r in target:
                for s in spellings:
                    cat.add_alias(r["id"], s)
            merged += 1
            continue
        ra = int(line[18:20]) + int(line[21:23]) / 60 + int(line[24:26]) / 3600
        dec = int(line[28:30]) + int(line[31:33]) / 60 + int(line[34:36]) / 3600
        if line[27] == "-":
            dec = -dec
        cat.add_row("OCl", raw, name, None, "Open Cluster", ra, dec, num(line[41:47]), spellings)
        added += 1
    return added, merged


def spelling_pass(cat):
    """Give every row the canonical spelling of each designation it carries,
    so "Barnard 68" (stored as "Barnard 68|B68") answers a search for "B 68"."""
    n = 0
    for rid, r in list(cat.rows.items()):
        for t in [r["name"]] + list(r["aliases"]):
            c = canon(t)
            if c != t and c.lower() not in {a.lower() for a in r["aliases"]} | {r["name"].lower()}:
                r["aliases"].append(c)
                r["dirty"] = True
                n += 1
        if r["catalog"] == "Cl" and re.match(r"^Cl \d+$", r["name"]):
            k = r["name"][3:]
            for a in (f"Cr {k}", f"Collinder {k}"):
                if a not in r["aliases"]:
                    r["aliases"].append(a)
                    r["dirty"] = True
                    n += 1
    return n


# ---------------------------------------------------------------------
# Write
# ---------------------------------------------------------------------

def write(con, cat):
    new = [(rid, r) for rid, r in cat.rows.items() if r.get("new")]
    if new:
        coords = SkyCoord(ra=[r["ra"] * 15 for _, r in new] * u.deg,
                          dec=[r["dec"] for _, r in new] * u.deg, frame="icrs")
        cons = get_constellation(coords, short_name=True)
    else:
        cons = np.array([])
    for (rid, r), con_name in zip(new, cons):
        cur = con.execute(
            """INSERT INTO objects (catalog, catalog_id, name, common_name, type, ra_hours, dec_deg,
               magnitude, size_arcmin, constellation, aliases) VALUES (?,?,?,?,?,?,?,?,?,?,?)""",
            (r["catalog"], r["cat_id"], r["name"], r["common"], r["type"], r["ra"], r["dec"],
             r["mag"], r["size"], str(con_name), "|".join(r["aliases"]) or None))
        oid = cur.lastrowid
        con.execute("INSERT INTO objects_idx (id, min_ra, max_ra, min_dec, max_dec) VALUES (?,?,?,?,?)",
                    (oid, r["ra"], r["ra"], r["dec"], r["dec"]))
        con.execute(f"INSERT INTO {OWNED} (id) VALUES (?)", (oid,))
    dirty = 0
    for rid, r in cat.rows.items():
        if rid > 0 and r.get("dirty"):
            con.execute(f"INSERT OR IGNORE INTO {TOUCHED} (id, aliases) VALUES (?, ?)", (rid, r["orig"]))
            con.execute("UPDATE objects SET aliases = ? WHERE id = ?", ("|".join(r["aliases"]), rid))
            dirty += 1
    return len(new), dirty


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--db", type=Path, default=DEFAULT_DB)
    p.add_argument("--cache", type=Path, default=DEFAULT_CACHE)
    a = p.parse_args()
    if not a.db.exists():
        sys.exit(f"{a.db} not found")
    con = sqlite3.connect(a.db)
    con.execute(f"CREATE TABLE IF NOT EXISTS {OWNED} (id INTEGER PRIMARY KEY)")
    old = [r[0] for r in con.execute(f"SELECT id FROM {OWNED}")]
    for oid in old:
        con.execute("DELETE FROM objects WHERE id = ?", (oid,))
        con.execute("DELETE FROM objects_idx WHERE id = ?", (oid,))
    con.execute(f"DELETE FROM {OWNED}")
    con.execute(f"CREATE TABLE IF NOT EXISTS {TOUCHED} (id INTEGER PRIMARY KEY, aliases TEXT)")
    restored = con.execute(f"UPDATE objects SET aliases = (SELECT t.aliases FROM {TOUCHED} t WHERE t.id = objects.id) "
                           f"WHERE id IN (SELECT id FROM {TOUCHED})").rowcount
    con.execute(f"DELETE FROM {TOUCHED}")

    cat = Catalogue(con)
    print(f"removed {len(old)} rows and restored the aliases of {restored} rows from the previous run")
    merged = {
        "Barnard": (barnard(cat, a.cache), 0)[1],
        "vdB": van_den_bergh(cat, a.cache)[1],
        "Cederblad": cederblad(cat, a.cache)[1],
        "RCW": rcw(cat, a.cache)[1],
        "Gum": gum(cat, a.cache)[1],
        "CG": (cometary_globules(cat, a.cache), 0)[1],
        "PN": planetary_nebulae(cat, a.cache)[1],
        "OCl": open_clusters(cat, a.cache)[1],
    }
    new = Counter(r["catalog"] for r in cat.rows.values() if r.get("new"))
    for (label, m), code in zip(merged.items(), ("B", "vdB", "Ced", "RCW", "Gum", "CG", "PN", "OCl")):
        print(f"  {label}: +{new[code]} rows, {m} merged by cross-identification")
    print(f"  {len(cat.merged_by_position)} merged by position (same kind within 1')")
    print(f"  spelling pass: {spelling_pass(cat)} aliases")
    rows, dirty = write(con, cat)
    con.commit()
    con.execute("ANALYZE")
    con.commit()
    con.execute("VACUUM")
    con.close()
    print(f"wrote {rows} rows, updated aliases on {dirty} rows ({cat.added_aliases} merged designations)")


if __name__ == "__main__":
    main()
