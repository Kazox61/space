using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using FFS.Libraries.StaticEcs;
using Fixed;
using Fixed32;
using Shenanicode.Rollback;

namespace Space.GameCore;

public abstract partial class Core<TWorld> where TWorld : struct, ISessionType, IWorldType {
	/// <summary>
	/// Box3d's sub-stepped "soft" contact and joint solver (solver.c/contact_solver.c/joint.c), ported
	/// single-threaded without solver sets or graph coloring — awake body state is gathered into packed
	/// buffers, solved by index, then scattered before CCD. Sleeping islands are excluded entirely.
	/// Joints (<see cref="JointSolver"/>) solve before contacts in every stage, as in box3d. Out of
	/// scope: gyroscopic torque correction (box3d calls it "optional polish"). Runs after
	/// <see cref="ContactSystem"/> each tick, so it always solves against that tick's freshly
	/// recomputed manifolds. Body and constraint buffers live in the world's
	/// <see cref="PhysicsRuntime"/> and are reused every tick.
	/// </summary>
	public struct ContactSolverSystem : ISystem {
		/// <summary>
		/// Contiguous tick-local working state, following Box3D's indexed BodyState/BodySim access.
		/// Only velocities/deltas are scattered; immutable integration inputs are gathered verbatim.
		/// Referenced static bodies have distinct shared entries rather than a mutable dummy body.
		/// </summary>
		internal struct SolverBodyState {
			public FVector3 LinearVelocity;
			public FVector3 AngularVelocity;
			public FVector3 DeltaPosition;
			public FQuaternion DeltaRotation;
			public FMatrix3 DeltaRotationMatrix;
			public FP InvMass;
			public FMatrix3 InvInertiaWorld;

			public static SolverBodyState Gather(in Body body) => new() {
				LinearVelocity = body.LinearVelocity,
				AngularVelocity = body.AngularVelocity,
				DeltaPosition = body.DeltaPosition,
				DeltaRotation = body.DeltaRotation,
				DeltaRotationMatrix = MakeDeltaRotationMatrix(body.DeltaRotation),
				InvMass = body.InvMass,
				InvInertiaWorld = body.InvInertiaWorld,
			};
		}

		/// <summary>
		/// Cache the exact coefficients of FQuaternion * FVector3, not FromQuaternion:
		/// doubling before multiplication preserves that operator's fixed-point rounding.
		/// Matrix/vector multiplication retains the same left-to-right component sums.
		/// </summary>
		internal static FMatrix3 MakeDeltaRotationMatrix(FQuaternion q) {
			var twoX = q.X * 2;
			var twoY = q.Y * 2;
			var twoZ = q.Z * 2;
			var xx2 = q.X * twoX;
			var yy2 = q.Y * twoY;
			var zz2 = q.Z * twoZ;
			var xy2 = q.X * twoY;
			var xz2 = q.X * twoZ;
			var yz2 = q.Y * twoZ;
			var wx2 = q.W * twoX;
			var wy2 = q.W * twoY;
			var wz2 = q.W * twoZ;
			return new FMatrix3(
				new FVector3(FP.One - (yy2 + zz2), xy2 + wz2, xz2 - wy2),
				new FVector3(xy2 - wz2, FP.One - (xx2 + zz2), yz2 + wx2),
				new FVector3(xz2 + wy2, yz2 - wx2, FP.One - (xx2 + yy2)));
		}

		/// <summary>
		/// Scalar solver matrix/vector product without the FP operator/value-copy call chain.
		/// Narrow each shifted product before adding, exactly as FMatrix3 * FVector3 does;
		/// summing wide products and narrowing once would change rounding/overflow behavior.
		/// </summary>
		internal static FVector3 MultiplySolverMatrix(in FMatrix3 m, in FVector3 v) {
#if CHECK_OVERFLOW
			// Retain the math library's checked-operator diagnostics in that opt-in build mode.
			return m * v;
#else
			unchecked {
				return new FVector3 {
					X = new FP {
						RawValue = (int)(((long)m.Cx.X.RawValue * v.X.RawValue) >> FP.FractionalBits)
							+ (int)(((long)m.Cy.X.RawValue * v.Y.RawValue) >> FP.FractionalBits)
							+ (int)(((long)m.Cz.X.RawValue * v.Z.RawValue) >> FP.FractionalBits)
					},
					Y = new FP {
						RawValue = (int)(((long)m.Cx.Y.RawValue * v.X.RawValue) >> FP.FractionalBits)
							+ (int)(((long)m.Cy.Y.RawValue * v.Y.RawValue) >> FP.FractionalBits)
							+ (int)(((long)m.Cz.Y.RawValue * v.Z.RawValue) >> FP.FractionalBits)
					},
					Z = new FP {
						RawValue = (int)(((long)m.Cx.Z.RawValue * v.X.RawValue) >> FP.FractionalBits)
							+ (int)(((long)m.Cy.Z.RawValue * v.Y.RawValue) >> FP.FractionalBits)
							+ (int)(((long)m.Cz.Z.RawValue * v.Z.RawValue) >> FP.FractionalBits)
					},
				};
			}
#endif
		}

		/// <summary>
		/// Exact scalar cross product for Solve: shift and narrow each signed product before
		/// subtraction, preserving FVector3.Cross rounding and unchecked 32-bit wrapping.
		/// </summary>
		internal static FVector3 CrossSolverVectors(in FVector3 a, in FVector3 b) {
#if CHECK_OVERFLOW
			return FVector3.Cross(a, b);
#else
			unchecked {
				return new FVector3 {
					X = new FP {
						RawValue = (int)(((long)a.Y.RawValue * b.Z.RawValue) >> FP.FractionalBits)
							- (int)(((long)a.Z.RawValue * b.Y.RawValue) >> FP.FractionalBits)
					},
					Y = new FP {
						RawValue = (int)(((long)a.Z.RawValue * b.X.RawValue) >> FP.FractionalBits)
							- (int)(((long)a.X.RawValue * b.Z.RawValue) >> FP.FractionalBits)
					},
					Z = new FP {
						RawValue = (int)(((long)a.X.RawValue * b.Y.RawValue) >> FP.FractionalBits)
							- (int)(((long)a.Y.RawValue * b.X.RawValue) >> FP.FractionalBits)
					},
				};
			}
#endif
		}

		/// <summary>
		/// Exact scalar vector subtraction for Solve, retaining the library's -b + a order
		/// and unchecked wrapping without its vector/FP operator and constructor chain.
		/// </summary>
		internal static FVector3 SubtractSolverVectors(in FVector3 a, in FVector3 b) {
#if CHECK_OVERFLOW
			return a - b;
#else
			unchecked {
				return new FVector3 {
					X = new FP { RawValue = -b.X.RawValue + a.X.RawValue },
					Y = new FP { RawValue = -b.Y.RawValue + a.Y.RawValue },
					Z = new FP { RawValue = -b.Z.RawValue + a.Z.RawValue },
				};
			}
#endif
		}

		/// <summary>
		/// Exact scalar vector addition for Solve, preserving componentwise int wrapping
		/// without the vector/FP operator and constructor chain.
		/// </summary>
		internal static FVector3 AddSolverVectors(in FVector3 a, in FVector3 b) {
#if CHECK_OVERFLOW
			return a + b;
#else
			unchecked {
				return new FVector3 {
					X = new FP { RawValue = a.X.RawValue + b.X.RawValue },
					Y = new FP { RawValue = a.Y.RawValue + b.Y.RawValue },
					Z = new FP { RawValue = a.Z.RawValue + b.Z.RawValue },
				};
			}
#endif
		}

		/// <summary>
		/// Exact scalar vector scaling for Solve: shift and narrow each signed product
		/// independently, preserving FP multiplication rounding and unchecked wrapping.
		/// </summary>
		internal static FVector3 ScaleSolverVector(in FVector3 v, FP scale) {
#if CHECK_OVERFLOW
			return v * scale;
#else
			unchecked {
				return new FVector3 {
					X = new FP { RawValue = (int)(((long)v.X.RawValue * scale.RawValue) >> FP.FractionalBits) },
					Y = new FP { RawValue = (int)(((long)v.Y.RawValue * scale.RawValue) >> FP.FractionalBits) },
					Z = new FP { RawValue = (int)(((long)v.Z.RawValue * scale.RawValue) >> FP.FractionalBits) },
				};
			}
#endif
		}

