"""Check all bundled panoramas with the extracted Windows renderer and Pillow."""
import argparse
import json
import os
from pathlib import Path
import subprocess
import tempfile

from PIL import Image, ImageChops, ImageStat

from verify import require


def check(verified, device, work):
    apps = list((verified / "msi-admin").rglob("Rhinoscape.App.exe"))
    require(len(apps) == 1, "Expected the MSI extraction from packaging/verify.ps1")
    app = apps[0].resolve()
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith("RHINOSCAPE_")}
    images = {}
    names = ("cloudy", "midday", "sunset", "dusk", "studio", "warehouse")
    for label in (*names, "rotated"):
        rotated = label == "rotated"
        output = work / (label + ".png")
        args = [str(app), "--smoke", str(output), "--backend", "cycles", "--device", device,
                "--lighting", "sunset" if rotated else label, "--rotation", "120" if rotated else "0",
                "--samples", "8", "--size", "640x400", "--transparent"]
        proc = subprocess.run(args, cwd=work, env=env, capture_output=True, timeout=120)
        log = (proc.stdout + proc.stderr).decode("utf-8", errors="replace")
        require(proc.returncode == 0 and "smoke: OK" in log, f"{label}: {log}")
        require(f"Cycles on {device.title()}" in log and str(app.parent) in log, f"{label}: wrong renderer")
        with Image.open(output) as source:
            require(source.size == (640, 400) and source.mode == "RGBA", f"{label}: bad output")
            alpha = source.getchannel("A")
            require(alpha.getextrema() == (0, 255), f"{label}: missing transparent background")
            if not images:
                coverage = alpha
                mask = coverage.point(lambda x: 255 if x == 255 else 0)
            else:
                require(not ImageChops.difference(coverage, alpha).getbbox(), f"{label}: coverage changed")
            images[label] = source.convert("RGB")

    # Measure only fully covered pixels so a change to the background alone cannot pass.
    differences = {}
    for i, name in enumerate(images):
        for other in list(images)[:i]:
            diff = ImageChops.difference(images[name], images[other])
            delta = sum(ImageStat.Stat(diff, mask=mask).mean) / 3
            require(delta > 1, f"{name} and {other} have indistinguishable lighting ({delta:.3f})")
            differences[f"{name}-{other}"] = round(delta, 3)
    return dict(device=device, samples=8, size="640x400", environments=list(names),
                rotation_degrees=120, foreground_pixels=mask.histogram()[255],
                mean_absolute_rgb_difference=differences)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("verified", type=Path)
    parser.add_argument("--device", default="hip", choices=["hip", "cpu"])
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="rs-lighting-") as folder:
        result = check(args.verified, args.device, Path(folder))
    print(json.dumps(result, indent=2))
