using System;
using System.Collections.Generic;
using System.Diagnostics;
using FFS.Libraries.StaticEcs;
using FFS.Libraries.StaticPack;
using Fixed;
using Fixed32;
using Shenanicode.Rollback;
using Space.GameCore;
using static Space.GameCore.Core<PhysicsSmokeTest.TestWorld>;

namespace PhysicsSmokeTest;

public static partial class Program {
	/// <summary>
	/// Regression test for the Transform/Body desync bug: gameplay code used to write the
	/// gameplay-facing Transform.Position directly while collision
	/// (ShapeProxySystem/ContactSystem/ContactSolverSystem) only ever looks at Body.Transform, so a
	/// kinematic body driven that way never actually moved in physics space and could never touch
	/// anything. This drives a kinematic body the correct way -- via Body.LinearVelocity, letting the
	/// solver move Body.Transform -- and checks both that BodyTransformSyncSystem mirrors the result
	/// into Transform, and that the moving kinematic body actually collides with and pushes a dynamic
	/// body in its path.
	/// </summary>
	private static void KinematicBodyDrivenByVelocityPushesDynamicBodyTest() {
		Console.WriteLine("--- KinematicBodyDrivenByVelocityPushesDynamicBodyTest ---");
		Bootstrap();

		var moverBody = W.NewEntity<Default>();
		moverBody.Set(new Transform { Rotation = Fixed64.FQuaternion.Identity });
		moverBody.Set(new Body {
			Type = BodyType.Kinematic,
			Transform = new FWorldTransform(FPos.Zero, FQuaternion.Identity),
		});
		ShapeFactory.CreateShape(moverBody, Shape.MakeSphere(FVector3.Zero, FP.One));

		var targetBody = W.NewEntity<Default>();
		targetBody.Set(new Body {
			Type = BodyType.Dynamic,
			GravityScale = FP.Zero,
			Transform = new FWorldTransform(new FPos(Fixed64.FP.FromRatio(6, 1), Fixed64.FP.Zero, Fixed64.FP.Zero), FQuaternion.Identity),
		});
		var targetShape = Shape.MakeSphere(FVector3.Zero, FP.One);
		targetShape.Density = FP.One;
		ShapeFactory.CreateShape(targetBody, targetShape);

		var startTargetX = targetBody.Read<Body>().Transform.Position.X;

		ref var mover = ref moverBody.Mut<Body>();
		mover.LinearVelocity = new FVector3(FP.FromRatio(3, 1), FP.Zero, FP.Zero);

		for (var tick = 0; tick < 120; tick++) {
			W.Tick();
			Systems.Update();
		}

		var moverBodyX = moverBody.Read<Body>().Transform.Position.X;
		var moverTransformX = moverBody.Read<Transform>().Position.X;
		var endTargetX = targetBody.Read<Body>().Transform.Position.X;

		Check("kinematic body actually moves via Body.LinearVelocity", moverBodyX > FP.FromRatio(2, 1).To64());
		Check("BodyTransformSyncSystem mirrors Body.Transform into Transform", moverTransformX == moverBodyX);
		Check("moving kinematic body pushes the dynamic body it collides with", endTargetX > startTargetX);

		Shutdown();
	}

	private const int CharacterInputChannel = 1;

	/// <summary>
	/// A dynamic-mover character exactly as the game builds one (Player/NavCharacter): Transform at the
	/// body origin, the standing Mover capsule and an intent. Its body, shapes and mover joint are
	/// created right away (the game does this on the character's first CharacterMoverSystem tick).
	/// </summary>
	private static W.Entity SpawnCharacter(FPos position, int filterGroup = 0, bool instantVelocity = false) {
		var character = W.NewEntity<Default>();
		character.Set(
			new Transform { Position = new Fixed64.FVector3(position.X, position.Y, position.Z), Rotation = Fixed64.FQuaternion.Identity },
			Mover.Standing(filterGroup, instantVelocity),
			new CharacterMoveIntent());
		CharacterMoverOperations.CreateCharacterBody(character, Systems.GetResource<CharacterRes>());
		return character;
	}

	/// <summary>Sets the character's intent (horizontal velocity, optional jump) and runs one full tick.</summary>
	private static void StepCharacter(W.Entity character, FVector3 desiredVelocity, bool jump = false) {
		ref var intent = ref character.Ref<CharacterMoveIntent>();
		intent.Velocity = new Fixed64.FVector2(desiredVelocity.X.To64(), desiredVelocity.Z.To64());
		intent.Jump = jump;
		W.Tick();
		Systems.Update();
		character.Ref<CharacterMoveIntent>().Jump = false;
	}