		/// <summary>
		/// Exact scalar dot product for Solve: narrow each shifted product before the original
		/// left-associated additions, retaining FP rounding and unchecked int wrapping.
		/// </summary>
		internal static FP DotSolverVectors(in FVector3 a, in FVector3 b) {
#if CHECK_OVERFLOW
			return FVector3.Dot(a, b);
#else
			unchecked {
				return new FP {
					RawValue = (int)(((long)a.X.RawValue * b.X.RawValue) >> FP.FractionalBits)
						+ (int)(((long)a.Y.RawValue * b.Y.RawValue) >> FP.FractionalBits)
						+ (int)(((long)a.Z.RawValue * b.Z.RawValue) >> FP.FractionalBits),
				};
			}
#endif
		}

		/// <summary>Cold integration inputs, kept apart from the state used by every constraint row.</summary>
		internal struct SolverBodyInput {
			public FVector3 Force;
			public FVector3 Torque;
			public FP GravityScale;
			public FP LinearDamping;
			public FP AngularDamping;
			public MotionLocks MotionLocks;
			public bool AllowFastRotation;

			public static SolverBodyInput Gather(in Body body) => new() {
				Force = body.Force,
				Torque = body.Torque,
				GravityScale = body.GravityScale,
				LinearDamping = body.LinearDamping,
				AngularDamping = body.AngularDamping,
				MotionLocks = body.MotionLocks,
				AllowFastRotation = body.AllowFastRotation,
			};
		}
		/// <summary>Per-manifold-point normal constraint row; friction stays manifold-level (see <see cref="ContactConstraint.FrictionAnchorRA"/>), matching box3d's single friction anchor per manifold.</summary>
		internal struct ContactConstraintPoint {
			/// <summary>World-frame anchor (center-of-mass relative), fixed at prepare time; rotated
			/// live by each body's accumulated <see cref="Body.DeltaRotation"/> during solving.</summary>
			public FVector3 RA;
			public FVector3 RB;
			public FP BaseSeparation;
			public FP NormalMass;

			/// <summary>Pre-solve relative normal velocity, captured once in Prepare, used by restitution.</summary>
			public FP RelativeVelocity;

			public FP NormalImpulse;
			public FP TotalNormalImpulse;

			/// <summary>Distance from the friction anchor, weighting this point's share of the twist-friction limit.</summary>
			public FP LeverArm;
		}

		internal struct ContactConstraint {
			public W.Entity ContactEntity;
			public W.Entity BodyA;
			public W.Entity BodyB;
			public int IndexA;
			public int IndexB;
			public FVector3 Normal;
			public FVector3 Tangent1;
			public FVector3 Tangent2;
			public EntityGID ShapeA;
			public EntityGID ShapeB;
			public bool EnableHitEvents;

			public int PointCount;
			public ContactConstraintPoint Point0;
			public ContactConstraintPoint Point1;
			public ContactConstraintPoint Point2;
			public ContactConstraintPoint Point3;

			/// <summary>Friction is solved once per manifold, not per point (box3d's single friction/
			/// twist anchor per manifold), through the average of every point's RA/RB.</summary>
			public FVector3 FrictionAnchorRA;
			public FVector3 FrictionAnchorRB;

			// Pre-inverted 2x2 tangent mass matrix, computed at the friction anchor.
			public FP TangentMassXX;
			public FP TangentMassYY;
			public FP TangentMassXY;

			public FP Friction;
			public FP Restitution;
			public FVector3 TangentVelocity;

			public FP FrictionImpulseX;
			public FP FrictionImpulseY;

			/// <summary>
			/// Central twist friction (box3d's contact_solver.c): an angular constraint about the normal,
			/// Coulomb-limited by friction times the lever-arm-weighted normal impulse. Single-anchor
			/// friction cannot resist spin about the normal, so without it resting bodies keep yawing.
			/// </summary>
			public FP TwistMass;
			public FP TwistImpulse;
			public Softness Softness;

			/// <summary>
			/// Rolling resistance: a Coulomb-limited torque that drives the bodies' relative angular
			/// velocity toward zero, ported from box3d's contact_solver.c. Zero (the common case,
			/// since <see cref="SurfaceMaterial.RollingResistance"/> defaults to zero) skips the block
			/// in <see cref="Solve"/> entirely.
			/// </summary>
			public FP RollingResistance;

			/// <summary>Full 3x3 effective inverse-inertia-sum mass for the rolling-resistance constraint (not projected onto a 2D basis, unlike friction).</summary>
			public FMatrix3 RollingMass;

			public FVector3 RollingImpulse;

			public ContactConstraintPoint GetPoint(int index) {
				return index switch {
					0 => Point0,
					1 => Point1,
					2 => Point2,
					_ => Point3,
				};
			}

			public void SetPoint(int index, ContactConstraintPoint point) {
				switch (index) {
					case 0:
						Point0 = point;
						break;
					case 1:
						Point1 = point;
						break;
					case 2:
						Point2 = point;
						break;
					default:
						Point3 = point;
						break;
				}
			}
		}

		public void Update() {
			var world = W.GetResource<PhysicsWorld>();
			PhysicsValidation.ValidateWorld(world);
			var runtime = PhysicsRuntime.Get();
			runtime.ClearSolverScratch();
			try {
				UpdateCore(world, runtime);
			} finally {
				runtime.ClearSolverScratch();
			}
		}

		private static void UpdateCore(PhysicsWorld world, PhysicsRuntime runtime) {
			var timestamp = PhysicsRuntime.Timestamp();

			var dt = Const.DeltaTime.To32();
			var subStepCount = world.SubStepCount;
			var h = dt / subStepCount.ToFP();
			var invH = h > FP.Zero ? FP.One / h : FP.Zero;
			var invDt = Const.InvDeltaTime.To32();

			var contactHertz = FP.Min(world.ContactHertz, FP.FromRatio(1, 8) * invH);
			var contactSoftness = Softness.Make(contactHertz, world.ContactDampingRatio, h);
			var staticSoftness = Softness.Make(2 * contactHertz, FP.Half * world.ContactDampingRatio, h);

			// Wake islands touched by awake bodies (including bodies woken by gameplay since the last
			// solve) before choosing what to simulate, so no constraint ever joins an awake body to a
			// sleeping one.
			PhysicsSleep.PropagateWake(runtime);

			var bodies = runtime.SolverBodies;
			bodies.Clear();
			var sleepingBodies = 0;
			foreach (var entity in W.Query<All<Body>>().Entities()) {
				ref var body = ref entity.Ref<Body>();
				if (body.Type == BodyType.Static || !BodyOperations.IsEnabled(body)) {
					continue;
				}
				if (!PhysicsSleep.IsAwake(body)) {
					if (world.EnableSleep) {
						sleepingBodies++;
						continue;
					}
					PhysicsSleep.WakeBody(ref body);
				}
				bodies.Add(entity);
				AddSolverState(runtime, entity, body);
				runtime.SolverInputs.Add(SolverBodyInput.Gather(body));
			}
			runtime.Pending.AwakeBodies = bodies.Count;
			runtime.Pending.SleepingBodies = sleepingBodies;

			// Every broad-phase-overlapping Contact is solved, not just ones flagged Touching:
			// Touching is a gameplay/event concern (begin/end-touch events), while the solver also
			// needs "approaching but not yet touching" contacts so the speculative-margin branch in
			// Solve (s > 0) can cap closing velocity before the bodies actually overlap. Skipping
			// non-touching contacts here would let fast-moving bodies tunnel through in a single tick.
			// Require both links in the filter itself (not just Contact) -- ContactSystem self-heals
			// any Contact entity missing a link, but since it runs earlier in the same tick's
			// pipeline rather than relying on that ordering, guard here too.
			var constraints = runtime.SolverConstraints;
			constraints.Clear();
#pragma warning disable FFSECS0050 // Link<ShapeA> and Link<ShapeB> are distinct relation types; the analyzer's duplicate check compares by open-generic definition and can't tell them apart.
			foreach (var contactEntity in W.Query<All<Contact, W.Link<ShapeA>, W.Link<ShapeB>>>().Entities()) {
#pragma warning restore FFSECS0050
				if (TryPrepare(runtime, contactEntity, world.EnableWarmStarting, contactSoftness, staticSoftness, out var constraint)) {
					constraints.Add(constraint);
				}
			}
			runtime.Pending.Constraints = constraints.Count;

			// Joints prepare after contacts so both share the static-body state entries; box3d prepares
			// joints first, but preparation only reads body data, so the order changes nothing.
			var jointContext = new JointSolver.StepContext(h, invH, world.EnableWarmStarting);
			PrepareJoints(runtime, jointContext);
			runtime.Pending.Joints = runtime.SolverJoints.Count;

			var states = CollectionsMarshal.AsSpan(runtime.SolverStates);
			var awakeStates = states[..bodies.Count];
			var inputs = CollectionsMarshal.AsSpan(runtime.SolverInputs);
			foreach (ref var body in awakeStates) {
				body.DeltaPosition = FVector3.Zero;
				body.DeltaRotation = FQuaternion.Identity;
				body.DeltaRotationMatrix = FMatrix3.Identity;
			}
			runtime.AddTime(PhysicsPhase.SolverPrepare, timestamp);

			timestamp = PhysicsRuntime.Timestamp();
			var constraintSpan = CollectionsMarshal.AsSpan(constraints);
			var jointSpan = CollectionsMarshal.AsSpan(runtime.SolverJoints);
			var jointEvents = CollectionsMarshal.AsSpan(runtime.SolverJointEvents);
			for (var substep = 0; substep < subStepCount; substep++) {
				IntegrateVelocities(awakeStates, inputs, h, world.Gravity);
				// Joints before contacts in every stage, matching box3d's overflow/color ordering.
				WarmStartJoints(jointSpan, states);
				WarmStart(constraintSpan, states);
				SolveJoints(jointSpan, jointEvents, states, jointContext, useBias: true);
				Solve(constraintSpan, states, h, invH, world.ContactSpeed, useBias: true);
				IntegratePositions(awakeStates, inputs, h, world.MaximumLinearSpeed, invDt);
				SolveJoints(jointSpan, jointEvents, states, jointContext, useBias: false);
				Solve(constraintSpan, states, h, invH, world.ContactSpeed, useBias: false);
			}

			ApplyRestitution(constraintSpan, states, world.RestitutionThreshold);
			// CCD reads and edits ECS motion, and hit events read its CCD-adjusted anchors. Scatter
			// exactly once before either boundary; never scatter stale packed state after CCD/sleep.
			ScatterSolverStates(runtime, states);
			runtime.AddTime(PhysicsPhase.Solve, timestamp);

			timestamp = PhysicsRuntime.Timestamp();
			SolveContinuousCollisions(runtime, bodies, W.GetResource<BroadPhase>(), world.Gravity, dt);
			runtime.AddTime(PhysicsPhase.Continuous, timestamp);

			timestamp = PhysicsRuntime.Timestamp();
			StoreImpulses(constraintSpan, world.HitEventThreshold);
			StoreJoints(runtime);
			FinalizeBodies(runtime, bodies, world.EnableSleep, dt, invDt);
			runtime.AddTime(PhysicsPhase.Finalize, timestamp);
			runtime.CompleteTick();
		}

