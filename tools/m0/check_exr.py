"""Independently decode a -Case diagrams Line export with OpenEXR and NumPy."""
import argparse
import json
from pathlib import Path

import numpy as np
import OpenEXR

from verify import require


def check(root):
    rows = [json.loads(line) for line in (root / "results.jsonl").read_text().splitlines()]
    frame = next(row["frame"] for row in rows if row["label"] == "Line")
    image = OpenEXR.File(str(root / (frame + "-passes.exr")), separate_channels=True)
    channels = {name: channel.pixels for name, channel in image.channels().items()}
    expected = {"R", "G", "B", "A", "Z", "AO", "ObjectID", "Normal.X", "Normal.Y", "Normal.Z",
                "Albedo.R", "Albedo.G", "Albedo.B", "Display.R", "Display.G", "Display.B", "Display.A"}
    require(set(channels) == expected, "Unexpected pass names")
    for name, pixels in channels.items():
        require(pixels.shape == (1080, 1920) and pixels.dtype == np.float32, f"{name}: wrong dimensions or type")
        require(not np.isnan(pixels).any(), f"{name}: NaN")
        if name != "Z":
            require(np.isfinite(pixels).all(), f"{name}: nonfinite pixels")
        if name in ("A", "Display.A"):
            require((pixels == 1).all(), f"{name}: opaque render lost coverage")
        else:
            require(pixels.min() < pixels.max(), f"{name}: constant pass")
    depth = channels["Z"]
    ids = channels["ObjectID"]
    hits = np.isfinite(depth)
    require(0 < hits.sum() < depth.size and (depth > 0).all(), "Expected geometry and distant sky")
    require(np.array_equal(hits, ids >= 0) and (np.floor(ids) == ids).all(), "Invalid object IDs")
    require((channels["AO"] >= 0).all() and (channels["AO"] <= 1).all(), "Invalid occlusion")
    print(f"PASS, {len(channels)} float channels, {hits.sum()} geometry pixels, {len(np.unique(ids[hits]))} visible IDs")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", type=Path)
    check(parser.parse_args().root)
