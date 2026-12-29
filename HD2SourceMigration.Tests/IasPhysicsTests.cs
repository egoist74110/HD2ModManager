using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using HD2ModAdaptation.PatchReconstruction;
using HD2SourceMigration.IasConversion;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class IasPhysicsTests
{
	[Fact]
	public void ReadsSampleHeadAndBodyWhenFixtureDirectoryIsProvided()
	{
		var directory = Environment.GetEnvironmentVariable("HD2_IAS_PHYSICS_FIXTURES");
		if (string.IsNullOrWhiteSpace(directory))
			return;
		var fixtures = Directory.EnumerateFiles(directory, "*.hd2phys")
			.Select(path => IasPhysicsReader.Read(File.ReadAllBytes(path))).ToDictionary(source => source.UnitId);
		Assert.Equal(2, fixtures.Count);
		AssertCounts(fixtures[0x1c0c131d96ecbb19], 41, 234);
		AssertCounts(fixtures[0x1a7498ba25211a65], 15, 62);

		static void AssertCounts(IasPhysicsSource source, int chains, int simulated)
		{
			Assert.Equal(chains, source.Chains.Count);
			Assert.Equal(simulated, source.Chains.Sum(chain => chain.Joints.Count - 1));
		}
	}

	[Fact]
	public void ReadsOneDriverAndOneSimulatedJointAndChecksCrc()
	{
		var bytes = Fixture();
		var source = IasPhysicsReader.Read(bytes);
		Assert.Equal(41ul, source.UnitId);
		var chain = Assert.Single(source.Chains);
		Assert.Equal("Back.001", chain.Name);
		Assert.Equal(new Vec3(0, 0, -4), chain.Gravity);
		Assert.Equal("head", chain.Joints[0].Name);
		Assert.False(chain.RootSwing);
		Assert.Equal(IasLimit.Cone, chain.Joints[1].Limit);
		Assert.Equal(0.025f, chain.Joints[1].Radius);
		bytes[^1] ^= 1;
		Assert.Throws<InvalidDataException>(() => IasPhysicsReader.Read(bytes));
	}

	[Fact]
	public void ReadsRootSwingFlagFromThePhysicalChain()
	{
		var bytes = Fixture();
		BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(80 + 112), 4);
		BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20), IasRigReader.Crc32(bytes.AsSpan(80)));
		Assert.True(Assert.Single(IasPhysicsReader.Read(bytes).Chains).RootSwing);
	}

	[Theory]
	[InlineData(1 << 13, 1 | 1 << 8, true)]
	[InlineData(0, 1 | 1 << 8, false)] // The range needs its feature bit.
	[InlineData(1 << 13, 1 | 2 << 8, false)] // Longer than the chain.
	[InlineData(1 << 13, 1 << 8, false)] // Segments count from one.
	public void ReadsCollidingSegments(uint features, uint range, bool valid)
	{
		var bytes = Fixture();
		BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(72), features);
		BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(80 + 116), range);
		BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20), IasRigReader.Crc32(bytes.AsSpan(80)));
		if (valid)
			Assert.True(Assert.Single(IasPhysicsReader.Read(bytes).Chains).SegmentContacts);
		else
			Assert.Throws<InvalidDataException>(() => IasPhysicsReader.Read(bytes));
	}

	[Fact]
	public void ReadsDualEndpointColliderAndChainLayer()
	{
		var bytes = Fixture();
		var offset = bytes.Length;
		Array.Resize(ref bytes, offset + 188);
		const uint layer = 1u << 29;
		BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), bytes.Length);
		BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(56), 1);
		BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(184), layer);
		BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(188), layer);
		"body"u8.CopyTo(bytes.AsSpan(offset));
		"head"u8.CopyTo(bytes.AsSpan(offset + 64));
		BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 140), 1);
		BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 144), layer);
		BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 148), layer);
		BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 152), 4);
		BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset + 180), 0.12f);
		BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 184), 2);
		BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20), IasRigReader.Crc32(bytes.AsSpan(80)));
		var source = IasPhysicsReader.Read(bytes);
		var chain = Assert.Single(source.Chains);
		var collider = Assert.Single(source.Colliders);
		Assert.Equal("head", collider.Bone);
		Assert.Equal(0, collider.Slot);
		Assert.Equal(1, collider.SlotB);
		Assert.Equal(0.12f, collider.Radius);
		Assert.Equal(layer, chain.GroupMask & collider.CollisionMask);
		Assert.Equal(layer, chain.CollisionMask & collider.GroupMask);
	}

	[Fact]
	public void ReadsGeneratedCompanionsWhenFixtureDirectoryIsProvided()
	{
		var directory = Environment.GetEnvironmentVariable("HD2_IAS_AUTO_PHYSICS_PACKAGES");
		if (string.IsNullOrWhiteSpace(directory)) return;
		var paths = Directory.GetFiles(directory, "IAS_Companion.hd2irpack.zip", SearchOption.AllDirectories);
		Assert.NotEmpty(paths);
		foreach (var path in paths)
		{
			using var zip = ZipFile.OpenRead(path);
			var profiles = new Dictionary<ulong, IasRigProfile>();
			foreach (var entry in zip.Entries.Where(entry => entry.Name.EndsWith(".rigbin", StringComparison.Ordinal)
				&& !entry.Name.Contains(".requires-shared-", StringComparison.Ordinal)))
			{
				using var stream = entry.Open();
				foreach (var (id, profile) in IasRigReader.Read(stream))
					profiles.Add(id, profile);
			}
			var physics = zip.Entries.Where(entry => entry.Name.EndsWith(".hd2phys", StringComparison.Ordinal)).ToArray();
			Assert.NotEmpty(physics);
			foreach (var entry in physics)
			{
				using var stream = entry.Open();
				using var data = new MemoryStream();
				stream.CopyTo(data);
				var source = IasPhysicsReader.Read(data.ToArray());
				var profile = profiles[source.UnitId];
				var slots = profile.Nodes.ToDictionary(node => node.Slot);
				foreach (var chain in source.Chains)
				{
					foreach (var joint in chain.Joints) Assert.Equal(joint.Name, slots[joint.Slot].Name);
					foreach (var (parent, child) in chain.Joints.Zip(chain.Joints.Skip(1)))
						Assert.Equal(parent.Name, profile.Nodes[slots[child.Slot].Parent].Name);
					Assert.Contains(source.Colliders, shape => (shape.GroupMask & chain.CollisionMask) != 0 &&
						(shape.CollisionMask & chain.GroupMask) != 0);
				}
				foreach (var collider in source.Colliders)
				{
					Assert.Equal(collider.Bone, slots[collider.Slot].Name);
					if (collider.SlotB is { } b) Assert.Contains(b, slots.Keys);
				}
			}
		}
	}

	[Fact]
	public void ConvertsToMasterSpringRigUnitsAndFlags()
	{
		var joint = new IasPhysicsJoint("Bang_R", 11, .025f, IasLimit.Cone, .5f, 0, 2, 1);
		var chain = new IasPhysicsChain("Bang_R", 6, .5f, new(0, 0, -4), [joint]);
		var spring = IasPhysicsMigration.ConvertParameters(chain, joint, 1f / 120, .2f);
		Assert.Equal(12, spring.YawStiffness);
		Assert.Equal(.2, spring.Length * .01905, 6);
		Assert.Equal(4, spring.TipMass * .01905, 5);
		Assert.Equal(.5, spring.AngleLimit);
		Assert.Equal(SourceJiggleBone.Flexible | SourceJiggleBone.LengthConstrained | SourceJiggleBone.AngleConstrained,
			spring.Flags);
	}

	[Fact]
	public void CarriesWindAndJointOverridesAndRejectsUnknownReferenceModes()
	{
		var bytes = Fixture();
		Array.Resize(ref bytes, bytes.Length + 16);
		BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), bytes.Length);
		BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(72), 1024);
		BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(80 + 92), 3);
		BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(bytes.Length - 8), 1u << 31);
		Checksum();
		var chain = Assert.Single(IasPhysicsReader.Read(bytes).Chains);
		Assert.Equal(new Vec3(3, 0, 0), chain.Wind);
		Assert.Equal(1u << 31, chain.Joints[1].GroupMask);
		Assert.Equal(0u, chain.Joints[1].CollisionMask);
		bytes[364 + 128] = 4;
		Checksum();
		Assert.Throws<InvalidDataException>(() => IasPhysicsReader.Read(bytes));

		void Checksum() => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20), IasRigReader.Crc32(bytes.AsSpan(80)));
	}

	[Fact]
	public void PoseOnlyPackageBindsAnArbitrarilyNamedWeightedNode()
	{
		var id = Mat4.Identity;
		var profile = new IasRigProfile(["head"], [new("head", -1, 0, 0, 1, id), new("布_α", 0, -1, 1, 256, id)])
		{ PaletteSlots = 2, PoseDigest = new byte[32] };
		using var stream = new MemoryStream();
		using var w = new BinaryWriter(stream);
		w.Write("HD2POSE1"u8);
		foreach (var value in new[] { 1, 120, 0, 0, 1, 0 }) w.Write(value);
		w.Write(1ul);
		w.Write(profile.PoseDigest);
		foreach (var v in new float[] { 1,0,0,0,0,1,0,0,0,0,1,0 }) w.Write(v);
		foreach (var v in new[] { 0, 1, 0, -1, -1, 0 }) w.Write(v);
		w.Write(1f);
		foreach (var v in new float[] { 1,0,0,0,1,0,0,0 }) w.Write(v);
		for (var i = 0; i < 3; i++)
		{
			foreach (var v in new[] { 0, i, 2, 0 }) w.Write(v);
			foreach (var v in new float[] { -90,0,0,-20,90,0,0,20 }) w.Write(v);
		}
		var bytes = stream.ToArray();
		BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), bytes.Length);
		BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20), IasRigReader.Crc32(bytes.AsSpan(120)));
		var pose = IasPoseReader.Read(bytes, profile);
		Assert.Equal("布_α", Assert.Single(pose.Rules).Target);
		var migration = new IasPhysicsMigration(new(1, 1f / 60, []), 1, profile, profile, pose: pose);
		var target = new Hd2Rig([new(0, "head", 0, id)]);
		migration.Plan([target.Bones[0], new(1, "布_α", 0, id)], target, new Dictionary<int, int> { [0] = 0 });
		var hash = Assert.IsType<uint>(migration.WeightTarget(1));
		migration.KeepWeightedChains(new HashSet<uint> { hash }, 1);
		var program = migration.BuildProgram(target, 1, new HashSet<string>());
		Assert.True(program.HasValue);
		Assert.True(program.Value.Data.AsSpan().StartsWith("IASGRF01"u8));
		var equipment = migration.BuildProgram(target, 2, new HashSet<string>(), equipmentKey: "shared family");
		using var data = new BinaryReader(new MemoryStream(equipment!.Value.Data));
		Assert.Equal("IASGRF02"u8.ToArray(), data.ReadBytes(8));
		string ReadName() => System.Text.Encoding.UTF8.GetString(data.ReadBytes(data.ReadUInt16()));
		Assert.Equal("shared family", ReadName());
		Assert.Equal("0000000000000001", ReadName());
		Assert.Equal("0000000000000002", ReadName());
		bytes[40] ^= 1;
		Assert.Throws<InvalidDataException>(() => IasPoseReader.Read(bytes, profile));
	}

	[Fact]
	public void ExtendedPoseRuleOnASimulatedRootLeavesTheSpringInCharge()
	{
		var id = Mat4.Identity;
		var profile = new IasRigProfile(["root", "hips"], [new("root", -1, 0, 0, 1, id), new("hips", 0, 1, 1, 1, id),
			new("skirt", 1, -1, 2, 256, id), new("hem", 2, -1, 3, 256, id)])
		{ PaletteSlots = 4, PoseDigest = new byte[32] };
		var rule = Assert.Single(IasPoseReader.Read(Pose(2, 0, 0), profile).Rules);
		Assert.True(rule.MayDriveSimulated);
		Assert.Equal(("skirt", "hips", "root"), (rule.Target, rule.Primary.Bone, rule.Primary.Reference));
		Assert.Throws<InvalidDataException>(() => IasPoseReader.Read(Pose(2, 1, 0), profile));
		Assert.Throws<InvalidDataException>(() => IasPoseReader.Read(Pose(2, 0, 2), profile));

		IasPhysicsJoint Joint(string name, int slot) => new(name, slot, 0, IasLimit.None, 0, 0, 0, 0);
		var physics = new IasPhysicsSource(1, 1f / 60, [new("skirt", 0, 0, Vec3.Zero, [Joint("skirt", 2), Joint("hem", 3)]) { RootSwing = true }]);
		Assert.True(new IasPhysicsMigration(physics, 1, profile, profile, pose: IasPoseReader.Read(Pose(2, 0, 0), profile)).HasBones);
		Assert.Throws<InvalidDataException>(() =>
			new IasPhysicsMigration(physics, 1, profile, profile, pose: IasPoseReader.Read(Pose(1, 0, 0), profile)));

		byte[] Pose(int ruleVersion, int falloff, int interpolation)
		{
			using var stream = new MemoryStream();
			using var w = new BinaryWriter(stream);
			w.Write("HD2POSE2"u8);
			foreach (var value in new[] { 2, 120, 0, 0, 1, 0 }) w.Write(value);
			w.Write(1ul);
			w.Write(profile.PoseDigest);
			foreach (var v in new float[] { 1,0,0,0,0,1,0,0,0,0,1,0 }) w.Write(v);
			foreach (var v in new[] { 1, 2, 0, 0, -1, 0 }) w.Write(v);
			w.Write(1f);
			foreach (var v in new float[] { 1,0,0,0,1,0,0,0 }) w.Write(v);
			w.Write(ruleVersion);
			w.Write(falloff);
			for (var i = 0; i < 3; i++)
			{
				foreach (var v in new[] { 0, i, 2, interpolation }) w.Write(v);
				foreach (var v in new float[] { -30,0,0,30,30,0,0,-30 }) w.Write(v);
			}
			var bytes = stream.ToArray();
			BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), bytes.Length);
			BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20), IasRigReader.Crc32(bytes.AsSpan(120)));
			return bytes;
		}
	}

	[Fact]
	public void WeightedFixedDescendantRetainsItsNearestSpring()
	{
		var id = Mat4.Identity;
		var profile = new IasRigProfile(["head"], [
			new("head", -1, 0, 0, 1, id), new("動", 0, -1, 1, 256, id), new("末端", 1, -1, 2, 256, id)]);
		var chain = new IasPhysicsChain("作者任意名", 1, .5f, Vec3.Zero,
			[new("head", 0, 0, IasLimit.None, 0, 0, 1, 1), new("動", 1, 0, IasLimit.None, 0, 0, 1, 1)]);
		var migration = new IasPhysicsMigration(new(1, 1f / 60, [chain]), 1, profile, profile);
		var target = new Hd2Rig([new(0, "head", 0, id)]);
		migration.Plan(profile.Nodes.Select((n, i) => new Hd2RigBone(i, n.Name, n.Parent, n.World)).ToArray(),
			target, new Dictionary<int, int> { [0] = 0 });
		var helper = Assert.IsType<uint>(migration.WeightTarget(2));
		Assert.Equal(migration.WeightTarget(1), helper);
		migration.KeepWeightedChains(new HashSet<uint> { helper }, 1);
		Assert.True(migration.BuildProgram(target, 1, new HashSet<string>()).HasValue);
	}

	internal static async Task<HashSet<uint>> ReadSpringHashesAsync(string patch)
	{
		var container = await PhysBoneCarrier.TryReadContainerFromFileAsync(patch + ".gpu_resources");
		if (container is null)
			return [];
		const int record = 48;
		var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(container.AsSpan(record));
		Assert.Equal(PhysBoneCarrier.RigRecordName, Encoding.UTF8.GetString(container, record + 56, nameLength));
		var offset = checked((int)BinaryPrimitives.ReadUInt64LittleEndian(container.AsSpan(record + 4)));
		var length = checked((int)BinaryPrimitives.ReadUInt64LittleEndian(container.AsSpan(record + 12)));
		return ReadSpringHashes(container.AsSpan(offset, length));
	}

	private static HashSet<uint> ReadSpringHashes(ReadOnlySpan<byte> rig)
	{
		Assert.True(rig.StartsWith(PhysBoneSpringRig.Magic));
		Assert.Equal(PhysBoneSpringRig.Version, BinaryPrimitives.ReadUInt32LittleEndian(rig[8..]));
		var count = BinaryPrimitives.ReadInt32LittleEndian(rig[12..]);
		var nameTable = BinaryPrimitives.ReadInt32LittleEndian(rig[16..]);
		var size = BinaryPrimitives.ReadInt32LittleEndian(rig[24..]);
		var hashes = new HashSet<uint>();
		for (var i = 0; i < count; i++)
		{
			var record = rig[(32 + i * size)..];
			var name = rig[(nameTable + BinaryPrimitives.ReadInt32LittleEndian(record[8..]))..];
			var bone = Encoding.UTF8.GetString(name[..name.IndexOf((byte)0)]);
			Assert.StartsWith("jiggle_", bone, StringComparison.Ordinal);
			Assert.True(hashes.Add(Hd2NameHash.Of(bone)));
			Assert.InRange(BinaryPrimitives.ReadInt32LittleEndian(record[4..]), -1, i - 1);
			Assert.InRange(BinaryPrimitives.ReadUInt32LittleEndian(record[16..]), 0u, 127u);
		}
		Assert.NotEmpty(hashes);
		return hashes;
	}

	private static byte[] Fixture()
	{
		const int size = 80 + 120 + 2 * 164;
		using var stream = new MemoryStream(new byte[size]);
		using var writer = new BinaryWriter(stream);
		writer.Write("HD2PHY1\0"u8);
		foreach (var value in new[] { 1, 80, size, 0 }) writer.Write(value);
		writer.Write(41ul);
		writer.Write(0ul);
		foreach (var value in new[] { 2, 2, 1, 2, 0, 0, 0 }) writer.Write(value);
		writer.Write(1f / 120);
		stream.Position = 80;
		writer.Write("Back.001"u8);
		stream.Position = 144;
		writer.Write(0);
		writer.Write(2);
		writer.Write(6f);
		writer.Write(.4f);
		stream.Position = 168;
		writer.Write(-4f);
		stream.Position = 200;
		writer.Write("head"u8);
		stream.Position = 364;
		writer.Write("Back.001"u8);
		stream.Position = 436;
		writer.Write(1);
		writer.Write(.025f);
		writer.Write((int)IasLimit.Cone);
		writer.Write(.5f);
		stream.Position = 20;
		writer.Write(IasRigReader.Crc32(stream.ToArray().AsSpan(80)));
		return stream.ToArray();
	}
}
