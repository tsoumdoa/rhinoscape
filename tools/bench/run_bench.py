"""Host-side benchmark driver: one Blender process per configuration.

    python run_bench.py --results results/2026-12-12-strix-halo.json
    python run_bench.py --devices HIP,HIPRT --results results/rerun.json   # GPU-only rerun

Needs psutil (for CPU-load sampling and process peak working set).
Raw Blender/Cycles logs go to out/logs/ (gitignored); renders go to out/renders/.
"""
import argparse
import datetime as dt
import json
import os
import platform
import re
import subprocess
import sys
import threading
import time

import psutil

HERE = os.path.dirname(os.path.abspath(__file__))
DEFAULT_BLENDER = r"C:\Program Files\Blender Foundation\Blender 5.2\blender.exe"

DEVICE_LINE_RE = re.compile(
    r"(HIPEW|CUEW|HIPRT|hiprt|Found precompiled|Added device|supports OpenImageDenoise|"
    r"Mapped host memory|Using .* CPU kernels|pre-compiled kernel|precompiled kernel|"
    r"Hardware Ray-Tracing|Path tracing on|Denoising on|OpenImageDenoise|OIDN|"
    r"Using BVH|error|Error|failed|Failed|not supported|fallback)")


def portable_results(results):
    """Keep host-specific checkout and home paths out of published reports."""
    report = json.dumps(results, indent=1)
    for path, label in ((os.path.abspath(os.path.join(HERE, "../..")), "<repo>"),
                        (os.path.expanduser("~"), "<home>")):
        for prefix in (path, path.replace(os.sep, "/")):
            report = report.replace(json.dumps(prefix)[1:-1], label)
    return report


def machine_info(blender):
    info = {"platform": platform.platform(), "cpu_count_logical": psutil.cpu_count(),
            "cpu_count_physical": psutil.cpu_count(logical=False),
            "ram_total_gb": round(psutil.virtual_memory().total / 2**30, 1)}
    ps = ("Get-CimInstance Win32_VideoController | Select-Object Name,DriverVersion,DriverDate,AdapterRAM "
          "| ConvertTo-Json -Compress; (Get-CimInstance Win32_Processor).Name")
    try:
        out = subprocess.run(["powershell", "-NoProfile", "-Command", ps], capture_output=True, text=True,
                             timeout=60).stdout.strip().splitlines()
        info["gpu"] = json.loads(out[0])
        info["cpu"] = out[1].strip() if len(out) > 1 else None
    except Exception as e:
        info["gpu_error"] = str(e)
    v = subprocess.run([blender, "--version"], capture_output=True, text=True).stdout
    info["blender_version"] = [line.strip() for line in v.splitlines() if line.strip()][:8]
    return info


def top_other_processes(n=5):
    procs = []
    for p in psutil.process_iter(["name"]):
        try:
            p.cpu_percent(None)
            procs.append(p)
        except psutil.Error:
            pass
    time.sleep(1.0)
    rows = []
    for p in procs:
        try:
            c = p.cpu_percent(None)
            if c > 5 and p.info["name"] not in ("System Idle Process",):
                rows.append((c, p.info["name"]))
        except psutil.Error:
            pass
    rows.sort(reverse=True)
    ncpu = psutil.cpu_count()
    return [{"name": nm, "cpu_pct_of_machine": round(c / ncpu, 1)} for c, nm in rows[:n]]


class Sampler(threading.Thread):
    """Samples system CPU % and the Blender process CPU % every 0.5 s."""

    def __init__(self, proc):
        super().__init__(daemon=True)
        self.proc = proc
        self.samples = []  # (t, system_pct, blender_pct_of_machine)
        self.stop = threading.Event()
        self.peak_wset = 0

    def run(self):
        ncpu = psutil.cpu_count()
        psutil.cpu_percent(None)
        try:
            self.proc.cpu_percent(None)
        except psutil.Error:
            return
        while not self.stop.wait(0.5):
            try:
                sysp = psutil.cpu_percent(None)
                own = self.proc.cpu_percent(None) / ncpu
                mi = self.proc.memory_info()
                self.peak_wset = max(self.peak_wset, getattr(mi, "peak_wset", mi.rss))
                self.samples.append((time.time(), sysp, own))
            except psutil.Error:
                break