	private static double CharacterY(W.Entity character) => Fixed64.FConversions.ToDouble(character.Read<Body>().Transform.Position.Y);

	private static W.Entity CreateGround(int halfExtent = 40) {
		var ground = W.NewEntity<Default>();
		BodyOperations.CreateBody(ground, BodyType.Static, new FWorldTransform(FPos.Zero, FQuaternion.Identity));
		ShapeFactory.CreateShape(ground, Shape.MakeBox(FVector3.Zero, new FVector3(halfExtent.ToFP(), FP.Half, halfExtent.ToFP())));
		return ground;
	}

	/// <summary>
	/// A character dropped above the ground falls, lands with its feet on the surface (the pogo holds
	/// the body origin one unit up), and is grounded; a jump lifts it clearly and it lands again.
	/// </summary>
	private static void MoverFallsLandsAndJumpsTest() {
		Console.WriteLine("--- MoverFallsLandsAndJumpsTest ---");
		Bootstrap();
		CreateGround();
		var character = SpawnCharacter(Pos(0, 4, 0));
		const double restY = 1.5; // ground top 0.5 + one unit to the body origin

		for (var tick = 0; tick < 120; tick++) {
			StepCharacter(character, FVector3.Zero);
		}
		var landedY = CharacterY(character);
		Check($"the character lands at the pogo's rest height (y {landedY:F3}, expected {restY})", Math.Abs(landedY - restY) < 0.03);
		Check("the character is grounded after landing", character.Read<Mover>().Grounded);
		Check("the pogo joint holds the character up from the ground",
			character.Read<Mover>().PogoJoint.TryUnpack<TestWorld>(out var pogo) && pogo.Read<Joint>().BodyA == character.Read<Mover>().GroundBody
			&& pogo.Read<Joint>().Data.Pogo.Hertz > FP.Zero);

		StepCharacter(character, FVector3.Zero, jump: true);
		var jumpSpeed = character.Read<Body>().LinearVelocity.Y.ToDouble();
		Check($"a jump launches the character upward ({jumpSpeed:F2})", jumpSpeed > 5);
		Check("a jumping character is not grounded", !character.Read<Mover>().Grounded && character.Read<Mover>().Jumping);

		var maxY = 0.0;
		for (var tick = 0; tick < 30; tick++) {
			StepCharacter(character, FVector3.Zero);
			maxY = Math.Max(maxY, CharacterY(character));
		}
		Check($"the jump rises well above the rest height (max {maxY:F3})", maxY > restY + 1);

		for (var tick = 0; tick < 120; tick++) {
			StepCharacter(character, FVector3.Zero);
		}
		Check($"the character lands again at rest height (y {CharacterY(character):F3})", Math.Abs(CharacterY(character) - restY) < 0.03);
		Check("the character is grounded again", character.Read<Mover>().Grounded && !character.Read<Mover>().Jumping);
		Shutdown();
	}

	/// <summary>A character walking into a resting sphere pushes it along without launching it or pressing it into the ground.</summary>
	private static void MoverPushesRestingSphereStablyTest() {
		Console.WriteLine("--- MoverPushesRestingSphereStablyTest ---");
		Bootstrap();
		CreateGround();
		var sphereBody = CreateDynamicSphere(Pos(0, 3, 3), FP.One);
		var character = SpawnCharacter(Pos(0, 3, 0, 2));
		for (var tick = 0; tick < 120; tick++) {
			StepCharacter(character, FVector3.Zero);
		}

		var minSphereY = double.MaxValue;
		var maxSphereSpeed = 0.0;
		for (var tick = 0; tick < 180; tick++) {
			StepCharacter(character, new FVector3(FP.Zero, FP.Zero, 7.ToFP()));
			var (_, sy, _, speed) = SampleSphere(sphereBody);
			minSphereY = Math.Min(minSphereY, sy);
			maxSphereSpeed = Math.Max(maxSphereSpeed, speed);
		}

		var (_, _, endZ, _) = SampleSphere(sphereBody);
		Check($"the sphere never runs away past the character's speed ({maxSphereSpeed:F3})", maxSphereSpeed < 7.5);
		Check($"the sphere never sinks into the ground ({minSphereY:F3})", minSphereY > 1.4);
		Check($"the character pushes the sphere along ({endZ:F3})", endZ > 6);
		Shutdown();
	}

