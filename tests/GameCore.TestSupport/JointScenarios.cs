using System;
using FFS.Libraries.StaticEcs;
using Fixed;
using Fixed32;
using Space.GameCore;
using static Space.GameCore.Core<PhysicsSmokeTest.TestWorld>;

namespace PhysicsSmokeTest;

/// <summary>Joint behavior checks for the box3d joint port (JointSolver/JointOperations).</summary>
public static partial class Program {
	private static double D(FP value) => value.ToDouble();

	private static double D(Fixed64.FP value) => Fixed64.FConversions.ToDouble(value);

	private static FTransform Frame(FP x, FP y, FP z) => new(new FVector3(x, y, z), FQuaternion.Identity);

	private static FPos WorldAnchor(W.Entity body, FVector3 localPoint) => FWorldTransform.TransformPoint(body.Read<Body>().Transform, localPoint);

	private static double JointDistance(FPos a, FPos b) => FVector3.Length(b - a).ToDouble();

	/// <summary>A box hanging off a world hinge swings but its anchor stays on the hinge.</summary>
	private static void RevolutePendulumKeepsAnchorTest() {
		Console.WriteLine("--- RevolutePendulumKeepsAnchorTest ---");
		Bootstrap();
		var box = CreateDynamicBox(Pos(2, 5, 0), FP.Quarter);
		var def = RevoluteJointDef.Default;
		def.Base.BodyB = box.GID;
		def.Base.LocalFrameA = Frame(FP.Zero, 5.ToFP(), FP.Zero);
		def.Base.LocalFrameB = Frame(-2.ToFP(), FP.Zero, FP.Zero);
		var joint = JointOperations.CreateRevoluteJoint(def);

		var maxError = 0.0;
		var minX = double.MaxValue;
		for (var tick = 0; tick < 180; tick++) {
			Step(1);
			var anchor = WorldAnchor(box, new FVector3(-2.ToFP(), FP.Zero, FP.Zero));
			maxError = Math.Max(maxError, JointDistance(anchor, Pos(0, 5, 0)));
			minX = Math.Min(minX, D(box.Read<Body>().Transform.Position.X));
		}

		Check($"the hinge anchor stays put while swinging (max error {maxError:F4})", maxError < 0.05);
		Check($"the box swings down through the bottom (min x {minX:F3})", minX < 0.5);
		Check("the hinge keeps the box in the swing plane", Math.Abs(D(box.Read<Body>().Transform.Position.Z)) < 0.01);
		Check("a joint entity carries the Joint component", joint.Has<Joint>() && joint.Read<Joint>().Type == JointType.Revolute);
		Shutdown();
	}

	/// <summary>A welded box hangs rigidly from the world.</summary>
	private static void WeldHoldsBodyTest() {
		Console.WriteLine("--- WeldHoldsBodyTest ---");
		Bootstrap();
		var box = CreateDynamicBox(Pos(1, 3, 0), FP.Half);
		var def = WeldJointDef.Default;
		def.Base.BodyB = box.GID;
		def.Base.LocalFrameA = Frame(FP.Zero, 3.ToFP(), FP.Zero);
		def.Base.LocalFrameB = Frame(-FP.One, FP.Zero, FP.Zero);
		JointOperations.CreateWeldJoint(def);

		Step(120);
		ref readonly var body = ref box.Read<Body>();
		var drift = JointDistance(body.Transform.Position, Pos(1, 3, 0));
		var angle = FQuaternion.GetAngle(body.Transform.Rotation.W < FP.Zero ? -body.Transform.Rotation : body.Transform.Rotation).ToDouble();
		Check($"the cantilevered box barely sags (drift {drift:F4})", drift < 0.05);
		Check($"the weld keeps the box level (angle {angle:F4})", angle < 0.05);
		Shutdown();
	}

