using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static HD2SourceModel.Tests.SourceFormatFixtures;

namespace HD2SourceModel.Tests;

public sealed class GlbAssetArchiveTests
{
	[Fact]
	public void Open_AppliesActiveSceneWorldTransformsAndRebasesIndices()
	{
		WithArchive(TriangleFixture(), archive =>
		{
			var geometry = archive.UnboundGeometry;
			Assert.Equal(6, geometry.Vertices.Count);
			Assert.Equal(new SourceTriangle(0, 1, 2, 0), geometry.Triangles[0]);
			Assert.Equal(new SourceTriangle(3, 4, 5, 1), geometry.Triangles[1]);
			Assert.Equal(3, geometry.Parts[1].VertexStart);
			Assert.Equal(1, geometry.Parts[1].TriangleStart);

			var position = geometry.Vertices[1].Position;
			Assert.Equal(0, position.X, 4);
			Assert.Equal(-2 / 0.0254, position.Y, 4);
			Assert.Equal(3 / 0.0254, position.Z, 4);
			var expectedNormal = Vector3.Normalize(new Vector3(-0.5f, -1, 0));
			var normal = geometry.Vertices[1].Normal;
			Assert.Equal(expectedNormal.X, normal.X, 6);
			Assert.Equal(expectedNormal.Y, normal.Y, 6);
			Assert.Equal(expectedNormal.Z, normal.Z, 6);
			Assert.Empty(geometry.Vertices[1].Influences());
			Assert.Empty(archive.WithExtension("mdl"));
			Assert.Equal(2, archive.WithExtension(".VMT").Count());
			Assert.Equal(2, archive.WithExtension("vtf").Count());
		});
	}

	[Fact]
	public void Open_ConvertsOutwardGltfWindingToInwardSourceWinding()
	{
		var fixture = TriangleFixture(model => model["nodes"]![1]!["matrix"]![0] = 2);
		WithArchive(fixture, archive =>
		{
			var geometry = archive.UnboundGeometry;
			var triangle = geometry.Triangles[0];
			Assert.Equal(new SourceTriangle(0, 2, 1, 0), triangle);
			var a = geometry.Vertices[triangle.A].Position;
			var b = geometry.Vertices[triangle.B].Position;
			var c = geometry.Vertices[triangle.C].Position;
			Assert.True(Vec3.Dot(Vec3.Cross(b - a, c - a), geometry.Vertices[triangle.A].Normal) < 0);
		});
	}

