"""Builds assets/materials: the curated F8 material library.

Downloads the CC0 source scans (Poly Haven, ambientCG) into a cache folder,
verifies them, resizes and re-encodes the maps, generates the two procedural
normal maps (fluted glass, water), and writes

    assets/materials/<key>/{color.jpg, roughness.jpg, normal.jpg|png, swatch.jpg}
    assets/materials/library.json   (the catalogue the app and plugin read)
    assets/materials/SOURCES.txt    (licence and provenance, one entry per scan)

Usage (from the repository root):

    python -I tools/materials/build_library.py --cache <download folder>

Requires Pillow. Every run rewrites the outputs; the same downloads give the same
files. Downloads are cached and verified against the size and MD5 that Poly Haven
publishes, or the zip that ambientCG serves; the SHA-256 of every source file is
recorded in SOURCES.txt.
"""

from __future__ import annotations

import argparse
import hashlib
import io
import json
import math
import os
import sys
import urllib.request
import zipfile
from pathlib import Path

from PIL import Image

REPO = Path(__file__).resolve().parents[2]
OUT = REPO / "assets" / "materials"
CATALOG_VERSION = 1
UA = "rhinoscape-material-library-builder/1"
SWATCH_PX = 128
SWATCH_METRES = 0.5  # every swatch shows the same 0.5 m square at real scale

# ----------------------------------------------------------------------------
# The curated set. Colours are sRGB 0..1. Size is the real-world width x height
# of one texture tile in metres (Poly Haven "dimensions", ambientCG
# dimensionX/Y, or an estimate flagged in "scaleNote").
#   ph  = Poly Haven asset id;  acg = ambientCG asset id;  gen = generated here
# ----------------------------------------------------------------------------

