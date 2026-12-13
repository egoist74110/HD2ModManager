using System.Text.Json;
using HD2ModCore.Ias;
using Xunit;

namespace HD2ModCore.Tests;

public sealed class IasReadyMaterialsTests
{
	[Fact]
	public void CombineKeepsSameNamedPatchesWithTheirOwnSidecarsInIncludeOrder()
	{
		var root = Directory.CreateTempSubdirectory();
		try
		{
			const string name = "123456789abcdef0.patch_0";
			var model = root.CreateSubdirectory("model");
			var materials = root.CreateSubdirectory("materials");
			File.WriteAllText(Path.Combine(model.FullName, "manifest.json"), """{"Options":[{"Include":["Data"]}]}""");
			File.WriteAllText(Path.Combine(materials.FullName, "manifest.json"),
				"""{"Options":[{"Include":["B/Data","A/Data","B"]}]}""");
			foreach (var part in new[] { "A", "B" })
			{
				var file = Path.Combine(materials.CreateSubdirectory(part + "/Data").FullName, name);
				File.WriteAllText(file, part);
				File.WriteAllText(file + ".gpu_resources", part + "-gpu");
				if (part == "B") File.WriteAllText(file + ".stream", "B-stream");
			}
			var target = IasReadyMaterials.Combine(model.FullName, materials.FullName, root.FullName, default);
			using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(target, "manifest.json")));
			var includes = manifest.RootElement.GetProperty("Options")[0].GetProperty("Include")
				.EnumerateArray().Select(value => value.GetString()!).ToArray();
			Assert.Equal(3, includes.Length);
			Assert.Equal("Data", includes[0]);
			var first = Path.Combine(target, includes[1], name);
			var second = Path.Combine(target, includes[2], name);
			Assert.Equal("B", File.ReadAllText(first));
			Assert.Equal("B-gpu", File.ReadAllText(first + ".gpu_resources"));
			Assert.Equal("B-stream", File.ReadAllText(first + ".stream"));
			Assert.Equal("A", File.ReadAllText(second));
			Assert.Equal("A-gpu", File.ReadAllText(second + ".gpu_resources"));
			Assert.False(File.Exists(second + ".stream"));
		}
		finally { root.Delete(true); }
	}
}
