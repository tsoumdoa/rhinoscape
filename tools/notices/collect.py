#!/usr/bin/env python3
"""Collect third-party licence and notice files into notices/.

    python -I tools/notices/collect.py            # rebuild notices/ (needs network)
    python -I tools/notices/collect.py --check DIR # map every file in a build output to a component

Sources, in this order of preference:
  * files that ship inside the NuGet packages we restore (%USERPROFILE%/.nuget/packages),
  * files from the pinned Cycles checkout (RS_DEPS_DIR/cycles, see docs/cycles-build.md),
  * the upstream project's own licence files at the tag or commit we ship.

Every copied file is recorded with its origin and SHA-256 in notices/SOURCES.txt.
Local paths are written as symbolic roots (nuget:, cycles:), never as user paths.
The component list below is the single source of truth: when a dependency or its
version changes, edit COMPONENTS and run the script again.
"""

from __future__ import annotations

import argparse
import base64
import fnmatch
import hashlib
import json
import os
import re
import shutil
import tempfile
import sys
import textwrap
import urllib.request
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
OUT = REPO / "notices"
NUGET = Path(os.environ.get("NUGET_PACKAGES", Path.home() / ".nuget" / "packages"))
DEPS = Path(os.environ.get("RS_DEPS_DIR", Path.home() / "rhinoscape-deps"))
CYCLES = DEPS / "cycles"
CYCLES_COMMIT = "c2dc903f88163ffc2aca8d7c7ff386f69d1118c2"

GH = "https://raw.githubusercontent.com/"
AVALONIA_COMMIT = "f82550b9cd828c89a362de308cf57e433b6f147f"  # tag release/12.2.1, from the nuspec


def gh(repo: str, ref: str, path: str) -> str:
    return f"{GH}{repo}/{ref}/{path}"


