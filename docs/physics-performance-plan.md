# Physics Performance Plan: Box3D Architecture, Klotho Reuse, and the Switch Question

Status: proposal, 2026-12-10. Builds on `physics-lab-performance-map.md` (micro-optimizations,
closed 2026-10-04), `physics-budgets.md`, and `klotho-workflow-comparison.md`.

## 1. Short answers

**Should we switch to Klotho?** No. Klotho's physics is a much simpler engine than ours. It
would be slower in contact-heavy scenes and would lose features the game already uses. A
switch also means replacing StaticEcs, static-rollback and FixedPoint, because Klotho's
`PhysicsSystem` is tied to its own ECS frame.

**Does Klotho have everything we have?** No. See the table in section 2.

**Why are collisions slow?** The math is not the main problem. The previous program already
tuned the scalar solver math. The cost comes from three multipliers on top of a per-contact
overhead that Box3D's data layout avoids:

1. **Debug builds.** GameCore, FixedPoint and StaticEcs compile with `Optimize=false` in
   Debug, and StaticEcs adds `FFS_ECS_ENABLE_DEBUG` checks on every entity access. The
   measured cost is about 12-13x Release (`physics-lab-performance-map.md`, baseline).
2. **Rollback replay.** The lab route ran about 5 replayed ticks per new tick on the client
   (618 replay callbacks / 120 ticks). Offline play also runs the server world in the same
   process. One simulated tick therefore costs about 6-7 physics steps of frame time.
3. **Entity indirection per contact.** Every contact resolves its shapes and bodies through
   `Link` → `EntityGID.TryUnpack` → `Has<>` → `Read<>`, and does it three separate times per
   tick: `ContactSystem`, `PhysicsSleep.PropagateWake`, and `ContactSolverSystem.TryPrepare`.
   The solver then maps entities to solver indices through a `Dictionary`. Box3D stores
   contacts, bodies and constraints in dense arrays and resolves each index once.

## 2. Feature comparison: Space vs Klotho

Verified against `references/Klotho/com.xpturn.klotho/Runtime/Deterministic/Physics`.

| Feature | Space (GameCore/Physics) | Klotho |
| --- | --- | --- |
| Number format | Fixed32 Q16.16 (cheap 64-bit multiply) | FP64 Q32.32 (needs 128-bit intermediates; slower) |
| Solver | Box3D soft-step, 4 sub-steps, relax pass, restitution | Plain iterative impulses (`solverIterations`) |
| Contact points per pair | Up to 4, persistent manifold with feature IDs | **1** (`FPContact` is a single point) |
| Warm starting | Yes (normal, friction, twist, rolling) | No |
| Box-box SAT cache | Yes (Box3D persistent feature cache) | No |
| Sleeping / islands | Yes | No |
| Collision filtering (category/mask/group) | Yes | No (no layer or mask fields) |
| Contact begin/end, hit, sensor events | Yes | Trigger enter/stay/exit only |
| Character mover (cast, collide, solve planes, push) | Yes | No |
| Shape casts / mover casts | Yes | Ray casts only |
| CCD | Bullet TOI against static, kinematic and dynamic | Sphere sweep plus speculative single contact |
| Rolling resistance, twist friction, motion locks | Yes | No |
| Broad phase | 3 dynamic AABB trees, incremental | Uniform grid **rebuilt every step** + static BVH |
| Triangle mesh shape | No | **Yes** (`FPMeshShape`) |
| Joints | No | Distance, hinge |
| Static colliders outside ECS and rollback state | No (statics are entities and are snapshotted) | **Yes** (baked `.bytes`, BVH, fingerprint) |
| Physics debug visualizer | F3 overlay (`PhysicsDebugView`) | Overlay, HUD and static-collider viewer |
| Desync tooling | Partial | Hashing funnel, determinism analyzer |

Klotho would give us mesh colliders, joints and better tooling. We would lose stacking
quality (one contact point and no warm starting make piles jitter and sink), sleeping,
filtering, events and the character mover. The rest of the game is built on those.

## 3. What to take from each reference

**From Box3D: the data architecture.** The narrowphase and solver algorithms are already
ported. The ECS-entity storage between them was not.

- Solver sets: an awake set, a static set, and per-island sleeping sets. Systems iterate only
  awake bodies and awake contacts. Static and sleeping data is never touched.
- Contacts stored in a dense array with cached body and shape indices. Resolve each index
  once per tick, not three times.
- Persistent islands: link and unlink contacts as touching begins and ends. Waking an island
  is O(island). Today's `PropagateWake` re-scans all contacts until nothing changes, and
  `UpdateIslands` rebuilds a union-find every tick.
- Broad-phase query filtering by body type: kinematic proxies query only the dynamic tree,
  and static proxies query nothing. Today a moving kinematic queries the static and
  kinematic trees. Each rejected pair is added to `_pairSet`, runs `TryCreateContact`, and is
  removed again on every tick it overlaps.
