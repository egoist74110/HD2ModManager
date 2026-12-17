using HD2SourceMigration.IasConversion;
using Xunit;

namespace HD2SourceMigration.Tests;

public class IasInstalledReplayTests
{
	[Fact]
	public async Task InstalledOutfitReplaysAllMotions()
	{
		if (Environment.GetEnvironmentVariable("HD2_IAS_REPLAY_OUTFIT") is not { } root) return;
		var game = Environment.GetEnvironmentVariable("HD2_IAS_COMPONENT_FIXTURE")!;
		var data = Environment.GetEnvironmentVariable("HD2_IAS_GAME_DATA");
		var output = Environment.GetEnvironmentVariable("HD2_IAS_REPLAY_OUTPUT");
		var files = Directory.GetFiles(root).Where(f => System.Text.RegularExpressions.Regex.IsMatch(f, @"\.patch_\d+$"));
		var parts = await IasStandardConverter.ReadOutfitAsync(files, default);
		var outfit = parts.First();
		Assert.True(outfit.IsOutfit, outfit.LayoutIssue);
		foreach (var motion in new[] { 0, 2, 3, 1 })
		{
			var scene = await IasStandardConverter.TestPhysicsAsync(outfit, motion, game, default, gameData: data);
			Assert.True(scene.Chains > 0);
			if (motion == 3) Assert.True(scene.HasWalkReference);
			using var writer = output == null ? null : new BinaryWriter(File.Open(Path.Combine(output, $"motion-{motion}.bin"), FileMode.CreateNew));
			writer?.Write(scene.Model.Meshes.Count);
			foreach (var mesh in scene.Model.Meshes)
			{
				writer?.Write(mesh.Points.Length);
				writer?.Write(mesh.Indices.Length);
				if (writer != null) foreach (var index in mesh.Indices) writer.Write(index);
			}
			for (var i = 0; i < scene.Count; i++)
			{
				var frame = scene.Frame(i, default);
				Assert.Equal(scene.Model.Meshes.Count, frame.Meshes.Count);
				foreach (var mesh in frame.Meshes)
				foreach (var v in mesh.Points)
				{
					if (!double.IsFinite(v.X) || !double.IsFinite(v.Y) || !double.IsFinite(v.Z))
						throw new InvalidDataException($"动作 {motion} 第 {i} 帧坐标无效。");
					writer?.Write((float)v.X);
					writer?.Write((float)v.Y);
					writer?.Write((float)v.Z);
				}
			}
		}
	}
}
