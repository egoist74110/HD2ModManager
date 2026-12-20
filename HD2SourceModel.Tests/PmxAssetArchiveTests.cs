using System.IO.Compression;
using System.Text;

namespace HD2SourceModel.Tests;

public sealed class PmxAssetArchiveTests
{
	[Fact]
	public void OptionalWarmTintOnlyChangesSelectedMaterialAndLeavesSourcePixelsIntact()
	{
		WithZip(zip =>
		{
			using (var writer = new BinaryWriter(zip.CreateEntry("character.pmx").Open()))
				WriteModel(writer, texture: "atlas.tga", secondTexture: "atlas.tga");
			AddTexture(zip, "atlas.tga", 12);
		}, path =>
		{
			using var original = PmxAssetArchive.Open(path, null, false, null);
			using var warm = PmxAssetArchive.Open(path, null, false, "肤");
			var vmts = warm.WithExtension("vmt").OrderBy(e => e.FileName).ToArray();
			Assert.Contains("$color2", Encoding.UTF8.GetString(warm.Read(vmts[0])));
			Assert.DoesNotContain("$color2", Encoding.UTF8.GetString(warm.Read(vmts[1])));
			Assert.All(original.WithExtension("vmt"), e => Assert.DoesNotContain("$color2", Encoding.UTF8.GetString(original.Read(e))));
			foreach (var e in original.WithExtension("vtf"))
				Assert.Equal(original.Read(e), warm.Read(warm.WithExtension("vtf").Single(w => w.FileName == e.FileName)));
		});
	}

	[Fact]
	public void WarmTintRequiresExplicitWholeMaterialNames()
	{
		Assert.Empty(PmxAssetArchive.WarmMaterials(null));
		var selected = PmxAssetArchive.WarmMaterials(" 颜 ; 肌 ; Face ; ;");
		Assert.Contains("颜", selected);
		Assert.Contains("face", selected, selected.Comparer);
		Assert.DoesNotContain("颜2", selected);
		Assert.DoesNotContain("肌着", selected);
		Assert.DoesNotContain("睫眉", selected);
	}

	[Fact]
	public void OnlyExplicitLocalVisibilityChangesBecomePartSwitches()
	{
		using var bytes = new MemoryStream();
		using var writer = new BinaryWriter(bytes);
		WriteModel(writer, secondTexture: "coat.tga");
		writer.Write(3);
		Morph("隐藏衣", 1, -1);
		Morph("透過", -1, -1);
		Morph("光泽", 0, 0);
		writer.Write(0); writer.Write(0); writer.Write(0);
		bytes.Position = 0;
		using var reader = new BinaryReader(bytes);
		var part = Assert.Single(new PmxReader(reader).Read().VisibilityOptions);
		Assert.Equal("衣", part.Name);
		Assert.True(part.DefaultEnabled);
		Assert.Equal(new[] { 1 }, part.Materials);

		void Morph(string name, sbyte material, float alphaDelta)
		{
			var text = Encoding.UTF8.GetBytes(name);
			writer.Write(text.Length); writer.Write(text); writer.Write(0);
			writer.Write((byte)4); writer.Write((byte)8); writer.Write(1);
			writer.Write(material); writer.Write((byte)1);
			writer.Write(new byte[12]); writer.Write(alphaDelta); writer.Write(new byte[96]);
		}
	}

	[Theory]
	[InlineData("model/tex/skin.tga", "model/tex/skin.tga", false)]
	[InlineData("model/TEX/SKIN.TGA", "model/TEX/SKIN.TGA", true)]
	[InlineData("model/Texture/skin.tga", "model/Texture/skin.tga", true)]
	[InlineData("library/skin.tga", "library/skin.tga", true)]
	public void LocatesTexturesByPathThenByUniqueFilename(string stored, string resolved, bool relocated)
	{
		WithZip(zip =>
		{
			AddModel(zip, "model/character.pmx", "tex/skin.tga");
			AddTexture(zip, stored, 12);
			if (stored.StartsWith("model/", StringComparison.Ordinal)) AddTexture(zip, "library/skin.tga", 99);
		}, path =>
		{
			using var archive = PmxAssetArchive.Open(path);
			var image = archive.ReadOriginalBaseImage(Assert.Single(archive.WithExtension("vtf")).FileName);
			Assert.NotNull(image);
			Assert.Equal(resolved, image.Name);
			Assert.Equal((byte)12, image.Rgba[0]);
			Assert.Equal(relocated, archive.Character.Model.Diagnostics.Any(d => d.Code == "PMX_TEXTURE_RELOCATED"
				&& d.Message == $"model/tex/skin.tga → {resolved}"));
		});
	}