	/// <summary>A rigid distance joint works like a rope of fixed length; a spring settles past rest under load.</summary>
	private static void DistanceJointTest() {
		Console.WriteLine("--- DistanceJointTest ---");
		Bootstrap();
		var ball = CreateDynamicSphere(Pos(3, 6, 0), FP.Quarter);
		var def = DistanceJointDef.Default;
		def.Base.BodyB = ball.GID;
		def.Base.LocalFrameA = Frame(FP.Zero, 6.ToFP(), FP.Zero);
		def.Length = 3.ToFP();
		JointOperations.CreateDistanceJoint(def);

		var maxError = 0.0;
		for (var tick = 0; tick < 180; tick++) {
			Step(1);
			maxError = Math.Max(maxError, Math.Abs(JointDistance(ball.Read<Body>().Center, Pos(0, 6, 0)) - 3));
		}
		Check($"the rope length holds while swinging (max error {maxError:F4})", maxError < 0.05);
		Shutdown();

		Bootstrap();
		var weight = CreateDynamicSphere(Pos(0, 4, 0), FP.Quarter);
		var spring = DistanceJointDef.Default;
		spring.Base.BodyB = weight.GID;
		spring.Base.LocalFrameA = Frame(FP.Zero, 6.ToFP(), FP.Zero);
		spring.Length = 2.ToFP();
		spring.EnableSpring = true;
		spring.Hertz = 2.ToFP();
		spring.DampingRatio = FP.One;
		JointOperations.CreateDistanceJoint(spring);
		Step(240);
		var stretch = JointDistance(weight.Read<Body>().Center, Pos(0, 6, 0)) - 2;
		Check($"a sprung distance joint stretches under gravity and settles (stretch {stretch:F3})", stretch > 0.01 && stretch < 1);
		Check("the sprung weight comes to rest", FVector3.Length(weight.Read<Body>().LinearVelocity).ToDouble() < 0.05);
		Shutdown();
	}

	/// <summary>A vertical prismatic slider falls to its lower limit and stays aligned with the axis.</summary>
	private static void PrismaticLimitTest() {
		Console.WriteLine("--- PrismaticLimitTest ---");
		Bootstrap();
		var slider = CreateDynamicBox(Pos(0, 4, 0), FP.Half);
		var def = PrismaticJointDef.Default;
		def.Base.BodyB = slider.GID;
		// The joint axis is frame A's x-axis: rotate it to point up.
		var up = FQuaternion.AxisAngleRadians(FVector3.Forward, FP.Half * FP.Pi);
		def.Base.LocalFrameA = new FTransform(new FVector3(FP.Zero, 4.ToFP(), FP.Zero), up);
		def.Base.LocalFrameB = new FTransform(FVector3.Zero, up);
		def.EnableLimit = true;
		def.LowerTranslation = -2.ToFP();
		def.UpperTranslation = FP.One;
		JointOperations.CreatePrismaticJoint(def);

		Step(180);
		ref readonly var body = ref slider.Read<Body>();
		var y = D(body.Transform.Position.Y);
		Check($"the slider rests on its lower limit (y {y:F3})", Math.Abs(y - 2) < 0.05);
		Check("the slider stays on the axis", Math.Abs(D(body.Transform.Position.X)) < 0.01 && Math.Abs(D(body.Transform.Position.Z)) < 0.01);

		// The upper limit catches it when launched upward.
		BodyOperations.SetLinearVelocity(slider, new FVector3(FP.Zero, 20.ToFP(), FP.Zero));
		var maxY = 0.0;
		for (var tick = 0; tick < 60; tick++) {
			Step(1);
			maxY = Math.Max(maxY, D(slider.Read<Body>().Transform.Position.Y));
		}
		Check($"the upper limit stops the launched slider (max y {maxY:F3})", maxY < 5.1);
		Shutdown();
	}