		private static int GetSolverIndex(PhysicsRuntime runtime, W.Entity entity, in Body body) {
			if (runtime.BodyIndices.TryGetValue(entity, out var index)) {
				return index;
			}
			return AddSolverState(runtime, entity, body);
		}

		private static int AddSolverState(PhysicsRuntime runtime, W.Entity entity, in Body body) {
			var index = runtime.SolverStates.Count;
			runtime.BodyIndices.Add(entity, index);
			runtime.SolverStateBodies.Add(entity);
			runtime.SolverStates.Add(SolverBodyState.Gather(body));
			return index;
		}

		private static void ScatterSolverStates(PhysicsRuntime runtime, ReadOnlySpan<SolverBodyState> states) {
			for (var i = 0; i < states.Length; i++) {
				if (i == runtime.WorldStateIndex) {
					continue;
				}
#pragma warning disable FFSECS0042 // Gather admits bodies only from All<Body> or TryPrepare's validated Body references; no structural changes occur before scatter.
				ref var body = ref runtime.SolverStateBodies[i].Ref<Body>();
#pragma warning restore FFSECS0042
				ref readonly var state = ref states[i];
				body.LinearVelocity = state.LinearVelocity;
				body.AngularVelocity = state.AngularVelocity;
				body.DeltaPosition = state.DeltaPosition;
				body.DeltaRotation = state.DeltaRotation;
			}
		}

		/// <summary>The static world anchor's state: zero inverse mass, so joint impulses never move it.</summary>
		private static int GetWorldSolverIndex(PhysicsRuntime runtime) {
			if (runtime.WorldStateIndex >= 0) {
				return runtime.WorldStateIndex;
			}
			var index = runtime.SolverStates.Count;
			runtime.WorldStateIndex = index;
			runtime.SolverStateBodies.Add(default);
			runtime.SolverStates.Add(new SolverBodyState {
				DeltaRotation = FQuaternion.Identity,
				DeltaRotationMatrix = FMatrix3.Identity,
			});
			return index;
		}

		/// <summary>
		/// Gathers every joint that touches a simulated body into tick-local copies and prepares them
		/// (box3d's b3PrepareJointsTask). Mirrors the contact rule: a joint is solved when at least one
		/// side is simulated and the other is simulated, static, or the world. Sleeping counterparts were
		/// already woken by <see cref="PhysicsSleep.PropagateWake"/>.
		/// </summary>
		private static void PrepareJoints(PhysicsRuntime runtime, in JointSolver.StepContext context) {
			foreach (var jointEntity in W.Query<All<Joint>>().Entities()) {
				ref readonly var joint = ref jointEntity.Read<Joint>();
				if (!TryGetJointSide(runtime, joint.BodyA, out var indexA, out var frameA, out var simulatedA)
					|| !TryGetJointSide(runtime, joint.BodyB, out var indexB, out var frameB, out var simulatedB)
					|| (!simulatedA && !simulatedB)) {
					continue;
				}

				var copy = new JointSim { Joint = joint, IndexA = indexA, IndexB = indexB };
				JointSolver.Prepare(ref copy, frameA, frameB, context);
				runtime.SolverJoints.Add(copy);
				runtime.SolverJointEntities.Add(jointEntity);
				runtime.SolverJointEvents.Add(false);
			}
		}

		/// <summary>Resolves one side of a joint to a solver state; false when that side keeps the joint inert.</summary>
		private static bool TryGetJointSide(PhysicsRuntime runtime, EntityGID bodyGid, out int index, out JointSolver.BodyFrame frame, out bool simulated) {
			index = -1;
			frame = default;
			simulated = false;
			if (JointOperations.IsWorld(bodyGid)) {
				index = GetWorldSolverIndex(runtime);
				frame = JointSolver.BodyFrame.World;
				return true;
			}
			if (!PhysicsSleep.TryGetBody(bodyGid, out var bodyEntity)) {
				return false;
			}
			ref readonly var body = ref bodyEntity.Read<Body>()!; // TryGetBody only resolves entities with Body.
			if (!BodyOperations.IsEnabled(body)) {
				return false;
			}
			simulated = PhysicsSleep.IsSimulated(body);
			if (!simulated && body.Type != BodyType.Static) {
				return false;
			}
			index = GetSolverIndex(runtime, bodyEntity, body);
			frame = JointSolver.BodyFrame.From(body);
			return true;
		}

		private static void WarmStartJoints(Span<JointSim> joints, Span<SolverBodyState> states) {
			for (var i = 0; i < joints.Length; i++) {
				JointSolver.WarmStart(ref joints[i], states);
			}
		}

		private static void SolveJoints(Span<JointSim> joints, Span<bool> events, Span<SolverBodyState> states, in JointSolver.StepContext context, bool useBias) {
			for (var i = 0; i < joints.Length; i++) {
				ref var joint = ref joints[i];
				JointSolver.Solve(ref joint, states, context, useBias);

				// box3d's b3SolveJointsTask: flag a joint once its reaction reaches a threshold.
				if (useBias && !events[i] && (joint.Joint.ForceThreshold < FP.MaxValue || joint.Joint.TorqueThreshold < FP.MaxValue)) {
					JointSolver.GetReaction(joint, context.InvH, out var force, out var torque);
					if (force >= joint.Joint.ForceThreshold || torque >= joint.Joint.TorqueThreshold) {
						events[i] = true;
					}
				}
			}
		}

		/// <summary>Writes the solved joints (impulses and spring state) back and sends threshold events.</summary>
		private static void StoreJoints(PhysicsRuntime runtime) {
			var joints = CollectionsMarshal.AsSpan(runtime.SolverJoints);
			for (var i = 0; i < joints.Length; i++) {
				var jointEntity = runtime.SolverJointEntities[i];
#pragma warning disable FFSECS0042 // PrepareJoints admits only entities from Query<All<Joint>>; nothing structural runs before this store.
				jointEntity.Ref<Joint>() = joints[i].Joint;
#pragma warning restore FFSECS0042
				if (runtime.SolverJointEvents[i]) {
					W.SendEvent(new JointEvent { Joint = jointEntity.GID });
				}
			}
		}

