"""Reference values for the AgX test in test_look.cpp, measured with Blender.

Run with the Python that ships with Blender (it has PyOpenColorIO and numpy):

    "C:/Program Files/Blender Foundation/Blender 5.2/5.2/python/bin/python.exe" -I \
        core/tests/agx_blender_reference.py [path/to/blender/datafiles/colormanagement/config.ocio]

It prints the C++ table used by the "AgX matches Blender" test: scene-linear
Rec.709 in, Blender's "AgX" view on the "sRGB" display out (display-encoded).
Nothing from Blender is shipped; only these measured numbers end up in the test.
"""
import glob
import sys

import PyOpenColorIO as OCIO
import numpy as np

if len(sys.argv) > 1:
    config = sys.argv[1]
else:
    found = sorted(glob.glob("C:/Program Files/Blender Foundation/Blender */*/datafiles/colormanagement/config.ocio"))
    if not found:
        sys.exit("pass the path of Blender's colormanagement/config.ocio")
    config = found[-1]

cfg = OCIO.Config.CreateFromFile(config)
proc = cfg.getProcessor("Linear Rec.709", "sRGB", "AgX", OCIO.TRANSFORM_DIR_FORWARD).getDefaultCPUProcessor()

samples = [[0.18 * 2.0 ** ev] * 3 for ev in (-8, -4, -2, -1, 0, 1, 2, 4, 6)]
samples += [
    [0.5, 0.1, 0.05],
    [0.05, 0.2, 0.6],
    [0.3, 0.3, 0.05],
    [2.0, 1.0, 0.3],
    [0.02, 0.15, 0.03],
    [5.0, 0.5, 0.5],
    [0.8, 0.02, 0.6],
    [12.0, 9.0, 4.0],
]
rgb = np.array(samples, dtype=np.float32)
out = rgb.copy()
proc.applyRGB(out)
def lit(v):
    t = "%.6g" % v
    return (t if any(c in t for c in ".e") else t + ".0") + "f"


print(f"// {config}")
for i, o in zip(rgb, out.reshape(-1, 3)):
    print("    {{{%s, %s, %s}, {%.6ff, %.6ff, %.6ff}}}," % (*map(lit, i), *o))