	/// <summary>A ball-and-socket chain hangs with every link attached; the cone limit holds a link near vertical.</summary>
	private static void SphericalJointTest() {
		Console.WriteLine("--- SphericalJointTest ---");
		Bootstrap();
		var link = CreateDynamicBox(Pos(1, 5, 0), FP.Quarter);
		var def = SphericalJointDef.Default;
		def.Base.BodyB = link.GID;
		def.Base.LocalFrameA = Frame(FP.Zero, 5.ToFP(), FP.Zero);
		def.Base.LocalFrameB = Frame(-FP.One, FP.Zero, FP.Zero);
		JointOperations.CreateSphericalJoint(def);

		var maxError = 0.0;
		for (var tick = 0; tick < 120; tick++) {
			Step(1);
			maxError = Math.Max(maxError, JointDistance(WorldAnchor(link, new FVector3(-FP.One, FP.Zero, FP.Zero)), Pos(0, 5, 0)));
		}
		Check($"the socket holds the link (max error {maxError:F4})", maxError < 0.05);
		Shutdown();

		Bootstrap();
		var limited = CreateDynamicBox(Pos(0, 4, 0), FP.Quarter);
		var cone = SphericalJointDef.Default;
		cone.Base.BodyB = limited.GID;
		// Frame z-axes point down so the cone is centered on the hanging direction.
		var down = FQuaternion.AxisAngleRadians(FVector3.Right, FP.Half * FP.Pi);
		cone.Base.LocalFrameA = new FTransform(new FVector3(FP.Zero, 5.ToFP(), FP.Zero), down);
		cone.Base.LocalFrameB = new FTransform(new FVector3(FP.Zero, FP.One, FP.Zero), down);
		cone.EnableConeLimit = true;
		cone.ConeAngle = FP.Quarter;
		JointOperations.CreateSphericalJoint(cone);
		BodyOperations.SetLinearVelocity(limited, new FVector3(8.ToFP(), FP.Zero, FP.Zero));
		var maxSwing = 0.0;
		for (var tick = 0; tick < 120; tick++) {
			Step(1);
			var offset = limited.Read<Body>().Center - Pos(0, 5, 0);
			maxSwing = Math.Max(maxSwing, Math.Atan2(Math.Abs(offset.X.ToDouble()), -offset.Y.ToDouble()));
		}
		Check($"the cone limit bounds the swing (max {maxSwing:F3} rad, limit 0.25)", maxSwing < 0.35);
		Shutdown();
	}

	/// <summary>Motors: a revolute motor spins a wheel at its speed; a motor joint drives a body's velocity.</summary>
	private static void JointMotorsTest() {
		Console.WriteLine("--- JointMotorsTest ---");
		Bootstrap();
		W.GetResource<PhysicsWorld>().Gravity = FVector3.Zero;
		var wheel = CreateDynamicSphere(Pos(0, 2, 0), FP.Half);
		var revolute = RevoluteJointDef.Default;
		revolute.Base.BodyB = wheel.GID;
		revolute.Base.LocalFrameA = Frame(FP.Zero, 2.ToFP(), FP.Zero);
		revolute.EnableMotor = true;
		revolute.MotorSpeed = 3.ToFP();
		revolute.MaxMotorTorque = 50.ToFP();
		JointOperations.CreateRevoluteJoint(revolute);
		Step(60);
		var spin = D(wheel.Read<Body>().AngularVelocity.Z);
		Check($"the revolute motor reaches its speed about z (w {spin:F3})", Math.Abs(spin - 3) < 0.05);
		Shutdown();

		Bootstrap();
		W.GetResource<PhysicsWorld>().Gravity = FVector3.Zero;
		var driven = CreateDynamicBox(Pos(0, 2, 0), FP.Half);
		var motor = MotorJointDef.Default;
		motor.Base.BodyB = driven.GID;
		motor.Base.LocalFrameA = Frame(FP.Zero, 2.ToFP(), FP.Zero);
		motor.LinearVelocity = new FVector3(2.ToFP(), FP.Zero, FP.Zero);
		motor.MaxVelocityForce = 100.ToFP();
		motor.AngularVelocity = new FVector3(FP.Zero, FP.One, FP.Zero);
		motor.MaxVelocityTorque = 100.ToFP();
		JointOperations.CreateMotorJoint(motor);
		Step(30);
		ref readonly var body = ref driven.Read<Body>();
		Check($"the motor joint drives linear velocity ({body.LinearVelocity})", Math.Abs(D(body.LinearVelocity.X) - 2) < 0.05);
		Check($"the motor joint drives angular velocity ({body.AngularVelocity})", Math.Abs(D(body.AngularVelocity.Y) - 1) < 0.05);
		Shutdown();
	}