	/// <summary>Rolling resistance brings a rolling sphere to rest.</summary>
	private static void RollingResistanceBringsPushedSphereToRestTest() {
		Console.WriteLine("--- RollingResistanceBringsPushedSphereToRestTest ---");
		Bootstrap();
		CreateGround();
		var sphereBody = W.NewEntity<Default>();
		BodyOperations.CreateBody(sphereBody, BodyType.Dynamic, new FWorldTransform(Pos(0, 3, 2, 2), FQuaternion.Identity));
		var sphereShape = Shape.MakeSphere(FVector3.Zero, FP.One);
		sphereShape.Material.RollingResistance = FP.FromRatio(1, 4); // matches SpawnSphereSystem's sphere
		ShapeFactory.CreateShape(sphereBody, sphereShape);
		Step(120);

		// Rolling at 7 units per second without slipping.
		BodyOperations.SetVelocity(sphereBody, new FVector3(FP.Zero, FP.Zero, 7.ToFP()), new FVector3(7.ToFP(), FP.Zero, FP.Zero));
		Step(5);
		var speedAfterRelease = FVector3.Length(sphereBody.Read<Body>().LinearVelocity).ToDouble();
		var lastSpeed = speedAfterRelease;
		for (var tick = 0; tick < 600; tick++) {
			Step(1);
			lastSpeed = FVector3.Length(sphereBody.Read<Body>().LinearVelocity).ToDouble();
		}
		Check($"the sphere is rolling right after release ({speedAfterRelease:F3})", speedAfterRelease > 5.0);
		Check($"rolling resistance brings it to rest ({lastSpeed:F4})", lastSpeed < 0.5);
		Shutdown();
	}

	/// <summary>A character walking into a static wall stops at it instead of tunneling through.</summary>
	private static void MoverBlockedByStaticWallTest() {
		Console.WriteLine("--- MoverBlockedByStaticWallTest ---");
		Bootstrap();
		CreateGround();
		var wallBody = W.NewEntity<Default>();
		BodyOperations.CreateBody(wallBody, BodyType.Static, new FWorldTransform(Pos(0, 3, 5), FQuaternion.Identity));
		ShapeFactory.CreateShape(wallBody, Shape.MakeBox(FVector3.Zero, new FVector3(5.ToFP(), 3.ToFP(), FP.Half)));
		var character = SpawnCharacter(Pos(0, 3, 0, 2));

		for (var tick = 0; tick < 180; tick++) {
			StepCharacter(character, new FVector3(FP.Zero, FP.Zero, 7.ToFP()));
		}
		var z = Fixed64.FConversions.ToDouble(character.Read<Body>().Transform.Position.Z);
		// The wall's near face is at z = 4.5 and the capsule radius keeps the center half a unit back.
		Check($"the character is blocked by a solid wall (z {z:F3})", z < 4.05 && z > 3.8);
		Check("the character stays grounded against the wall", character.Read<Mover>().Grounded);
		Shutdown();
	}

	/// <summary>
	/// Long, wide movement with periodic jumps across the real-sized ground and off its edges keeps
	/// every fixed-point value bounded and never throws (the geometric mover once crashed GJK here).
	/// </summary>
	private static void MoverStressTestAgainstRealGroundSize() {
		Console.WriteLine("--- MoverStressTestAgainstRealGroundSize ---");
		Bootstrap();
		CreateGround();
		var character = SpawnCharacter(Pos(0, 3, 0, 2));

		var threw = false;
		var bounded = true;
		try {
			for (var tick = 0; tick < 3000 && BodyOperations.IsEnabled(character.Read<Body>()); tick++) {
				var angle = FP.FromRatio(tick % 120, 1) * (2 * FP.Pi) / FP.FromRatio(120, 1);
				StepCharacter(character, new FVector3(FP.Sin(angle) * 7, FP.Zero, FP.Cos(angle) * 7), jump: tick % 47 == 0);
				var y = CharacterY(character);
				if (double.IsNaN(y) || Math.Abs(y) > 10000) {
					bounded = false;
				}
			}
		} catch (Exception e) {
			Console.WriteLine($"  threw: {e}");
			threw = true;
		}
		Check("wide movement across the real-sized ground does not throw", !threw);
		Check("the character's position stays bounded", bounded);
		Shutdown();
	}

