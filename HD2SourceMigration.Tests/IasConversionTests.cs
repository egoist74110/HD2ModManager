using System.Text;
using System.Text.Json;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2ModAdaptation.PatchReconstruction.UnitMesh.Canonical;
using HD2SourceMigration.IasConversion;
using HD2SourceMigration.VpkConversion;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class IasConversionTests
{
	[Fact]
	public void SharedHelmetKeepsOneBodyVariantAndAllItsVisiblePieces()
	{
		(IasTargetSlot Slot, bool Hidden)[] parts =
		[
			(new(1, "torso", "Stocky", 0), false), (new(2, "torso", "Stocky", 1), false),
			(new(3, "torso", "Slim", 0), false), (new(4, "arms", "Any", 0), false),
			(new(5, "hips", "Stocky", 0), true), (new(6, "hips", "Slim", 0), false),
		];
		Assert.Equal([1ul, 2ul, 4ul], IasStandardConverter.SelectOutfitSlots(parts, "Any").Select(slot => slot.Unit));
		Assert.Equal([3ul, 4ul, 6ul], IasStandardConverter.SelectOutfitSlots(parts, "Slim").Select(slot => slot.Unit));
		Assert.Equal([3ul, 4ul, 6ul], IasStandardConverter.SelectOutfitSlots(
			parts.Where(part => part.Slot.Body != "Stocky"), "Any").Select(slot => slot.Unit));
	}

	[Fact]
	public void EveryFullBodyHelmetOptionContainsTheSelectedClothesAndHead()
	{
		var body = new IasPackagePlan(new(false, 1, 1), [new(1, 10)], [new("衣服",
			[new("白", "white", [new(2, 20)]), new("黑", "black", [new(2, 21)])])]);
		var head = new IasPackagePlan(new(true, 2, 2), [new(3, 30)], [new("头发",
			[new("长", "long", [new(4, 40)]), new("短", "short", [new(4, 41)])])]);
		var choices = IasStandardConverter.FullBodyChoices(body, head).ToArray();
		Assert.Equal(["白 / 长", "白 / 短", "黑 / 长", "黑 / 短"], choices.Select(choice => choice.Name));
		for (var i = 0; i < choices.Length; i++)
		{
			Assert.Equal([10ul, 20ul + (ulong)(i / 2)], choices[i].Body.Select(route => route.Published));
			Assert.Equal([30ul, 40ul + (ulong)(i % 2)], choices[i].Head.Select(route => route.Published));
		}
		Assert.Single(IasStandardConverter.FullBodyChoices(body with { Groups = [] }, head with { Groups = [] }));
	}

	[Fact]
	public void NativeBodyShellMustMatchPublishedLodSelectorsAndTheirMeshOrder()
	{
		var surface = new UnitMeshInfo(0, 0, 100, 0, 0, 0, 0, 0, 0, 0, UnitMeshSemanticInfo.Empty(0, 0), [], []);
		var proxy = surface with { Index = 1, MeshId = 101, LodIndex = -1 };
		var published = new UnitMeshModel(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, UnitCustomizationInfo.Empty,
			[], [], [surface, proxy], [], [], []) { UnreversedLodGroupListData = [1, 0, 0, 0] };

		Assert.True(IasNativeMesh.MatchesPublishedLodFamily(published with { Meshes = [surface, proxy] }, published));
		Assert.False(IasNativeMesh.MatchesPublishedLodFamily(published with { Meshes = [proxy, surface] }, published));
		Assert.False(IasNativeMesh.MatchesPublishedLodFamily(published with { UnreversedLodGroupListData = [1, 1, 0, 0] }, published));
	}

	[Theory]
	[InlineData(3, 2, 3, true)]
	[InlineData(308, 306, 3, true)]
	[InlineData(4096, 4095, 3, true)]
	[InlineData(4097, 2, 3, false)]
	[InlineData(308, 308, 3, false)]
	[InlineData(308, 306, 257, false)]
	public void RigReaderFoldsCustomChainIntoMappedNativeAncestorAndChecksCrc(int palette, int lastSlot, int targets, bool valid)
	{
		using var payload = new MemoryStream();
		using var body = new BinaryWriter(payload, Encoding.UTF8, leaveOpen: true);
		WriteName(body, "head");
		body.Write(-1);
		body.Write(0u);
		WriteMatrix(body, 1);
		body.Write(42ul);
		body.Write(targets);
		body.Write(0);
		body.Write(0);
		body.Write(palette);
		body.Write(8u);
		WriteTarget("head", -1, 0, 0, 1);
		WriteTarget("hair", 0, 1, 256, 0.1f);
		WriteTarget("hair_tip", 1, lastSlot, 256, 0.2f);

		var bytes = payload.ToArray();
		using var rig = new MemoryStream();
		using var header = new BinaryWriter(rig, Encoding.UTF8, leaveOpen: true);
		header.Write("HD2IRG1\0"u8);
		header.Write(1);
		header.Write(32);
		header.Write(1);
		header.Write(1);
		header.Write(IasRigReader.Crc32(bytes));
		header.Write(2u);
		header.Write(bytes);
		rig.Position = 0;
		if (!valid)
		{
			Assert.Throws<InvalidDataException>(() => IasRigReader.Read(rig));
			return;
		}
		var profile = IasRigReader.Read(rig)[42];
		Assert.Equal(palette, profile.PaletteSlots);
		Assert.Equal(lastSlot, profile.Nodes[2].Slot);
		Assert.Equal(0, profile.ResolveSemanticNode(2));
		Assert.Equal(1.3, profile.Nodes[2].World.Origin.Z, 6);
		rig.Position = rig.Length - 1;
		rig.WriteByte(1);
		rig.Position = 0;
		Assert.Throws<InvalidDataException>(() => IasRigReader.Read(rig));
		return;

		void WriteTarget(string name, int parent, int slot, uint flags, float z)
		{
			WriteName(body, name);
			body.Write(parent);
			body.Write(0);
			body.Write(slot);
			body.Write(flags);
			body.Write(1f);
			WriteMatrix(body, z);
		}
	}

	[Fact]
	public void FoldedWeightsMergeBeforeTakingFourAndNormalize()
	{
		var merged = IasNativeMesh.MergeInfluences(
			[new(1, 0.24f), new(2, 0.25f), new(3, 0.16f), new(1, 0.05f), new(4, 0.16f), new(5, 0.09f)]);
		Assert.Equal(new uint[] { 1, 2, 3, 4 }, merged.Select(item => item.BoneHash));
		Assert.Equal(1f, merged.Sum(item => item.Weight), 6);
		Assert.Equal(0.29f / 0.86f, merged[0].Weight, 6);
	}

	[Fact]
	public void CustomWeightsFoldIntoTheOriginalGameBone()
	{
		var profile = new IasRigProfile(["head"], [
			new("head", -1, 0, 1, 1, Mat4.Identity),
			new("hair", 0, -1, 4, 256, Mat4.Identity),
			new("hair_tip", 1, -1, 7, 256, Mat4.Identity),
		]);
		var folded = IasNativeMesh.FoldVertexWeights([(1, .25f), (4, .25f), (7, .5f)],
			new Dictionary<int, int> { [1] = 0, [4] = 1, [7] = 2 }, new Dictionary<int, int>(), profile);
		Assert.Equal(new SourceVertexWeight(0, 1), Assert.Single(folded));
	}

	[Fact]
	public void MeshConversionPreservesMaterialsThatShareABoneGroup()
	{
		var (meshes, materials) = ConvertMeshWithBoneGroups([0, 1, 0]);
		var mesh = meshes[0];

		Assert.Equal(new ulong[] { 101, 102, 103 }, materials.OrderBy(pair => pair.Key).Select(pair => pair.Value));
		Assert.Equal(6, mesh.Vertices.Count);
		Assert.Equal(new[] { 0, 1, 2 }, mesh.Sections.Select(section => section.SourceMaterialIndex));
		var first = Assert.Single(mesh.Sections[0].Triangles);
		var second = Assert.Single(mesh.Sections[1].Triangles);
		Assert.Equal(first, Assert.Single(mesh.Sections[2].Triangles));
		Assert.All(new[] { first.A, first.B, first.C },
			index => Assert.Equal(11u, Assert.Single(mesh.Vertices[index].Influences).BoneHash));
		Assert.All(new[] { second.A, second.B, second.C },
			index => Assert.Equal(22u, Assert.Single(mesh.Vertices[index].Influences).BoneHash));
	}

	[Fact]
	public void MeshConversionDoesNotUseAnExistingMaterialOrdinalForDifferentBoneGroup()
	{
		var (meshes, _) = ConvertMeshWithBoneGroups([1, 0]);
		var mesh = meshes[0];

		var first = Assert.Single(mesh.Sections[0].Triangles);
		var second = Assert.Single(mesh.Sections[1].Triangles);
		Assert.Equal(22u, Assert.Single(mesh.Vertices[first.A].Influences).BoneHash);
		Assert.Equal(11u, Assert.Single(mesh.Vertices[second.A].Influences).BoneHash);
	}

	[Fact]
	public void MeshConversionReportsMissingBoneGroupEvenWhenMaterialOrdinalExists()
	{
		var error = Assert.Throws<InvalidDataException>(() => ConvertMeshWithBoneGroups([7]));

		Assert.Contains("LOD 0", error.Message);
		Assert.Contains("骨骼组 7", error.Message);
	}

	[Fact]
	public void MeshConversionReportsOutOfRangeActiveBoneIndex()
	{
		var error = Assert.Throws<InvalidDataException>(() => ConvertMeshWithBoneGroups([0], boneIndex: 1));

		Assert.Contains("LOD 0", error.Message);
		Assert.Contains("顶点 0", error.Message);
		Assert.Contains("骨骼组 0", error.Message);
	}

	[Theory]
	[InlineData(4)]
	[InlineData(5)]
	[InlineData(7)]
	public void MeshConversionSkipsUnboundDefaultCullingProxyAtAnyLod(int lod)
	{
		const uint defaultMaterialSlot = 155175220;
		var (meshes, _) = ConvertMeshWithBoneGroups([0], extraMesh: (lod, defaultMaterialSlot, false));

		Assert.Equal(0, Assert.Single(meshes).Key);
	}

	[Fact]
	public void MeshConversionStillRequiresMaterialsOnVisualLods()
	{
		var (meshes, _) = ConvertMeshWithBoneGroups([0], extraMesh: (5, 99, true));
		Assert.True(meshes.ContainsKey(5));

		var error = Assert.Throws<InvalidDataException>(() =>
			ConvertMeshWithBoneGroups([0], extraMesh: (5, 99, false)));
		Assert.Contains("LOD 5", error.Message);
		Assert.Contains("SourceMaterialBindingMissing", error.Message);
	}

	[Theory]
	[InlineData(0.8, 1.5)]
	[InlineData(1.2, 0.75)]
	public void ModelAndHeadScaleReachTheAuthoredVerticesOnEveryLod(double scale, double head)
	{
		var (meshes, _) = ConvertMeshWithBoneGroups([0, 1], extraMesh: (2, 99, true), scale: scale, head: head);
		Assert.Equal(2, meshes.Count);
		foreach (var mesh in meshes.Values)
		foreach (var vertex in mesh.Vertices)
		{
			var expected = scale * (vertex.Influences.Single().BoneHash == 11 ? head : 1);
			Assert.Equal(vertex.U * expected, vertex.Position.X, 6);
			Assert.Equal(vertex.V * expected, vertex.Position.Y, 6);
		}
	}

	private static (IReadOnlyDictionary<int, RetargetedMesh> Meshes, IReadOnlyDictionary<int, ulong> Materials)
		ConvertMeshWithBoneGroups(uint[] groups, uint boneIndex = 0, (int Lod, uint Slot, bool Bound)? extraMesh = null,
			double scale = 1, double head = 1)
	{
		var names = new[] { "head", "chest" };
		uint Hash(string name) => name == "head" ? 11u : 22u;
		var transform = TestRig.TransformInfo([TestRig.RowVectorAt(0, 0, 0), TestRig.RowVectorAt(0, 0, 0)],
			names.Select(Hash).ToArray());
		var profile = new IasRigProfile(names, [new("head", -1, 0, 0, 1, Mat4.Identity),
			new("chest", -1, 1, 1, 1, Mat4.Identity)]);
		var target = new Hd2Rig([TestRig.Hd2Bone(0, "head"), TestRig.Hd2Bone(1, "chest")]);
		var triangle = new UnitTriangleIndices(0, 1, 2);
		var vertices = new[] { Vertex(0, 0, 0), Vertex(1, 1, 0), Vertex(2, 0, 1) };
		var slots = groups.Select((_, index) => 10u + (uint)index).ToArray();
		var sections = slots.Select((slot, index) => new UnitRawMeshSectionData((uint)index, slot, [triangle])).ToArray();
		var headers = sections.Select((section, index) =>
			new UnitMeshSectionInfo(0, section.MaterialIndex, section.MaterialSlotId, 0, 3, 0, 3, groups[index])).ToArray();
		var raw = new UnitRawMeshData(0, 0, 0, 0, sections, [triangle], vertices);
		var mesh = new UnitMeshInfo(0, 0, 0, 0, 0, 0, (uint)slots.Length, 0, (uint)sections.Length, 0,
			UnitMeshSemanticInfo.Empty(0, 0), slots, headers);
		var boneInfo = new UnitBoneInfo(0, 0, 2, 0, 0, 0, [0, 1], [new(0, 0, [0]), new(1, 0, [1])]);
		var materials = slots.Select((slot, index) => new UnitMaterialBinding(slot, 101UL + (ulong)index)).ToArray();
		var model = new UnitMeshModel(10800438, 0, 0, 0, 0, 0, 0, 0, 0, 0, UnitCustomizationInfo.Empty,
			[boneInfo], [], [mesh], materials, [], [raw]) { TransformInfo = transform };
		if (extraMesh is { } extra)
		{
			var extraRaw = new UnitRawMeshData(1, 1, extra.Lod, 0, [new(0, extra.Slot, [triangle])], [triangle], vertices);
			var extraInfo = mesh with
			{
				Index = 1,
				MeshId = 1,
				LodIndex = extra.Lod,
				SemanticInfo = UnitMeshSemanticInfo.Empty(extra.Lod, 1) with { IsCullingBody = !extra.Bound },
				NumMaterials = 1,
				NumSections = 1,
				MaterialSlotIds = [extra.Slot],
				Sections = [headers[0] with { MaterialSlotId = extra.Slot }],
			};
			model = model with
			{
				BoneInfos = [boneInfo, boneInfo with { Index = extra.Lod }],
				Meshes = [mesh, extraInfo],
				Materials = extra.Bound ? [.. materials, new(extra.Slot, 201)] : materials,
				RawMeshData = [raw, extraRaw],
			};
		}

		return IasNativeMesh.Convert(model, profile, target, transform, Hash, alignArms: false, modelScale: scale, headScale: head);

		UnitRawVertexRecord Vertex(uint index, float x, float y) => new(index, [],
			[new(0, "position", 0, "", 0, [x, y, 0], [], []),
			 new(1, "normal", 0, "", 0, [0, 0, 1], [], []),
			 new(4, "texcoord", 0, "", 0, [x, y], [], []),
			 new(6, "bone_index", 0, "", 0, [], [boneIndex], []),
			 new(7, "bone_weight", 0, "", 0, [1], [], [])]);
	}

	[Fact]
	public async Task StandardMilfyOutputUsesOnlyGameAndSpringSkinBonesWhenFixtureIsProvided()
	{
		var output = Environment.GetEnvironmentVariable("HD2_IAS_STANDARD_OUTPUT");
		if (string.IsNullOrWhiteSpace(output))
			return;
		var companion = Environment.GetEnvironmentVariable("HD2_IAS_PHYSICS_FIXTURES")
			?? throw new InvalidOperationException("HD2_IAS_PHYSICS_FIXTURES is required for the Milfy output check.");
		var game = Environment.GetEnvironmentVariable("HD2_IAS_GAME_DATA")
			?? throw new InvalidOperationException("HD2_IAS_GAME_DATA is required for the Milfy output check.");
		var formerNames = new HashSet<uint>();
		var rigs = Directory.EnumerateFiles(companion, "*.consumers.rigbin")
			.Concat(Directory.EnumerateFiles(companion, "*.canonical.rigbin"))
			.Concat(Directory.EnumerateFiles(companion, "*.84fd7aab7cf6f62d.rigbin"));
		foreach (var path in rigs)
		{
			using var rig = File.OpenRead(path);
			foreach (var profile in IasRigReader.Read(rig).Values)
				foreach (var node in profile.SourceNames.Concat(profile.Nodes.Select(node => node.Name)))
					formerNames.Add(Hd2NameHash.Of("ias_" + node));
		}
		output = Path.GetFullPath(output);
		var root = Path.Combine(output, "mod");
		var files = Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories).ToArray();
		Assert.DoesNotContain(files, path => Path.GetFileName(path) is "arm-pose.json" or "joint-pose.json");
		Assert.Contains(Path.Combine(root, "manifest.json"), files);
		var scanner = new PatchTocScanner();
		var reader = new PatchUnitMeshReader();
		var resolver = new GameDataPackageResolver(game);
		var avatar = await new CanonicalAvatarRigReader(resolver).ReadTransformInfoAsync();
		var vanilla = new GameDataUnitMeshReader(resolver);
		var baseUnits = 0;
		var optionUnits = 0;
		var weightedVertices = 0;
		foreach (var patch in files.Where(path => Path.GetFileName(path).EndsWith(".patch_0", StringComparison.Ordinal)))
		{
			var entries = await scanner.ScanEntriesAsync(patch);
			var archive = Path.GetFileNameWithoutExtension(patch);
			var springHashes = await IasPhysicsTests.ReadSpringHashesAsync(patch);
			var weightedSprings = new HashSet<uint>();
			foreach (var entry in entries.Where(entry => entry.AssetKey.TypeId == PatchUnitMeshReader.UnitTypeId))
			{
				if (Path.GetDirectoryName(patch) == root)
					baseUnits++;
				else
					optionUnits++;
				var unit = await reader.ReadCanonicalSourceAsync(entry, entries);
				var donor = await vanilla.ReadAsync(archive, entry.AssetKey);
				var model = unit.Model;
				var allowed = avatar.NameHashes.Concat(donor.Model.TransformNameHashes).Concat(springHashes).ToHashSet();
				Assert.All(model.TransformNameHashes, hash =>
				{
					Assert.DoesNotContain(hash, formerNames);
					Assert.Contains(hash, allowed);
				});
				foreach (var boneInfo in model.BoneInfos)
				foreach (var index in boneInfo.RealIndices)
				{
					var hash = model.TransformNameHashes[checked((int)index)];
					Assert.DoesNotContain(hash, formerNames);
					if (springHashes.Contains(hash))
						weightedSprings.Add(hash);
				}
				weightedVertices += model.RawMeshData.Where(mesh => mesh.LodIndex >= 0).Sum(mesh => mesh.Vertices.Count);
			}
			if (springHashes.Count > 0)
				Assert.NotEmpty(weightedSprings);
		}
		Assert.Equal(20, baseUnits);
		Assert.Equal(6, optionUnits);
		Assert.True(weightedVertices > 0);
	}

	[Fact]
	public void 读取同域多份清单以及头盔三选一()
	{
		var directory = Directory.CreateTempSubdirectory("ias-routes-");
		try
		{
			Write("body.isolation.ini", ["isolation_version=1", "domain=body", "archive=abc", "equipment=10",
				"unit=1,101", "unit=2,201", "unit=3,301"]);
			WriteOptions("body-one", "body", "abc", "10", "tail", "尾巴", 1, "有");
			WriteOptions("body-two", "body", "abc", "10", "under", "底衣", 2, "内衣", "打底裤");
			WriteOptions("head", "helmet", "def", "20", "face", "表情", 8, "默认", "看到鸡蛋", "拿到鸡蛋");

			var plans = IasPackageRoutes.Read(directory.FullName);
			Assert.Equal(2, plans.Count);
			Assert.Equal(new IasEquipment(false, 0xabc, 0x10), plans[0].Equipment);
			Assert.Equal(new IasRoute(3, 0x301), Assert.Single(plans[0].Base));
			Assert.Equal(new IasEquipment(true, 0xdef, 0x20), plans[1].Equipment);
			Assert.Empty(plans[1].Base);
			var groups = plans.SelectMany(plan => plan.Groups).ToArray();
			Assert.Equal(["尾巴", "底衣", "表情"], groups.Select(group => group.Name));
			Assert.Equal([1, 2, 3], groups.Select(group => group.Options.Count));
			Assert.Equal(["默认", "看到鸡蛋", "拿到鸡蛋"], groups[2].Options.Select(option => option.Name));
			Assert.Equal([0x801UL, 0x802UL, 0x803UL],
				groups[2].Options.Select(option => Assert.Single(option.Routes).Published));
			var folders = groups.SelectMany(group => group.Options).Select(option => option.Folder).ToArray();
			Assert.Equal(folders.Length, folders.Distinct().Count());
			Assert.Equal(folders, IasPackageRoutes.Read(directory.FullName).SelectMany(plan => plan.Groups)
				.SelectMany(group => group.Options).Select(option => option.Folder));

			using var manifest = JsonDocument.Parse(IasStandardConverter.SerializeManifest("夹具 · 目标名称", groups));
			Assert.Equal("ias-per-archive-v1", manifest.RootElement.GetProperty("sectionalPatchNumbering").GetString());
			var face = manifest.RootElement.GetProperty("options")[2];
			Assert.Equal(folders[3], face.GetProperty("include")[0].GetString());
			Assert.Equal(folders[5], face.GetProperty("subOptions")[2].GetProperty("include")[0].GetString());
		}
		finally
		{
			directory.Delete(recursive: true);
		}

		void Write(string file, IEnumerable<string> rows) =>
			File.WriteAllLines(Path.Combine(directory.FullName, file), rows);

		void WriteOptions(string file, string domain, string archive, string item, string part, string name,
			int unit, params string[] choices)
		{
			var rows = new List<string>
			{
				"manifest_version=6", $"domain={domain}", $"archive={archive}", $"equipment={item}",
				$"free_part={part},slot,choice1", $"free_part_display_name={part},{name}",
			};
			foreach (var (displayName, index) in choices.Select((value, index) => (value, index)).Reverse())
			{
				var choice = $"choice{index + 1}";
				rows.Add($"free_option={part},{choice},{index}");
				rows.Add($"free_option_display_name={part},{choice},{displayName}");
				rows.Add($"free_route={part},{choice},{unit:x},{unit:x}01,{unit:x}0{index + 1}");
			}
			Write(file + ".difference.ini", rows);
		}
	}

	[Theory]
	[InlineData(null, "缺少 isolation.ini 或 difference.ini")]
	[InlineData("5", "不支持 manifest_version=5")]
	[InlineData("6", "缺少有效的 domain")]
	public void 不支持的清单报告中文原因(string? version, string expected)
	{
		var directory = Directory.CreateTempSubdirectory("ias-invalid-");
		try
		{
			if (version is not null)
				File.WriteAllText(Path.Combine(directory.FullName, "unsupported.difference.ini"), $"manifest_version={version}");
			var error = Assert.Throws<InvalidDataException>(() => IasPackageRoutes.Read(directory.FullName));
			Assert.Contains(expected, error.Message);
		}
		finally
		{
			directory.Delete(recursive: true);
		}
	}

	[Fact]
	public void HiddenUnitGeneratorProducesOnlyASubMillimetrePlaceholder()
	{
		var stream = new UnitStreamInfo(0, 0, 0, 1, 0, 0, 12, 0, 0, 0, 0, 0, 0, 0,
			[new(0, "position", 2, "vec3_float", 0, 0, 12)]);
		var mesh = new UnitRawMeshData(0, 0, 0, 0, [new(0, 123, [new(0, 1, 2)])], [new(0, 1, 2)], []);
		var result = new HiddenUnitGenerator().Generate(mesh, stream);
		Assert.True(result.IsValid);
		Assert.Single(result.Mesh!.Triangles);
		Assert.Equal(3, result.Mesh.Vertices.Count);
		Assert.All(result.Mesh.Vertices, vertex =>
			Assert.All(vertex.Components[0].FloatValues, coordinate => Assert.InRange(coordinate, 0f, .0001f)));
	}

	[Fact]
	public async Task 转换元数据沿用角色名介绍与图标并写入清单()
	{
		var root = Directory.CreateTempSubdirectory("ias-meta-");
		try
		{
			var main = Path.Combine(root.FullName, "main");
			var companion = Path.Combine(root.FullName, "companion");
			Directory.CreateDirectory(main);
			Directory.CreateDirectory(companion);
			File.WriteAllText(Path.Combine(companion, "mod_group.json"), """{"name":"VRC-milfy-CE-07","description":"配套介绍"}""");
			File.WriteAllBytes(Path.Combine(companion, "icon.png"), [1, 2, 3, 4]);
			File.WriteAllText(Path.Combine(main, "manifest.json"), """{"name":"MainPkgName","description":"主包介绍","iconPath":"../escape.png"}""");

			var fromCompanion = await IasStandardConverter.ReadPackageMetadataAsync(root.FullName, main, null, default);
			Assert.Equal("VRC-milfy-CE-07", fromCompanion.Name);
			Assert.Equal("主包介绍", fromCompanion.Description);
			Assert.Equal(Path.Combine(companion, "icon.png"), fromCompanion.IconSourcePath);

			var withPreferred = await IasStandardConverter.ReadPackageMetadataAsync(root.FullName, main, "自定义角色名", default);
			Assert.Equal("自定义角色名", withPreferred.Name);

			File.WriteAllBytes(Path.Combine(main, "preview.webp"), [5, 6]);
			File.WriteAllText(Path.Combine(main, "manifest.json"), """{"name":"MainPkgName","iconPath":"preview.webp"}""");
			var withMainIcon = await IasStandardConverter.ReadPackageMetadataAsync(root.FullName, main, null, default);
			Assert.Equal("配套介绍", withMainIcon.Description);
			Assert.Equal(Path.Combine(main, "preview.webp"), withMainIcon.IconSourcePath);

			using var serialized = JsonDocument.Parse(IasStandardConverter.SerializeManifest(
				"VRC-milfy-CE-07 · B-01（由 IAS 转换）", [], "主包介绍", "icon.png"));
			Assert.Equal("VRC-milfy-CE-07 · B-01（由 IAS 转换）", serialized.RootElement.GetProperty("name").GetString());
			Assert.Equal("主包介绍", serialized.RootElement.GetProperty("description").GetString());
			Assert.Equal("icon.png", serialized.RootElement.GetProperty("iconPath").GetString());
		}
		finally
		{
			root.Delete(recursive: true);
		}
	}

	private static void WriteName(BinaryWriter writer, string name)
	{
		var bytes = Encoding.UTF8.GetBytes(name);
		writer.Write(bytes);
		writer.Write(new byte[64 - bytes.Length]);
	}

	private static void WriteMatrix(BinaryWriter writer, float z)
	{
		foreach (var value in new[] { 1f, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, z })
			writer.Write(value);
	}
}