	/// <summary>The parallel joint aligns a body's z-axis with the world's.</summary>
	private static void ParallelJointTest() {
		Console.WriteLine("--- ParallelJointTest ---");
		Bootstrap();
		W.GetResource<PhysicsWorld>().Gravity = FVector3.Zero;
		var box = CreateDynamicBox(Pos(0, 2, 0), FP.Half);
		BodyOperations.SetAngularVelocity(box, new FVector3(2.ToFP(), FP.Zero, FP.Zero));
		var def = ParallelJointDef.Default;
		def.Base.BodyB = box.GID;
		def.Hertz = 4.ToFP();
		JointOperations.CreateParallelJoint(def);
		Step(120);
		var zAxis = box.Read<Body>().Transform.Rotation * FVector3.Forward;
		Check($"the body's z-axis returns parallel to the world's ({zAxis})", D(zAxis.Z) > 0.99);
		Shutdown();
	}

	/// <summary>The mover joint drives a fixed-rotation body to a target planar velocity within its force budget.</summary>
	private static void MoverJointDrivesVelocityTest() {
		Console.WriteLine("--- MoverJointDrivesVelocityTest ---");
		Bootstrap();
		W.GetResource<PhysicsWorld>().Gravity = FVector3.Zero;
		var body = CreateDynamicSphere(Pos(0, 2, 0), FP.Half);
		var def = MoverJointDef.Default;
		def.Base.BodyB = body.GID;
		def.Base.CollideConnected = true;
		def.LinearVelocity = new FVector3(3.ToFP(), 5.ToFP(), -FP.One);
		def.MaxForce = 100.ToFP();
		var joint = JointOperations.CreateMoverJoint(def);
		Step(30);
		var v = body.Read<Body>().LinearVelocity;
		Check($"the mover reaches its planar target velocity ({v})", Math.Abs(D(v.X) - 3) < 0.02 && Math.Abs(D(v.Z) + 1) < 0.02);
		Check("the mover leaves the vertical axis alone", Math.Abs(D(v.Y)) < 0.001);

		joint.Ref<Joint>().Data.Mover.MaxForce = FP.Zero;
		joint.Ref<Joint>().Data.Mover.LinearVelocity = FVector3.Zero;
		Step(10);
		Check("a zero force budget leaves the body coasting", Math.Abs(D(body.Read<Body>().LinearVelocity.X) - 3) < 0.02);
		Shutdown();
	}

	/// <summary>A pogo joint holds a fixed-rotation body at its rest length above the ground anchor.</summary>
	private static void PogoJointHoldsRestLengthTest() {
		Console.WriteLine("--- PogoJointHoldsRestLengthTest ---");
		Bootstrap();
		var ground = CreateStaticGround();
		var body = W.NewEntity<Default>();
		BodyOperations.CreateBody(body, BodyType.Dynamic, new FWorldTransform(Pos(0, 3, 0), FQuaternion.Identity));
		ref var data = ref body.Ref<Body>();
		data.MotionLocks = new MotionLocks { AngularX = true, AngularY = true, AngularZ = true };
		ShapeFactory.CreateShape(body, Shape.MakeSphere(FVector3.Zero, FP.Half));

		var mass = body.Read<Body>().Mass;
		var def = PogoJointDef.Default;
		def.Base.BodyA = ground.GID;
		def.Base.BodyB = body.GID;
		def.Base.CollideConnected = true;
		def.Base.LocalFrameA = Frame(FP.Zero, FP.Half, FP.Zero);
		def.RestLength = 2.ToFP();
		def.Hertz = 3.ToFP();
		def.DampingRatio = FP.One;
		def.MaxCompressionForce = 100 * 10 * mass;
		def.MaxTensionForce = 100 * 10 * mass;
		JointOperations.CreatePogoJoint(def);

		Step(240);
		var y = D(body.Read<Body>().Transform.Position.Y);
		Check($"the pogo holds the body near rest length above the ground (y {y:F3}, rest 2.5)", Math.Abs(y - 2.5) < 0.1);
		Check("the pogo comes to rest", FVector3.Length(body.Read<Body>().LinearVelocity).ToDouble() < 0.05);
		Shutdown();
	}

