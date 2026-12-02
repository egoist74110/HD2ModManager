using System.Text;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceMigration.VpkConversion;

namespace HD2SourceMigration.Tests;

public sealed class UnitCustomizationRewriterTests
{
	[Fact]
	public void SameArmorSlotPreservesNativeRecordAndFollowingData()
	{
		// The reader exposes four strings. The game record also contains descriptors and padded strings.
		const int offset = 128;
		var slot = new UnitCustomizationInfo("Stocky", "Torso", "Light", "Undergarment");
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream);
		writer.Write(new byte[offset]);
		writer.Write(Enumerable.Repeat((byte)0xa1, 24).ToArray());
		var fields = new[] { slot.BodyType, slot.Slot, slot.Weight, slot.PieceType };
		for (var i = 0; i < fields.Length; i++)
		{
			var bytes = Encoding.UTF8.GetBytes(fields[i] + "\0");
			writer.Write(bytes.Length);
			writer.Write(bytes);
			if (i + 1 < fields.Length) writer.Write(Enumerable.Repeat((byte)0xb2, 12).ToArray());
		}
		writer.Write(0x12345678);
		var toc = stream.ToArray();
		var expected = toc.ToArray();
		var model = new UnitMeshModel(0, 0, 0, 0, offset, 0, 0, 0, 0, 0, slot, [], [], [], [], [], []);
		var diagnostics = new List<string>();

		var result = UnitCustomizationRewriter.Rewrite(model, toc, slot with { }, diagnostics);

		Assert.Empty(diagnostics);
		Assert.Equal(expected, result.TocData);
	}

	[Fact]
	public void RewriteShiftsHeaderOffsets0x44And0x48WhenRecordGrows()
	{
		const int offset = 128;
		var oldSlot = new UnitCustomizationInfo("Any", "Hip", "Light", "Armor");
		var newSlot = new UnitCustomizationInfo("Stocky", "LeftShoulder", "Medium", "Undergarment");
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream);
		writer.Write(new byte[offset]);
		writer.Write(new byte[24]);
		var fields = new[] { oldSlot.BodyType, oldSlot.Slot, oldSlot.Weight, oldSlot.PieceType };
		for (var i = 0; i < fields.Length; i++)
		{
			var bytes = Encoding.UTF8.GetBytes(fields[i] + "\0");
			writer.Write(bytes.Length);
			writer.Write(bytes);
			if (i + 1 < fields.Length) writer.Write(new byte[12]);
		}
		var afterRecord = (uint)stream.Position;
		writer.Write(new byte[32]);
		var toc = stream.ToArray();
		System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(toc.AsSpan(0x44, 4), afterRecord);
		System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(toc.AsSpan(0x48, 4), afterRecord + 16);
		var model = new UnitMeshModel(0, 0, 0, 0, offset, 0, 0, 0, 0, 0, oldSlot, [], [], [], [], [], []);
		var diagnostics = new List<string>();

		var result = UnitCustomizationRewriter.Rewrite(model, toc, newSlot, diagnostics);
		var delta = (uint)(result.TocData.Length - toc.Length);

		Assert.Empty(diagnostics);
		Assert.True(delta > 0);
		Assert.Equal(afterRecord + delta, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(result.TocData.AsSpan(0x44, 4)));
		Assert.Equal(afterRecord + 16 + delta, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(result.TocData.AsSpan(0x48, 4)));
	}
}