	/// <summary>
	/// The character's capsule follows collision filtering: it is blocked by a normal wall, passes a
	/// wall in its own negative group (how players pass their own projectiles), and its pogo ignores
	/// ground in that group.
	/// </summary>
	private static void CharacterMoverFilterTest() {
		Console.WriteLine("--- CharacterMoverFilterTest ---");
		Bootstrap();
		CreateGround();
		var wall = W.NewEntity<Default>();
		BodyOperations.CreateBody(wall, BodyType.Static, new FWorldTransform(Pos(3, 2, 0), FQuaternion.Identity));
		var wallShape = Shape.MakeBox(FVector3.Zero, new FVector3(FP.Quarter, 2.ToFP(), 2.ToFP()));
		wallShape.Filter.GroupIndex = -9;
		ShapeFactory.CreateShape(wall, wallShape);

		var blocked = SpawnCharacter(Pos(0, 3, -1, 2));
		var passing = SpawnCharacter(Pos(0, 3, 1, 2), filterGroup: -9);
		passing.Ref<CharacterMoveIntent>().Velocity = new Fixed64.FVector2(4.ToFP().To64(), Fixed64.FP.Zero);
		for (var tick = 0; tick < 120; tick++) {
			StepCharacter(blocked, new FVector3(4.ToFP(), FP.Zero, FP.Zero));
		}
		var blockedX = Fixed64.FConversions.ToDouble(blocked.Read<Body>().Transform.Position.X);
		var passingX = Fixed64.FConversions.ToDouble(passing.Read<Body>().Transform.Position.X);
		Check($"a wall blocks a character outside its group (x {blockedX:F3})", blockedX < 2.3);
		Check($"a character passes a wall in its own negative group (x {passingX:F3})", passingX > 4);
		Shutdown();

		Bootstrap();
		var floor = W.NewEntity<Default>();
		BodyOperations.CreateBody(floor, BodyType.Static, new FWorldTransform(FPos.Zero, FQuaternion.Identity));
		var floorShape = Shape.MakeBox(FVector3.Zero, new FVector3(10.ToFP(), FP.Half, 10.ToFP()));
		floorShape.Filter.GroupIndex = -4;
		ShapeFactory.CreateShape(floor, floorShape);
		var ghost = SpawnCharacter(Pos(0, 3, 0, 2), filterGroup: -4);
		for (var tick = 0; tick < 20; tick++) {
			StepCharacter(ghost, FVector3.Zero);
		}
		Check("the pogo ignores ground in the character's own negative group", !ghost.Read<Mover>().GroundHit && CharacterY(ghost) < 1);
		Shutdown();
	}

	/// <summary>The pogo probe grounds a standing character and lets go when it is far above the ground.</summary>
	private static void PogoGroundingRayTest() {
		Console.WriteLine("--- PogoGroundingRayTest ---");
		Bootstrap();
		CreateGround();
		var character = SpawnCharacter(Pos(0, 3, 0, 2));
		for (var tick = 0; tick < 30; tick++) {
			StepCharacter(character, FVector3.Zero);
		}
		ref readonly var mover = ref character.Read<Mover>();
		Check("a standing character's pogo finds the ground", mover.GroundHit && mover.OnGround && mover.Walkable);
		Check($"the pogo is at its rest length ({mover.PogoLength})", Math.Abs(mover.PogoLength.ToDouble() - mover.PogoRestLength.ToDouble()) < 0.03);

		CharacterMoverOperations.Teleport(character, Pos(0, 20, 0));
		StepCharacter(character, FVector3.Zero);
		Check("a character far above the ground is airborne", !character.Read<Mover>().GroundHit && !character.Read<Mover>().Grounded);
		Check("an airborne character's pogo is inert",
			character.Read<Mover>().PogoJoint.TryUnpack<TestWorld>(out var pogo) && pogo.Read<Joint>().BodyA.Raw == 0 && pogo.Read<Joint>().Data.Pogo.Hertz == FP.Zero);
		Shutdown();
	}