- The moved buffer uses a per-node flag instead of `List.Contains`, which is O(n) per move
  today (`BroadPhase.BufferMove`).
- Constraint graph coloring and wide SIMD come last, and only if profiling still points at
  Solve after the steps above.

**From Klotho: static geometry and tooling.**

- Keep static colliders out of ECS and out of rollback snapshots. Bake them from the level,
  build a BVH once, and compare a fingerprint at connect. Statics never change, yet today
  they are serialized in every snapshot and visited by `ShapeProxySystem` every tick.
- `FPMeshShape` and the static BVH are a reference for adding triangle-mesh level collision
  later. Box3D's `mesh.c` and `mesh_contact.c` are the higher-quality source.
- Determinism and desync tooling (`klotho-workflow-comparison.md` items 3-5, 9). These are
  the safety net for the refactor in phase 3.

## 4. Plan

Every phase keeps the existing gates: the 480-tick golden oracle, the rollback state-hash
tests, 0 bytes/tick allocation, and `bench --enforce`.

### Phase 0: Measure contact scaling — done 2026-12-10

`dotnet run --project benchmarks/GameCore.Benchmarks -c Release -- --scaling` runs
`tests/GameCore.TestSupport/ScalingBenchmarks.cs`: piles of 64/256/1024 boxes, then 64 boxes
among 0/256/1024 static obstacles, with kinematic patrollers and four movers. It reports
ms/tick per physics phase, a 30-tick rollback burst, and snapshot size and save/load time.

Findings (final configuration, Release; Debug is now within a few percent of it):

| Scene | Settle ms/tick | Steady ms/tick | Burst (30) ms | Snapshot KB |
| --- | ---: | ---: | ---: | ---: |
| 64 boxes | 1.00 (first scene, JIT) | 0.046 | 0.81 | 135 |
| 256 boxes | 0.25 | 0.066 | 1.89 | 459 |
| 1024 boxes | 0.84 | 0.114 | 3.95 | 1751 |
| 1024 statics | 0.12 | 0.060 | 1.85 | 1523 |

- Awake work scales linearly. Nothing is O(n²) at these sizes.
- **Sleeping contacts still cost per tick.** With 16 awake bodies, the solver prepare and
  narrowphase phases still grow with the total contact count (1030 contacts: prepare 0.043 ms
  against 0.005 ms at 64). This is phase 3's target.
- **Snapshots grow about 1.4-1.7 KB per body, static or dynamic.** 1024 statics make a 1.5 MB
  snapshot. That is phase 4's target, and it matters more than the plan first assumed.

### Phase 1: Remove the multipliers — done 2026-12-10

Three changes, all verified by the unchanged golden oracle and the full suite (365 tests,
Release and Debug):

1. **Simulation libraries optimized in Debug** (`Directory.Build.targets`). GameCore,
   FixedPoint, StaticEcs and static-rollback compile with `/optimize+` in Debug, and StaticEcs
   with `FFS_ECS_DISABLE_DEBUG`. Client code stays unoptimized. Opt out with
   `-p:SimDebug=true`, or keep only the ECS checks with `-p:EcsChecks=true`.
   1024-box burst in Debug: 74.4 ms before, 12.5 ms with optimization only, 3.6 ms with the
   checks off as well.
2. **No snapshot reload when nothing changed** (`static-rollback`, `Session.Data.cs`). On a
   client, every `FastForwardToTick` reloaded the last saved frame and re-simulated
   `CurrentTick % saveEachNthTick` ticks, even when every prediction was right: 23 one-tick
   advances simulated 66 ticks. They now simulate 23. A real correction still rolls back to
   the saved frame. Tests: `CorrectPredictionDoesNotResimulateTest`, and two equivalence tests
   (arena, and a navigation level with re-planning agents) that compare a client with a late
   correction against a forward-only run. Both pass on the old and the new code, so results
   are unchanged. Regular nav-level client tick: 1.20 ms → 0.42 ms before the JIT change below.
   `saveEachNthTick` stays at 5: the alignment cost now applies only to real corrections.
3. **JIT optimized code from the first call** (`TieredCompilationQuickJit=false` in
   `Directory.Build.props`). With default tiering, after about 1000 ticks the physics tick still
   ran 5x slower than fully optimized code. Budget scene: regular tick 0.30 → 0.057 ms, 125-tick
   burst 12.4 → 5.5 ms, nav 30-tick burst 15 → 3.9 ms. The benchmark process also finishes
   faster (2.6 s → 1.3 s). All earlier measurements, including the scalar micro-optimization
   program, were taken on partly tier-0 code.

   This reaches exported clients, the server, tests and benchmarks through their
   runtimeconfig. **A game started from the Godot editor ignores it**: `TOOLS_ENABLED` builds
   initialize .NET with the editor's `GodotPlugins.runtimeconfig.json`
   (`modules/mono/mono_gd/gd_mono.cpp`). Launch the editor with `DOTNET_TC_QuickJit=0` in its
   environment to get the same speed in editor play sessions.