# Each component: id, name, version, licence (SPDX where one exists), group
# (managed/native), what ships it, upstream homepage, and files {dest: source}.
# Source forms: "https://..." (fetched), "nuget:<pkg>/<ver>/<file>", "cycles:<path>",
# "gitiles:<url>" (googlesource base64 text).
COMPONENTS: list[dict] = [
    # ---------------------------------------------------------------- managed (app)
    dict(id="avalonia", name="Avalonia", version="12.2.1", licence="MIT", group="managed",
         ships="Avalonia*.dll (all Avalonia.* assemblies, including the unused macOS/Linux back ends)",
         home="https://github.com/AvaloniaUI/Avalonia",
         files={"licence.md": gh("AvaloniaUI/Avalonia", AVALONIA_COMMIT, "licence.md"),
                "NOTICE.md": gh("AvaloniaUI/Avalonia", AVALONIA_COMMIT, "NOTICE.md")}),
    dict(id="inter-font", name="Inter typeface (embedded in Avalonia.Fonts.Inter.dll)", version="3.19",
         licence="OFL-1.1", group="managed", ships="Avalonia.Fonts.Inter.dll (embedded TTF resources)",
         home="https://github.com/rsms/inter",
         files={"LICENSE.txt": gh("rsms/inter", "v3.19", "LICENSE.txt")}),
    dict(id="angle", name="ANGLE (Avalonia.Angle.Windows.Natives)", version="2.1.27548.20260419",
         licence="BSD-3-Clause", group="managed", ships="av_libglesv2.dll",
         home="https://github.com/AvaloniaUI/angle",
         files={"LICENSE": "nuget:avalonia.angle.windows.natives/2.1.27548.20260419/LICENSE"}),
    dict(id="skiasharp", name="SkiaSharp and Skia", version="3.119.4",
         licence="MIT (SkiaSharp); BSD-3-Clause (Skia); others in THIRD-PARTY-NOTICES.txt",
         group="managed", ships="SkiaSharp.dll, libSkiaSharp.dll",
         home="https://github.com/mono/SkiaSharp",
         files={"LICENSE.txt": "nuget:skiasharp/3.119.4/LICENSE.txt",
                "THIRD-PARTY-NOTICES.txt": "nuget:skiasharp.nativeassets.win32/3.119.4/THIRD-PARTY-NOTICES.txt"}),
    dict(id="harfbuzzsharp", name="HarfBuzzSharp and HarfBuzz", version="8.3.1.3",
         licence="MIT (HarfBuzzSharp); MIT-style 'Old MIT' (HarfBuzz); see THIRD-PARTY-NOTICES.txt",
         group="managed", ships="HarfBuzzSharp.dll, libHarfBuzzSharp.dll",
         home="https://github.com/mono/SkiaSharp",
         files={"LICENSE.txt": "nuget:harfbuzzsharp/8.3.1.3/LICENSE.txt",
                "THIRD-PARTY-NOTICES.txt": "nuget:harfbuzzsharp.nativeassets.win32/8.3.1.3/THIRD-PARTY-NOTICES.txt"}),
    dict(id="communitytoolkit-mvvm", name="CommunityToolkit.Mvvm", version="8.4.2", licence="MIT",
         group="managed", ships="CommunityToolkit.Mvvm.dll",
         home="https://github.com/CommunityToolkit/dotnet",
         files={"License.md": "nuget:communitytoolkit.mvvm/8.4.2/License.md",
                "ThirdPartyNotices.txt": "nuget:communitytoolkit.mvvm/8.4.2/ThirdPartyNotices.txt"}),
    dict(id="tmds-dbus", name="Tmds.DBus.Protocol", version="0.94.1", licence="MIT", group="managed",
         ships="Tmds.DBus.Protocol.dll (Linux-only code path, shipped by Avalonia)",
         home="https://github.com/tmds/Tmds.DBus",
         files={"COPYING": gh("tmds/Tmds.DBus", "b4a7fed0b878f74cb54f7cca84d2889af4e596ba", "COPYING")}),
    dict(id="microcom", name="MicroCom.Runtime", version="0.11.7", licence="MIT", group="managed",
         ships="MicroCom.Runtime.dll", home="https://github.com/kekekeks/MicroCom",
         files={"LICENSE": gh("kekekeks/MicroCom", "cd2fa3c89525fbe7b46bd13f9ec8c77bd829e815", "LICENSE")}),
    dict(id="dotnet-apphost", name=".NET application host and Windows x64 runtime", version="10.0.9", licence="MIT",
         group="managed", ships="Rhinoscape.App.exe uses the apphost template. The self-contained MSI also includes the runtime pack listed in Rhinoscape.App.deps.json.",
         home="https://github.com/dotnet/runtime",
         files={"LICENSE.TXT": gh("dotnet/runtime", "v10.0.9", "LICENSE.TXT"),
                "THIRD-PARTY-NOTICES.TXT": gh("dotnet/runtime", "v10.0.9", "THIRD-PARTY-NOTICES.TXT")}),

    # ---------------------------------------------------------------- native core
    dict(id="cycles", name="Cycles", version=f"5.2.3 ({CYCLES_COMMIT[:12]})",
         licence="Apache-2.0; some files BSD-3-Clause, MIT or Zlib (see COPYRIGHT-NOTICES.txt)",
         group="native",
         ships="statically linked into rhinoscape_core.dll; lib/kernel_*.fatbin.zst (compiled Cycles kernel)",
         home="https://projects.blender.org/blender/cycles",
         files={"LICENSE": "cycles:LICENSE",
                "Apache2-license.txt": "cycles:src/doc/license/Apache2-license.txt",
                "BSD-3-Clause-license.txt": "cycles:src/doc/license/BSD-3-Clause-license.txt",
                "MIT-license.txt": "cycles:src/doc/license/MIT-license.txt",
                "Zlib-license.txt": "cycles:src/doc/license/Zlib-license.txt",
                "SPDX-license-identifiers.txt": "cycles:src/doc/license/SPDX-license-identifiers.txt",
                "hipew-LICENSE": "cycles:third_party/hipew/LICENSE",
                "COPYRIGHT-NOTICES.txt": "generated:cycles"}),
    dict(id="embree", name="Intel Embree", version="4.4.1", licence="Apache-2.0", group="native",
         ships="embree4.dll", home="https://github.com/RenderKit/embree",
         files={n: gh("RenderKit/embree", "v4.4.1", n) for n in (
             "LICENSE.txt", "third-party-programs.txt", "third-party-programs-TBB.txt",
             "third-party-programs-DPCPP.txt", "third-party-programs-oneAPI-DPCPP.txt")}),
    dict(id="rocm-kernel", name="ROCm HIP headers and device libraries", version="6.4.0",
         licence="MIT (HIP and CLR), NCSA (device libraries), LLVM notices included",
         group="native", ships="lib/kernel_gfx*.fatbin.zst (HIP build inputs)",
         home="https://github.com/ROCm/llvm-project/tree/rocm-6.4.0/amd/device-libs",
         files={"HIP-LICENSE.txt": gh("ROCm/HIP", "rocm-6.4.0", "LICENSE.txt"),
                "CLR-LICENSE.txt": gh("ROCm/clr", "rocm-6.4.0", "LICENSE.txt"),
                "Device-Libs-LICENSE.TXT": gh("ROCm/llvm-project", "rocm-6.4.0", "amd/device-libs/LICENSE.TXT"),
                "LLVM-LICENSE.TXT": gh("ROCm/llvm-project", "rocm-6.4.0", "llvm/LICENSE.TXT")}),
    dict(id="oidn", name="Intel Open Image Denoise", version="2.5.0", licence="Apache-2.0", group="native",
         ships="OpenImageDenoise.dll, OpenImageDenoise_core.dll, OpenImageDenoise_device_{cpu,hip,cuda,sycl}.dll",
         home="https://github.com/RenderKit/oidn",
         files={n: gh("RenderKit/oidn", "v2.5.0", n) for n in (
             "LICENSE.txt", "third-party-programs.txt", "third-party-programs-oneTBB.txt",
             "third-party-programs-DPCPP.txt")}),
    dict(id="onetbb", name="oneTBB", version="2022.3.0", licence="Apache-2.0", group="native",
         ships="tbb12.dll, tbbmalloc.dll, tbbmalloc_proxy.dll", home="https://github.com/uxlfoundation/oneTBB",
         files={n: gh("uxlfoundation/oneTBB", "v2022.3.0", n) for n in ("LICENSE.txt", "third-party-programs.txt")}),
    dict(id="openimageio", name="OpenImageIO", version="3.1.13.1", licence="Apache-2.0 (plus THIRD-PARTY.md)",
         group="native", ships="OpenImageIO.dll, OpenImageIO_Util.dll",
         home="https://github.com/AcademySoftwareFoundation/OpenImageIO",
         files={n: gh("AcademySoftwareFoundation/OpenImageIO", "v3.1.13.1", n) for n in ("LICENSE.md", "THIRD-PARTY.md")}),
    dict(id="opencolorio", name="OpenColorIO", version="2.5.0", licence="BSD-3-Clause (plus THIRD-PARTY.md)",
         group="native", ships="OpenColorIO_2_5.dll", home="https://github.com/AcademySoftwareFoundation/OpenColorIO",
         files={n: gh("AcademySoftwareFoundation/OpenColorIO", "v2.5.0", n) for n in ("LICENSE", "THIRD-PARTY.md")}),
    dict(id="openexr", name="OpenEXR", version="3.4.10", licence="BSD-3-Clause", group="native",
         ships="OpenEXR.dll, OpenEXRCore.dll, OpenEXRUtil.dll, Iex.dll, IlmThread.dll",
         home="https://github.com/AcademySoftwareFoundation/openexr",
         files={"LICENSE.md": gh("AcademySoftwareFoundation/openexr", "v3.4.10", "LICENSE.md")}),
    dict(id="imath", name="Imath", version="3.2.2", licence="BSD-3-Clause", group="native", ships="imath.dll",
         home="https://github.com/AcademySoftwareFoundation/Imath",
         files={"LICENSE.md": gh("AcademySoftwareFoundation/Imath", "v3.2.2", "LICENSE.md")}),
    dict(id="openjph", name="OpenJPH", version="0.25.2", licence="BSD-2-Clause", group="native",
         ships="openjph.0.25.dll", home="https://github.com/aous72/OpenJPH",
         files={"LICENSE": gh("aous72/OpenJPH", "0.25.2", "LICENSE")}),
    dict(id="aom", name="AOM AV1 codec library (aom)", version="3.13.1",
         licence="BSD-2-Clause plus the Alliance for Open Media Patent License 1.0", group="native",
         ships="aom.dll (used by the AVIF support in OpenImageIO through libheif)",
         home="https://aomedia.googlesource.com/aom/",
         files={"LICENSE": "gitiles:https://aomedia.googlesource.com/aom/+/refs/tags/v3.13.1/LICENSE?format=TEXT",
                "PATENTS": "gitiles:https://aomedia.googlesource.com/aom/+/refs/tags/v3.13.1/PATENTS?format=TEXT"}),
    dict(id="libheif", name="libheif", version="1.20.2", licence="LGPL-3.0-or-later (library)", group="native",
         ships="statically linked into OpenImageIO.dll (see the gap note in index.txt)",
         home="https://github.com/strukturag/libheif",
         files={"COPYING": gh("strukturag/libheif", "v1.20.2", "COPYING")}),
    dict(id="libjpeg-turbo", name="libjpeg-turbo", version="2.1.3", licence="IJG AND BSD-3-Clause AND Zlib",
         group="native", ships="statically linked into OpenImageIO.dll",
         home="https://github.com/libjpeg-turbo/libjpeg-turbo",
         files={n: gh("libjpeg-turbo/libjpeg-turbo", "2.1.3", n) for n in ("LICENSE.md", "README.ijg")}),
    dict(id="libpng", name="libpng", version="1.6.58", licence="libpng-2.0", group="native",
         ships="statically linked into OpenImageIO.dll", home="https://github.com/pnggroup/libpng",
         files={"LICENSE": gh("pnggroup/libpng", "v1.6.58", "LICENSE")}),
    dict(id="libtiff", name="LibTIFF", version="4.7.1", licence="libtiff", group="native",
         ships="statically linked into OpenImageIO.dll", home="https://gitlab.com/libtiff/libtiff",
         files={"LICENSE.md": "https://gitlab.com/libtiff/libtiff/-/raw/v4.7.1/LICENSE.md"}),
    dict(id="libwebp", name="libwebp", version="1.6.0", licence="BSD-3-Clause plus Google patent grant",
         group="native", ships="statically linked into OpenImageIO.dll",
         home="https://github.com/webmproject/libwebp",
         files={n: gh("webmproject/libwebp", "v1.6.0", n) for n in ("COPYING", "PATENTS")}),
    dict(id="openjpeg", name="OpenJPEG", version="2.5.3", licence="BSD-2-Clause", group="native",
         ships="statically linked into OpenImageIO.dll", home="https://github.com/uclouvain/openjpeg",
         files={"LICENSE": gh("uclouvain/openjpeg", "v2.5.3", "LICENSE")}),
    dict(id="libdeflate", name="libdeflate", version="1.18", licence="MIT", group="native",
         ships="statically linked (OpenEXRCore.dll and/or OpenImageIO.dll)", home="https://github.com/ebiggers/libdeflate",
         files={"COPYING": gh("ebiggers/libdeflate", "v1.18", "COPYING")}),
    dict(id="zlib", name="zlib", version="1.3.1", licence="Zlib", group="native",
         ships="statically linked into rhinoscape_core.dll, OpenImageIO.dll, OpenColorIO_2_5.dll",
         home="https://zlib.net", files={"LICENSE": gh("madler/zlib", "v1.3.1", "LICENSE")}),
    dict(id="zstd", name="Zstandard", version="1.5.7", licence="BSD-3-Clause (zstd is dual BSD/GPL-2.0; BSD terms used)",
         group="native", ships="statically linked into rhinoscape_core.dll", home="https://github.com/facebook/zstd",
         files={"LICENSE": gh("facebook/zstd", "v1.5.7", "LICENSE")}),
    dict(id="pugixml", name="pugixml", version="1.10", licence="MIT", group="native",
         ships="statically linked into rhinoscape_core.dll; also used by OpenImageIO.dll",
         home="https://pugixml.org", files={"LICENSE.md": gh("zeux/pugixml", "v1.10", "LICENSE.md")}),
    dict(id="fmt", name="{fmt}", version="12.1.0", licence="MIT", group="native",
         ships="compiled into OpenImageIO*.dll and rhinoscape_core.dll (header use)",
         home="https://github.com/fmtlib/fmt", files={"LICENSE": gh("fmtlib/fmt", "12.1.0", "LICENSE")}),
    dict(id="robin-map", name="robin-map", version="1.3.0", licence="MIT", group="native",
         ships="compiled into OpenImageIO*.dll (header-only)", home="https://github.com/Tessil/robin-map",
         files={"LICENSE": gh("Tessil/robin-map", "v1.3.0", "LICENSE")}),
    dict(id="yaml-cpp", name="yaml-cpp", version="0.8.0", licence="MIT", group="native",
         ships="statically linked into OpenColorIO_2_5.dll", home="https://github.com/jbeder/yaml-cpp",
         files={"LICENSE": gh("jbeder/yaml-cpp", "0.8.0", "LICENSE")}),
    dict(id="expat", name="Expat", version="2.7.5", licence="MIT", group="native",
         ships="statically linked into OpenColorIO_2_5.dll", home="https://github.com/libexpat/libexpat",
         files={"COPYING": gh("libexpat/libexpat", "R_2_7_5", "expat/COPYING")}),
    dict(id="pystring", name="pystring", version="1.1.3", licence="BSD-3-Clause", group="native",
         ships="statically linked into OpenColorIO_2_5.dll", home="https://github.com/imageworks/pystring",
         files={"LICENSE": gh("imageworks/pystring", "v1.1.3", "LICENSE")}),
    dict(id="minizip-ng", name="minizip-ng", version="4.0.10", licence="Zlib", group="native",
         ships="statically linked into OpenColorIO_2_5.dll", home="https://github.com/zlib-ng/minizip-ng",
         files={"LICENSE": gh("zlib-ng/minizip-ng", "4.0.10", "LICENSE")}),
    dict(id="pthreads4w", name="PThreads4W", version="3.0.0", licence="Apache-2.0", group="native",
         ships="linked into rhinoscape_core.dll (pthreadVC3.lib from the Blender library bundle)",
         home="https://sourceforge.net/projects/pthreads4w/",
         files={"LICENSE": "https://sourceforge.net/p/pthreads4w/code/ci/master/tree/LICENSE?format=raw",
                "NOTICE": "https://sourceforge.net/p/pthreads4w/code/ci/master/tree/NOTICE?format=raw"}),
    dict(id="dpcpp", name="oneAPI DPC++ runtime (SYCL, Unified Runtime, XPTI)", version="6.3.0",
         licence="Apache-2.0 WITH LLVM-exception", group="native",
         ships="sycl8.dll, ur_loader.dll, ur_win_proxy_loader.dll, ur_adapter_level_zero.dll, ur_adapter_level_zero_v2.dll "
               "(needed because the bundle's Embree is built with SYCL)",
         home="https://github.com/intel/llvm",
         files={"LICENSE.TXT": gh("intel/llvm", "v6.3.0", "LICENSE.TXT"),
                "sycl-LICENSE.TXT": gh("intel/llvm", "v6.3.0", "sycl/LICENSE.TXT"),
                "unified-runtime-LICENSE.TXT": gh("intel/llvm", "v6.3.0", "unified-runtime/LICENSE.TXT")}),
    dict(id="umf", name="Unified Memory Framework", version="1.0.0-rc2", licence="Apache-2.0 WITH LLVM-exception",
         group="native", ships="statically linked into ur_adapter_level_zero*.dll",
         home="https://github.com/oneapi-src/unified-memory-framework",
         files={"LICENSE.TXT": gh("oneapi-src/unified-memory-framework", "v1.0.0-rc2", "LICENSE.TXT")}),
    dict(id="level-zero", name="oneAPI Level Zero headers", version="35c037cdf4a", licence="MIT", group="native",
         ships="headers compiled into ur_adapter_level_zero*.dll (the loader ze_loader.dll is not shipped)",
         home="https://github.com/oneapi-src/level-zero",
         files={"LICENSE": gh("oneapi-src/level-zero", "35c037cdf4aa9a2e6df34b6f1ce1bdc86ac5422f", "LICENSE")}),
]