def window_load(samples, t0, t1):
    w = [s for s in samples if t0 <= s[0] <= t1 + 0.5]
    if not w:
        return None
    sysp = sum(s[1] for s in w) / len(w)
    own = sum(s[2] for s in w) / len(w)
    return {"system_cpu_pct": round(sysp, 1), "blender_cpu_pct": round(own, 1),
            "other_cpu_pct": round(max(0.0, sysp - own), 1), "n_samples": len(w)}


def parse_segment(lines):
    """Pull the numbers out of the Cycles log lines of one render."""
    text = "\n".join(lines)
    r = {}

    def num(pat, key, cast=float):
        m = re.search(pat, text)
        if m:
            r[key] = cast(m.group(1).replace(",", ""))

    num(r"Total time spent synchronizing data: ([\d.eE+-]+)", "blender_sync_s")
    num(r"Total render time: ([\d.eE+-]+)", "cycles_total_s")
    num(r"Render time \(without synchronization\): ([\d.eE+-]+)", "cycles_render_no_sync_s")
    num(r"Path Tracing\s+([\d.eE+-]+)\s+[\d.eE+-]+", "path_tracing_s")
    num(r"Denoiser\s+([\d.eE+-]+)\s+[\d.eE+-]+", "denoise_s")
    num(r"Rendering in main loop is done in ([\d.eE+-]+)", "main_loop_s")
    num(r"after full device sync:\s*\n\s*\|\s*Usage: ([\d,]+)", "sys_mem_usage_bytes", int)
    num(r"after full device sync:\s*\n\s*\|\s*Usage: [^\n]*\n\s*\|\s*Peak: ([\d,]+)", "sys_mem_peak_bytes", int)
    if "cycles_total_s" in r and "cycles_render_no_sync_s" in r:
        r["sync_incl_bvh_s"] = r["cycles_total_s"] - r["cycles_render_no_sync_s"]
    m = re.search(r"Path tracing on: (.*)\n\s*\|\s*Hardware Ray-Tracing: (\w+)", text)
    if m:
        r["path_tracing_on"] = m.group(1).strip()
        r["path_tracing_hwrt"] = m.group(2)
    m = re.search(r"Denoising on: (.*)\n\s*\|\s*Hardware Ray-Tracing: (\w+)", text)
    if m:
        r["denoising_on"] = m.group(1).strip()
    m = re.search(r"Denoiser:\s*\n\s*\|\s*Use: (\w+)(?:\s*\n\s*\|\s*Type: ([^\n]+))?", text)
    if m:
        r["denoiser_use"] = m.group(1)
        r["denoiser_type"] = (m.group(2) or "").strip()
    r["device_lines"] = [l.rstrip() for l in lines if DEVICE_LINE_RE.search(l)]
    return r


