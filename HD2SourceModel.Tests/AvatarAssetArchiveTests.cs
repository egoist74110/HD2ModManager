using System.Formats.Tar;
using System.IO.Compression;
using System.Text;

namespace HD2SourceModel.Tests;

public sealed class AvatarAssetArchiveTests
{
	[Theory]
	[InlineData(1, true)]
	[InlineData(0, false)]
	[InlineData(2, false)]
	public void ReadsExplicitOneByteDoubleSidedFlag(int flag, bool expected)
	{
		var material = new Assimp.Material();
		Assert.False(AvatarAssetArchive.IsDoubleSided(material));
		material.AddProperty(new Assimp.MaterialProperty("$mat.twosided", new byte[] { (byte)flag }));
		Assert.Equal(expected, AvatarAssetArchive.IsDoubleSided(material));
	}

	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	public void StandaloneFbxImportsSkinAndBindsIsolatedUnweightedVerticesToMeshOwner(int unweighted)
	{
		string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".fbx");
		try
		{
			File.WriteAllBytes(path, Fbx("Hips", unweighted));
			using var archive = SourceAssetArchive.OpenEmbeddedCharacter(path);
			var character = archive.Character;
			var hips = Assert.Single(character.Model.Bones, b => b.Name == "ValveBiped.Bip01_Pelvis");
			var owner = Assert.Single(character.Model.Bones, b => b.OriginalName == "Mesh");
			Assert.Equal(24, character.Geometry.Vertices.Count);
			Assert.Equal(24 - unweighted, character.Geometry.Vertices.Count(v => v.Weight0.BoneIndex == hips.Index));
			Assert.Equal(unweighted, character.Geometry.Vertices.Count(v => v.Weight0 == new SourceVertexWeight(owner.Index, 1)));
			Assert.Equal(unweighted > 0, character.Model.Diagnostics.Any(d => d.Code == "AVATAR_UNWEIGHTED_VERTICES"));

			File.WriteAllBytes(path, Fbx("Hips", 3));
			var error = Assert.Throws<InvalidDataException>(() => SourceAssetArchive.OpenEmbeddedCharacter(path));
			Assert.Contains("3/24", error.Message);
		}
		finally { File.Delete(path); }
	}

	[Fact]
	public void UnityPackageReadsPathnamesBeforeAssetsAndUsesFbxMeta()
	{
		using var buffer = new MemoryStream();
		using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
		using (var tar = new TarWriter(gzip))
		{
			var model = Guid.NewGuid().ToString("N");
			var unrelated = Guid.NewGuid().ToString("N");
			var texture = Guid.NewGuid().ToString("N");
			Write(model, "asset", Fbx("CustomJoint", 0));
			Write(model, "asset.meta", "- boneName: CustomJoint\n  humanName: Hips\n"u8.ToArray());
			// This asset exceeds the retained-item limit but should only be streamed past.
			using (var oversizedScene = new ZeroFilledStream(257L << 20))
				tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, $"{unrelated}/asset") { DataStream = oversizedScene });
			Write(texture, "asset", [4, 5, 6]);
			Write(model, "pathname", Encoding.UTF8.GetPreamble().Concat("Assets/Model.fbx\r\nignored"u8.ToArray()).ToArray());
			Write(unrelated, "pathname", "Assets/Scene.unity"u8.ToArray());
			Write(texture, "pathname", "Assets/Albedo.PNG\n"u8.ToArray());

			void Write(string guid, string kind, byte[] data)
			{
				using var stream = new MemoryStream(data);
				tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, $"{guid}/{kind}") { DataStream = stream });
			}
		}

		var bytes = buffer.ToArray();
		var package = AvatarPackage.ReadUnity(() => new MemoryStream(bytes, writable: false));
		Assert.Equal(new[] { "Assets/Albedo.PNG", "Assets/Model.fbx", "Assets/Model.fbx.meta" }, package.Paths.Order());
		Assert.Equal(new byte[] { 4, 5, 6 }, package.Read("Assets/Albedo.PNG"));
		string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".unitypackage");
		try
		{
			File.WriteAllBytes(path, bytes);
			using var archive = Assert.IsType<AvatarAssetArchive>(SourceAssetArchive.OpenEmbeddedCharacter(path));
			Assert.Equal("Assets/Model.fbx", archive.ModelPath);
			var hips = Assert.Single(archive.Character.Model.Bones, b => b.Name == "ValveBiped.Bip01_Pelvis");
			Assert.Equal("CustomJoint", hips.OriginalName);
			Assert.All(archive.Character.Geometry.Vertices, v => Assert.Equal(new SourceVertexWeight(hips.Index, 1), v.Weight0));
		}
		finally { File.Delete(path); }
	}

	[Theory]
	[InlineData("-0.000000000002", true)]
	[InlineData("-0.01", false)]
	public void RoundingNoiseWeightsAreIgnoredAndRealNegativesAreRejected(string weight, bool accepted)
	{
		string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".fbx");
		try
		{
			File.WriteAllBytes(path, Fbx("Hips", 0, weight));
			if (!accepted)
			{
				Assert.Throws<InvalidDataException>(() => SourceAssetArchive.OpenEmbeddedCharacter(path));
				return;
			}
			using var archive = SourceAssetArchive.OpenEmbeddedCharacter(path);
			Assert.Equal(24, archive.Character.Geometry.Vertices.Count);
		}
		finally { File.Delete(path); }
	}

	[Fact]
	public void UnityPackageSkipsPropsAndOpensTheChosenCharacter()
	{
		using var buffer = new MemoryStream();
		using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
		using (var tar = new TarWriter(gzip))
		{
			Add("Assets/Body.fbx", Fbx("Hips", 0), "- boneName: Hips\n  humanName: Hips\n");
			Add("Assets/Dressed.fbx", Fbx("Hips", 0), "- boneName: Hips\n  humanName: Hips\n");
			Add("Assets/Sofa.fbx", Fbx("Seat", 0), "humanDescription:\n");

			void Add(string name, byte[] model, string meta)
			{
				var guid = Guid.NewGuid().ToString("N");
				foreach (var (kind, data) in new[] { ("pathname", Encoding.UTF8.GetBytes(name)), ("asset", model),
					("asset.meta", Encoding.UTF8.GetBytes(meta)) })
				{
					using var stream = new MemoryStream(data);
					tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, $"{guid}/{kind}") { DataStream = stream });
				}
			}
		}

		string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".unitypackage");
		try
		{
			File.WriteAllBytes(path, buffer.ToArray());
			Assert.Equal(new[] { "Assets/Body.fbx", "Assets/Dressed.fbx" }, SourceAssetArchive.ListAvatarModels(path));
			var error = Assert.Throws<InvalidDataException>(() => SourceAssetArchive.OpenEmbeddedCharacter(path));
			Assert.Contains("2 个", error.Message);
			using var archive = Assert.IsType<AvatarAssetArchive>(SourceAssetArchive.OpenEmbeddedCharacter(path, "Assets/Dressed.fbx"));
			Assert.Equal("Assets/Dressed.fbx", archive.ModelPath);
		}
		finally { File.Delete(path); }
	}

	[Fact]
	public void UnityMaterialAssignmentSuppliesTheBaseTextureAndTint()
	{
		string model = Guid.NewGuid().ToString("N"), material = Guid.NewGuid().ToString("N"), texture = Guid.NewGuid().ToString("N");
		using var bitmap = new SkiaSharp.SKBitmap(2, 2);
		bitmap.Erase(new SkiaSharp.SKColor(200, 100, 40));
		using var png = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
		var fbx = Encoding.UTF8.GetString(Fbx("Hips", 0))
			.Replace("PolygonVertexIndex:", "LayerElementMaterial: 0 {\n MappingInformationType: \"AllSame\"\n ReferenceInformationType: \"IndexToDirect\"\n Materials: *1 { a: 0 }\n }\n Layer: 0 {\n LayerElement: {\n Type: \"LayerElementMaterial\"\n TypedIndex: 0\n }\n }\n PolygonVertexIndex:")
			.Replace("Deformer: 4,","Material: 6, \"Material::Skin_body\", \"\" {\n Version: 102\n }\n Deformer: 4,")
			.Replace("C: \"OO\",2,0", "C: \"OO\",2,0\n C: \"OO\",6,2");
		using var buffer = new MemoryStream();
		using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
		using (var tar = new TarWriter(gzip))
		{
			Add(model, "Assets/Model.fbx", Encoding.UTF8.GetBytes(fbx),
				$"externalObjects:\n  - first:\n      type: UnityEngine:Material\n      assembly: UnityEngine.CoreModule\n      name: Skin_body\n    second: {{fileID: 2100000, guid: {material}, type: 2}}\n");
			Add(material, "Assets/Skin.mat", Encoding.UTF8.GetBytes(
				$"    - _MainTex:\n        m_Texture: {{fileID: 2800000, guid: {texture}, type: 3}}\n    - _Color: {{r: 0.5, g: 1, b: 1, a: 1}}\n"), "");
			Add(texture, "Assets/Unrelated name.png", png.ToArray(), "");

			void Add(string guid, string name, byte[] data, string meta)
			{
				foreach (var (kind, bytes) in new[] { ("pathname", Encoding.UTF8.GetBytes(name)), ("asset", data),
					("asset.meta", Encoding.UTF8.GetBytes(meta)) })
				{
					using var stream = new MemoryStream(bytes);
					tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, $"{guid}/{kind}") { DataStream = stream });
				}
			}
		}

		string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".unitypackage");
		try
		{
			File.WriteAllBytes(path, buffer.ToArray());
			using var archive = Assert.IsType<AvatarAssetArchive>(SourceAssetArchive.OpenEmbeddedCharacter(path));
			var entry = Assert.Single(archive.WithExtension("vtf"));
			var image = Assert.IsType<SourceBaseImage>(archive.ReadOriginalBaseImage(entry.FileName));
			Assert.Equal("Assets/Unrelated name.png", image.Name);
			Assert.Equal(new byte[] { 200, 100, 40, 255 }, image.Rgba.Take(4));
			// The tint is applied to the converted texture, not to the untouched original.
			var vtf = archive.Read(entry);
			Assert.Equal(new byte[] { 100, 100, 40, 255 }, vtf.Skip(64).Take(4));
		}
		finally { File.Delete(path); }
	}

	[Theory]
	[InlineData("m_IsActive", "GameObject->", "")]
	[InlineData("m_Enabled", "SkinnedMeshRenderer->", "/SkinnedMeshRenderer")]
	public void MeshSwitchedOffByThePrefabBecomesAnOffSwitch(string property, string type, string component)
	{
		Assert.Equal(unchecked((long)0xEF46DB3751D8E999), AvatarAssetArchive.UnityFileId(""));
		string model = Guid.NewGuid().ToString("N"), prefab = Guid.NewGuid().ToString("N");
		var fbx = Fbx("Hips", 0);
		var plain = Read(null);
		var mesh = Assert.Single(plain.Geometry.Parts).BodyPart;
		Assert.Empty(plain.Model.VisibilityOptions);
		long id = AvatarAssetArchive.UnityFileId($"Type:{type}//RootNode/root/{mesh}{component}0");
		long joint = AvatarAssetArchive.UnityFileId("Type:Transform->//RootNode/root/Hips/Transform0");
		var character = Read(
			// A collider and a dynamic bone on the joint, and one that points at a model the package lacks.
			$"--- !u!4 &11 stripped\nTransform:\n  m_CorrespondingSourceObject: {{fileID: {joint}, guid: {model}, type: 3}}\n" +
			$"--- !u!4 &12 stripped\nTransform:\n  m_CorrespondingSourceObject: {{fileID: {joint}, guid: {prefab}, type: 3}}\n" +
			"--- !u!114 &21\nMonoBehaviour:\n  m_Enabled: 1\n  rootTransform: {fileID: 11}\n  shapeType: 1\n  insideBounds: 0\n" +
			"  radius: 0.05\n  height: 0.3\n  position: {x: 0, y: 0.1, z: 0}\n  rotation: {x: 0, y: 0, z: 0, w: 1}\n" +
			"--- !u!114 &22\nMonoBehaviour:\n  m_Enabled: 1\n  rootTransform: {fileID: 11}\n  pull: 0.2\n  spring: 0.6\n  gravity: 0.5\n  limitType: 1\n  maxAngleX: 60\n" +
			"--- !u!114 &23\nMonoBehaviour:\n  m_Enabled: 1\n  rootTransform: {fileID: 12}\n  pull: 0.2\n  spring: 0.6\n" +
			"--- !u!1001 &31\nPrefabInstance:\n" +
			$"  m_Modification:\n    m_Modifications:\n    - target: {{fileID: {id}, guid: {model}, type: 3}}\n" +
			$"      propertyPath: {property}\n      value: 0\n  m_SourcePrefab: {{fileID: 100100000, guid: {model}, type: 3}}\n");
		var option = Assert.Single(character.Model.VisibilityOptions);
		Assert.Equal(mesh, option.Name);
		Assert.False(option.DefaultEnabled);
		Assert.Equal(character.Geometry.Triangles.Select(t => t.MaterialIndex).Distinct(), option.Materials);
		var spring = Assert.Single(character.Model.SpringChains);
		Assert.Equal("Hips", character.Model.Bones[spring.Root].OriginalName);
		Assert.Equal((.2, .6, .5, Math.PI / 3), (spring.Pull, spring.Spring, spring.Gravity, spring.Limit!.Value));
		var collider = Assert.Single(character.Model.SpringColliders);
		Assert.Equal(.05 / 0.0254, collider.Radius, 3);
		Assert.Equal(.2 / 0.0254, (collider.End - collider.Start).Length, 3);
		Assert.Contains(character.Model.Diagnostics, d => d.Code == "AVATAR_SPRINGS_READ" && d.Message.Contains("1 项"));

		SourceCharacter Read(string? prefabText)
		{
			var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".unitypackage");
			using (var file = File.Create(path))
			using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
			using (var tar = new TarWriter(gzip))
			{
				Add(tar, model, "Assets/Model.fbx", fbx);
				if (prefabText is not null) Add(tar, prefab, "Assets/Model.prefab", Encoding.UTF8.GetBytes(prefabText));
			}
			try
			{
				using var archive = SourceAssetArchive.Open(path);
				return SourceAssetArchive.ReadCharacter(archive, path).Item1;
			}
			finally { File.Delete(path); }

			static void Add(TarWriter tar, string guid, string name, byte[] data)
			{
				foreach (var (kind, bytes) in new[] { ("pathname", Encoding.UTF8.GetBytes(name)), ("asset", data) })
				{
					using var stream = new MemoryStream(bytes);
					tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, $"{guid}/{kind}") { DataStream = stream });
				}
			}
		}
	}

	[Theory]
	[InlineData("""{"nodes":[]}""", "extensions")]
	[InlineData("""{"extensions":{} }""", "nodes")]
	[InlineData("""{"nodes":[],"extensions":{"VRMC_vrm":{}}}""", "VRMC_vrm.humanoid")]
	[InlineData("""{"nodes":[],"extensions":{"VRM":{"humanoid":{}}}}""", "VRM.humanoid.humanBones")]
	[InlineData("""{"nodes":[],"extensions":{"VRMC_vrm":{"humanoid":{"humanBones":{"hips":{}}}}}}""", "humanBones[hips].node")]
	[InlineData("""{"nodes":[],"extensions":{"VRM":{"humanoid":{"humanBones":[{"node":0}]}}}}""", "humanBones[0].bone")]
	[InlineData("""{"nodes":[{}],"extensions":{"VRM":{"humanoid":{"humanBones":[{"node":0,"bone":"hips"}]}}}}""", "nodes[0].name")]
	public void MissingVrmFieldIdentifiesItsPath(string json, string field)
	{
		using var document = System.Text.Json.JsonDocument.Parse(json);
		var bytes = GlbAssetArchiveTests.BuildGlb(document.RootElement, []);
		var error = Assert.Throws<InvalidDataException>(() => AvatarHumanoid.ReadRoles("model.vrm", bytes, new(), out _));
		Assert.Contains(field, error.Message);
	}

	private static byte[] Fbx(string joint, int unweighted, string firstWeight = "1")
	{
		const int vertices = 24;
		const string identity = "1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1";
		var points = string.Join(",", Enumerable.Range(0, vertices)
			.Select(i => $"{i / 3 * 2 + (i % 3 == 1 ? 1 : 0)},{(i % 3 == 2 ? 1 : 0)},0"));
		var polygons = string.Join(",", Enumerable.Range(0, vertices).Select(i => i % 3 == 2 ? -i - 1 : i));
		var indexes = string.Join(",", Enumerable.Range(0, vertices - unweighted));
		var weights = string.Join(",", Enumerable.Repeat("1", vertices - unweighted - 1).Prepend(firstWeight));
		return Encoding.UTF8.GetBytes($$"""
			; FBX 7.4.0 project file
			FBXHeaderExtension:  {
				FBXHeaderVersion: 1003
				FBXVersion: 7400
			}
			GlobalSettings:  {
				Properties70:  {
					P: "UnitScaleFactor", "double", "Number", "",100
				}
			}
			Objects:  {
				Geometry: 1, "Geometry::Mesh", "Mesh" {
					Vertices: *72 { a: {{points}} }
					PolygonVertexIndex: *24 { a: {{polygons}} }
				}
				Model: 2, "Model::Mesh", "Mesh" {
					Version: 232
				}
				Model: 3, "Model::{{joint}}", "LimbNode" {
					Version: 232
				}
				Deformer: 4, "Deformer::Skin", "Skin" {
					Version: 101
				}
				Deformer: 5, "SubDeformer::Cluster", "Cluster" {
					Version: 100
					Indexes: *{{vertices - unweighted}} { a: {{indexes}} }
					Weights: *{{vertices - unweighted}} { a: {{weights}} }
					Transform: *16 { a: {{identity}} }
					TransformLink: *16 { a: {{identity}} }
				}
			}
			Connections:  {
				C: "OO",1,2
				C: "OO",2,0
				C: "OO",3,0
				C: "OO",4,1
				C: "OO",5,4
				C: "OO",3,5
			}
			""");
	}

	private sealed class ZeroFilledStream(long length) : Stream
	{
		public override bool CanRead => true;
		public override bool CanSeek => true;
		public override bool CanWrite => false;
		public override long Length => length;
		public override long Position { get; set; }

		public override int Read(byte[] buffer, int offset, int count)
		{
			int read = (int)Math.Min(count, Length - Position);
			buffer.AsSpan(offset, read).Clear();
			Position += read;
			return read;
		}

		public override long Seek(long offset, SeekOrigin origin) =>
			Position = offset + (origin switch
			{
				SeekOrigin.Begin => 0,
				SeekOrigin.Current => Position,
				SeekOrigin.End => Length,
				_ => throw new ArgumentOutOfRangeException(nameof(origin))
			});
		public override void Flush() { }
		public override void SetLength(long value) => throw new NotSupportedException();
		public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
	}

	[Fact]
	public void CentreSkirtChainFollowsTheSideThatAlreadyDrivesThePanel()
	{
		var thigh = new AvatarAssetArchive.Panel(1, 2, System.Numerics.Vector3.UnitX, -System.Numerics.Vector3.UnitX);
		var panels = new Dictionary<int, AvatarAssetArchive.Panel>
		{
			[8] = thigh,
			[9] = thigh with { AnchorSide = -1 },
		};
		var result = AvatarAssetArchive.ResolvePanelWeights([new(8, .9f), new(9, .1f)],
			System.Numerics.Vector3.UnitX, panels);
		Assert.Contains(new SourceVertexWeight(2, .9f), result);
		Assert.Contains(new SourceVertexWeight(9, .1f), result);
		Assert.DoesNotContain(result, w => w.BoneIndex == 1);
	}
	[Fact]
	public void ZippedVrmUsesAuthoredJointRolesAndInverseBind()
	{
		using var buffer = new MemoryStream();
		using var writer = new BinaryWriter(buffer);
		foreach (float p in new float[] { 0,0,0, 1,0,0, 0,1,0 }) writer.Write(p);
		writer.Write(new byte[12]);
		for (int i = 0; i < 3; i++) foreach (float w in new float[] { 1,0,0,0 }) writer.Write(w);
		foreach (float m in new float[] { 1,0,0,0, 0,1,0,0, 0,0,1,0, -1,0,0,1 }) writer.Write(m);
		var bytes = GlbAssetArchiveTests.BuildGlb(new
		{
			asset = new { version = "2.0" }, scene = 0, scenes = new[] { new { nodes = new[] { 0,1 } } },
			nodes = new object[] { new { name = "skin", mesh = 0, skin = 0 }, new { name = "arbitrary", translation = new[] { 2,0,0 } } },
			extensions = new { VRM = new { humanoid = new { humanBones = new[] { new { bone = "hips", node = 1 } } } } },
			skins = new[] { new { joints = new[] { 1 }, inverseBindMatrices = 3 } },
			meshes = new[] { new { primitives = new[] { new { attributes = new { POSITION = 0, JOINTS_0 = 1, WEIGHTS_0 = 2 } } } } },
			buffers = new[] { new { byteLength = buffer.Length } },
			bufferViews = new[] { (0,36), (36,12), (48,48), (96,64) }.Select(p => new { buffer = 0, byteOffset = p.Item1, byteLength = p.Item2 }),
			accessors = new[] { (0,5126,3,"VEC3"),(1,5121,3,"VEC4"),(2,5126,3,"VEC4"),(3,5126,1,"MAT4") }
				.Select(a => new { bufferView = a.Item1, componentType = a.Item2, count = a.Item3, type = a.Item4 })
		}, buffer.ToArray());
		string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".zip");
		try
		{
			using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
			using (var stream = zip.CreateEntry("avatar/avatar.vrm").Open()) stream.Write(bytes);
			Assert.True(SourceAssetArchive.IsSupportedPath(path));
			using var archive = SourceAssetArchive.Open(path);
			var (character, modelPath, _, _) = SourceAssetArchive.ReadCharacter(archive, path);
			Assert.Equal("avatar/avatar.vrm", modelPath);
			var pelvis = Assert.Single(character.Model.Bones, b => b.Name == "ValveBiped.Bip01_Pelvis");
			Assert.Equal("arbitrary", pelvis.OriginalName);
			Assert.Equal(2 / 0.0254, pelvis.WorldOrigin.X, 4);
			Assert.Equal(1 / 0.0254, character.Geometry.Vertices.Min(v => v.Position.X), 4);
			Assert.All(character.Geometry.Vertices, v => Assert.Equal(new SourceVertexWeight(pelvis.Index, 1), Assert.Single(v.Influences())));
		}
		finally { File.Delete(path); }
	}
}