# Build-output file name -> component ids (for --check). "own" = rhinoscape's own code.
SHIP_MAP: list[tuple[str, list[str]]] = [
    ("Rhinoscape.App.exe", ["own", "dotnet-apphost"]),
    ("Rhinoscape.*", ["own"]),
    ("rhinoscape_core.dll", ["own", "cycles", "zstd", "zlib", "pugixml", "pthreads4w", "fmt"]),
    ("Avalonia.Fonts.Inter.dll", ["avalonia", "inter-font"]),
    ("Avalonia*.dll", ["avalonia"]),
    ("av_libglesv2.dll", ["angle"]),
    ("*SkiaSharp.dll", ["skiasharp"]),
    ("*HarfBuzzSharp.dll", ["harfbuzzsharp"]),
    ("CommunityToolkit.Mvvm.dll", ["communitytoolkit-mvvm"]),
    ("Tmds.DBus.Protocol.dll", ["tmds-dbus"]),
    ("MicroCom.Runtime.dll", ["microcom"]),
    ("embree4.dll", ["embree"]),
    ("OpenImageDenoise*.dll", ["oidn"]),
    ("tbb*.dll", ["onetbb"]),
    ("OpenImageIO.dll", ["openimageio", "libheif", "libjpeg-turbo", "libpng", "libtiff", "libwebp",
                         "openjpeg", "libdeflate", "zlib", "pugixml", "fmt", "robin-map"]),
    ("OpenImageIO_Util.dll", ["openimageio", "fmt", "robin-map"]),
    ("OpenColorIO*.dll", ["opencolorio", "yaml-cpp", "expat", "pystring", "minizip-ng", "zlib"]),
    ("OpenEXR*.dll", ["openexr", "libdeflate"]),
    ("Iex.dll", ["openexr"]),
    ("IlmThread.dll", ["openexr"]),
    ("imath.dll", ["imath"]),
    ("openjph*.dll", ["openjph"]),
    ("aom.dll", ["aom"]),
    ("sycl8.dll", ["dpcpp"]),
    ("ur_adapter_level_zero*.dll", ["dpcpp", "umf", "level-zero"]),
    ("ur_*.dll", ["dpcpp"]),
    ("lib/kernel_*.fatbin*", ["cycles", "rocm-kernel"]),
]
# Matched against the file name, except patterns with a "/" (matched against the relative path).
IGNORED = ["*.pdb", "*.deps.json", "*.runtimeconfig.json", "*.xml", "ThirdPartyNotices/*"]


