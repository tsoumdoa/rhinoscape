"""Turn a run_bench.py results JSON into markdown tables (printed to stdout).

    python report.py results/2026-12-12-strix-halo.json [results/rerun.json ...]
"""
import json
import sys


def f(x, nd=2):
    return "–" if x is None else f"{x:.{nd}f}"


def short_dev(s):
    if not s:
        return "?"
    return "CPU" if "CPU" in s and "HIP" not in s else ("8060S HIP" if "HIP" in s else s[:30])


def table(results, title):
    print(f"\n### {title}\n")
    print("| fixture | device | denoise | first image s | 1 spp s | 16 spp s | 128 spp s | PT 128 spp s "
          "| denoise s (720p, warm) | sync+BVH s | 1080p 1spp+dn wall s (best) | 1080p PT s | 1080p dn s "
          "| PT on | HW RT | denoise on | peak WS MB | other CPU % |")
    print("|" + "---|" * 18)
    for c in results["configs"]:
        r = {x["tag"].split("_", 3)[-1]: x for x in c["renders"]}
        g = lambda k, f_: r.get(k, {}).get(f_)  # noqa: E731
        lat = [x for k, x in r.items() if k.startswith("1080p")]
        best = min(lat, key=lambda x: x["wall_s"]) if lat else {}
        other = (c.get("load_whole_run") or {}).get("other_cpu_pct")
        first = r.get("720p_1spp", {})
        print(f"| {c['fixture']} | {c['device']} | {c['denoise']} | {f(c.get('time_to_first_image_s'))} "
              f"| {f(g('720p_1spp', 'wall_s'))} | {f(g('720p_16spp', 'wall_s'))} | {f(g('720p_128spp', 'wall_s'))} "
              f"| {f(g('720p_128spp', 'path_tracing_s'))} | {f(g('720p_16spp', 'denoise_s'), 3)} "
              f"| {f(g('720p_128spp', 'sync_incl_bvh_s'), 3)} | {f(best.get('wall_s'))} "
              f"| {f(best.get('path_tracing_s'), 3)} | {f(best.get('denoise_s'), 3)} "
              f"| {short_dev(first.get('path_tracing_on'))} | {first.get('path_tracing_hwrt', '–')} "
              f"| {short_dev(first.get('denoising_on'))} "
              f"| {f(c.get('process_peak_working_set_mb_self') or c.get('process_peak_working_set_mb_psutil'), 0)} "
              f"| {f(other, 0)} |")


def latency(results, title):
    """1920x1080, 1 spp + denoise. r0 is the first 1080p render of the process; warm = r1..rN."""
    import statistics as st
    print(f"\n### 1080p 1 spp + denoise latency: {title}\n")
    print("| fixture | device | denoise | settings | cold wall s | warm wall s median (min) | warm PT s median "
          "| warm denoise s median | warm sync+BVH s median | other CPU % |")
    print("|" + "---|" * 10)
    for c in results["configs"]:
        lat = [x for x in c["renders"] if "_1080p_" in x["tag"]]
        if not lat:
            continue
        warm = lat[1:] or lat
        med = lambda k: st.median([x.get(k) or 0 for x in warm])  # noqa: E731
        info = c.get("info") or {}
        sett = f"{info.get('denoising_prefilter', 'ACCURATE')}/{info.get('denoising_quality', 'HIGH')}"
        other = (c.get("load_whole_run") or {}).get("other_cpu_pct")
        print(f"| {c['fixture']} | {c['device']} | {c['denoise']} | {sett} | {f(lat[0]['wall_s'])} "
              f"| {f(med('wall_s'))} ({f(min(x['wall_s'] for x in warm))}) | {f(med('path_tracing_s'), 3)} "
              f"| {f(med('denoise_s'), 3)} | {f(med('sync_incl_bvh_s'), 3)} | {f(other, 0)} |")


for path in sys.argv[1:]:
    res = json.load(open(path, encoding="utf-8"))
    if any("_720p_" in x["tag"] for c in res["configs"] for x in c["renders"]):
        table(res, path)
    latency(res, path)