		private static void SolveContinuousCollisions(PhysicsRuntime runtime, List<W.Entity> bodies, BroadPhase broadPhase, FVector3 gravity, FP dt) {
			bodies.Sort(static (a, b) => a.GID.Raw.CompareTo(b.GID.Raw));
			// Every proxy, GID-sorted, gathered once on the first bullet of the tick: proxies do not
			// change during this stage.
			var allCandidates = runtime.ContinuousCandidates;
			allCandidates.Clear();
			var allCandidatesCollected = false;
			var staticCandidates = runtime.RentGidList();
			for (var bodyIndex = 0; bodyIndex < bodies.Count; bodyIndex++) {
				var bodyEntity = bodies[bodyIndex];
				if (!bodyEntity.Has<Body>()) {
					continue;
				}
				ref var body = ref bodyEntity.Ref<Body>();
				body.HadTimeOfImpact = false; // This step's constraints have consumed it.
				if (!bodyEntity.Has<W.Links<Shapes>>() || !TryGetContinuousPolicy(bodyEntity, body, out var explicitBullet)) {
					continue;
				}

				var bestFraction = FP.One;
				var bestBulletShape = default(EntityGID);
				var bestTargetShape = default(EntityGID);
				var bestNormal = FVector3.Zero;
				var bestPoint = FPos.Zero;
				var bestTargetBody = default(W.Entity);
				var bestEnablesEvents = false;
				runtime.Pending.ContinuousBodies++;
				if (explicitBullet && !allCandidatesCollected) {
					broadPhase.CollectProxies(allCandidates);
					allCandidates.Sort(static (a, b) => a.Raw.CompareTo(b.Raw));
					allCandidatesCollected = true;
				}
				var bodyEndTransform = GetSweepEnd(body);
				ref readonly var shapeLinks = ref bodyEntity.Read<W.Links<Shapes>>();
				for (var shapeIndex = 0; shapeIndex < shapeLinks.Length; shapeIndex++) {
					if (!shapeLinks[shapeIndex].Value.TryUnpack<TWorld>(out var bulletShapeEntity) || !bulletShapeEntity.Has<Shape>()) {
						continue;
					}
					ref readonly var bulletShape = ref bulletShapeEntity.Read<Shape>();
					if (bulletShape.IsSensor) {
						continue;
					}

					var sweptAabb = ComputeSweptAabb(body, bulletShape);
					// Bullets also hit moving bodies, whose fat AABBs need not cover this step's motion, so
					// they test every proxy. Other fast bodies only hit static shapes, which the tree finds.
					var candidates = allCandidates;
					if (!explicitBullet) {
						candidates = staticCandidates;
						candidates.Clear();
						broadPhase.Query(sweptAabb, ulong.MaxValue, BodyType.Static, candidates);
						// GID order keeps ties and callbacks independent of the tree's shape.
						candidates.Sort(static (a, b) => a.Raw.CompareTo(b.Raw));
					}
					for (var candidateIndex = 0; candidateIndex < candidates.Count; candidateIndex++) {
						var targetGid = candidates[candidateIndex];
						if (targetGid == bulletShapeEntity.GID || !targetGid.TryUnpack<TWorld>(out var targetShapeEntity)
							|| !targetShapeEntity.Has<Shape>() || !targetShapeEntity.Has<W.Link<BodyOwner>>()) {
							continue;
						}
						ref readonly var targetShape = ref targetShapeEntity.Read<Shape>();
						ref readonly var targetOwner = ref targetShapeEntity.Read<W.Link<BodyOwner>>();
						if (targetShape.IsSensor || !Filter.ShouldCollide(bulletShape.Filter, targetShape.Filter)
							|| !targetOwner.Value.TryUnpack<TWorld>(out var targetBodyEntity) || targetBodyEntity == bodyEntity
							|| !targetBodyEntity.Has<Body>()) {
							continue;
						}
						ref readonly var targetBody = ref targetBodyEntity.Read<Body>();
						if (!BodyOperations.IsEnabled(targetBody) || targetBody.IsBullet
							|| (!explicitBullet && targetBody.Type != BodyType.Static)) {
							continue;
						}
						var targetEndTransform = GetSweepEnd(targetBody);
						var targetSweptAabb = ComputeSweptAabb(targetBody, targetShape);
						if (!FAABB.Overlaps(sweptAabb, targetSweptAabb)) {
							continue;
						}
						// Joints with CollideConnected off suppress CCD like they suppress contacts.
						if (!JointOperations.ShouldBodiesCollide(targetBodyEntity.GID, bodyEntity.GID)) {
							continue;
						}

						var output = Distance.TimeOfImpact(new TimeOfImpactInput {
							ProxyA = targetShape.MakeProxy(),
							ProxyB = bulletShape.MakeProxy(),
							TransformAStart = targetBody.Transform,
							TransformAEnd = targetEndTransform,
							LocalCenterA = targetBody.LocalCenter,
							TransformBStart = body.Transform,
							TransformBEnd = bodyEndTransform,
							LocalCenterB = body.LocalCenter,
							MaxFraction = bestFraction,
						});
						var usableHit = output.State == TimeOfImpactState.Hit
							|| (output.State == TimeOfImpactState.Failed && output.Fraction > FP.Zero);
						if (!usableHit || output.Fraction <= FP.Zero || output.Fraction >= bestFraction) {
							continue;
						}
						if (!PhysicsCallbacks.AllowContact(targetShape, bulletShape, targetGid, bulletShapeEntity.GID, output.Point, output.Normal)) {
							continue;
						}

						bestFraction = output.Fraction;
						bestBulletShape = bulletShapeEntity.GID;
						bestTargetShape = targetGid;
						bestNormal = output.Normal;
						bestPoint = output.Point;
						bestTargetBody = targetBodyEntity;
						bestEnablesEvents = bulletShape.EnableContactEvents || targetShape.EnableContactEvents;
					}
				}

				if (bestFraction < FP.One) {
					runtime.Pending.ContinuousHits++;
					body.DeltaPosition *= bestFraction;
					body.DeltaRotation = FQuaternion.Nlerp(FQuaternion.Identity, body.DeltaRotation, bestFraction);
					if (!bestTargetBody.Has<Body>()) {
						continue;
					}
					if (body.Type == BodyType.Dynamic) {
						// Keep the approach velocity: the next step's contact solves the impact, with its
						// restitution, events and the impulse on the target. Take back the gravity of the
						// part of the step that was cut off.
						body.HadTimeOfImpact = true;
						body.LinearVelocity -= (FP.One - bestFraction) * dt * body.GravityScale * gravity;
					} else {
						RemoveApproachVelocity(ref body, bestTargetBody.Read<Body>(), bestFraction, bestPoint, bestNormal);
					}
					if (explicitBullet && bestEnablesEvents) {
						W.SendEvent(new ContinuousHitEvent {
							BulletShape = bestBulletShape,
							TargetShape = bestTargetShape,
							Point = bestPoint,
							Normal = bestNormal,
							Fraction = bestFraction,
						});
					}
				}
			}
			runtime.Return(staticCandidates);
		}

		/// <summary>Stops a kinematic bullet at its target; contacts cannot, because it has infinite mass.</summary>
		private static void RemoveApproachVelocity(ref Body body, in Body targetBody, FP fraction, FPos point, FVector3 normal) {
			var bodyCenter = body.Center + body.DeltaPosition;
			var targetCenter = targetBody.Center + fraction * targetBody.DeltaPosition;
			var bodyPointVelocity = body.LinearVelocity + FVector3.Cross(body.AngularVelocity, point - bodyCenter);
			var targetPointVelocity = targetBody.LinearVelocity + FVector3.Cross(targetBody.AngularVelocity, point - targetCenter);
			var relativeNormalVelocity = FVector3.Dot(bodyPointVelocity - targetPointVelocity, normal);
			if (relativeNormalVelocity < FP.Zero) {
				body.LinearVelocity -= relativeNormalVelocity * normal;
			}
		}

		private static bool TryGetContinuousPolicy(W.Entity bodyEntity, in Body body, out bool explicitBullet) {
			explicitBullet = body.IsBullet && body.Type != BodyType.Static;
			if (explicitBullet) {
				return body.DeltaPosition != FVector3.Zero || !FQuaternion.ApproximatelyEqual(body.DeltaRotation, FQuaternion.Identity);
			}
			if (body.Type != BodyType.Dynamic || !TryGetBodyExtents(bodyEntity, body.LocalCenter, out var minExtent, out var maxExtent)) {
				return false;
			}

			var deltaRotation = body.DeltaRotation.W < FP.Zero ? -body.DeltaRotation : body.DeltaRotation;
			var maxMotion = FVector3.Length(body.DeltaPosition) + FQuaternion.GetAngle(deltaRotation) * maxExtent;
			return maxMotion > FP.Half * minExtent;
		}