# --------------------------------------------------------------------------- fetch

def fetch(url: str) -> bytes:
    req = urllib.request.Request(url, headers={"User-Agent": "notices-collector"})
    with urllib.request.urlopen(req, timeout=60) as r:
        return r.read()


def read_source(src: str) -> tuple[bytes, str]:
    """Return (content, origin label)."""
    if src.startswith("nuget:"):
        rel = src[len("nuget:"):]
        return (NUGET / rel).read_bytes(), src
    if src.startswith("cycles:"):
        rel = src[len("cycles:"):]
        return (CYCLES / rel).read_bytes(), f"cycles@{CYCLES_COMMIT[:12]}:{rel}"
    if src.startswith("gitiles:"):
        url = src[len("gitiles:"):]
        return base64.b64decode(fetch(url)), url.replace("?format=TEXT", "")
    if src.startswith("https://"):
        data = fetch(src)
        if data.lstrip()[:15].lower().startswith((b"<!doctype html", b"<html")):
            raise RuntimeError(f"got HTML instead of a licence file: {src}")
        return data, src.replace("?format=raw", "")
    raise ValueError(src)


# ----------------------------------------------------------------- cycles notices

CYCLES_DIRS = ["src", "third_party/atomic", "third_party/hipew", "third_party/mikktspace",
               "third_party/sky", "third_party/libc_compat"]