def run_config(blender, fixture, device, denoise, out_dir, log_dir, spp, repeats, preview_quality=False):
    stem = f"{fixture}_{device}_{denoise}" + ("_pq" if preview_quality else "")
    cmd = [blender, "-b", "--factory-startup", "--debug-cycles", "--python",
           os.path.join(HERE, "bench_render.py"), "--", "--fixture", fixture, "--device", device,
           "--denoise", denoise, "--out", out_dir, "--spp", spp, "--latency-repeats", str(repeats)] + (["--preview-quality"] if preview_quality else [])
    pre_load = top_other_processes()
    pre_sys = psutil.cpu_percent(interval=1.0)
    t_launch = time.time()
    p = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
                         encoding="utf-8", errors="replace", bufsize=1)
    sampler = Sampler(psutil.Process(p.pid))
    sampler.start()
    all_lines, info, renders, done = [], None, [], None
    seg, cur = [], None
    for line in p.stdout:
        all_lines.append(line.rstrip("\n"))
        if line.startswith("BENCH_INFO "):
            info = json.loads(line[11:])
        elif line.startswith("BENCH_BEGIN "):
            cur, seg = json.loads(line[12:]), []
        elif line.startswith("BENCH_END "):
            end = json.loads(line[10:])
            rec = {**end, "t_begin": cur["t"] if cur else None, **parse_segment(seg)}
            rec["load"] = window_load(sampler.samples, rec["t_begin"] or t_launch, end["t_end"])
            renders.append(rec)
            cur = None
        elif line.startswith("BENCH_DONE "):
            done = json.loads(line[11:])
        elif cur is not None:
            seg.append(line.rstrip("\n"))
    rc = p.wait()
    sampler.stop.set()
    sampler.join(2)
    with open(os.path.join(log_dir, stem + ".log"), "w", encoding="utf-8") as f:
        f.write("CMD " + subprocess.list2cmdline(cmd) + "\n" + "\n".join(all_lines))
    first_begin = next((i for i, l in enumerate(all_lines) if l.startswith("BENCH_BEGIN")), len(all_lines))
    preamble = [l for l in all_lines[:first_begin] if DEVICE_LINE_RE.search(l)]
    errors = [l for l in all_lines if re.search(r"(?i)\b(error|failed|exception|traceback)\b", l)
              and "CUEW" not in l and not l.startswith("BENCH_")]
    res = {"fixture": fixture, "device": device, "denoise": denoise, "preview_quality": preview_quality,
           "returncode": rc,
           "cmd": subprocess.list2cmdline(cmd), "info": info, "renders": renders,
           "preamble_device_lines": preamble, "error_lines": errors[:40],
           "process_peak_working_set_mb_psutil": round(sampler.peak_wset / 2**20, 1),
           "process_peak_working_set_mb_self": (done or {}).get("peak_working_set_mb"),
           "process_wall_s": time.time() - t_launch,
           "load_before": {"system_cpu_pct": pre_sys, "top_other_processes": pre_load},
           "load_whole_run": window_load(sampler.samples, t_launch, time.time())}
    if renders:
        res["time_to_first_image_s"] = renders[0]["t_end"] - t_launch
    return res


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--blender", default=DEFAULT_BLENDER)
    ap.add_argument("--fixtures", default="interior,exterior,axon")
    ap.add_argument("--devices", default="CPU,HIP,HIPRT")
    ap.add_argument("--denoise", default="cpu,gpu")
    ap.add_argument("--spp", default="1,16,128")
    ap.add_argument("--latency-repeats", type=int, default=3)
    ap.add_argument("--preview-quality", action="store_true",
                    help="OIDN prefilter FAST + quality BALANCED (Cycles viewport denoise defaults)")
    ap.add_argument("--results", required=True)
    a = ap.parse_args()

    out_dir = os.path.join(HERE, "out", "renders")
    log_dir = os.path.join(HERE, "out", "logs")
    os.makedirs(out_dir, exist_ok=True)
    os.makedirs(log_dir, exist_ok=True)
    results = {"started": dt.datetime.now().isoformat(timespec="seconds"),
               "machine": machine_info(a.blender), "configs": []}
    for fx in a.fixtures.split(","):
        for dev in a.devices.split(","):
            for dn in a.denoise.split(","):
                print(f"== {fx} {dev} denoise={dn}", flush=True)
                r = run_config(a.blender, fx, dev, dn, out_dir, log_dir, a.spp, a.latency_repeats,
                               a.preview_quality)
                results["configs"].append(r)
                summ = [(x["tag"].split("_", 3)[-1], round(x["wall_s"], 2), x.get("path_tracing_on"),
                         x.get("path_tracing_hwrt"), x.get("denoising_on"), x.get("denoise_s"))
                        for x in r["renders"]]
                print(f"   rc={r['returncode']} first={r.get('time_to_first_image_s', 0):.2f}s "
                      f"load={r['load_whole_run']}", flush=True)
                for s in summ:
                    print("   ", s, flush=True)
                for e in r["error_lines"][:5]:
                    print("   ERR", e, flush=True)
                results["finished"] = dt.datetime.now().isoformat(timespec="seconds")
                os.makedirs(os.path.dirname(os.path.abspath(a.results)), exist_ok=True)
                with open(a.results, "w", encoding="utf-8") as f:
                    f.write(portable_results(results))
    return 0


if __name__ == "__main__":
    sys.exit(main())