		private static bool TryGetBodyExtents(W.Entity bodyEntity, FVector3 localCenter, out FP minExtent, out FP maxExtent) {
			minExtent = FP.MaxValue;
			maxExtent = FP.Zero;
			if (!bodyEntity.Has<W.Links<Shapes>>()) {
				return false;
			}
			var found = false;
			ref readonly var links = ref bodyEntity.Read<W.Links<Shapes>>();
			for (var i = 0; i < links.Length; i++) {
				if (!links[i].Value.TryUnpack<TWorld>(out var shapeEntity) || !shapeEntity.Has<Shape>()) {
					continue;
				}
				ref readonly var shape = ref shapeEntity.Read<Shape>();
				if (shape.IsSensor) {
					continue;
				}
				var shapeMin = shape.ComputeMinimumExtent();
				if (shapeMin <= FP.Zero) {
					continue;
				}
				found = true;
				minExtent = FP.Min(minExtent, shapeMin);
				maxExtent = FP.Max(maxExtent, shape.ComputeSweepRadius(localCenter));
			}
			return found;
		}

		private static FWorldTransform GetSweepEnd(in Body body) {
			var deltaRotation = FQuaternion.NormalizeSafe(body.DeltaRotation, FQuaternion.Identity);
			var rotation = FQuaternion.Normalize(deltaRotation * body.Transform.Rotation);
			var center = body.Center + body.DeltaPosition;
			return new FWorldTransform(center + -(rotation * body.LocalCenter), rotation);
		}

		private static FAABB ComputeSweptAabb(in Body body, in Shape shape) {
			var radiusValue = shape.ComputeSweepRadius(body.LocalCenter) + B3Config.SpeculativeDistance;
			var radius = new FVector3(radiusValue, radiusValue, radiusValue);
			var start = new FVector3(body.Center.X.To32(), body.Center.Y.To32(), body.Center.Z.To32());
			var end = start + body.DeltaPosition;
			return new FAABB(FVector3.MinComponents(start, end) - radius, FVector3.MaxComponents(start, end) + radius);
		}

		private static bool TryPrepare(PhysicsRuntime runtime, W.Entity contactEntity, bool enableWarmStarting, Softness contactSoftness, Softness staticSoftness, out ContactConstraint constraint) {
			constraint = default;

			// contactEntity always comes from Query<All<Contact, Link<ShapeA>, Link<ShapeB>>> in Update().
			// Rejections run cheapest first: contact flags, then the manifold, then the two bodies,
			// and only then the shapes. Every check must pass, so the order changes no result; it
			// keeps sleeping and event-only contacts from paying for shape lookups every tick.
			ref readonly var contact = ref contactEntity.Read<Contact>()!;

			// A sensor never participates in collision response (Shape.IsSensor's own doc comment) --
			// it still gets a manifold and touch events out of ContactSystem (which doesn't check this
			// flag, on purpose: sensors need overlap detection too), but the solver must not turn that
			// manifold into an impulse. Matches box3d's sensors never entering the solid-contact graph.
			if (contact.IsSensorContact || contact.IsEventOnly) {
				return false;
			}

			// Distance.ShapeDistance can report a degenerate (zero-length) normal — it early-returns
			// "treat as overlap" when the GJK simplex fails to normalize (see its NormalTolerance
			// check). FVector3.Perp divides by the normal's assumed unit length, so skip solving this
			// contact for this tick rather than crash; it'll either resolve next tick as the bodies
			// separate a little, or get destroyed by ContactSystem once the AABBs stop overlapping.
			ref readonly var manifold = ref contact.Manifold;
			if (manifold.PointCount == 0 || FVector3.LengthSqr(manifold.Normal) < FP.CalculationsEpsilonSqr) {
				return false;
			}

			if (!PhysicsSleep.TryGetBody(contact.BodyA, out var bodyAEntity) || !PhysicsSleep.TryGetBody(contact.BodyB, out var bodyBEntity)
				|| bodyAEntity == bodyBEntity) {
				return false;
			}

			ref readonly var bodyA = ref bodyAEntity.Read<Body>()!; // TryGetBody only resolves entities with Body.
			ref readonly var bodyB = ref bodyBEntity.Read<Body>()!;
			if (!BodyOperations.IsEnabled(bodyA) || !BodyOperations.IsEnabled(bodyB)) {
				return false;
			}
			// Only solve between simulated bodies and static ones: a sleeping island's contacts keep
			// their manifolds and impulses untouched until it wakes.
			var simulatedA = PhysicsSleep.IsSimulated(bodyA);
			var simulatedB = PhysicsSleep.IsSimulated(bodyB);
			if ((!simulatedA && !simulatedB)
				|| (!simulatedA && bodyA.Type != BodyType.Static)
				|| (!simulatedB && bodyB.Type != BodyType.Static)) {
				return false;
			}

			// The stored pair GIDs equal the Link<ShapeA>/<ShapeB> targets (BroadPhase.Validate checks this).
			if (!contact.ShapeA.TryUnpack<TWorld>(out var shapeAEntity) || !contact.ShapeB.TryUnpack<TWorld>(out var shapeBEntity)) {
				return false;
			}
			ref readonly var shapeDataA = ref shapeAEntity.Read<Shape>()!; // Link<ShapeA>/<ShapeB> always resolve to shape entities.
			ref readonly var shapeDataB = ref shapeBEntity.Read<Shape>()!;
			if (shapeDataA.IsSensor || shapeDataB.IsSensor) {
				return false;
			}

			// Manifold.Normal/points are in shape A's local frame (Distance.ShapeDistance's
			// contract) — rotate/transform into world using bodyA's transform now, before this tick's
			// integration moves anything.
			var worldNormal = bodyA.Transform.Rotation * manifold.Normal;

			var invMassA = bodyA.InvMass;
			var invMassB = bodyB.InvMass;
			var invIA = bodyA.InvInertiaWorld;
			var invIB = bodyB.InvInertiaWorld;

			constraint.ContactEntity = contactEntity;
			constraint.BodyA = bodyAEntity;
			constraint.BodyB = bodyBEntity;
			constraint.IndexA = GetSolverIndex(runtime, bodyAEntity, bodyA);
			constraint.IndexB = GetSolverIndex(runtime, bodyBEntity, bodyB);
			constraint.Normal = worldNormal;
			constraint.ShapeA = shapeAEntity.GID;
			constraint.ShapeB = shapeBEntity.GID;
			constraint.EnableHitEvents = shapeDataA.EnableHitEvents || shapeDataB.EnableHitEvents;
			constraint.PointCount = manifold.PointCount;

			// Continuous collision left this body at the surface with its full approach speed. A soft
			// contact would let it sink in, so its points start slightly in the speculative band, which
			// makes them rigid (box3d's B3_TOI_RIGID_SEPARATION). Deeper points still need the push out.
			var hadTimeOfImpact = bodyA.HadTimeOfImpact || bodyB.HadTimeOfImpact;
			var rigidSeparation = FP.FromRatio(1, 100) * B3Config.LinearSlop;
			var rigidSeparationLimit = -B3Config.MeshRestOffset - B3Config.LinearSlop;

			// Friction is solved once per manifold, through the average anchor of every point (matches
			// box3d), rather than per point.
			var frictionAnchorRA = FVector3.Zero;
			var frictionAnchorRB = FVector3.Zero;

			for (var i = 0; i < manifold.PointCount; i++) {
				var manifoldPoint = manifold.GetPoint(i);
				var worldPoint = FWorldTransform.TransformPoint(bodyA.Transform, manifoldPoint.Point);

				var rA = worldPoint - bodyA.Center;
				var rB = worldPoint - bodyB.Center;
				frictionAnchorRA += rA;
				frictionAnchorRB += rB;

				var separation = manifoldPoint.Separation;
				if (hadTimeOfImpact && separation > rigidSeparationLimit) {
					separation = FP.Max(separation, rigidSeparation);
				}
				var baseSeparation = separation - FVector3.Dot(rB - rA, worldNormal);

				var rnA = FVector3.Cross(rA, worldNormal);
				var rnB = FVector3.Cross(rB, worldNormal);
				var kNormal = invMassA + invMassB + FVector3.Dot(rnA, invIA * rnA) + FVector3.Dot(rnB, invIB * rnB);
				var normalMass = kNormal > FP.Zero ? FP.One / kNormal : FP.Zero;

				var vrA = bodyA.LinearVelocity + FVector3.Cross(bodyA.AngularVelocity, rA);
				var vrB = bodyB.LinearVelocity + FVector3.Cross(bodyB.AngularVelocity, rB);
				var relativeVelocity = FVector3.Dot(worldNormal, vrB - vrA);

				constraint.SetPoint(i, new ContactConstraintPoint {
					RA = rA,
					RB = rB,
					BaseSeparation = baseSeparation,
					NormalMass = normalMass,
					RelativeVelocity = relativeVelocity,
					NormalImpulse = enableWarmStarting ? manifoldPoint.NormalImpulse : FP.Zero,
					TotalNormalImpulse = FP.Zero,
				});
			}

			frictionAnchorRA /= manifold.PointCount;
			frictionAnchorRB /= manifold.PointCount;
			constraint.FrictionAnchorRA = frictionAnchorRA;
			constraint.FrictionAnchorRB = frictionAnchorRB;
			for (var i = 0; i < manifold.PointCount; i++) {
				var point = constraint.GetPoint(i);
				point.LeverArm = FVector3.Distance(point.RA, frictionAnchorRA);
				constraint.SetPoint(i, point);
			}

			var twistK = FVector3.Dot(worldNormal, (invIA + invIB) * worldNormal);
			constraint.TwistMass = twistK > FP.Zero ? FP.One / twistK : FP.Zero;

			var tangent1 = FVector3.Perp(worldNormal);
			var tangent2 = FVector3.Cross(tangent1, worldNormal);
			constraint.Tangent1 = tangent1;
			constraint.Tangent2 = tangent2;

			var rtA1 = FVector3.Cross(frictionAnchorRA, tangent1);
			var rtA2 = FVector3.Cross(frictionAnchorRA, tangent2);
			var rtB1 = FVector3.Cross(frictionAnchorRB, tangent1);
			var rtB2 = FVector3.Cross(frictionAnchorRB, tangent2);

			var kxx = invMassA + invMassB + FVector3.Dot(rtA1, invIA * rtA1) + FVector3.Dot(rtB1, invIB * rtB1);
			var kyy = invMassA + invMassB + FVector3.Dot(rtA2, invIA * rtA2) + FVector3.Dot(rtB2, invIB * rtB2);
			var kxy = FVector3.Dot(rtA1, invIA * rtA2) + FVector3.Dot(rtB1, invIB * rtB2);

			// The determinant is a product of two effective masses: in Q16.16 it wraps for light bodies,
			// which makes friction add energy, and loses its precision for heavy ones.
			JointMath.InvertSymmetric2(kxx, kxy, kyy,
				out constraint.TangentMassXX, out constraint.TangentMassXY, out constraint.TangentMassYY);

			constraint.Friction = FP.Sqrt(shapeDataA.Material.Friction * shapeDataB.Material.Friction);
			constraint.Restitution = FP.Max(shapeDataA.Material.Restitution, shapeDataB.Material.Restitution);
			// Relative material motion is local to each shape; only its tangent projections enter friction.
			constraint.TangentVelocity = bodyB.Transform.Rotation * shapeDataB.Material.TangentVelocity
				- bodyA.Transform.Rotation * shapeDataA.Material.TangentVelocity;
			var hasPersistedPoint = false;
			for (var i = 0; i < manifold.PointCount; i++) {
				hasPersistedPoint |= manifold.GetPoint(i).Persisted;
			}
			var frictionImpulse = enableWarmStarting && hasPersistedPoint ? contact.FrictionImpulse : FVector3.Zero;
			constraint.FrictionImpulseX = FVector3.Dot(frictionImpulse, tangent1);
			constraint.FrictionImpulseY = FVector3.Dot(frictionImpulse, tangent2);

			// Rolling resistance combining, matching box3d's b3UpdateConvexContact: the stronger of
			// the two materials' coefficients, scaled by whichever shape's own rolling radius is
			// larger (a sphere/capsule's radius, or a quarter of a hull's inner radius).
			constraint.RollingResistance = FP.Max(shapeDataA.Material.RollingResistance, shapeDataB.Material.RollingResistance)
				* FP.Max(shapeDataA.RollingRadius(), shapeDataB.RollingRadius());
			constraint.RollingMass = FMatrix3.Invert(invIA + invIB);
			constraint.RollingImpulse = enableWarmStarting && hasPersistedPoint ? contact.RollingImpulse : FVector3.Zero;
			constraint.TwistImpulse = enableWarmStarting && hasPersistedPoint ? contact.TwistImpulse : FP.Zero;
			constraint.Softness = bodyA.Type == BodyType.Static || bodyB.Type == BodyType.Static ? staticSoftness : contactSoftness;

			return true;
		}