# Parts of the Cycles tree that are not compiled into our libraries.
CYCLES_SKIP = re.compile(r"^src/(app|blender|hydra|test|doc)/|^src/kernel/osl/|^src/kernel/device/(cuda|optix|metal|oneapi)/")


def cycles_notices() -> bytes:
    holders: dict[str, set[str]] = {}
    non_apache: dict[str, list[str]] = {}
    for d in CYCLES_DIRS:
        for p in sorted((CYCLES / d).rglob("*")):
            if p.suffix not in {".h", ".hh", ".c", ".cpp", ".cc"}:
                continue
            rel = p.relative_to(CYCLES).as_posix()
            if CYCLES_SKIP.search(rel):
                continue
            head = p.read_text(encoding="utf-8", errors="replace")[:4000]
            lic = re.findall(r"SPDX-License-Identifier:\s*([^\s*]+)", head)
            lic_id = lic[0] if lic else "(no SPDX tag)"
            for c in re.findall(r"SPDX-FileCopyrightText:\s*(.+?)\s*(?:\*/)?\s*$", head, re.M):
                holders.setdefault(lic_id, set()).add(c.strip())
            if lic and lic_id != "Apache-2.0":
                non_apache.setdefault(lic_id, []).append(rel)
    out = [
        "Cycles: copyright notices collected from the source files compiled into rhinoscape_core.dll",
        f"Cycles commit {CYCLES_COMMIT} (release/5.2, 5.2.3)",
        "",
        "Cycles is licensed under the Apache License 2.0 (LICENSE in this folder). Individual",
        "files carry SPDX tags. The full texts for every SPDX identifier used are in this folder",
        "(Apache2-license.txt, BSD-3-Clause-license.txt, MIT-license.txt, Zlib-license.txt).",
        "Files under the BSD-3-Clause, MIT or Zlib licences are adapted from Open Shading",
        "Language, OpenImageIO, Intel and other sources as their headers state.",
        "",
        "Directories scanned: " + ", ".join(CYCLES_DIRS),
        "Excluded (not compiled into our build): src/app, src/blender, src/hydra, src/test,",
        "src/kernel/osl, and the CUDA, OptiX, Metal and oneAPI device kernels.",
        "",
    ]
    for lic_id in sorted(holders, key=lambda k: (k != "Apache-2.0", k)):
        out.append(f"== Copyright holders in files tagged {lic_id}")
        out += [f"   {h}" for h in sorted(holders[lic_id])]
        out.append("")
    for lic_id, files in sorted(non_apache.items()):
        out.append(f"== Files tagged {lic_id} ({len(files)})")
        out += [f"   {f}" for f in files]
        out.append("")
    # third_party/atomic has no SPDX tags; reproduce its jemalloc notice verbatim.
    atomic = (CYCLES / "third_party/atomic/atomic_ops.h").read_text(encoding="utf-8")
    m = re.search(r"/\*(.*?)\*\*\*\*\* BEGIN GPL", atomic, re.S)
    out.append("== third_party/atomic (atomic_ops.h and intern/*.h), no SPDX tags")
    out.append("   Notice reproduced verbatim from the file header:")
    out.append("")
    if m:
        out += [("   " + line.strip(" *")).rstrip() for line in m.group(1).strip().splitlines()]
    out += [
        "",
        "   The same headers also contain a 'GPL LICENSE BLOCK' (GNU GPL v2 or later,",
        "   'The Original Code is Copyright (C) 2016 Blender Foundation'). See the gap note",
        "   about third_party/atomic in notices/index.txt.",
        "",
    ]
    return "\n".join(out).encode("utf-8")


