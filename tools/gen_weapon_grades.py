#!/usr/bin/env python3
"""Generate server/Services/Kbe/WeaponGrades.g.cs from the game's own `system_weapon` config asset.

The server must hand a freshly-owned weapon to the client with the weapon's real defaultGrade and minimum
level (a Grade_Empty weapon is treated as not-owned and hidden from the inventory). That config lives in the
game; this reads it from the player's own copy and emits a git-ignored generated table. No game data is
committed — only this extractor and the fallback in WeaponGrades.cs are in the repo.

Usage: gen_weapon_grades.py <configs_bundle | folder | .apk | .xapk> <out.g.cs>
  The first arg may be the Unity `configs_assets_all_*.bundle`, a folder to search for it, an .apk or an .xapk.
Hand-parses the needed protobuf fields (SystemWeaponProps: id=1, lvInfos=4, defaultGrade=15), so it needs only
UnityPy to crack the TextAsset out of the bundle — no .proto/descriptor dependency. When the input or UnityPy is
unavailable it keeps an existing output (a good snapshot is never replaced by an empty one) and otherwise writes an
empty Load, so the build never hard-fails for want of a game copy.

Also holds the helpers gen_armor_types.py shares: the protobuf walker, the bundle search and the TextAsset reader.
"""
import glob
import io
import os
import sys
import zipfile

BUNDLE_PREFIX = "assets/aa/Android/configs_assets_all_"


def varint(b, i):
    s = r = 0
    while True:
        x = b[i]; r |= (x & 0x7f) << s; i += 1
        if not x & 0x80:
            return r, i
        s += 7


def fields(b):
    """Yield (field_number, wire_type, value_bytes_or_int, next_index) over a protobuf message."""
    i = 0
    while i < len(b):
        tag, i = varint(b, i)
        fn, wt = tag >> 3, tag & 7
        if wt == 0:
            v, i = varint(b, i); yield fn, wt, v
        elif wt == 2:
            ln, i = varint(b, i); yield fn, wt, b[i:i + ln]; i += ln
        elif wt == 5:
            yield fn, wt, b[i:i + 4]; i += 4
        elif wt == 1:
            yield fn, wt, b[i:i + 8]; i += 8
        else:
            raise ValueError(f"bad wire type {wt}")


def parse_table(raw):
    """system_weapon = map<uint32, SystemWeaponProps>. Return {id: (defaultGrade, minLevel)}."""
    table = {}
    for fn, wt, val in fields(raw):
        if wt != 2:
            continue
        key = grade = None
        lv_keys = []
        for efn, ewt, ev in fields(val):          # map entry: key=1, value=2 (SystemWeaponProps)
            if efn == 1 and ewt == 0:
                key = ev
            elif efn == 2 and ewt == 2:
                for sfn, swt, sv in fields(ev):   # SystemWeaponProps
                    if sfn == 15 and swt == 0:
                        grade = sv                # defaultGrade
                    elif sfn == 4 and swt == 2:   # lvInfos map entry: its key (field 1) is a level
                        for lfn, lwt, lv in fields(sv):
                            if lfn == 1 and lwt == 0:
                                lv_keys.append(lv)
        if key is not None:
            table[key] = (grade or 1, min(lv_keys) if lv_keys else 1)
    return table


def find_bundle(path):
    """The configs bundle itself, or the first one (by path) found under a folder."""
    if os.path.isfile(path):
        return path
    hits = glob.glob(os.path.join(path, "**", "configs_assets_all_*.bundle"), recursive=True)
    return sorted(hits)[0] if hits else None


def bundle_bytes(src):
    """The configs bundle as bytes from a bundle file, a folder holding one, an .apk, or an .xapk (base APK inside)."""
    if os.path.isfile(src) and zipfile.is_zipfile(src):
        with zipfile.ZipFile(src) as z:
            hit = next((n for n in z.namelist() if n.startswith(BUNDLE_PREFIX) and n.endswith(".bundle")), None)
            if hit:
                return z.read(hit)
            for inner in sorted((n for n in z.namelist() if n.endswith(".apk")), key=lambda n: "config." in n):
                with zipfile.ZipFile(io.BytesIO(z.read(inner))) as iz:
                    hit = next((n for n in iz.namelist() if n.startswith(BUNDLE_PREFIX) and n.endswith(".bundle")), None)
                    if hit:
                        return iz.read(hit)
        return None
    bundle = find_bundle(src)
    if not bundle:
        return None
    with open(bundle, "rb") as f:
        return f.read()


def extract_text_asset(data, name):
    """The bytes of the TextAsset called `name` in a Unity bundle (needs UnityPy), or None."""
    import UnityPy
    env = UnityPy.load(data)
    for o in env.objects:
        if o.type.name == "TextAsset":
            d = o.read()
            if getattr(d, "m_Name", "") == name:
                s = d.m_Script
                return s.encode("utf-8", "surrogateescape") if isinstance(s, str) else bytes(s)
    return None


def read_table(tool, src, asset, parse):
    """parse(TextAsset `asset` of the configs bundle in `src`); {} when the input, the asset or UnityPy is missing."""
    try:
        data = bundle_bytes(src)
        raw = extract_text_asset(data, asset) if data else None
        return parse(raw) if raw else {}
    except Exception as e:                        # UnityPy missing / unreadable input
        sys.stderr.write(f"{tool}: {e}\n")
        return {}


def write_partial(tool, out, lines, count, what):
    """Write the generated partial, unless nothing was read and an earlier output exists: that one is kept, so a run
    without UnityPy or with an unreadable copy never replaces a good snapshot with an empty one."""
    if count == 0 and os.path.exists(out):
        sys.stderr.write(f"{tool}: nothing read; kept existing {out}\n")
        return
    with open(out, "w") as f:
        f.write("\n".join(lines))
    print(f"{tool}: wrote {out} with {count} {what}")


def main():
    src, out = sys.argv[1], sys.argv[2]
    table = read_table("gen_weapon_grades", src, "system_weapon", parse_table)

    lines = [
        "// <auto-generated> Weapon grade/level table extracted from the game's system_weapon config.",
        "// Generated by tools/gen_weapon_grades.py. Not committed (game data). Do not edit by hand.",
        "namespace Cnr.Services.Kbe;",
        "",
        "public static partial class WeaponGrades",
        "{",
        "    static partial void Load(Dictionary<uint, (uint, uint)> t)",
        "    {",
    ]
    for wid in sorted(table):
        g, lv = table[wid]
        lines.append(f"        t[{wid}] = ({g}, {lv});")
    lines += ["    }", "}", ""]
    write_partial("gen_weapon_grades", out, lines, len(table), "weapons")


if __name__ == "__main__":
    main()