SPEC = [
    # Wood
    dict(key="oak", name="Oak", category="Wood", ph="oak_veneer_01", colorPx=1024,
         specular=0.5, notes="Natural oak veneer, fine straight grain, satin finish."),
    dict(key="walnut", name="Walnut", category="Wood", ph="walnut_veneer", colorPx=1024,
         specular=0.5, notes="Walnut veneer, dark with figured grain."),
    dict(key="ash", name="Ash", category="Wood", ph="ash_veneer", colorPx=1024,
         specular=0.5, notes="Pale ash veneer."),
    dict(key="timber-floorboards", name="Timber floorboards", category="Wood", ph="wood_floor", colorPx=1024,
         specular=0.5, notes="Clean timber floorboards; boards run along the texture's vertical axis."),
    dict(key="herringbone-parquet", name="Herringbone parquet", category="Wood", ph="herringbone_parquet", colorPx=1024,
         specular=0.5, notes="Herringbone parquet floor."),
    dict(key="plywood", name="Plywood", category="Wood", ph="plywood", colorPx=1024,
         specular=0.5, notes="Sanded plywood sheet face."),
    dict(key="cork", name="Cork", category="Wood", acg="Cork002", colorPx=1024, size=[0.5, 0.5],
         scaleNote="ambientCG publishes no dimensions for this scan; 0.5 m estimated from the granule size.",
         specular=0.4, notes="Agglomerated cork board."),
    # Stone and masonry
    dict(key="travertine", name="Travertine", category="Stone", acg="Travertine009", colorPx=1024,
         specular=0.5, notes="Honed travertine slab."),
    dict(key="terrazzo", name="Terrazzo", category="Stone", acg="Terrazzo019M", colorPx=1024,
         specular=0.5, notes="Polished terrazzo, medium aggregate."),
    dict(key="marble", name="White marble", category="Stone", acg="Marble012", colorPx=1024, size=[1.5, 1.5],
         scaleNote="ambientCG publishes no dimensions for this scan; 1.5 m estimated from the vein spacing of a slab.",
         specular=0.5, notes="Polished white marble with grey veining."),
    dict(key="slate", name="Slate floor", category="Stone", ph="slate_floor", colorPx=1024,
         specular=0.5, notes="Slate floor tiles."),
    dict(key="red-brick", name="Red brick", category="Stone", ph="red_brick", colorPx=1024,
         specular=0.4, notes="Red brick in stretcher bond."),
    dict(key="gravel", name="Gravel", category="Stone", ph="gravel_floor_02", colorPx=1024,
         specular=0.4, notes="Loose gravel for paths and site plans."),
    # Concrete
    dict(key="board-formed-concrete", name="Board-formed concrete", category="Concrete", ph="wood_textured_concrete",
         colorPx=1024, specular=0.4, notes="Concrete cast against timber boards."),
    dict(key="smooth-concrete", name="Smooth concrete", category="Concrete", ph="concrete_wall_008",
         colorPx=1024, specular=0.5, notes="Pale, smooth fair-faced concrete."),
    dict(key="cast-concrete", name="Cast concrete", category="Concrete", ph="concrete_wall_004",
         colorPx=1024, specular=0.4, notes="Off-form concrete wall."),
    # Plaster, paint, tiles
    dict(key="lime-plaster", name="Lime plaster", category="Plaster", ph="white_plaster_02", colorPx=1024,
         specular=0.3, notes="White lime plaster with a soft trowelled texture."),
    dict(key="clay-plaster", name="Clay plaster", category="Plaster", ph="clay_plaster", colorPx=1024,
         specular=0.3, notes="Earthy clay plaster."),
    dict(key="white-paint", name="White paint", category="Plaster", flat=True,
         baseColor=[0.90, 0.89, 0.87], roughness=0.85, specular=0.35,
         notes="Matt white emulsion. No texture."),
    dict(key="white-tiles", name="White tiles", category="Tiles", ph="long_white_tiles", colorPx=1024,
         specular=0.5, notes="Glazed white wall tiles."),
    dict(key="terracotta-tiles", name="Terracotta tiles", category="Tiles", ph="terracotta_floor_tiles", colorPx=1024,
         specular=0.4, notes="Unglazed terracotta floor tiles."),
    # Fabric
    dict(key="linen", name="Linen", category="Fabric", acg="Fabric066", colorPx=512,
         specular=0.3, notes="Undyed linen-weave fabric."),
    dict(key="wool", name="Wool herringbone", category="Fabric", ph="poly_wool_herringbone", colorPx=512,
         specular=0.3, notes="Grey wool-blend herringbone upholstery."),
    dict(key="velvet", name="Velvet", category="Fabric", ph="velour_velvet", colorPx=512,
         specular=0.3, notes="Velour velvet."),
    # Metal (no scans: base colours are measured F0 values for each metal)
    dict(key="brushed-steel", name="Brushed steel", category="Metal", flat=True, metallic=1.0,
         baseColor=[0.77, 0.78, 0.78], roughness=0.35, notes="Stainless steel, satin brushed finish."),
    dict(key="brass", name="Brass", category="Metal", flat=True, metallic=1.0,
         baseColor=[0.957, 0.898, 0.686], roughness=0.3, notes="Satin brass."),
    dict(key="aluminium", name="Aluminium", category="Metal", flat=True, metallic=1.0,
         baseColor=[0.96, 0.96, 0.97], roughness=0.4, notes="Clear anodised aluminium."),
    dict(key="blackened-steel", name="Blackened steel", category="Metal", flat=True, metallic=1.0,
         baseColor=[0.25, 0.25, 0.26], roughness=0.45, notes="Dark oxidised steel."),
    # Glass and water (generated normal maps are original work, CC0)
    dict(key="clear-glass", name="Clear glass", category="Glass", flat=True,
         baseColor=[1.0, 1.0, 1.0], roughness=0.0, opacity=0.0, ior=1.52, notes="Clear float glass."),
    dict(key="frosted-glass", name="Frosted glass", category="Glass", flat=True,
         baseColor=[1.0, 1.0, 1.0], roughness=0.35, opacity=0.0, ior=1.52, opacityRoughness=0.35,
         notes="Acid-etched glass."),
    dict(key="fluted-glass", name="Fluted glass", category="Glass", gen="fluted", size=[0.16, 0.16],
         baseColor=[1.0, 1.0, 1.0], roughness=0.05, opacity=0.0, ior=1.52,
         notes="Clear glass with 20 mm vertical half-round flutes (normal map)."),
    dict(key="water", name="Water", category="Glass", gen="water", size=[2.0, 2.0],
         baseColor=[0.85, 0.93, 0.95], roughness=0.02, opacity=0.0, ior=1.333,
         notes="Still water with gentle ripples (normal map)."),
]


