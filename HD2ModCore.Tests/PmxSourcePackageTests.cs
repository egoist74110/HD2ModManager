using System.IO.Compression;
using System.Text;
using HD2ModCore.Ias;
using HD2ModCore.Infrastructure;
using HD2SourceModel;

namespace HD2ModCore.Tests;

public sealed class PmxSourcePackageTests
{
	[Fact]
	public async Task LooseModelsKeepReferencedTexturesAndAreDiscoveredByBothImportRoutes()
	{
		var root = Directory.CreateTempSubdirectory("pmx-source-test-").FullName;
		try
		{
			var modelFolder = Path.Combine(root, "角色");
			var textures = Path.Combine(modelFolder, "贴图");
			Directory.CreateDirectory(textures);
			var model = Path.Combine(modelFolder, "角色.pmx");
			using (var writer = new BinaryWriter(File.Create(model)))
			{
				writer.Write("PMX "u8);
				writer.Write(2f);
				writer.Write(new byte[] { 8, 1, 0, 1, 1, 1, 1, 1, 1 });
				for (int i = 0; i < 6; i++) writer.Write(0); // Four strings, vertices and faces.
				writer.Write(1);
				var reference = Encoding.UTF8.GetBytes("贴图\\底色.png");
				writer.Write(reference.Length);
				writer.Write(reference);
			}
			await File.WriteAllBytesAsync(Path.Combine(textures, "底色.png"), [1, 2, 3]);
			await File.WriteAllBytesAsync(Path.Combine(textures, "预览.png"), [4]);

			using var source = Assert.IsType<PmxSourcePackage>(await PmxSourcePackage.TryOpenAsync(root));
			Assert.Equal("角色/角色.pmx", Assert.Single(source.Models));
			AssertZip(source.ZipPath);

			using var workspace = new IasDropWorkspace();
			var drop = await workspace.InspectAsync(root, default);
			var staged = Assert.Single(drop.Sources);
			AssertZip(staged);
			Assert.Equal("角色/角色.pmx", Assert.Single(PmxAssetArchive.ListModels(staged)));

			var plan = await CoreServices.CreateModImportPlanner().PlanArchiveAsync(staged);
			Assert.Empty(plan.Items);
			Assert.Contains(plan.Diagnostics, diagnostic => diagnostic.Code == "ModelSourceOnly" && !diagnostic.IsBlocking);
			Assert.DoesNotContain(plan.Diagnostics, diagnostic => diagnostic.Code == "NoImportablePayload");
		}
		finally { Directory.Delete(root, recursive: true); }

		static void AssertZip(string path)
		{
			using var zip = ZipFile.OpenRead(path);
			Assert.Equal(["角色/角色.pmx", "角色/贴图/底色.png"], zip.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal));
		}
	}
}