		private static void IntegrateVelocities(Span<SolverBodyState> bodies, ReadOnlySpan<SolverBodyInput> inputs, FP h, FVector3 gravity) {
			for (var i = 0; i < bodies.Length; i++) {
				ref var body = ref bodies[i];
				ref readonly var input = ref inputs[i];

				var gravityScale = body.InvMass > FP.Zero ? input.GravityScale : FP.Zero;
				var linearDamping = FP.One / (FP.One + h * input.LinearDamping);
				var angularDamping = FP.One / (FP.One + h * input.AngularDamping);

				body.LinearVelocity = h * gravityScale * gravity + body.InvMass * (h * input.Force) + linearDamping * body.LinearVelocity;
				body.AngularVelocity = body.InvInertiaWorld * (h * input.Torque) + angularDamping * body.AngularVelocity;

				// Locks before solving (box3d enforces them on every velocity write-back, e.g.
				// b3ScatterBodies): without this, the relax pass after IntegratePositions can leave
				// impulse-added velocity on locked axes stored in the body across ticks.
				BodyOperations.ApplyLinearLocks(ref body.LinearVelocity, input.MotionLocks);
				BodyOperations.ApplyAngularLocks(ref body.AngularVelocity, input.MotionLocks);
			}
		}

		private static void IntegratePositions(Span<SolverBodyState> bodies, ReadOnlySpan<SolverBodyInput> inputs, FP h, FP maxLinearSpeed, FP invDt) {
			var maxLinearSpeedSquared = maxLinearSpeed * maxLinearSpeed;
			var maxAngularSpeed = B3Config.MaxRotation * invDt;
			var maxAngularSpeedSquared = maxAngularSpeed * maxAngularSpeed;

			for (var i = 0; i < bodies.Length; i++) {
				ref var body = ref bodies[i];
				ref readonly var input = ref inputs[i];

				var v = body.LinearVelocity;
				var w = body.AngularVelocity;

				if (input.MotionLocks.LinearX)
					v.X = FP.Zero;
				if (input.MotionLocks.LinearY)
					v.Y = FP.Zero;
				if (input.MotionLocks.LinearZ)
					v.Z = FP.Zero;
				if (input.MotionLocks.AngularX)
					w.X = FP.Zero;
				if (input.MotionLocks.AngularY)
					w.Y = FP.Zero;
				if (input.MotionLocks.AngularZ)
					w.Z = FP.Zero;

				ClampSpeed(ref v, maxLinearSpeed, maxLinearSpeedSquared);
				if (!input.AllowFastRotation) {
					ClampSpeed(ref w, maxAngularSpeed, maxAngularSpeedSquared);
				}

				body.LinearVelocity = v;
				body.AngularVelocity = w;
				body.DeltaPosition += h * v;
				body.DeltaRotation = FQuaternion.IntegrateRotation(body.DeltaRotation, h * w);
				body.DeltaRotationMatrix = MakeDeltaRotationMatrix(body.DeltaRotation);
			}
		}

		/// <summary>
		/// Limits a velocity to <paramref name="maximum"/>. Any component above the maximum goes through the
		/// Fixed64 clamp, because the squared length wraps in Q16.16 from a speed of about 181.
		/// </summary>
		private static void ClampSpeed(ref FVector3 velocity, FP maximum, FP maximumSquared) {
			if (velocity.X > maximum || velocity.X < -maximum
				|| velocity.Y > maximum || velocity.Y < -maximum
				|| velocity.Z > maximum || velocity.Z < -maximum) {
				velocity = PhysicsValidation.ClampMagnitude(velocity.To64(), maximum);
			} else if (FVector3.LengthSqr(velocity) > maximumSquared) {
				velocity *= maximum / FVector3.Length(velocity);
			}
		}