	/// <summary>The floating capsule climbs a step lower than its float height without touching it.</summary>
	private static void MoverClimbsStepTest() {
		Console.WriteLine("--- MoverClimbsStepTest ---");
		Bootstrap();
		CreateGround();
		var step = W.NewEntity<Default>();
		BodyOperations.CreateBody(step, BodyType.Static, new FWorldTransform(new FPos(Fixed64.FP.Zero, Fixed64.FP.FromRatio(13, 20), Fixed64.FP.FromRatio(6, 1)), FQuaternion.Identity));
		ShapeFactory.CreateShape(step, Shape.MakeBox(FVector3.Zero, new FVector3(3.ToFP(), FP.FromRatio(3, 20), 3.ToFP())));
		// Step top at 0.65 + 0.15 = 0.8, 0.3 above the ground.
		var character = SpawnCharacter(Pos(0, 3, 0, 2));
		for (var tick = 0; tick < 120; tick++) {
			StepCharacter(character, new FVector3(FP.Zero, FP.Zero, 4.ToFP()));
		}
		var y = CharacterY(character);
		var z = Fixed64.FConversions.ToDouble(character.Read<Body>().Transform.Position.Z);
		Check($"the character walked onto the step (z {z:F3})", z > 5);
		Check($"the character stands on the step at rest height (y {y:F3}, expected 1.8)", Math.Abs(y - 1.8) < 0.05);
		Shutdown();
	}

	/// <summary>A character standing on a moving kinematic platform rides along without input.</summary>
	private static void MoverRidesKinematicPlatformTest() {
		Console.WriteLine("--- MoverRidesKinematicPlatformTest ---");
		Bootstrap();
		var platform = W.NewEntity<Default>();
		BodyOperations.CreateBody(platform, BodyType.Kinematic, new FWorldTransform(Pos(0, 0, 0), FQuaternion.Identity));
		ShapeFactory.CreateShape(platform, Shape.MakeBox(FVector3.Zero, new FVector3(3.ToFP(), FP.Half, 3.ToFP())));
		var character = SpawnCharacter(Pos(0, 3, 0, 2));
		for (var tick = 0; tick < 60; tick++) {
			StepCharacter(character, FVector3.Zero);
		}
		BodyOperations.SetLinearVelocity(platform, new FVector3(FP.One, FP.Zero, FP.Zero));
		for (var tick = 0; tick < 120; tick++) {
			StepCharacter(character, FVector3.Zero);
		}
		var characterX = Fixed64.FConversions.ToDouble(character.Read<Body>().Transform.Position.X);
		var platformX = Fixed64.FConversions.ToDouble(platform.Read<Body>().Transform.Position.X);
		Check($"the mover joint attaches to the platform it stands on", character.Read<Mover>().MoverJoint.TryUnpack<TestWorld>(out var joint) && joint.Read<Joint>().BodyA == platform.GID);
		Check($"the character rides the platform (character x {characterX:F3}, platform x {platformX:F3})", Math.Abs(characterX - platformX) < 0.1 && platformX > 1.9);
		Check($"the character stays on top ({CharacterY(character):F3})", Math.Abs(CharacterY(character) - 1.5) < 0.05);
		Shutdown();
	}

	/// <summary>Characters, their joints and their ground state replay identically from a world snapshot.</summary>
	private static void MoverRollbackReplayTest() {
		Console.WriteLine("--- MoverRollbackReplayTest ---");
		Bootstrap();
		CreateGround();
		CreateDynamicBox(Pos(2, 1, 3), FP.Half);
		var character = SpawnCharacter(Pos(0, 3, 0, 2));
		for (var tick = 0; tick < 60; tick++) {
			StepCharacter(character, new FVector3(FP.One, FP.Zero, 2.ToFP()), jump: tick == 40);
		}

		var snapshot = W.Serializer.CreateWorldSnapshot();
		void Run() {
			for (var tick = 0; tick < 90; tick++) {
				StepCharacter(character, new FVector3(2.ToFP(), FP.Zero, FP.One), jump: tick % 30 == 0);
			}
		}
		Run();
		var live = character.Read<Body>().Transform;
		var liveVelocity = character.Read<Body>().LinearVelocity;
		var liveMover = character.Read<Mover>();
		W.Serializer.LoadWorldSnapshot(snapshot, hardReset: true);
		Run();
		Check("a character replays to the same position from a snapshot", character.Read<Body>().Transform == live);
		Check("a character replays to the same velocity", character.Read<Body>().LinearVelocity == liveVelocity);
		Check("a character replays to the same ground state",
			character.Read<Mover>().Grounded == liveMover.Grounded && character.Read<Mover>().PogoLength == liveMover.PogoLength);
		Shutdown();
	}

	private static (double x, double y, double z, double speed) SampleSphere(W.Entity sphereBody) {
		ref readonly var body = ref sphereBody.Read<Body>();
		return (
			Fixed64.FConversions.ToDouble(body.Transform.Position.X),
			Fixed64.FConversions.ToDouble(body.Transform.Position.Y),
			Fixed64.FConversions.ToDouble(body.Transform.Position.Z),
			FVector3.Length(body.LinearVelocity).ToDouble());
	}
}
