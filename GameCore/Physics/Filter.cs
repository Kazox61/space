namespace Space.GameCore;

/// <summary>
/// Used to filter collision on shapes. Affects shape-vs-shape collision and shape-versus-query
/// collision (such as ray casts).
/// </summary>
public struct Filter {
	/// <summary>
	/// The collision category bits. Normally you would just set one bit, representing your
	/// application's object types (e.g. Static = 1, Dynamic = 2, Debris = 4, Player = 8, ...).
	/// </summary>
	public ulong CategoryBits;

	/// <summary>
	/// The collision mask bits. States the categories that this shape would accept for collision.
	/// </summary>
	public ulong MaskBits;

	/// <summary>
	/// Collision groups allow a certain group of objects to never collide (negative) or always
	/// collide (positive). A group index of zero has no effect. Non-zero group filtering always
	/// wins against the mask bits.
	/// </summary>
	public int GroupIndex;

	public static Filter Default => new() {
		CategoryBits = ulong.MaxValue,
		MaskBits = ulong.MaxValue,
		GroupIndex = 0,
	};

	/// <summary>Category of a character's trigger capsule (a sensor reaching its feet); it only pairs with <see cref="TriggerCategory"/>.</summary>
	public const ulong CharacterTriggerCategory = 1ul << 62;

	/// <summary>Category of trigger sensors such as pressure plates; they only pair with <see cref="CharacterTriggerCategory"/>.</summary>
	public const ulong TriggerCategory = 1ul << 61;

	/// <summary>A character's trigger capsule: touches triggers, but no other character.</summary>
	public static Filter CharacterTrigger => new() { CategoryBits = CharacterTriggerCategory, MaskBits = TriggerCategory };

	/// <summary>A trigger sensor: touched by character trigger capsules, but no other trigger.</summary>
	public static Filter Trigger => new() { CategoryBits = TriggerCategory, MaskBits = CharacterTriggerCategory };

	/// <summary>
	/// A negative group index unique to one player's input channel, so a player's own shapes (once
	/// they have any) and their own projectiles never collide with each other -- see
	/// <see cref="ShouldCollide"/>: equal negative group indices always skip collision, regardless of
	/// category/mask bits. Shifted by 1 so channel 0 doesn't produce the no-op GroupIndex 0.
	/// </summary>
	public static int SelfGroup(ushort inputChannel) => -(inputChannel + 1);

	/// <summary>Should two shapes with these filters collide?</summary>
	public static bool ShouldCollide(Filter filterA, Filter filterB) {
		if (filterA.GroupIndex == filterB.GroupIndex && filterA.GroupIndex != 0) {
			return filterA.GroupIndex > 0;
		}

		return (filterA.MaskBits & filterB.CategoryBits) != 0 && (filterA.CategoryBits & filterB.MaskBits) != 0;
	}
}