# ------------------------------------------------------------------------- index

HEADER = """\
rhinoscape: third-party notices
================================

This folder lists the third-party software that ships with the rhinoscape
Windows app (Rhinoscape.App and its native render core) and the Rhinoscape
Rhino 8 plugin, together with each component's licence and notice files.

rhinoscape's own licence is not part of this folder. This folder is a working
inventory prepared to help meet attribution requirements. It is not legal
advice, and it has not been reviewed by a lawyer. Read "Known gaps" below before
relying on it for a release.

How it is organised
-------------------

  index.txt          this file: the entry point
  SOURCES.txt        where every file here came from, with its SHA-256
  paper001.txt       ambientCG Paper 001, embedded in the core (CC0 1.0).
                     Staged from assets/ by the Windows app build.
  environments.txt   Poly Haven HDRIs (CC0 1.0), authors and asset hashes.
  materials.txt      CC0 material sources, credits and scan hashes.
  managed/<id>/      .NET assemblies and their native helpers (app only)
  native/<id>/       the native render core: Cycles and the libraries it uses

Each folder holds the component's own licence file(s), unmodified, as
published by the project at the version listed (or as shipped inside the NuGet
package we restore). The folders are regenerated by tools/notices/collect.py.

The Rhino plugin
----------------

The plugin package (Rhinoscape.rhp, Rhinoscape.Plugin.Core.dll,
Rhinoscape.Protocol.dll) contains no third-party code that we know of.
RhinoCommon is supplied by Rhino at run time and is not redistributed. The
XXH64 hash in Rhinoscape.Protocol (Xxh64.cs) is written in this repository to
match the published XXH64 algorithm; it was not checked line by line against
the xxHash reference code (BSD-2-Clause).

"""