# ---------------------------------------------------------------- helpers

def fetch(url: str, dest: Path) -> bytes:
    if dest.exists():
        return dest.read_bytes()
    dest.parent.mkdir(parents=True, exist_ok=True)
    req = urllib.request.Request(url, headers={"User-Agent": UA})
    with urllib.request.urlopen(req, timeout=120) as r:
        data = r.read()
    tmp = dest.with_suffix(dest.suffix + ".part")
    tmp.write_bytes(data)
    tmp.replace(dest)
    return data


def fetch_json(url: str, dest: Path):
    return json.loads(fetch(url, dest).decode("utf-8"))


def sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def srgb_to_linear(c: float) -> float:
    return c / 12.92 if c <= 0.04045 else ((c + 0.055) / 1.055) ** 2.4


def linear_to_srgb(c: float) -> float:
    c = max(0.0, min(1.0, c))
    return c * 12.92 if c <= 0.0031308 else 1.055 * c ** (1 / 2.4) - 0.055


def mean_srgb(img: Image.Image) -> list[float]:
    """Mean colour in linear light, returned sRGB-encoded (what a flat stand-in should look like)."""
    small = img.convert("RGB").resize((64, 64), Image.BILINEAR)
    lut = [srgb_to_linear(i / 255) for i in range(256)]
    acc = [0.0, 0.0, 0.0]
    px = list(small.getdata())
    for p in px:
        for i in range(3):
            acc[i] += lut[p[i]]
    return [round(linear_to_srgb(a / len(px)), 4) for a in acc]


def mean_gray(img: Image.Image) -> float:
    small = img.convert("L").resize((64, 64), Image.BILINEAR)
    px = list(small.getdata())
    return round(sum(px) / len(px) / 255, 3)


def save_jpg(img: Image.Image, path: Path, px: int, quality: int, mode: str = "RGB") -> bytes:
    im = img.convert(mode)
    if im.width != px or im.height != px:
        # Keep the aspect of non-square tiles: scale the longer side to px.
        s = px / max(im.width, im.height)
        im = im.resize((max(1, round(im.width * s)), max(1, round(im.height * s))), Image.LANCZOS)
    buf = io.BytesIO()
    im.save(buf, "JPEG", quality=quality, optimize=True, progressive=False, subsampling=0 if mode == "RGB" and quality >= 90 else 2)
    data = buf.getvalue()
    path.write_bytes(data)
    return data


def save_png(img: Image.Image, path: Path) -> bytes:
    buf = io.BytesIO()
    img.save(buf, "PNG", optimize=True)
    data = buf.getvalue()
    path.write_bytes(data)
    return data


def swatch_from_texture(color: Image.Image, size_m: list[float]) -> Image.Image:
    """A SWATCH_METRES square at real scale: tile the colour map as often as needed."""
    w_m, h_m = size_m
    px_per_m = color.width / w_m
    span = max(1, round(SWATCH_METRES * px_per_m))
    tiled = Image.new("RGB", (span, span))
    for y in range(0, span, color.height):
        for x in range(0, span, color.width):
            tiled.paste(color.convert("RGB"), (x, y))
    return tiled.resize((SWATCH_PX, SWATCH_PX), Image.LANCZOS)