		private static void WarmStart(Span<ContactConstraint> constraints, Span<SolverBodyState> states) {
			foreach (ref readonly var c in constraints) {
				ref var bodyA = ref states[c.IndexA];
				ref var bodyB = ref states[c.IndexB];
				for (var k = 0; k < c.PointCount; k++) {
					var pt = c.GetPoint(k);
					ApplyImpulse(ref bodyA, ref bodyB, pt.RA, pt.RB, pt.NormalImpulse * c.Normal);
				}

				var friction = c.FrictionImpulseX * c.Tangent1 + c.FrictionImpulseY * c.Tangent2;
				ApplyImpulse(ref bodyA, ref bodyB, c.FrictionAnchorRA, c.FrictionAnchorRB, friction);

				ApplyAngularImpulse(ref bodyA, ref bodyB, c.RollingImpulse + c.TwistImpulse * c.Normal);
			}
		}

		private static void Solve(Span<ContactConstraint> constraints, Span<SolverBodyState> states, FP h, FP invH, FP contactSpeed, bool useBias) {
			for (var i = 0; i < constraints.Length; i++) {
				ref var c = ref constraints[i];

				ref var bodyA = ref states[c.IndexA];
				ref var bodyB = ref states[c.IndexB];

				var dp = SubtractSolverVectors(bodyB.DeltaPosition, bodyA.DeltaPosition);
				var totalNormalImpulse = FP.Zero;
				var totalTwistLimit = FP.Zero;

				for (var k = 0; k < c.PointCount; k++) {
					var pt = c.GetPoint(k);

					var ds = AddSolverVectors(dp, SubtractSolverVectors(MultiplySolverMatrix(bodyB.DeltaRotationMatrix, pt.RB), MultiplySolverMatrix(bodyA.DeltaRotationMatrix, pt.RA)));
					var s = DotSolverVectors(ds, c.Normal) + pt.BaseSeparation;

					FP velocityBias = FP.Zero, massScale = FP.One, impulseScale = FP.Zero;
					if (s > FP.Zero) {
						// Speculative: not yet touching — cap approach velocity so this substep can't tunnel past the surface.
						velocityBias = s * invH;
					} else if (useBias) {
						velocityBias = FP.Max(c.Softness.MassScale * c.Softness.BiasRate * s, -contactSpeed);
						massScale = c.Softness.MassScale;
						impulseScale = c.Softness.ImpulseScale;
					}

					var vrA = AddSolverVectors(bodyA.LinearVelocity, CrossSolverVectors(bodyA.AngularVelocity, pt.RA));
					var vrB = AddSolverVectors(bodyB.LinearVelocity, CrossSolverVectors(bodyB.AngularVelocity, pt.RB));
					var vn = DotSolverVectors(SubtractSolverVectors(vrB, vrA), c.Normal);

					var deltaImpulse = -pt.NormalMass * (massScale * vn + velocityBias) - impulseScale * pt.NormalImpulse;
					var newImpulse = FP.Max(pt.NormalImpulse + deltaImpulse, FP.Zero);
					deltaImpulse = newImpulse - pt.NormalImpulse;
					pt.NormalImpulse = newImpulse;
					pt.TotalNormalImpulse += newImpulse;
					totalNormalImpulse += newImpulse;
					totalTwistLimit += pt.LeverArm * pt.NormalImpulse;

					var p = ScaleSolverVector(c.Normal, deltaImpulse);
					bodyA.LinearVelocity = SubtractSolverVectors(bodyA.LinearVelocity, ScaleSolverVector(p, bodyA.InvMass));
					bodyA.AngularVelocity = SubtractSolverVectors(bodyA.AngularVelocity, MultiplySolverMatrix(bodyA.InvInertiaWorld, CrossSolverVectors(pt.RA, p)));
					bodyB.LinearVelocity = AddSolverVectors(bodyB.LinearVelocity, ScaleSolverVector(p, bodyB.InvMass));
					bodyB.AngularVelocity = AddSolverVectors(bodyB.AngularVelocity, MultiplySolverMatrix(bodyB.InvInertiaWorld, CrossSolverVectors(pt.RB, p)));

					c.SetPoint(k, pt);
				}

				// Friction only during the unbiased "relax" pass, matching box3d. Solved once per
				// manifold through the friction anchor (RA/RB averaged across points), not per point.
				if (!useBias) {
					// Central twist friction, before rolling resistance and tangent friction (box3d order).
					if (c.TwistMass > FP.Zero) {
						var twistSpeed = DotSolverVectors(c.Normal, SubtractSolverVectors(bodyB.AngularVelocity, bodyA.AngularVelocity));
						var maxTwistImpulse = FP.Abs(c.Friction * totalTwistLimit);
						var oldTwistImpulse = c.TwistImpulse;
						c.TwistImpulse = FP.Clamp(oldTwistImpulse - c.TwistMass * twistSpeed, -maxTwistImpulse, maxTwistImpulse);
						var twist = ScaleSolverVector(c.Normal, c.TwistImpulse - oldTwistImpulse);
						bodyA.AngularVelocity = SubtractSolverVectors(bodyA.AngularVelocity, MultiplySolverMatrix(bodyA.InvInertiaWorld, twist));
						bodyB.AngularVelocity = AddSolverVectors(bodyB.AngularVelocity, MultiplySolverMatrix(bodyB.InvInertiaWorld, twist));
					}

					// Rolling resistance, right before friction (matches box3d's ordering). A
					// Coulomb-limited torque driving the bodies' relative angular velocity toward
					// zero -- see ContactConstraint.RollingResistance's remarks. Skipped entirely
					// when zero, which is the default (SurfaceMaterial.RollingResistance defaults to
					// zero), so this has no effect unless a shape opts in.
					if (c.RollingResistance > FP.Zero) {
						var deltaRollingImpulse = -MultiplySolverMatrix(c.RollingMass, SubtractSolverVectors(bodyB.AngularVelocity, bodyA.AngularVelocity));
						var newRollingImpulse = AddSolverVectors(c.RollingImpulse, deltaRollingImpulse);

						// Box-clamp rather than box3d's precise Euclidean (disc) clamp, for the same
						// Fixed32 squaring-overflow reason as the friction cone clamp below.
						var maxRollingImpulse = FP.Abs(c.RollingResistance * totalNormalImpulse);
						newRollingImpulse = new FVector3(
							FP.Clamp(newRollingImpulse.X, -maxRollingImpulse, maxRollingImpulse),
							FP.Clamp(newRollingImpulse.Y, -maxRollingImpulse, maxRollingImpulse),
							FP.Clamp(newRollingImpulse.Z, -maxRollingImpulse, maxRollingImpulse));

						deltaRollingImpulse = SubtractSolverVectors(newRollingImpulse, c.RollingImpulse);
						c.RollingImpulse = newRollingImpulse;

						bodyA.AngularVelocity = SubtractSolverVectors(bodyA.AngularVelocity, MultiplySolverMatrix(bodyA.InvInertiaWorld, deltaRollingImpulse));
						bodyB.AngularVelocity = AddSolverVectors(bodyB.AngularVelocity, MultiplySolverMatrix(bodyB.InvInertiaWorld, deltaRollingImpulse));
					}

					var vrA = AddSolverVectors(bodyA.LinearVelocity, CrossSolverVectors(bodyA.AngularVelocity, c.FrictionAnchorRA));
					var vrB = AddSolverVectors(bodyB.LinearVelocity, CrossSolverVectors(bodyB.AngularVelocity, c.FrictionAnchorRB));
					var vr = AddSolverVectors(SubtractSolverVectors(vrB, vrA), c.TangentVelocity);
					var vtX = DotSolverVectors(vr, c.Tangent1);
					var vtY = DotSolverVectors(vr, c.Tangent2);

					var dImpulseX = -(c.TangentMassXX * vtX + c.TangentMassXY * vtY);
					var dImpulseY = -(c.TangentMassXY * vtX + c.TangentMassYY * vtY);

					var newX = c.FrictionImpulseX + dImpulseX;
					var newY = c.FrictionImpulseY + dImpulseY;

					// Box-clamp to the friction cone rather than box3d's precise Euclidean (disc)
					// clamp: Fixed32.FP is Q16.16 (32-bit raw, ~32767 range) — squaring an impulse
					// component past ~181 silently overflows and can wrap to negative, which previously
					// crashed FP.Sqrt below (hit in practice from bodies spawned overlapping, producing
					// large corrective impulses). A box clamp needs no squaring at all, so it can't
					// overflow this way; the only cost is friction can be up to ~1.41x stronger exactly
					// on the diagonal between tangent1/tangent2, which doesn't affect stability.
					var maxImpulse = FP.Abs(c.Friction * totalNormalImpulse);
					newX = FP.Clamp(newX, -maxImpulse, maxImpulse);
					newY = FP.Clamp(newY, -maxImpulse, maxImpulse);

					dImpulseX = newX - c.FrictionImpulseX;
					dImpulseY = newY - c.FrictionImpulseY;
					c.FrictionImpulseX = newX;
					c.FrictionImpulseY = newY;

					var p2 = AddSolverVectors(ScaleSolverVector(c.Tangent1, dImpulseX), ScaleSolverVector(c.Tangent2, dImpulseY));
					bodyA.LinearVelocity = SubtractSolverVectors(bodyA.LinearVelocity, ScaleSolverVector(p2, bodyA.InvMass));
					bodyA.AngularVelocity = SubtractSolverVectors(bodyA.AngularVelocity, MultiplySolverMatrix(bodyA.InvInertiaWorld, CrossSolverVectors(c.FrictionAnchorRA, p2)));
					bodyB.LinearVelocity = AddSolverVectors(bodyB.LinearVelocity, ScaleSolverVector(p2, bodyB.InvMass));
					bodyB.AngularVelocity = AddSolverVectors(bodyB.AngularVelocity, MultiplySolverMatrix(bodyB.InvInertiaWorld, CrossSolverVectors(c.FrictionAnchorRB, p2)));
				}
			}
		}