GAPS = """\
Known gaps and limitations
--------------------------

1. libheif (LGPL-3.0-or-later) is statically linked into OpenImageIO.dll.
   The OpenImageIO.dll we ship comes from Blender's precompiled library bundle
   (OpenImageIO reports "Libheif 1.20.2" in its build string). The LGPL v3 lets
   a library be combined with other code only if users can replace it, which
   in practice means dynamic linking or providing the material needed to
   relink, plus the library's source. Shipping the licence text here does NOT
   meet those terms. Before a public release, either rebuild OpenImageIO
   without libheif (which also removes the need for aom.dll), or build libheif
   as a separate DLL and ship its source or a written offer. This is the most
   important open item.

2. Cycles third_party/atomic carries a GPL notice. atomic_ops.h and the
   files in third_party/atomic/intern contain the BSD notice of the jemalloc
   code they were adapted from and, in addition, a "GPL LICENSE BLOCK"
   (GNU GPL v2 or later, Blender Foundation 2016). These headers are compiled
   into the Cycles libraries in rhinoscape_core.dll. The Cycles project as a
   whole is published under Apache-2.0, and this may be a leftover header, but
   that has not been confirmed with the Blender/Cycles maintainers. It needs
   review before release.

3. The HIP kernels lib/kernel_gfx*.fatbin.zst are compiled from Cycles with
   AMD HIP SDK 6.4. The ROCm 6.4.0 HIP, CLR, device library and LLVM notices
   are included. Before public release verify the exact Windows SDK patch
   and device bitcode inputs against these upstream versions.

4. What is statically linked was worked out from the build configuration
   (docs/cycles-build.md, core/src/backends/cycles/CMakeLists.txt), each DLL's
   import table and the version strings inside the DLLs. This is not a full
   binary composition analysis. Code that OpenImageIO, OpenColorIO, oneTBB,
   Embree and OIDN embed is covered by their own THIRD-PARTY / third-party-
   programs files, which are included whole. Statically linked libraries that
   leave no version string behind could be missed.

5. The native libraries are Blender's precompiled Windows builds (library
   commit 60d6e96b9175). Their licence files were taken from the upstream
   project at the matching version tag, not from Blender's build tree, and
   Blender's patches to those libraries were not reviewed. pthreads4w's files
   come from the upstream master branch because the 3.0.0 tag does not serve
   them. Whether pthreadVC3.lib is a static library or an import library
   that is never used was not checked, so it is listed to be safe.

6. The following components are supplied separately by the host machine.
   These include the Microsoft Visual C++ runtime (MSVCP140, VCRUNTIME140, UCRT),
   the AMD HIP runtime (amdhip64_*.dll, part of the graphics driver), the
   Level Zero loader (ze_loader.dll, part of the Intel driver) and RhinoCommon.
   If the installer bundles the VC++ redistributable, add its notices.

7. Shipped but unused: the OIDN CUDA and SYCL device DLLs and the Avalonia
   macOS/Linux back ends (Avalonia.Native, Avalonia.X11, Avalonia.FreeDesktop*,
   Tmds.DBus.Protocol) are in the build output today. Their notices are
   included. Dropping them from the package would shrink this list.
   sycl8.dll and the ur_*.dll files are required because embree4.dll imports
   sycl8.dll.

8. ANGLE (av_libglesv2.dll), Skia and HarfBuzz are covered by the files their
   packages ship (LICENSE, THIRD-PARTY-NOTICES.txt). Code ANGLE pulls in from
   its own third_party folders is not listed separately.

9. Debug symbol files (*.pdb) and build-only tools (doctest, CMake, the HIP
   SDK compiler, Avalonia.BuildServices) are not shipped and not listed.

10. Patent terms: aom and libwebp include patent licences (PATENTS files in
    their folders). No patent review of the image codecs (AVIF/HEIF, JPEG 2000,
    WebP) has been done.

"""


def write_index(records: list[tuple[dict, list[str]]], dest: Path) -> None:
    lines = [HEADER, "Components", "----------", ""]
    for group, title in (("managed", "Managed (.NET) and their native helpers, app only"),
                         ("native", "Native render core (rhinoscape_core.dll and the DLLs next to it)")):
        lines += [title, "~" * len(title), ""]
        for c, files in records:
            if c["group"] != group:
                continue
            lines.append(f"{c['name']} {c['version']}")
            lines.append(textwrap.fill(f"Licence: {c['licence']}", 78, initial_indent="  ", break_on_hyphens=False,
                                       subsequent_indent="           "))
            lines.append(textwrap.fill(f"Ships as: {c['ships']}", 78, initial_indent="  ", break_on_hyphens=False,
                                       subsequent_indent="            "))
            lines.append(f"  Project: {c['home']}")
            lines.append(f"  Files: {group}/{c['id']}/ ({', '.join(files)})")
            lines.append("")
    lines.append(GAPS)
    lines.append("Regenerate with: python -I tools/notices/collect.py")
    lines.append("Check a build output: python -I tools/notices/collect.py --check <output folder>")
    lines.append("")
    (dest / "index.txt").write_text("\n".join(lines), encoding="utf-8", newline="\r\n")


# ------------------------------------------------------------------------- main

def collect() -> int:
    # A failed download must leave the checked-in bundle usable.
    with tempfile.TemporaryDirectory(prefix="rs-notices-") as tmp:
        staged = Path(tmp)
        if collect_into(staged):
            return 1
        shutil.copytree(staged, OUT, dirs_exist_ok=True)
    return 0


def collect_into(staged: Path) -> int:
    sources = ["Origin of every file in this folder", "SHA-256  path  <-  origin", ""]
    records = []
    failures = []
    for c in COMPONENTS:
        folder = staged / c["group"] / c["id"]
        folder.mkdir(parents=True)
        written = []
        for dest, src in c["files"].items():
            try:
                if src == "generated:cycles":
                    data, origin = cycles_notices(), "generated by tools/notices/collect.py from the Cycles sources"
                else:
                    data, origin = read_source(src)
            except Exception as e:  # noqa: BLE001 - report every missing file at the end
                failures.append(f"{c['id']}/{dest}: {e}")
                continue
            (folder / dest).write_bytes(data)
            written.append(dest)
            rel = (folder / dest).relative_to(staged).as_posix()
            sources.append(f"{hashlib.sha256(data).hexdigest()}  {rel}  <-  {origin}")
        records.append((c, written))
    sources.append("")
    (staged / "SOURCES.txt").write_text("\n".join(sources), encoding="utf-8", newline="\r\n")
    write_index(records, staged)
    total = sum(p.stat().st_size for p in staged.rglob("*") if p.is_file())
    count = sum(1 for p in staged.rglob("*") if p.is_file())
    print(f"notices/: {count} files, {total / 1024:.0f} KiB, {len(COMPONENTS)} components")
    for f in failures:
        print("MISSING", f, file=sys.stderr)
    return 1 if failures else 0