Not done: offline-mode profiling (step 3) and the rendered lab-route verification. Both need
a Godot capture run.

### Re-measurement before Phases 2 and 3 (2026-12-10)

With Phase 1 in place, `--scaling` (now with `SCALING_SETTLE_PHASES=1` for a per-phase split of
the all-awake settle window) shows little left for Phases 2 and 3 to win:

| scene | settle (all awake) | steady total | pair update | proxy update |
|---|---|---|---|---|
| 1024 boxes | 0.84 ms (Solve 0.48) | 0.11 ms | 0.009 ms | 0.049 ms (settle) |
| 1024 statics | 0.11 ms | 0.06 ms | 0.009 ms | 0.016 ms |

Broad-phase work is at most 0.01–0.05 ms per tick even with 1024 statics, and sleeping contacts
cost ~0.04 ms. The only remaining hot spot is the solver itself while bodies are awake, which is
Phase 5 territory (graph coloring, fewer substeps), not storage layout.

Done from Phases 2 and 3, all bit-for-bit equivalent (a layout-independent state hash matched on
all 480 oracle ticks):
- Broad phase: O(1) moved-proxy buffering (set mirror of the ordered list), allocation-free
  `ForgetPairsForShape`, and `Write` without per-save allocations (byte-identical format).
- Contacts cache their bodies' GIDs (`Contact` v2), so narrowphase, solver prepare and sleep
  reach bodies directly instead of through shape → `Link<BodyOwner>`. Solver prepare rejects
  sleeping, sensor and event-only contacts before any shape lookup.
- The golden oracle was rebased once for the Contact v2 layout (snapshot bytes only).

Deferred, because the measurements do not justify them yet: tree filtering by proxy type,
skipping statics in `ShapeProxySystem`, dense `ContactSim`/`BodySim` storage and persistent
islands. Revisit if a real level shows broad phase or sleeping contacts above ~0.2 ms/tick.

### Phase 2: Box3D broad-phase fixes (1-2 days, small and local)

1. Filter pair queries by proxy type, like Box3D: dynamic proxies query all three trees,
   kinematic proxies query only the dynamic tree, static proxies query none. Keep the
   current exception for event-enabled kinematic pairs (projectiles against dummies) with an
   explicit flag, not a full query.
2. Replace `_movedProxies.Contains` with a moved flag on the tree node.
3. Skip static shapes in `ShapeProxySystem.Update`. Keep a separate list of non-static
   shapes, or iterate awake bodies and their `Links<Shapes>`.
4. Make `ForgetPairsForShape` allocation-free (no capturing lambda).

**Done when:** golden oracle unchanged, and the pair-update phase stays flat as static count
grows.

### Phase 3: Physics-owned dense storage, Box3D solver sets (1-2 weeks, the main gain)

Move the simulation hot data out of per-entity components into a `PhysicsWorld` resource
with blittable arrays. ECS keeps authoring and the gameplay-facing API.

- `BodySim[]` for the awake set, in contiguous memory. ECS `Body` keeps a stable handle
  (index and generation). Gameplay mutations go through `BodyOperations`, which already
  exists as the mutation boundary.
- `ContactSim[]` with cached shape indices, body indices and manifold. Contacts stop being
  entities. Contact events are still sent as ECS events.
- Persistent islands with sleeping sets (port `island.c` and `solver_set.c`). Delete
  `PropagateWake`'s fixed-point loop and the per-tick union-find.
- Snapshot the arrays with `WriteArrayUnmanaged` (a raw copy) instead of thousands of
  component pools. Rollback save and load become cheaper as well.

Go in this order, verifying the oracle after each step: contacts first (largest win: removes
3x resolution and the `Dictionary`), then the awake body set, then islands.

**Done when:** the phase 0 scaling curve is linear in awake contacts, steady-state
allocation is still 0, and the rollback hash tests pass.

### Phase 4: Static geometry out of the rollback state (3-5 days, adopted from Klotho)

Load static shapes into an immutable static tree at level load. They get no entities and
no snapshot data. Add a level fingerprint to the connect handshake so client and server
statics cannot diverge silently. This also makes phase 1, step 2 cheaper.

### Phase 5: Only if profiling still demands it

- Constraint graph coloring, as the prerequisite for any parallel or SIMD solve.
- Configurable sub-steps per world (Box3D's default is 4, and a lower value may be enough
  for this game's scale).
- Triangle mesh and height-field shapes (Box3D `mesh.c`, with Klotho's BVH as a simple
  reference) when level art needs them.

## 5. Not recommended

- Switching to Klotho physics or the full Klotho framework (section 2).
- Moving to FP64 math. Fixed32 is cheaper per operation, and `physics-limits.md` already
  covers its range.
- More scalar micro-optimizations before phases 1-3. The previous program showed they don't
  move frame time consistently.
