# FPS arms experiment

Branch: `experiment/fps-arms`. Base: `main`.

## Goal and acceptance criteria

Try first-person gameplay in an existing map with GDQuest's arms,
laser pistol and animations, keeping Space's fixed-point character mover,
projectiles, offline hosting and rollback networking.

- Eye-level 80-degree camera, mouse-look, sensitivity and pitch limits.
- WASD follows horizontal camera yaw; Space uses the existing jump behavior.
- Left mouse fires in full 3D, including upward/downward aim, with a
  simulation-owned cooldown and immediate release.
- Escape releases the mouse; clicking captures it without firing that click.
- On mobile, show a floating left movement joystick, right-side drag-look,
  hold-to-fire button and jump button above it. Fingers keep independent roles
  until release, permitting simultaneous movement, aim, fire and jump.
- Hide touch controls on desktop; mobile input works without mouse capture.
- Clear touch input on focus loss, pause, resize, hiding and OS cancellation.
- Only the local player gets a camera and arms overlay. Other players keep
  their world models and face their replicated look yaw.
- GDQuest idle/walk/fire animations, cosmetic sway/landing feedback, laser
  bolts, muzzle lighting, crosshair and firing audio.
- One-shot firing feedback uses the existing deduplicated simulation FX flow.
- Camera position uses existing interpolation/correction smoothing; local
  look orientation remains render-rate responsive.
- Firing origin cannot cross nearby geometry. Simulation never uses Godot
  scene collision or the cosmetic viewport's muzzle as authoritative data.

## Run

Open `Client/project.godot` in Godot .NET 4.8 rc2 and run the project (F6/F5 as
appropriate). The normal launch starts an offline host automatically.

From the repository root on this machine:

```sh
dotnet build Client/Space.csproj
/Users/florianpawelka/Applications/Godot_mono-4.8.rc2.app/Contents/MacOS/Godot --path Client
```

For a second client, use the same build and map:

```sh
/Users/florianpawelka/Applications/Godot_mono-4.8.rc2.app/Contents/MacOS/Godot --path Client -- --server 127.0.0.1 --port 8153
```

Controls: WASD / arrows, Space, mouse, left click, Escape.
Sensitivity is exported on the `FpsInput` node. FOV is exported on the player's
`CameraViewBehavior` node.

## Mobile controls

Android/iOS show touch controls automatically, using a landscape layout and
the display safe area to keep buttons clear of notches/home indicators:

- Touch/drag on the left half for movement; the floating joystick appears
  under your finger.
- Drag on the right half to aim. Starting on a button reserves that finger
  for the button, so it cannot accidentally turn the camera.
- Hold **FIRE** for repeated shots, with the same simulation-owned cooldown.
- Tap **JUMP**, above the fire button. Holding it does not repeat jumps.

`TouchSensitivity` on `FpsInput` is radians per screen-height of swipe, keeping
look sensitivity independent of display resolution. Touch fire/jump taps
remain queued until a simulation tick accepts them; cancellation/focus loss
clears queued taps. Each finger retains its role until release.

Preview the layout on desktop (mouse emulates one touch):

```sh
/Users/florianpawelka/Applications/Godot_mono-4.8.rc2.app/Contents/MacOS/Godot --path Client -- --touch-controls
```

## Implementation notes

`FpsControls` defines fixed-point movement/aim conventions and eye height.
Absolute yaw/pitch is quantized to 1/4096 radians in input. Fire is evaluated
only on fresh ticks; held buttons are sampled every frame, and short clicks
are retained until accepted, with their shot aim separate from current look.
Released `PendingShot` records retain the cooldown until their expiry tick
and are part of the world snapshot. FPS shots release immediately, with a 0.2-second cooldown, 60 m/s
speed, 60 m range and 0.05 m radius. Legacy directional input remains usable
by existing simulation fixtures.

The camera sits 0.6 m above the capsule center. Before creating an FPS bolt,
the simulation sweeps its sphere from capsule center to eye height and
rejects a shot if the offset crosses an obstruction. There is no forward
muzzle spawn offset, so a wall in front cannot be skipped by the spawn.

The GDQuest overlay uses its own transparent 3D world and lighting. Remote
and pooled overlays have rendering and processing disabled. Only the local
overlay is active. The local world model is hidden; remote world models
remain visible. Gun animation, audio and muzzle light are triggered at
`ShotReleased`, after FX deduplication.

Input and component layouts changed: use matching experiment client/server
builds. Asset revision, license and modifications are in
`Client/assets/fps/ATTRIBUTION.md`.

## Checks

```sh
dotnet build Client/Space.csproj
dotnet build Server/Server.csproj
dotnet test tests/GameCore.Tests/GameCore.Tests.csproj
```

New tests cover cardinal-yaw movement/aim agreement, pitch limits, vertical
projectile velocity, fresh-input cooldown, aged-fire suppression, and
snapshot restoration of cooldown, independent pending-shot aim, obstruction
sweeps and late remote shot feedback.

Engine-side input/camera checks (requires a window-capable display for mouse capture):

```sh
/Users/florianpawelka/Applications/Godot_mono-4.8.rc2.app/Contents/MacOS/Godot --path Client --script res://tests/fps_smoke.gd -- --port 8253
```

Mobile input checks, including four simultaneous fingers, short taps, held
fire, canceled touches, reset behavior and smaller viewport layout:

```sh
/Users/florianpawelka/Applications/Godot_mono-4.8.rc2.app/Contents/MacOS/Godot --headless --path Client --script res://tests/fps_smoke.gd -- --port 8553 --touch-controls
```

Verified: client/server builds without warnings, nine new simulation tests,
370 regression tests, a rendered mouse-look/firing smoke check, and the
engine smoke checks with two clients connected to one host. The full-suite
attempt exceeded its timeout at
`LevelNavigationTests.EveryCorruptedNavmeshByteIsRejectedCleanlyOrStillValid`.
The passing regression run excluded that case and the two explicit
wall-clock benchmark fixtures; it included the existing independent pre-D
physics snapshot hashes without changing their recording.

Reproduce the passing regression run:

```sh
dotnet test tests/GameCore.Tests/GameCore.Tests.csproj --filter 'FullyQualifiedName!~EveryCorruptedNavmeshByteIsRejectedCleanlyOrStillValid&FullyQualifiedName!~BoxSatCachePerformanceTests&FullyQualifiedName!~PhysicsLabPerformanceTests'
```

In-game acceptance: inspect arms at different window sizes, walk/strafe/jump,
aim above/below targets, fire at walls and near ceilings, and run two clients
to check ownership and remote poses. Tune FOV/sensitivity and camera correction
feel during playtesting. Verify touch ergonomics on an actual Android/iOS
device. Ammo, functional reload, crouch, aim-down-sights, gamepad controls
and gameplay recoil are follow-up work.