def swatch_flat(m: dict) -> Image.Image:
    """Simple shaded tile for scan-free materials: a lit gradient, plus a checker behind glass."""
    base = [srgb_to_linear(c) for c in m["baseColor"]]
    metallic = m.get("metallic", 0.0)
    rough = m.get("roughness", 0.5)
    transmissive = m.get("opacity", 1.0) < 1.0
    img = Image.new("RGB", (SWATCH_PX, SWATCH_PX))
    px = img.load()
    for y in range(SWATCH_PX):
        for x in range(SWATCH_PX):
            v = 1 - y / (SWATCH_PX - 1)
            light = 0.55 + 0.45 * v
            # A soft horizontal highlight band whose width follows roughness.
            band = math.exp(-((v - 0.72) ** 2) / (0.004 + 0.06 * rough))
            spec = (0.9 if metallic else 0.08) * band * (1 - 0.6 * rough)
            if transmissive:
                checker = 0.55 if ((x // 16) + (y // 16)) % 2 else 0.35
                frost = m.get("opacityRoughness", 0.0)
                bg = checker * (1 - frost) + 0.45 * frost
                c = [bg * base[i] * 0.9 + spec for i in range(3)]
            else:
                c = [base[i] * light * (0.6 if metallic else 1.0) + spec * (base[i] if metallic else 1.0) for i in range(3)]
            px[x, y] = tuple(int(round(linear_to_srgb(ch) * 255)) for ch in c)
    return img


def gen_fluted(px: int = 512, flutes: int = 8) -> Image.Image:
    """Vertical half-round flutes, OpenGL normal map (+Y up)."""
    img = Image.new("RGB", (px, px))
    pitch = px / flutes
    row = []
    for x in range(px):
        t = ((x + 0.5) % pitch) / pitch * 2 - 1  # -1..1 across one flute
        t = max(-0.999, min(0.999, t))
        slope = -t / math.sqrt(1 - t * t) * 0.35  # flattened half-round
        n = (-slope, 0.0, 1.0)
        l = math.sqrt(sum(c * c for c in n))
        row.append(tuple(int(round((c / l * 0.5 + 0.5) * 255)) for c in n))
    for y in range(px):
        for x in range(px):
            img.putpixel((x, y), row[x])
    return img


def gen_water(px: int = 512) -> Image.Image:
    """Tileable gentle ripples from a few periodic waves, OpenGL normal map."""
    waves = [(1, 2, 0.0, 0.020), (3, -1, 1.3, 0.012), (-2, 5, 2.1, 0.008), (6, 3, 0.7, 0.005), (-7, -4, 4.0, 0.004)]
    img = Image.new("RGB", (px, px))
    p = img.load()
    for y in range(px):
        for x in range(px):
            u, v = x / px, y / px
            dx = dy = 0.0
            for kx, ky, ph, a in waves:
                arg = 2 * math.pi * (kx * u + ky * v) + ph
                d = a * 2 * math.pi * math.cos(arg)
                dx += d * kx
                dy += d * ky
            n = (-dx, dy, 1.0)  # image rows go down, +Y (green) is up
            l = math.sqrt(sum(c * c for c in n))
            p[x, y] = tuple(int(round((c / l * 0.5 + 0.5) * 255)) for c in n)
    return img


# ---------------------------------------------------------------- sources

def polyhaven(asset: str, cache: Path) -> dict:
    info = fetch_json(f"https://api.polyhaven.com/info/{asset}", cache / "ph" / f"{asset}.info.json")
    files = fetch_json(f"https://api.polyhaven.com/files/{asset}", cache / "ph" / f"{asset}.files.json")
    out = {"maps": {}, "files": []}
    for key, slot in (("Diffuse", "color"), ("Rough", "roughness"), ("nor_gl", "normal")):
        entry = files.get(key, {}).get("1k", {}).get("jpg")
        if not entry:
            continue
        url = entry["url"]
        data = fetch(url, cache / "ph" / asset / Path(url).name)
        if len(data) != entry["size"] or hashlib.md5(data).hexdigest() != entry["md5"]:
            raise SystemExit(f"{asset}: {url} does not match Poly Haven's size/md5")
        out["maps"][slot] = Image.open(io.BytesIO(data))
        out["files"].append((Path(url).name, url, sha256(data)))
    dims = info.get("dimensions") or [0, 0]
    out["size"] = [round(dims[0] / 1000, 4), round(dims[1] / 1000, 4)]
    out["authors"] = ", ".join(sorted(info.get("authors", {}).keys()))
    out["page"] = f"https://polyhaven.com/a/{asset}"
    out["title"] = info.get("name", asset)
    out["source"] = "Poly Haven"
    out["licenseUrl"] = "https://polyhaven.com/license"
    return out


def ambientcg(asset: str, cache: Path) -> dict:
    meta = fetch_json(f"https://ambientcg.com/api/v2/full_json?id={asset}&include=dimensionsData",
                      cache / "acg" / f"{asset}.json")
    a = meta["foundAssets"][0]
    url = f"https://ambientcg.com/get?file={asset}_1K-JPG.zip"
    data = fetch(url, cache / "acg" / f"{asset}_1K-JPG.zip")
    out = {"maps": {}, "files": [(f"{asset}_1K-JPG.zip", url, sha256(data))]}
    with zipfile.ZipFile(io.BytesIO(data)) as z:
        for name in z.namelist():
            for suffix, slot in (("_Color.jpg", "color"), ("_Roughness.jpg", "roughness"), ("_NormalGL.jpg", "normal")):
                if name.endswith(suffix):
                    out["maps"][slot] = Image.open(io.BytesIO(z.read(name)))
    dx, dy = a.get("dimensionX") or 0, a.get("dimensionY") or a.get("dimensionX") or 0
    out["size"] = [round(dx / 100, 4), round(dy / 100, 4)]  # ambientCG dimensions are centimetres
    out["authors"] = "ambientCG (Lennart Demes)"
    out["page"] = f"https://ambientcg.com/view?id={asset}"
    out["title"] = a.get("displayName", asset)
    out["source"] = "ambientCG"
    out["licenseUrl"] = "https://docs.ambientcg.com/license/"
    return out


# ---------------------------------------------------------------- main

def build(cache: Path) -> None:
    OUT.mkdir(parents=True, exist_ok=True)
    catalog = []
    sources = []
    total = 0
    for m in SPEC:
        key = m["key"]
        d = OUT / key
        d.mkdir(exist_ok=True)
        for old in d.iterdir():
            old.unlink()
        entry = {
            "key": key, "name": m["name"], "category": m["category"],
            "metallic": m.get("metallic", 0.0), "specular": m.get("specular", 0.5),
            "opacity": m.get("opacity", 1.0), "ior": m.get("ior", 1.5),
            "opacityRoughness": m.get("opacityRoughness", 0.0),
            "notes": m["notes"], "maps": {}, "files": {},
        }
        def put(name: str, data: bytes):
            entry["files"][name] = sha256(data)
            return data

        if "ph" in m or "acg" in m:
            src = polyhaven(m["ph"], cache) if "ph" in m else ambientcg(m["acg"], cache)
            size = m.get("size") or src["size"]
            if not size or size[0] <= 0 or size[1] <= 0:
                raise SystemExit(f"{key}: no real-world size")
            color = src["maps"]["color"].convert("RGB")
            entry["baseColor"] = mean_srgb(color)
            entry["maps"]["color"] = "color.jpg"
            total += len(put("color.jpg", save_jpg(color, d / "color.jpg", m.get("colorPx", 1024), 85)))
            if "roughness" in src["maps"]:
                r = src["maps"]["roughness"]
                entry["roughness"] = mean_gray(r)
                entry["maps"]["roughness"] = "roughness.jpg"
                total += len(put("roughness.jpg", save_jpg(r, d / "roughness.jpg", 512, 85, "L")))
            else:
                entry["roughness"] = m.get("roughness", 0.6)
            if "normal" in src["maps"]:
                entry["maps"]["normal"] = "normal.jpg"
                total += len(put("normal.jpg", save_jpg(src["maps"]["normal"], d / "normal.jpg", 512, 90)))
            swatch = swatch_from_texture(color, size)
            entry["size"] = size
            entry["source"] = {
                "name": src["source"], "asset": m.get("ph") or m.get("acg"), "title": src["title"],
                "url": src["page"], "authors": src["authors"], "license": "CC0-1.0",
            }
            if m.get("scaleNote"):
                entry["source"]["scaleNote"] = m["scaleNote"]
            sources.append((m, src, size))
        else:
            entry["baseColor"] = m["baseColor"]
            entry["roughness"] = m["roughness"]
            entry["size"] = m.get("size", [1.0, 1.0])
            if m.get("gen"):
                normal = gen_fluted() if m["gen"] == "fluted" else gen_water()
                entry["maps"]["normal"] = "normal.png"
                total += len(put("normal.png", save_png(normal, d / "normal.png")))
                entry["source"] = {"name": "rhinoscape", "license": "CC0-1.0",
                                   "generator": "tools/materials/build_library.py"}
            else:
                entry["source"] = {"name": "rhinoscape", "license": "CC0-1.0"}
            swatch = swatch_flat(m)
        entry["swatch"] = "swatch.jpg"
        total += len(put("swatch.jpg", save_jpg(swatch, d / "swatch.jpg", SWATCH_PX, 88)))
        # Stable key order for review diffs.
        ordered = {k: entry[k] for k in ("key", "name", "category", "baseColor", "metallic", "roughness", "specular",
                                          "opacity", "ior", "opacityRoughness", "size", "maps", "swatch", "files",
                                          "source", "notes")}
        catalog.append(ordered)
        print(f"{key:24s} {entry['size']} {sorted(entry['maps'])}")

    doc = {
        "format": "rhinoscape-material-library",
        "version": CATALOG_VERSION,
        "units": "Colours are sRGB 0..1; size is the real-world width and height of one texture tile in metres.",
        "materials": catalog,
    }
    (OUT / "library.json").write_text(json.dumps(doc, indent=2, ensure_ascii=False) + "\n", encoding="utf-8", newline="\n")
    write_sources(sources)
    print(f"{len(catalog)} materials, {total / 1e6:.1f} MB of maps and swatches")


def write_sources(sources) -> None:
    lines = [
        "rhinoscape material library",
        "CC0 1.0 Universal https://creativecommons.org/publicdomain/zero/1.0/",
        "Poly Haven licence: https://polyhaven.com/license",
        "ambientCG licence: https://docs.ambientcg.com/license/",
        "",
        "The materials below are built from these CC0 scans. The maps are resized",
        "and re-encoded (colour JPEG, roughness greyscale JPEG, OpenGL normal JPEG)",
        "by tools/materials/build_library.py. The digest is the SHA-256 of the file",
        "as downloaded. Glass, water, metal and paint materials use no scans; the",
        "fluted glass and water normal maps are generated by the same script and are",
        "dedicated to the public domain (CC0) as well.",
        "",
    ]
    for m, src, size in sources:
        lines.append(f"{m['name']} ({m['key']}): {src['title']} by {src['authors']}, {src['source']}")
        lines.append(src["page"])
        lines.append(f"Real-world tile size {size[0]} x {size[1]} m" + (" (estimated)" if m.get("scaleNote") else ""))
        for name, url, digest in src["files"]:
            lines.append(url)
            lines.append(f"{digest}  {name}")
        lines.append("")
    (OUT / "SOURCES.txt").write_text("\n".join(lines), encoding="utf-8", newline="\n")


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--cache", required=True, help="download cache folder (outside the repository)")
    args = ap.parse_args()
    cache = Path(args.cache).resolve()
    if REPO in cache.parents or cache == REPO:
        raise SystemExit("put the download cache outside the repository")
    build(cache)


if __name__ == "__main__":
    sys.exit(main())
