"""Create a self-contained, masked comparison from photos and Rhino reference runs."""
import argparse
import base64
import json
import secrets
from pathlib import Path
from PIL import Image, ImageChops, ImageStat

# Choose the presets before collecting responses. Use the same camera and model.
VIEWS = (("facade", "overcast-soft"), ("room", "gallery-white"))


def png(path):
    with Image.open(path) as im:
        if im.format != "PNG" or im.size != (1920, 1080):
            raise ValueError(f"Unexpected format or size: {path}")
        im.verify()
    return "data:image/png;base64," + base64.b64encode(path.read_bytes()).decode("ascii")


def prepare(photos, reference, output, control=False):
    log = (reference / "reference.log").read_text()
    photos_summary = json.loads((photos / "summary.json").read_text())
    if photos_summary["case"] != "photos":
        raise ValueError("Supply the evidence directory for the photos run")
    views = list(VIEWS)
    secrets.SystemRandom().shuffle(views)
    key, pairs = [], []
    code = ("practice-" if control else "") + secrets.token_hex(4)
    first_side = secrets.randbits(1)
    for index, (view, preset) in enumerate(views):
        if f"{view} Raytraced mode" not in log:
            raise ValueError("Missing Raytraced record for " + view)
        a = png(photos / preset / "frame-1-large.png")
        b = png(reference / (view + ("-control.png" if control else ".png")))
        if not control:
            with Image.open(reference / (view + ".png")) as requested, Image.open(
                    reference / (view + "-control.png")) as raster:
                delta = ImageChops.difference(requested.convert("RGB"), raster.convert("RGB"))
                if max(ImageStat.Stat(delta).mean) < 1:
                    raise ValueError("Raytraced capture matches the Rendered control for " + view)
            if f"{view} active renderer" not in log:
                raise ValueError("No active real-time renderer verified for " + view)
        if a == b:
            raise ValueError("Both images are identical")
        swap = (first_side + index) % 2
        key.append(dict(view=view, preset=preset, rhinoscape="B" if swap else "A"))
        pairs.append([b, a] if swap else [a, b])
    page = TEMPLATE.replace("PAIR_DATA", json.dumps(pairs)).replace("TRIAL_CODE", code)
    if control:
        page = page.replace("<main>", "<main><strong>Practice only · Excluded from study results</strong>")
    output.mkdir(parents=True, exist_ok=False)
    (output / "comparison.html").write_text(page, encoding="utf-8")
    reference_mode = "Rendered control" if control else "Raytraced"
    (output / "key.json").write_text(json.dumps(dict(code=code, reference=reference_mode, trials=key),
                                               indent=2), encoding="utf-8")
    print(output / "comparison.html")


TEMPLATE = """<!doctype html><html lang="en"><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>Architectural image review</title>
<style>
body{margin:0;padding:3vw;font:16px/1.5 system-ui,sans-serif;background:#151619;color:#f8f8fa}
main{max-width:1800px;margin:auto}header,nav{display:flex;align-items:center;gap:12px;flex-wrap:wrap}
header{justify-content:space-between}h1{font-size:clamp(21px,2vw,32px);font-weight:550}
p,small{color:#c6c7cd}section{display:grid;grid-template-columns:1fr 1fr;gap:12px}
figure{margin:0}img{display:block;width:100%;cursor:zoom-in}figcaption{padding:8px 0}
nav{justify-content:center;margin:24px 0}button{font:inherit;border:1px solid #85858b;background:none;
color:inherit;padding:10px 22px;border-radius:7px;cursor:pointer}button:hover,button:focus{background:#42454d}
dialog{border:0;background:#151619;padding:0;max-width:97vw}dialog::backdrop{background:#080808e8}
dialog img{max-height:1080px;object-fit:contain;cursor:zoom-out}
output{display:block;overflow-wrap:anywhere;font-size:20px}
@media(max-width:850px){section{grid-template-columns:1fr}button{padding:8px 14px}}
</style><main><header><h1>Which image would you show a client?</h1><small id="number"></small></header>
<p>Compare the lighting, materials and overall appearance. Select either image to enlarge it.</p>
<section><figure><img alt="Image A" tabindex="0"><figcaption>A</figcaption></figure>
<figure><img alt="Image B" tabindex="0"><figcaption>B</figcaption></figure></section>
<nav><button value="A">Prefer A</button><button value="-">No preference</button><button value="B">Prefer B</button></nav>
</main><dialog><img alt="Enlarged image"></dialog><script>
const pairs=PAIR_DATA, choices=[], modal=document.querySelector("dialog");
const images=Array.from(document.querySelectorAll("figure img"));
function display(){
  const n=choices.length;
  if(n===pairs.length){
    document.querySelector("main").innerHTML="<h1>Thank you</h1><p>Give this response code to the reviewer. Your answers stay on this device.</p><output></output>";
    document.querySelector("output").textContent="TRIAL_CODE "+choices.join(" ");
    return;
  }
  document.getElementById("number").textContent="View "+(n+1)+" of "+pairs.length;
  images.forEach((im,i)=>im.src=pairs[n][i]);
}
images.forEach(im=>{
  im.onclick=()=>{modal.querySelector("img").src=im.src;modal.showModal()};
  im.onkeydown=e=>{if(e.key==="Enter")im.click()};
});
modal.onclick=()=>modal.close();
document.querySelectorAll("button").forEach(b=>b.onclick=()=>{choices.push(b.value);display();window.scrollTo(0,0)});
display();
</script></html>"""


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("photos", type=Path)
    parser.add_argument("reference", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--control", action="store_true", help="Practice only, use Rhino Rendered mode")
    args = parser.parse_args()
    prepare(args.photos, args.reference, args.output, args.control)