	[Fact]
	public void RecoversTextureReferenceWithTrailingWhitespace()
	{
		WithZip(zip =>
		{
			AddModel(zip, "model/character.pmx", "tex/skin.tga ");
			AddTexture(zip, "model/tex/skin.tga", 12);
		}, path =>
		{
			using var archive = PmxAssetArchive.Open(path);
			Assert.Contains(archive.Character.Model.Diagnostics, d =>
				d.Message == "model/tex/skin.tga  → model/tex/skin.tga");
		});
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void DistinguishesIdenticalCopiesFromAmbiguousTextures(bool identical)
	{
		WithZip(zip =>
		{
			AddModel(zip, "character.pmx", "tex/skin.tga");
			AddTexture(zip, "skin.tga", 12);
			AddTexture(zip, "other/skin.tga", identical ? (byte)12 : (byte)99);
		}, path =>
		{
			if (identical)
			{
				using var archive = PmxAssetArchive.Open(path);
				Assert.Contains(archive.Character.Model.Diagnostics, d => d.Message == "tex/skin.tga → skin.tga");
				return;
			}
			var error = Assert.Throws<InvalidDataException>(() => PmxAssetArchive.Open(path));
			Assert.Contains("歧义", error.Message);
			Assert.Contains("候选：skin.tga、other/skin.tga", error.Message);
		});
	}

	[Theory]
	[InlineData(932, true)]
	[InlineData(65001, false)]
	public void ChoosesLegacyEncodingByPmxReferencesAndHonorsUtf8Flag(int codePage, bool shiftJisDiagnostic)
	{
		Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
		WithZip(zip =>
		{
			AddModel(zip, "モデル/人物.pmx", "テクスチャ/肌.tga");
			AddTexture(zip, "モデル/テクスチャ/肌.tga", 12);
		}, path =>
		{
			using var archive = PmxAssetArchive.Open(path);
			Assert.Equal("モデル/人物.pmx", archive.ModelPath);
			Assert.Equal("モデル/テクスチャ/肌.tga",
				archive.ReadOriginalBaseImage(Assert.Single(archive.WithExtension("vtf")).FileName)?.Name);
			Assert.Equal(shiftJisDiagnostic, archive.Character.Model.Diagnostics.Any(d => d.Code == "PMX_ZIP_ENCODING"));
		}, Encoding.GetEncoding(codePage));
	}

	[Fact]
	public void ListsBothModelsAndStagesOnlyTheSelectedModel()
	{
		WithZip(zip =>
		{
			AddModel(zip, "white/白.pmx", "white.tga");
			AddModel(zip, "black/黑.pmx", "black.tga");
			AddTexture(zip, "white/white.tga", 255);
			AddTexture(zip, "black/black.tga", 0);
		}, path =>
		{
			var error = Assert.Throws<InvalidDataException>(() => PmxAssetArchive.Open(path));
			Assert.Contains("white/白.pmx", error.Message);
			Assert.Contains("black/黑.pmx", error.Message);
			using var archive = PmxAssetArchive.Open(path, "black\\黑.pmx");
			Assert.Equal("black/黑.pmx", archive.ModelPath);
			var staged = Path.ChangeExtension(path, ".selected.zip");
			try
			{
				archive.CopySelectedModel(staged);
				using var selected = PmxAssetArchive.Open(staged);
				Assert.Equal(archive.ModelPath, selected.ModelPath);
				Assert.Equal(archive.Character.Model.MaterialPaths, selected.Character.Model.MaterialPaths);
			}
			finally { File.Delete(staged); }
		});
	}

	[Theory]
	[InlineData(false, false)]
	[InlineData(true, false)]
	[InlineData(false, true)]
	public void MixedArchiveSelectsByHumanoidSkinAndPreservesAmbiguousChoices(bool secondCharacter, bool uncertainCharacter)
	{
		const string accessory = "archive/character-accessory.pmx";
		const string first = "archive/bag-shaped-name.pmx";
		const string second = "archive/alternate.pmx";
		const string uncertain = "archive/partial-rig.pmx";
		WithZip(zip =>
		{
			using (var detail = new BinaryWriter(zip.CreateEntry(accessory).Open()))
				WriteModel(detail, bonesOverride: ["Mount"], texture: "skin.tga");
			AddHumanoid(zip, first);
			if (secondCharacter) AddHumanoid(zip, second);
			if (uncertainCharacter)
			{
				using var partial = new BinaryWriter(zip.CreateEntry(uncertain).Open());
				WriteModel(partial, bonesOverride: ["頭"], texture: "skin.tga");
			}
			AddTexture(zip, "archive/skin.tga", 12);
		}, path =>
		{
			var expected = secondCharacter ? new[] { first, second } : uncertainCharacter ? [first, uncertain] : [first];
			Assert.Equal(expected, PmxAssetArchive.ListCharacterModels(path));
			Assert.Contains(accessory, PmxAssetArchive.ListModels(path));
			if (expected.Length > 1)
			{
				var error = Assert.Throws<InvalidDataException>(() => PmxAssetArchive.Open(path));
				Assert.Contains(first, error.Message);
				Assert.Contains(expected[1], error.Message);
				Assert.DoesNotContain(accessory, error.Message);
			}
			else
			{
				using var character = PmxAssetArchive.Open(path);
				Assert.Equal(first, character.ModelPath);
				Assert.True(character.Character.RecognizeRig().HighConfidence);
			}
			using var explicitAttachment = PmxAssetArchive.Open(path, accessory);
			Assert.Equal(accessory, explicitAttachment.ModelPath);
		});
	}

	private static void AddHumanoid(ZipArchive zip, string path)
	{
		var names = new List<string> { "下半身", "上半身", "頭" };
		var positions = new List<Vec3> { new(0, 0, 10), new(0, 0, 13), new(0, 0, 17) };
		var parents = new List<int> { -1, 0, 1 };
		foreach (var (side, sign) in new[] { ("左", 1), ("右", -1) })
		{
			int start = names.Count;
			names.AddRange(new[] { "肩", "腕", "ひじ", "手首", "足", "ひざ", "足首" }.Select(name => side + name));
			positions.AddRange([new(sign * .4, 0, 13), new(sign * 1.4, 0, 13), new(sign * 2.6, 0, 13), new(sign * 4, 0, 13),
				new(sign, 0, 9), new(sign, 0, 5), new(sign, 0, 1)]);
			parents.AddRange([1, start, start + 1, start + 2, 0, start + 4, start + 5]);
		}
		using var writer = new BinaryWriter(zip.CreateEntry(path).Open());
		WriteModel(writer, bonesOverride: names.ToArray(), vertexBones: Enumerable.Range(0, names.Count).Select(i => (byte)i).ToArray(),
			parents: parents.ToArray(), positions: positions.ToArray(), vertexPositions: positions.ToArray(), texture: "skin.tga");
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void MissingTextureUsesMaterialColorUnlessEveryReferenceIsMissing(bool hasTexture)
	{
		WithZip(zip =>
		{
			using (var writer = new BinaryWriter(zip.CreateEntry("character.pmx").Open()))
				WriteModel(writer, texture: "skin.tga", secondTexture: "cloth.tga");
			if (hasTexture) AddTexture(zip, "skin.tga", 12);
		}, path =>
		{
			if (!hasTexture)
			{
				Assert.Contains("缺少全部底色贴图", Assert.Throws<InvalidDataException>(() => PmxAssetArchive.Open(path)).Message);
				return;
			}
			using var archive = PmxAssetArchive.Open(path);
			var warning = Assert.Single(archive.Character.Model.Diagnostics, d => d.Code == "PMX_TEXTURE_MISSING");
			Assert.Contains("cloth.tga", warning.Message);
			var color = archive.WithExtension("vtf").Single(e => archive.ReadOriginalBaseImage(e.FileName) is null);
			Assert.Equal(new byte[] { 64, 128, 191, 255 }, archive.Read(color)[64..]);
		});
	}

	private static void WithZip(Action<ZipArchive> write, Action<string> verify, Encoding? encoding = null)
	{
		var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.zip");
		try
		{
			using (var zip = ZipFile.Open(path, ZipArchiveMode.Create, encoding)) write(zip);
			verify(path);
		}
		finally { File.Delete(path); }
	}

	private static void AddModel(ZipArchive zip, string entryPath, string texture)
	{
		using var writer = new BinaryWriter(zip.CreateEntry(entryPath).Open());
		WriteModel(writer, texture: texture);
	}

	private static void AddTexture(ZipArchive zip, string entryPath, byte red)
	{
		using var texture = zip.CreateEntry(entryPath).Open();
		texture.Write(new byte[] { 0,0,2,0,0,0,0,0,0,0,0,0,1,0,1,0,24,32,0,0,red });
	}

	[Theory]
	[InlineData("左腕", "L_UpperArm")]
	[InlineData("右ひじ", "R_Forearm")]
	[InlineData("左手首", "L_Hand")]
	[InlineData("左親指０", "L_Finger0")]
	[InlineData("右人指１", "R_Finger1")]
	[InlineData("右中指２", "R_Finger21")]
	[InlineData("左薬指３", "L_Finger32")]
	[InlineData("右小指３", "R_Finger42")]
	public void PreservesSharedArmAndPhalanxNames(string name, string joint)
		=> Assert.Equal("ValveBiped.Bip01_" + joint, PmxReader.MappedName(name));

	[Fact]
	public void ReadsLegacyZipNamesRleTgaAndTopOriginUvs()
	{
		var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.zip");
		try
		{
			Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
			using (var zip = ZipFile.Open(path, ZipArchiveMode.Create, Encoding.GetEncoding(936)))
			{
				using (var writer = new BinaryWriter(zip.CreateEntry("角色/人物.pmx").Open()))
					WriteModel(writer);
				using var tga = zip.CreateEntry("角色/贴图.tga").Open();
				// Bottom row blue, top row red. Two raw packets inside an RLE true-colour image.
				tga.Write(new byte[] { 0,0,10,0,0,0,0,0,0,0,0,0,1,0,2,0,24,0,0,255,0,0,0,0,0,255 });
			}

			Assert.True(SourceAssetArchive.IsSupportedPath(path));
			using var archive = SourceAssetArchive.Open(path);
			var (character, pmxPath, _, _) = SourceAssetArchive.ReadCharacter(archive, path);
			Assert.Equal("角色/人物.pmx", pmxPath);
			Assert.Equal(3, character.Geometry.Vertices.Count);
			Assert.Equal(.75f, character.Geometry.Vertices[0].V);
			Assert.Equal(new SourceTriangle(0, 1, 2, 0), Assert.Single(character.Geometry.Triangles));
			Assert.Equal("ValveBiped.Bip01_L_Hand", Assert.Single(character.Model.Bones).Name);
			var vtf = archive.Read(Assert.Single(archive.WithExtension("vtf")));
			Assert.Equal(new byte[] { 255,0,0,255,0,0,255,255 }, vtf[64..]);
		}
		finally { File.Delete(path); }
	}

	[Fact]
	public void ArmTwistWeightsUseTheirSegmentBeforeReducingInfluences()
	{
		using var bytes = new MemoryStream();
		using var writer = new BinaryWriter(bytes);
		WriteModel(writer, twist: true);
		bytes.Position = 0;
		using var reader = new BinaryReader(bytes);
		var model = new PmxReader(reader).Read();
		Assert.Equal(0, model.ReducedWeights);
		foreach (var vertex in model.Geometry.Vertices)
		{
			var weights = vertex.Influences().ToDictionary(w => model.Bones[w.BoneIndex].Name!, w => w.Weight);
			Assert.Equal(.6f, weights["ValveBiped.Bip01_R_UpperArm"], 5);
			Assert.Equal(.4f, weights["ValveBiped.Bip01_R_Forearm"], 5);
			Assert.Equal(2, weights.Count);
		}
	}

	[Theory]
	[InlineData(-3.5, true)]
	[InlineData(-2, false)]
	public void NumberedTwistBonesUseTheFixedAxisAndRotationGrant(double helperX, bool insideSegment)
	{
		using var bytes = new MemoryStream();
		using var writer = new BinaryWriter(bytes);
		WriteModel(writer, twist: true, bonesOverride: ["右腕", "piece_1", "piece_2", "右ひじ", "右手首"],
			positions: [new(-2, 0, 9), new(-3, 0, 9), new(helperX, 0, 9), new(-4, 0, 9), new(-6, 0, 9)],
			parents: [-1, 0, 0, 1, 3], grants: new() { [2] = (1, .5f) },
			fixedAxes: new() { [1] = new(-1, 0, 0) });
		bytes.Position = 0;
		using var reader = new BinaryReader(bytes);
		var model = new PmxReader(reader).Read();
		foreach (var vertex in model.Geometry.Vertices)
		{
			var weights = vertex.Influences().ToDictionary(w => w.BoneIndex, w => w.Weight);
			Assert.Equal(insideSegment ? .85f : .6f, weights[0], 5);
			Assert.Equal(.15f, weights[3], 5);
			Assert.Equal(insideSegment ? 2 : 3, weights.Count);
			if (!insideSegment)
				Assert.Equal(.25f, weights[2], 5);
		}
	}

	[Theory]
	[InlineData("png")]
	[InlineData("tga")]
	public void ShrinksDiffuseBeyond8kWithAlphaAndRowOrderPreserved(string format)
	{
		var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.zip");
		try
		{
			using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
			{
				using (var w = new BinaryWriter(zip.CreateEntry("model.pmx").Open()))
					WriteModel(w, texture: "atlas." + format);
				using var texture = zip.CreateEntry("atlas." + format).Open();
				using var image = new SkiaSharp.SKBitmap(8194, 5, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Unpremul);
				for (int y = 0; y < image.Height; y++)
				for (int x = 0; x < image.Width; x++)
					image.SetPixel(x, y, y == 4 ? SkiaSharp.SKColors.Lime : x % 2 == 0 ? SkiaSharp.SKColors.Red : new SkiaSharp.SKColor(0, 0, 255, 0));
				if (format == "png")
				{
					using var encoded = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
					encoded.SaveTo(texture);
				}
				else
				{
					texture.Write(new byte[] { 0,0,2,0,0,0,0,0,0,0,0,0,2,32,5,0,32,40 });
					foreach (var p in image.Pixels) texture.Write(new byte[] { p.Blue, p.Green, p.Red, p.Alpha });
				}
			}
			using var archive = PmxAssetArchive.Open(path);
			var vtf = archive.Read(Assert.Single(archive.WithExtension("vtf")));
			Assert.Equal(2049, BitConverter.ToUInt16(vtf, 16));
			Assert.Equal(2, BitConverter.ToUInt16(vtf, 18));
			Assert.Equal(new byte[] { 255, 0, 0, 128 }, vtf[64..68]);
			Assert.Equal(new byte[] { 0, 255, 0, 255 }, vtf[^4..]);
			Assert.Contains(archive.Character.Model.Diagnostics, d => d.Code == "PMX_TEXTURE_RESIZED");
			Assert.Contains("$translucent", Encoding.UTF8.GetString(archive.Read(Assert.Single(archive.WithExtension("vmt")))));
		}
		finally { File.Delete(path); }
	}

	[Theory]
	[InlineData("strandA", "strandB", "sleeve")]
	[InlineData("ValveBiped.attachment", "ValveBiped.attachment", "sleeve")]
	public void LinkedDynamicHairAndSleeveBonesBecomeSprings(string first, string second, string sleeve)
	{
		using var bytes = new MemoryStream();
		using var writer = new BinaryWriter(bytes);
		WriteModel(writer, bonesOverride: ["頭", first, second, "unconnected", "左腕", sleeve]);
		writer.Write(0); writer.Write(0); // morphs and display frames
		writer.Write(6);
		for (int i = 0; i < 6; i++)
		{
			writer.Write(new byte[8]); writer.Write((sbyte)i);
			writer.Write(new byte[4 + 36 + 20]);
			writer.Write((byte)(i is 0 or 4 ? 0 : i == 1 ? 2 : 1));
		}
		writer.Write(3);
		foreach (var (a, b) in new[] { (1, 0), (1, 2), (4, 5) })
		{
			writer.Write(new byte[9]); writer.Write((sbyte)a); writer.Write((sbyte)b);
			writer.Write(new byte[48]);
			foreach (float angle in new[] { -.2f, -.3f, -.4f, .2f, .3f, .4f }) writer.Write(angle);
			writer.Write(new byte[24]);
		}
		bytes.Position = 0;
		using var reader = new BinaryReader(bytes);
		var springs = new PmxReader(reader).Read().Bones.Where(b => b.Jiggle is not null).ToArray();
		Assert.Equal(new[] { 1, 2, 5 }, springs.Select(b => b.Index));
		Assert.Equal(new[] { first, second, sleeve }, springs.Select(b => b.Name));
		Assert.All(springs, b => Assert.Equal(.4f, b.Jiggle!.AngleLimit));
	}

	[Theory]
	[InlineData("左")]
	[InlineData("右")]
	public void DeformLegChainFollowsItsAnimatedThighKneeAndToe(string side)
	{
		using var bytes = new MemoryStream();
		using var writer = new BinaryWriter(bytes);
		string[] bones = ["下半身", .. new[] { "足", "ひざ", "足首", "つま先", "足D", "足D2", "ひざD", "ひざ補助", "足首D", "足先EX" }.Select(n => side + n)];
		WriteModel(writer, bonesOverride: bones, vertexBones: [6, 8, 10], parents: [-1, 0, 1, 2, 3, 0, 5, 5, 5, 7, 9],
			grants: new() { [5] = (1, 1), [7] = (2, 1), [8] = (7, .5f), [9] = (3, 1) });
		bytes.Position = 0;
		using var reader = new BinaryReader(bytes);
		var vertices = new PmxReader(reader).Read().Geometry.Vertices;
		Assert.Equal(new SourceVertexWeight(5, 1), Assert.Single(vertices[0].Influences()));
		Assert.Equal(new[] { new SourceVertexWeight(5, .5f), new SourceVertexWeight(7, .5f) },
			vertices[1].Influences().OrderBy(w => w.BoneIndex));
		Assert.Equal(new SourceVertexWeight(4, 1), Assert.Single(vertices[2].Influences()));
	}

	[Fact]
	public void StaticAccessoryOnControlKneeFollowsSelectedSkinKnee()
	{
		using var bytes = new MemoryStream();
		using var writer = new BinaryWriter(bytes);
		string[] names = ["下半身", "左足", "左ひざ", "左足首", "左足D", "左ひざD", "左足首D", "buckle", "strap"];
		WriteModel(writer, bonesOverride: names, vertexBones: [4, 5, 6, 7, 8], parents: [-1, 0, 1, 2, 0, 4, 5, 8, 2],
			grants: new() { [4] = (1, 1), [5] = (2, 1), [6] = (3, 1) });
		bytes.Position = 0;
		using var reader = new BinaryReader(bytes);
		var model = new PmxReader(reader).Read();
		Assert.Equal("ValveBiped.Bip01_L_Calf", model.Bones[5].Name);
		Assert.All(model.Geometry.Vertices.Skip(3), v => Assert.Equal(new SourceVertexWeight(5, 1), Assert.Single(v.Influences())));
	}

	[Theory]
	[InlineData(1f, 0, false)]
	[InlineData(1f, 0, true)]
	[InlineData(.5f, 0, false)]
	[InlineData(1f, .1, false)]
	public void DistinguishesAuthoredLegCopiesFromAmbiguousLegChains(float leftKneeGrant, double leftKneeOffset, bool renumber)
	{
		string[] names = ["下半身", "左足", "左ひざ", "左足首", "左足D", "左ひざD", "左足首D",
			"右足", "右ひざ", "右足首", "右足D", "右ひざD", "右足首D",
			"left hip cloth", "left knee cloth", "left shoelace", "right hip cloth", "right knee cloth", "right shoelace"];
		if (renumber)
			foreach (int index in new[] { 4, 5, 6, 10, 11, 12 })
				names[index] = $"piece_{index}";
		Vec3[] positions = [new(0, 0, 11), new(1, 0, 10), new(1, 0, 6), new(1, 0, 2),
			new(1, 0, 10), new(1 + leftKneeOffset, 0, 6), new(1, 0, 2),
			new(-1, 0, 10), new(-1, 0, 6), new(-1, 0, 2), new(-1, 0, 10), new(-1, 0, 6), new(-1, 0, 2),
			new(1, 0, 10), new(1, 0, 6), new(1, 0, 2), new(-1, 0, 10), new(-1, 0, 6), new(-1, 0, 2)];
		using var bytes = new MemoryStream();
		using var writer = new BinaryWriter(bytes);
		WriteModel(writer, bonesOverride: names, positions: positions,
			vertexBones: [4, 5, 6, 10, 11, 12, 13, 14, 15, 16, 17, 18],
			parents: [-1, 0, 1, 2, 0, 4, 5, 0, 7, 8, 0, 10, 11, 1, 2, 3, 7, 8, 9],
			grants: new() { [4] = (1, 1), [5] = (2, leftKneeGrant), [6] = (3, 1), [10] = (7, 1), [11] = (8, 1), [12] = (9, 1) });
		bytes.Position = 0;
		using var reader = new BinaryReader(bytes);
		if (leftKneeGrant != 1 || leftKneeOffset != 0)
		{
			var error = Assert.Throws<InvalidDataException>(() => new PmxReader(reader).Read());
			Assert.Contains("多条带权骨链", error.Message);
			Assert.Contains("左ひざD", error.Message);
			return;
		}

		var model = new PmxReader(reader).Read();
		Assert.Equal("ValveBiped.Bip01_L_Calf", model.Bones[5].Name);
		Assert.Equal("ValveBiped.Bip01_R_Calf", model.Bones[11].Name);
		Assert.Equal(new[] { 4, 5, 6, 10, 11, 12, 4, 5, 6, 10, 11, 12 },
			model.Geometry.Vertices.Select(vertex => Assert.Single(vertex.Influences()).BoneIndex));
	}

	[Fact]
	public void DistantFootCopiesRequireUnambiguousSpringWeightsInEveryMaterial()
	{
		var spring = new SourceJiggleBone(1, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
			0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
		SourceBone Bone(int id, string name, double z, bool dynamic = false)
		{
			var rest = Mat4.FromBoneDirection(new(0, 0, z), new(0, 0, 1));
			return new(id, name, -1, rest.Inverse(), rest, dynamic ? spring : null);
		}
		SourceBone[] bones = [Bone(0, "ValveBiped.Bip01_L_Foot", 0), Bone(1, "ValveBiped.Bip01_L_Calf", 1),
			Bone(2, "strand", 2, true), Bone(3, "other strand", 2, true)];
		SourceVertex Vertex(int bone, double z = 2) => new(new(0, 0, z), default, 0, 0, new(bone, 1), default, default);
		SourceVertex[] vertices = [Vertex(0), Vertex(2), Vertex(0), Vertex(3), Vertex(0, 0), Vertex(2, 0)];
		SourceTriangle[] faces = [new(0, 1, 2, 0), new(2, 3, 1, 1), new(4, 5, 1, 2)];
		Assert.Equal(1, PmxReader.RepairCoincidentFootWeights(vertices, faces, bones));
		Assert.Equal(Vertex(2), vertices[0]);
		Assert.Equal(Vertex(0), vertices[2]);
		Assert.Equal(Vertex(0, 0), vertices[4]);
	}

	internal static void WriteModel(BinaryWriter w, bool twist = false, string[]? bonesOverride = null,
		byte[]? vertexBones = null, int[]? parents = null, Dictionary<int, (int Bone, float Fraction)>? grants = null,
		string texture = "贴图.tga", string? secondTexture = null, Vec3[]? positions = null, Vec3[]? vertexPositions = null,
		Dictionary<int, Vec3>? fixedAxes = null)
	{
		void Text(string s)
		{
			var bytes = Encoding.UTF8.GetBytes(s);
			w.Write(bytes.Length);
			w.Write(bytes);
		}
		w.Write("PMX "u8);
		w.Write(2f);
		w.Write(new byte[] { 8,1,0,1,1,1,1,1,1 });
		Text("角色"); Text(""); Text(""); Text("");
		int vertexCount = vertexBones?.Length ?? 3;
		w.Write(vertexCount);
		for (int i = 0; i < vertexCount; i++)
		{
			var point = vertexPositions?[i] ?? new(i == 1 ? 1 : 0, 0, i == 2 ? 1 : 0);
			foreach (var value in new[] { (float)point.X, (float)point.Z, (float)point.Y, 0f, 0f, -1f, 0f, .25f })
				w.Write(value);
			if (twist)
			{
				w.Write((byte)2);
				w.Write(new byte[] { 0, 1, 2, 3 });
				foreach (var fraction in new[] { .25f, .35f, .25f, .15f }) w.Write(fraction);
			}
			else { w.Write((byte)0); w.Write(vertexBones?[i] ?? (byte)0); }
			w.Write(1f);
		}
		w.Write(secondTexture is null ? 3 : 6); w.Write(new byte[] { 0,1,2 });
		if (secondTexture is not null) w.Write(new byte[] { 0,1,2 });
		w.Write(secondTexture is null ? 1 : 2); Text(texture);
		if (secondTexture is not null) Text(secondTexture);
		w.Write(secondTexture is null ? 1 : 2);
		Material("肤", 0, 1, 1, 1);
		if (secondTexture is not null) Material("衣", 1, .25f, .5f, .75f);
		void Material(string name, byte index, float red, float green, float blue)
		{
			Text(name); Text("");
			w.Write(red); w.Write(green); w.Write(blue); w.Write(1f);
			w.Write(new byte[28 + 1 + 20]);
			w.Write(new byte[] { index,255,0,1,0 });
			Text(""); w.Write(3);
		}
		var bones = bonesOverride ?? (twist ? new[] { "右腕", "右腕捩２", "右ひじ", "右手捩3" } : ["左手首"]);
		w.Write(bones.Length);
		for (int i = 0; i < bones.Length; i++)
		{
			Text(bones[i]); Text("");
			var p = positions?[i] ?? Vec3.Zero;
			w.Write((float)p.X); w.Write((float)p.Z); w.Write((float)p.Y);
			w.Write((sbyte)(parents?[i] ?? (i - 1))); w.Write(0);
			bool hasGrant = grants?.ContainsKey(i) == true;
			bool hasAxis = fixedAxes?.ContainsKey(i) == true;
			w.Write((ushort)((hasGrant ? 0x100 : 0) | (hasAxis ? 0x400 : 0)));
			w.Write(1f); w.Write(0f); w.Write(0f);
			if (hasGrant) { var grant = grants![i]; w.Write((sbyte)grant.Bone); w.Write(grant.Fraction); }
			if (hasAxis) { var axis = fixedAxes![i]; w.Write((float)axis.X); w.Write((float)axis.Z); w.Write((float)axis.Y); }
		}
	}
}