def check(build_dir: Path) -> int:
    manifest = build_dir / "Rhinoscape.App.deps.json"
    if not manifest.is_file():
        print(f"Missing {manifest}", file=sys.stderr)
        return 1
    deps = json.loads(manifest.read_text(encoding="utf-8-sig"))
    target = deps["targets"][deps["runtimeTarget"]["name"]]
    version = next(c["version"] for c in COMPONENTS if c["id"] == "dotnet-apphost")
    pack = target.get(f"runtimepack.Microsoft.NETCore.App.Runtime.win-x64/{version}", {})
    runtime = {Path(name).name for kind in ("runtime", "native") for name in pack.get(kind, {})}
    errors = []
    shipped = build_dir / "ThirdPartyNotices"
    expected = {f"{c['group']}/{c['id']}/{name}" for c in COMPONENTS for name in c["files"]}
    indexed = set()
    for line in (OUT / "SOURCES.txt").read_text(encoding="utf-8").splitlines()[3:]:
        if not line.strip():
            continue
        digest, rel = line.split("  <-  ", 1)[0].split("  ", 1)
        indexed.add(rel)
        file = shipped / rel
        if not file.is_file() or hashlib.sha256(file.read_bytes()).hexdigest() != digest:
            errors.append(f"Missing or modified notice {rel}")
    for name in sorted(expected - indexed):
        errors.append(f"Missing notice from SOURCES.txt: {name}")
    for rel, source in (("index.txt", OUT), ("SOURCES.txt", OUT), ("paper001.txt", REPO / "assets"),
                        ("environments.txt", REPO / "assets")):
        file = shipped / rel
        if not file.is_file() or file.read_bytes() != (source / rel).read_bytes():
            errors.append(f"Missing or outdated {rel}")
    panoramas = {}
    for line in (REPO / "assets" / "environments.txt").read_text(encoding="utf-8").splitlines():
        match = re.fullmatch(r"([a-f0-9]{64})  ([a-z0-9_]+\.hdr)", line)
        if match:
            panoramas["Environments/" + match[2]] = match[1]
    if not panoramas:
        errors.append("Missing environment inventory")
    for path, digest in panoramas.items():
        asset = build_dir / path
        if not asset.is_file() or hashlib.sha256(asset.read_bytes()).hexdigest() != digest:
            errors.append(f"Missing or modified environment {path}")
    sources = REPO / "assets" / "materials"
    inventory = sources / "library.json"
    material_files = {"Materials/library.json": hashlib.sha256(inventory.read_bytes()).hexdigest()}
    for item in json.loads(inventory.read_text(encoding="utf-8"))["materials"]:
        for filename, digest in item["files"].items():
            material_files[f"Materials/{item['key']}/{filename}"] = digest
    for path, digest in material_files.items():
        asset = build_dir / path
        if not asset.is_file() or hashlib.sha256(asset.read_bytes()).hexdigest() != digest:
            errors.append(f"Missing or modified material asset {path}")
    manifest = shipped / "materials.txt"
    if not manifest.is_file() or manifest.read_bytes() != (sources / "SOURCES.txt").read_bytes():
        errors.append("Missing or outdated materials.txt")
    known = {c["id"] for c in COMPONENTS} | {"own", "polyhaven", "material-library"}
    unmapped = []
    for p in sorted(build_dir.rglob("*")):
        if not p.is_file():
            continue
        rel = p.relative_to(build_dir).as_posix()
        if any(fnmatch.fnmatch(rel if "/" in g else p.name, g) for g in IGNORED):
            continue
        ids = next((ids for pat, ids in SHIP_MAP if fnmatch.fnmatch(rel, pat)), None)
        if ids is None and rel in runtime:
            ids = ["dotnet-apphost"]
        if rel in panoramas:
            ids = ["polyhaven"]
        if rel in material_files:
            ids = ["material-library"]
        if ids is None:
            unmapped.append(rel)
            continue
        bad = [i for i in ids if i not in known]
        if bad:
            errors.append(f"{rel}: unknown components {bad}")
        print(f"{rel:40} {', '.join(ids)}" + (f"   (unknown id: {bad})" if bad else ""))
    for u in unmapped:
        print(f"{u:40} NOT COVERED")
    for error in errors:
        print(error, file=sys.stderr)
    return 1 if unmapped or errors else 0


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--check", type=Path, help="build or publish folder to map against the component list")
    a = ap.parse_args()
    sys.exit(check(a.check) if a.check else collect())