	[Fact]
	public void Open_PreservesTextureRowsAndUsesSourceBottomUpV()
	{
		WithArchive(TriangleFixture(), archive =>
		{
			var vmt = Encoding.UTF8.GetString(archive.Read(archive.WithExtension("vmt").First()));
			Assert.Contains("$alphatest", vmt);
			var baseTexture = archive.WithExtension("vtf").First();
			Assert.Contains(baseTexture.FileName, vmt);
			var vtf = archive.Read(baseTexture);
			Assert.True(vtf.AsSpan(0, 4).SequenceEqual("VTF\0"u8));
			Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(vtf.AsSpan(16)));
			var height = BinaryPrimitives.ReadUInt16LittleEndian(vtf.AsSpan(18));
			Assert.Equal(2, height);
			var vertices = archive.UnboundGeometry.Vertices;
			foreach (var (index, originalGltfV) in new[] { (0, 0f), (2, 1f) })
			{
				var gltfRow = MathF.Round(originalGltfV * (height - 1));
				var sourceRow = MathF.Round((1 - vertices[index].V) * (height - 1));
				Assert.Equal(gltfRow, sourceRow);
			}

			var topPixel = 64 + 4 * (int)MathF.Round((1 - vertices[0].V) * (height - 1));
			var bottomPixel = 64 + 4 * (int)MathF.Round((1 - vertices[2].V) * (height - 1));
			Assert.Equal(new byte[] { 188, 0, 0, 0 }, vtf.AsSpan(topPixel, 4).ToArray());
			Assert.Equal(new byte[] { 0, 0, 255, 255 }, vtf.AsSpan(bottomPixel, 4).ToArray());
			vtf[topPixel] = 0;
			Assert.Equal(188, archive.Read(baseTexture)[topPixel]);
		});
	}

	[Fact]
	public void Open_ReusesTheSameTextureVariantAcrossMaterials()
	{
		var fixture = TriangleFixture(model => model["materials"]![1] = model["materials"]![0]!.DeepClone());
		WithArchive(fixture, archive =>
		{
			Assert.Equal(2, archive.WithExtension("vmt").Count());
			Assert.Single(archive.WithExtension("vtf"));
		});
	}

	[Fact]
	public void Open_GeneratesNormalsForAnUnindexedTriangle()
	{
		var fixture = TriangleFixture(model =>
		{
			var first = model["meshes"]![0]!["primitives"]![0]!.AsObject();
			first.Remove("indices");
			first["attributes"]!.AsObject().Remove("NORMAL");
		});
		WithArchive(fixture, archive =>
		{
			var normal = archive.UnboundGeometry.Vertices[0].Normal;
			Assert.Equal(new Vec3(0, -1, 0), normal);
			Assert.Equal(new SourceTriangle(0, 1, 2, 0), archive.UnboundGeometry.Triangles[0]);
		});
	}

	[Theory]
	[InlineData(false, -1, 0)]
	[InlineData(true, 0, 1)]
	public void Open_RepairsZeroNormalsWithoutChangingValidNormals(bool degenerate, double expectedY, double expectedZ)
	{
		var fixture = TriangleFixture(normal0: Vector3.Zero, degenerate: degenerate);
		WithArchive(fixture, archive =>
		{
			var geometry = archive.UnboundGeometry;
			Assert.Equal(new Vec3(0, expectedY, expectedZ), geometry.Vertices[0].Normal);
			var valid = geometry.Vertices[1].Normal;
			Assert.Equal(-1 / Math.Sqrt(5), valid.X, 6);
			Assert.Equal(-2 / Math.Sqrt(5), valid.Y, 6);
			Assert.Equal(0, valid.Z, 6);
			Assert.Equal(new SourceTriangle(0, 1, degenerate ? 1 : 2, 0), geometry.Triangles[0]);
		});
	}

	[Fact]
	public void Open_ShrinksLargeImagesAndKeepsOriginalForReadback()
	{
		using var bitmap = new SkiaSharp.SKBitmap(4097, 2);
		bitmap.Erase(SkiaSharp.SKColors.Red);
		using var png = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
		WithFile(TriangleFixture(image: png.ToArray()), path =>
		{
			using var archive = GlbAssetArchive.Open(path, retainOriginalImages: true);
			var entry = archive.WithExtension("vtf").First();
			var vtf = archive.Read(entry);
			Assert.Equal(2049, BinaryPrimitives.ReadUInt16LittleEndian(vtf.AsSpan(16)));
			Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(vtf.AsSpan(18)));
			var original = archive.ReadOriginalBaseImage(entry.FileName);
			Assert.NotNull(original);
			Assert.Equal((4097, 2), (original.Width, original.Height));
		});
	}

	[Fact]
	public void Open_DecodesEmbeddedJpegWithOpaqueAlpha()
	{
		var jpeg = Convert.FromBase64String(
			"/9j//gAPTGF2YzYzLjEuMTAyAP/bAEMACAQEBAQEBQUFBQUFBgYGBgYGBgYGBgcHBwgICAcH" +
			"BwYGBwcICAgICQkJCAgICAkJCgoKDAwLCw4ODhERFP/EAaIAAAEFAQEBAQEBAAAAAAAAAAAB" +
			"AgMEBQYHCAkKCwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoLEAACAQMDAgQDBQUEBAAA" +
			"AX0BAgMABBEFEiExQQYTUWEHInEUMoGRoQgjQrHBFVLR8CQzYnKCCQoWFxgZGiUmJygpKjQ1" +
			"Njc4OTpDREVGR0hJSlNUVVZXWFlaY2RlZmdoaWpzdHV2d3h5eoOEhYaHiImKkpOUlZaXmJma" +
			"oqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4eLj5OXm5+jp6vHy8/T19vf4" +
			"+foRAAIBAgQEAwQHBQQEAAECdwABAgMRBAUhMQYSQVEHYXETIjKBCBRCkaGxwQkjM1LwFWJy" +
			"0QoWJDThJfEXGBkaJicoKSo1Njc4OTpDREVGR0hJSlNUVVZXWFlaY2RlZmdoaWpzdHV2d3h5" +
			"eoKDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ" +
			"2uLj5OXm5+jp6vLz9PX29/j5+v/AABEIAAgACAMBEgACEgADEgD/2gAMAwEAAhEDEQA/AJaK" +
			"/PwPvgP/2Q==");
		var fixture = TriangleFixture(model =>
		{
			var material = model["materials"]![0]!.AsObject();
			material.Remove("alphaMode");
			material["pbrMetallicRoughness"]!.AsObject().Remove("baseColorFactor");
		}, jpeg, "image/jpeg");
		WithArchive(fixture, archive =>
		{
			var vtf = archive.Read(archive.WithExtension("vtf").First());
			Assert.Equal(64 + 8 * 8 * 4, vtf.Length);
			Assert.Equal(8, BinaryPrimitives.ReadUInt16LittleEndian(vtf.AsSpan(16)));
			Assert.Equal(8, BinaryPrimitives.ReadUInt16LittleEndian(vtf.AsSpan(18)));
			Assert.InRange(vtf[64], 217, 223);
			Assert.InRange(vtf[65], 107, 113);
			Assert.InRange(vtf[66], 17, 23);
			Assert.Equal(255, vtf[67]);
		});
	}

	[Theory]
	[InlineData("external-image", "bufferView")]
	[InlineData("external-buffer", "BIN")]
	[InlineData("skinned", "蒙皮")]
	[InlineData("cycle", "环")]
	[InlineData("bad-range", "越出缓冲区")]
	[InlineData("bad-index", "顶点索引")]
	[InlineData("morph-target", "形变")]
	[InlineData("required-extension", "必需扩展")]
	[InlineData("unsupported-mode", "TRIANGLES")]
	[InlineData("missing-uv", "TEXCOORD_0")]
	[InlineData("invalid-png", "PNG/JPEG")]
	public void Open_RejectsUnsupportedOrDamagedInput(string condition, string message)
	{
		var fixture = TriangleFixture(model =>
		{
			var primitive = model["meshes"]![0]!["primitives"]![0]!.AsObject();
			var node = model["nodes"]![1]!.AsObject();
			switch (condition)
			{
				case "external-image": model["images"]![0]!["uri"] = "../../image.png"; break;
				case "external-buffer": model["buffers"]![0]!["uri"] = "remote.bin"; break;
				case "skinned": node["skin"] = 0; break;
				case "cycle": node["children"] = new JsonArray(0); break;
				case "bad-range": model["accessors"]![0]!["count"] = 1_000_000; break;
				case "bad-index": model["accessors"]![3]!["bufferView"] = 1; break;
				case "morph-target": primitive["targets"] = new JsonArray(new JsonObject { ["POSITION"] = 0 }); break;
				case "required-extension": model["extensionsRequired"] = new JsonArray("KHR_draco_mesh_compression"); break;
				case "unsupported-mode": primitive["mode"] = 5; break;
				case "missing-uv": primitive["attributes"]!.AsObject().Remove("TEXCOORD_0"); break;
				case "invalid-png": model["images"]![0]!["bufferView"] = 0; break;
			}
		});

		WithFile(fixture, path =>
		{
			var exception = Assert.Throws<InvalidDataException>(() => GlbAssetArchive.Open(path));
			Assert.Contains(message, exception.Message);
		});
	}

	[Fact]
	public void Open_RejectsTruncatedBuffers()
	{
		WithFile(TriangleFixture()[..^1], path =>
			Assert.Throws<InvalidDataException>(() => GlbAssetArchive.Open(path)));
	}

	internal static byte[] BuildGlb(object model, byte[] binary)
	{
		var json = JsonSerializer.SerializeToUtf8Bytes(model);
		var jsonPadding = (4 - json.Length % 4) % 4;
		var binPadding = (4 - binary.Length % 4) % 4;
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream);
		writer.Write("glTF"u8);
		writer.Write(2);
		writer.Write(28 + json.Length + jsonPadding + binary.Length + binPadding);
		writer.Write(json.Length + jsonPadding);
		writer.Write("JSON"u8);
		writer.Write(json);
		for (var i = 0; i < jsonPadding; i++)
			writer.Write((byte)' ');
		writer.Write(binary.Length + binPadding);
		writer.Write("BIN\0"u8);
		writer.Write(binary);
		writer.Write(new byte[binPadding]);
		return stream.ToArray();
	}

	private static byte[] TriangleFixture(Action<JsonObject>? mutate = null, byte[]? image = null, string mime = "image/png",
		Vector3? normal0 = null, bool degenerate = false)
	{
		using var bin = new MemoryStream();
		using var writer = new BinaryWriter(bin);
		foreach (var coordinate in new[] { 0f, 0, 0, 1, 0, 0, 0, 1, 0 })
			writer.Write(coordinate);
		var firstNormal = normal0 ?? new Vector3(0.7071068f, 0, 0.7071068f);
		foreach (var coordinate in new[] { firstNormal.X, firstNormal.Y, firstNormal.Z, 0.7071068f, 0, 0.7071068f, 0.7071068f, 0, 0.7071068f })
			writer.Write(coordinate);
		foreach (var coordinate in new[] { 0f, 0, 1, 0, 0, 1 })
			writer.Write(coordinate);
		writer.Write((ushort)0);
		writer.Write((ushort)1);
		writer.Write((ushort)(degenerate ? 1 : 2));
		writer.Write((ushort)0);
		image ??= Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAACCAYAAACZgbYnAAAAEklEQVR4nGP4z8DQwMDA8P8/AA7+A35TPsZnAAAAAElFTkSuQmCC");
		writer.Write(image);
		var model = JsonNode.Parse("""
			{
			  "asset":{"version":"2.0"}, "scene":1,
			  "scenes":[{"nodes":[2]},{"nodes":[0]}],
			  "nodes":[
			    {"translation":[2,3,2],"children":[1]},
			    {"matrix":[-2,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1],"mesh":0},
			    {"mesh":99}
			  ],
			  "buffers":[{"byteLength":0}],
			  "bufferViews":[
			    {"buffer":0,"byteOffset":0,"byteLength":36},
			    {"buffer":0,"byteOffset":36,"byteLength":36},
			    {"buffer":0,"byteOffset":72,"byteLength":24},
			    {"buffer":0,"byteOffset":96,"byteLength":6},
			    {"buffer":0,"byteOffset":104,"byteLength":0}
			  ],
			  "accessors":[
			    {"bufferView":0,"componentType":5126,"count":3,"type":"VEC3"},
			    {"bufferView":1,"componentType":5126,"count":3,"type":"VEC3"},
			    {"bufferView":2,"componentType":5126,"count":3,"type":"VEC2"},
			    {"bufferView":3,"componentType":5123,"count":3,"type":"SCALAR"}
			  ],
			  "images":[{"bufferView":4,"mimeType":"image/png"}],
			  "textures":[{"source":0}],
			  "materials":[
			    {"alphaMode":"MASK","alphaCutoff":0.75,"pbrMetallicRoughness":{"baseColorFactor":[0.5,1,1,1],"baseColorTexture":{"index":0}}},
			    {"pbrMetallicRoughness":{"baseColorFactor":[1,0,0,1]}}
			  ],
			  "meshes":[{"primitives":[
			    {"attributes":{"POSITION":0,"NORMAL":1,"TEXCOORD_0":2},"indices":3,"material":0},
			    {"attributes":{"POSITION":0,"NORMAL":1,"TEXCOORD_0":2},"indices":3,"material":1}
			  ]}]
			}
			""")!.AsObject();
		model["buffers"]![0]!["byteLength"] = (int)bin.Length;
		model["bufferViews"]![4]!["byteLength"] = image.Length;
		model["images"]![0]!["mimeType"] = mime;
		mutate?.Invoke(model);
		return BuildGlb(model, bin.ToArray());
	}

	private static void WithArchive(byte[] bytes, Action<GlbAssetArchive> test)
	{
		WithFile(bytes, path =>
		{
			using var archive = GlbAssetArchive.Open(path);
			test(archive);
		});
	}

	private static void WithFile(byte[] bytes, Action<string> test)
	{
		var path = WriteTempFile(".glb", bytes);
		try
		{
			test(path);
		}
		finally
		{
			File.Delete(path);
		}
	}
}
