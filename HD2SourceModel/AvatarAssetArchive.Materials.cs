using System.Numerics;
using System.Text;
using Assimp;

namespace HD2SourceModel;

public sealed partial class AvatarAssetArchive
{
	private static List<string> ReadMaterials(Scene scene, string model, AvatarPackage package, SourceGeometry geometry,
		string prefix, Dictionary<string, MaterialEntry> entries, Dictionary<string, SourceBaseImage> originals,
		List<SourceModelDiagnostic> diagnostics)
	{
		var materials = new List<string>();
		var textures = new Dictionary<(string, Vector4), (string Stem, byte[] Data, int Width, int Height)>();
		var triangles = geometry.Triangles.ToLookup(t => t.MaterialIndex);
		long total = 0;
		for (int i = 0; i < scene.MaterialCount; i++)
		{
			var m = scene.Materials[i];
			var color = m.HasColorDiffuse ? m.ColorDiffuse : Vector4.One;
			var reference = m.TextureDiffuse.FilePath ?? "";
			var embedded = reference.Length > 0 ? scene.GetEmbeddedTexture(reference) : null;
			var file = embedded is null && reference.Length > 0 ? package.ResolveTexture(reference, model) : null;
			if (reference.Length > 0 && embedded is null && file is null)
				diagnostics.Add(new("AVATAR_TEXTURE_MISSING", $"材质 {m.Name} 的底色 {reference} 未随包提供。散装 FBX 请与贴图一起打成 ZIP。"));
			string key = file ?? reference;
			if (!textures.TryGetValue((key, color), out var texture))
			{
				SourceRgbaImage pixels;
				if (embedded is not null && embedded.IsCompressed)
					pixels = PmxAssetArchive.Decode(embedded.CompressedData, embedded.Filename);
				else if (embedded is not null) throw new InvalidDataException($"不支持的未压缩内嵌纹理：{reference}");
				else if (file is not null) pixels = PmxAssetArchive.Decode(package.Read(file), file);
				else pixels = new(1, 1, [255, 255, 255, 255]);
				var original = pixels;
				while (Math.Max(pixels.Width, pixels.Height) > SourceRgbaImage.MaxSide) pixels = pixels.HalfSize();
				if (original != pixels) diagnostics.Add(new("AVATAR_TEXTURE_RESIZED", $"{key}：{original.Width}×{original.Height} → {pixels.Width}×{pixels.Height}"));
				total += original.Pixels.LongLength;
				if (total > 512L << 20) throw new InvalidDataException("VRChat 材质超出像素预算。");
				string stem = $"{prefix}_t{textures.Count}";
				byte[] data = CreateRgbaVtf(pixels.Width, pixels.Height);
				if (embedded is not null || file is not null)
					originals.Add(stem, new(key, original.Width, original.Height, original.Pixels) { AlphaFactor = color.W });
				float[] factors = [color.X, color.Y, color.Z, color.W];
				if (color == Vector4.One) pixels.Pixels.CopyTo(data, 64);
				else for (int p = 0; p < pixels.Pixels.Length; p++) data[64+p] = (byte)Math.Clamp(MathF.Round(pixels.Pixels[p] * factors[p % 4]), 0, 255);
				texture = (stem, data, pixels.Width, pixels.Height);
				textures.Add((key, color), texture);
				Add(stem, "vtf", data);
			}
			var material = $"{prefix}_m{i}";
			var alpha = MaterialAlpha.Measure(texture.Data.AsSpan(64), texture.Width, texture.Height, geometry.Vertices, triangles[i]);
			var vmt = new StringBuilder("VertexLitGeneric\n{\n").AppendLine($"\"$basetexture\" \"{texture.Stem}\"");
			if (m.IsTwoSided) vmt.AppendLine("\"$nocull\" \"1\"");
			if (alpha.Mode == MaterialAlphaMode.Cutout) vmt.AppendLine("\"$alphatest\" \"1\"");
			if (alpha.Mode == MaterialAlphaMode.Translucent) vmt.AppendLine("\"$translucent\" \"1\"");
			Add(material, "vmt", Encoding.UTF8.GetBytes(vmt.AppendLine("}").ToString()));
			materials.Add(material);
		}
		return materials;

		void Add(string stem, string ext, byte[] data)
		{
			string path = $"materials/{stem}.{ext}";
			entries.Add(path, new(path, stem, ext, data));
		}
	}
}