		private static void ApplyRestitution(Span<ContactConstraint> constraints, Span<SolverBodyState> states, FP restitutionThreshold) {
			for (var i = 0; i < constraints.Length; i++) {
				ref var c = ref constraints[i];

				if (c.Restitution == FP.Zero) {
					continue;
				}

				ref var bodyA = ref states[c.IndexA];
				ref var bodyB = ref states[c.IndexB];

				for (var k = 0; k < c.PointCount; k++) {
					var pt = c.GetPoint(k);

					if (pt.RelativeVelocity > -restitutionThreshold || pt.TotalNormalImpulse == FP.Zero) {
						continue;
					}

					var vrA = bodyA.LinearVelocity + FVector3.Cross(bodyA.AngularVelocity, pt.RA);
					var vrB = bodyB.LinearVelocity + FVector3.Cross(bodyB.AngularVelocity, pt.RB);
					var vn = FVector3.Dot(vrB - vrA, c.Normal);

					var impulse = -pt.NormalMass * (vn + c.Restitution * pt.RelativeVelocity);
					var newImpulse = FP.Max(pt.NormalImpulse + impulse, FP.Zero);
					impulse = newImpulse - pt.NormalImpulse;
					pt.NormalImpulse = newImpulse;
					pt.TotalNormalImpulse += impulse;

					var p = impulse * c.Normal;
					bodyA.LinearVelocity -= bodyA.InvMass * p;
					bodyA.AngularVelocity -= bodyA.InvInertiaWorld * FVector3.Cross(pt.RA, p);
					bodyB.LinearVelocity += bodyB.InvMass * p;
					bodyB.AngularVelocity += bodyB.InvInertiaWorld * FVector3.Cross(pt.RB, p);

					c.SetPoint(k, pt);
				}
			}
		}

		private static void FinalizeBodies(PhysicsRuntime runtime, List<W.Entity> bodies, bool worldEnablesSleep, FP dt, FP invDt) {
			List<W.Entity>? escaped = null;
			foreach (var entity in bodies) {
				// Mut, not Ref: this is the one place Transform actually changes, and
				// ShapeProxySystem's AABB-refresh pass only reacts to AllChanged<Body>.
				// bodies is built from a Query<All<Body>> filter.
				ref var body = ref entity.Mut<Body>()!;

				body.Center += body.DeltaPosition;
				body.Transform.Rotation = FQuaternion.Normalize(body.DeltaRotation * body.Transform.Rotation);
				body.Transform.Position = body.Center + -(body.Transform.Rotation * body.LocalCenter);
				if (!PhysicsValidation.IsInsideSimulationBounds(body.Transform.Position)) {
					escaped ??= new List<W.Entity>();
					escaped.Add(entity);
				}

				PhysicsSleep.UpdateSleepTime(ref body, worldEnablesSleep, dt, invDt);
				body.DeltaPosition = FVector3.Zero;
				body.DeltaRotation = FQuaternion.Identity;
				body.Force = FVector3.Zero;
				body.Torque = FVector3.Zero;

				// Rotation changed — refresh the world-frame inverse inertia for next tick's solve.
				var rotationMatrix = FMatrix3.FromQuaternion(body.Transform.Rotation);
				body.InvInertiaWorld = rotationMatrix * body.InvInertiaLocal * FMatrix3.Transpose(rotationMatrix);
			}

			PhysicsSleep.UpdateIslands(runtime, bodies);

			// Escaping bodies leave the simulation instead of throwing mid-step: EscapeMargin keeps all of
			// their geometry inside the Q16.16 envelope, and disabling drops their proxies and contacts
			// before the next broad-phase update narrows anything. bodies is GID-sorted, so this is deterministic.
			if (escaped != null) {
				foreach (var entity in escaped) {
					BodyOperations.Disable(entity);
					entity.Set<OutOfPhysicsBounds>();
				}
			}
		}

		private static void StoreImpulses(Span<ContactConstraint> constraints, FP hitEventThreshold) {
			foreach (ref readonly var c in constraints) {
				ref var contact = ref c.ContactEntity.Ref<Contact>()!; // TryPrepare only stores entities with Contact.
				var pushed = false;
				for (var k = 0; k < c.PointCount; k++) {
					var solvedPoint = c.GetPoint(k);
					pushed |= solvedPoint.TotalNormalImpulse > FP.Zero;
					var manifoldPoint = contact.Manifold.GetPoint(k);
					manifoldPoint.NormalImpulse = solvedPoint.NormalImpulse;
					contact.Manifold.SetPoint(k, manifoldPoint);
				}
				// The bodies met inside the step. A fast rebound separates them again before the next
				// narrow phase could see an overlap, so the touch is reported here.
				if (pushed && !contact.Touching) {
					contact.Touching = true;
					ContactSystem.SendBeginEvent(contact, c.ShapeA, c.ShapeB);
				}

				contact.FrictionImpulse = c.FrictionImpulseX * c.Tangent1 + c.FrictionImpulseY * c.Tangent2;
				contact.RollingImpulse = c.RollingImpulse;
				contact.TwistImpulse = c.TwistImpulse;

				if (!c.EnableHitEvents) {
					continue;
				}
				var bestIndex = -1;
				var bestSpeed = hitEventThreshold;
				for (var k = 0; k < c.PointCount; k++) {
					var point = c.GetPoint(k);
					var approachSpeed = -point.RelativeVelocity;
					if (approachSpeed > bestSpeed && point.TotalNormalImpulse > FP.Zero) {
						bestSpeed = approachSpeed;
						bestIndex = k;
					}
				}
				if (bestIndex >= 0) {
					if (!c.BodyA.Has<Body>() || !c.BodyB.Has<Body>()) {
						continue;
					}
					var point = c.GetPoint(bestIndex);
#pragma warning disable FFSECS0042 // Constraint bodies are admitted by TryPrepare only after resolving entities with Body; Has guards stale entities above.
					ref var bodyA = ref c.BodyA.Ref<Body>();
					ref var bodyB = ref c.BodyB.Ref<Body>();
#pragma warning restore FFSECS0042
					var pointA = bodyA.Center + bodyA.DeltaPosition + bodyA.DeltaRotation * point.RA;
					var pointB = bodyB.Center + bodyB.DeltaPosition + bodyB.DeltaRotation * point.RB;
					W.SendEvent(new ContactHitEvent {
						ShapeA = c.ShapeA,
						ShapeB = c.ShapeB,
						Point = FPos.Lerp(pointA, pointB, FP.Half),
						Normal = c.Normal,
						ApproachSpeed = bestSpeed,
						NormalImpulse = point.NormalImpulse,
					});
				}
			}
		}

		/// <summary>Pure angular impulse (no linear component, no application point) -- used by the rolling-resistance constraint.</summary>
		private static void ApplyAngularImpulse(ref SolverBodyState bodyA, ref SolverBodyState bodyB, FVector3 angularImpulse) {
			bodyA.AngularVelocity -= bodyA.InvInertiaWorld * angularImpulse;
			bodyB.AngularVelocity += bodyB.InvInertiaWorld * angularImpulse;
		}

		private static void ApplyImpulse(ref SolverBodyState bodyA, ref SolverBodyState bodyB, FVector3 rA, FVector3 rB, FVector3 p) {
			bodyA.LinearVelocity -= bodyA.InvMass * p;
			bodyA.AngularVelocity -= bodyA.InvInertiaWorld * FVector3.Cross(rA, p);
			bodyB.LinearVelocity += bodyB.InvMass * p;
			bodyB.AngularVelocity += bodyB.InvInertiaWorld * FVector3.Cross(rB, p);
		}
	}
}
