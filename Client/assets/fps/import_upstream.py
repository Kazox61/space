"""Import the pinned GDQuest presentation assets from a local upstream checkout.

Usage: python3 Client/assets/fps/import_upstream.py /path/to/godot-4-FPS-arms
"""
import pathlib
import re
import subprocess
import sys

REVISION = "c76bc362b488e71c375837226eebdb15f5e4e5b2"
source = pathlib.Path(sys.argv[1]).resolve()
target = pathlib.Path(__file__).resolve().parent
revision = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=source, text=True).strip()
if revision != REVISION:
    raise SystemExit(f"Expected upstream {REVISION}, got {revision}")

paths = ["LICENSE", "assets/fps_arms.glb", "assets/small_laser_pistol.glb",
         "assets/sounds/laserSmall_001.ogg", "assets/sounds/LICENSE.md",
         "fps_arms/arms_view.tscn", "fps_arms/custom_animations/custom_library.res",
         "fps_arms/custom_animations/footstep.res"]
paths += [str(p.relative_to(source)) for p in (source / "fps_arms/materials").iterdir()]
for relative in paths:
    destination = target / relative
    destination.parent.mkdir(parents=True, exist_ok=True)
    data = (source / relative).read_bytes()
    if destination.suffix in {".tscn", ".tres", ".gdshader"}:
        text = data.decode().replace("res://", "res://assets/fps/")
        text = re.sub(r' uid="uid://[^"]+"', "", text)
        if destination.suffix == ".tscn":
            # Space owns footsteps; don't import the demo's external method-track library.
            text = re.sub(r'^\[ext_resource type="AnimationLibrary"[^\n]+\n', '', text, flags=re.M)
            text = text.replace('"": SubResource("AnimationLibrary_52u5k"),\n"custom_library": ExtResource("5_6ipce")', '"": SubResource("AnimationLibrary_52u5k")')
            text = text.replace('animation = &"custom_library/footstep"', 'animation = &"Idle"')
            text = text.replace('res://assets/fps/fps_arms/arms_view.gd', 'res://assets/fps/FpsArms.gd')
            text = text.replace('stretch = true', 'stretch = true\nmouse_filter = 2')
            text = text.replace('transparent_bg = true', 'transparent_bg = true\nown_world_3d = true')
        data = text.encode()
    destination.write_bytes(data)
print(f"Imported {len(paths)} GDQuest resources at {REVISION}")