	/// <summary>
	/// Joint bodies don't collide unless asked; destroying a body destroys its joints; joint state
	/// round-trips through a world snapshot and replays deterministically.
	/// </summary>
	private static void JointLifecycleAndRollbackTest() {
		Console.WriteLine("--- JointLifecycleAndRollbackTest ---");
		Bootstrap();
		var a = CreateDynamicBox(Pos(0, 3, 0), FP.Half);
		var b = CreateDynamicBox(Pos(1, 3, 0), FP.Half);
		var hingeDef = RevoluteJointDef.Default;
		hingeDef.Base.BodyB = a.GID;
		hingeDef.Base.LocalFrameA = Frame(FP.Zero, 3.ToFP(), FP.Zero);
		JointOperations.CreateRevoluteJoint(hingeDef);
		var def = RevoluteJointDef.Default;
		def.Base.BodyA = a.GID;
		def.Base.BodyB = b.GID;
		def.Base.LocalFrameA = Frame(FP.Half, FP.Zero, FP.Zero);
		def.Base.LocalFrameB = Frame(-FP.Half, FP.Zero, FP.Zero);
		var joint = JointOperations.CreateRevoluteJoint(def);

		Step(30);
		var contactsBetween = 0;
		foreach (var contactEntity in W.Query<All<Contact>>().Entities()) {
			ref readonly var contact = ref contactEntity.Read<Contact>();
			if ((contact.BodyA == a.GID && contact.BodyB == b.GID) || (contact.BodyA == b.GID && contact.BodyB == a.GID)) {
				contactsBetween++;
			}
		}
		Check("touching jointed bodies get no contact by default", contactsBetween == 0);

		var snapshot = W.Serializer.CreateWorldSnapshot();
		Step(40);
		var live = b.Read<Body>().Transform;
		var liveImpulse = joint.Read<Joint>().Data.Revolute.LinearImpulse;
		W.Serializer.LoadWorldSnapshot(snapshot, hardReset: true);
		Step(40);
		Check("a joint chain replays identically from a snapshot", b.Read<Body>().Transform == live);
		Check("joint impulses replay identically", joint.Read<Joint>().Data.Revolute.LinearImpulse == liveImpulse);

		PhysicsBodyLifecycle.DestroyBody(a);
		var remaining = 0;
		foreach (var _ in W.Query<All<Joint>>().Entities()) {
			remaining++;
		}
		Check("destroying a body destroys its joints", remaining == 0 && !joint.Has<Joint>());
		Step(90);
		Check($"the freed body falls away ({b.Read<Body>().Transform.Position.Y})", D(b.Read<Body>().Transform.Position.Y) < -2);
		Shutdown();
	}

	/// <summary>Joints wake sleeping islands and join them; force thresholds raise joint events.</summary>
	private static void JointSleepAndEventsTest() {
		Console.WriteLine("--- JointSleepAndEventsTest ---");
		Bootstrap();
		CreateStaticGround();
		var left = CreateDynamicBox(Pos(-1, 1, 0), FP.Half);
		var right = CreateDynamicBox(Pos(1, 1, 0), FP.Half);
		var def = DistanceJointDef.Default;
		def.Base.BodyA = left.GID;
		def.Base.BodyB = right.GID;
		def.Length = 2.ToFP();
		JointOperations.CreateDistanceJoint(def);
		Step(20);
		Check("two jointed bodies on the ground form one island", PhysicsDiagnostics.LastStep.Islands == 1);
		Step(300);
		Check("the jointed pair falls asleep", BodyOperations.IsSleeping(left) && BodyOperations.IsSleeping(right));
		BodyOperations.Wake(left);
		Step(1);
		Check("waking one side wakes the other through the joint", !BodyOperations.IsSleeping(right));
		Shutdown();

		Bootstrap();
		var heavy = CreateDynamicBox(Pos(0, 3, 0), FP.Half);
		var weak = WeldJointDef.Default;
		weak.Base.BodyB = heavy.GID;
		weak.Base.LocalFrameA = Frame(FP.Zero, 3.ToFP(), FP.Zero);
		weak.Base.ForceThreshold = FP.One;
		var weld = JointOperations.CreateWeldJoint(weak);
		var receiver = W.RegisterEventReceiver<JointEvent>();
		var events = 0;
		for (var tick = 0; tick < 3; tick++) {
			Step(1);
			foreach (var jointEvent in receiver) {
				if (jointEvent.Value.Joint == weld.GID) {
					events++;
				}
			}
		}
		Check($"a loaded joint past its force threshold sends joint events ({events})", events > 0);
		Shutdown();
	}
}
