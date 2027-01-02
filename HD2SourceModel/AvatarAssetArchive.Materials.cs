using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using Assimp;

namespace HD2SourceModel;

public sealed partial class AvatarAssetArchive
{
	// Some glTF importers expose ai_bool as a one-byte buffer. AssimpNetter’s
	// typed getter can return false for that representation even when the byte is 1.
	internal static bool IsDoubleSided(Material material) => material.IsTwoSided ||
		material.GetProperty("$mat.twosided", TextureType.None, 0) is { PropertyType: PropertyType.Buffer, RawData: [1] };

	private static List<string> ReadMaterials(Scene scene, string model, AvatarPackage package, SourceGeometry geometry,
		string prefix, Dictionary<string, MaterialEntry> entries, Dictionary<string, SourceBaseImage> originals,
		List<SourceModelDiagnostic> diagnostics)
	{
		var materials = new List<string>();
		var textures = new Dictionary<(string, Vector4), (string Stem, byte[] Data, int Width, int Height)>();
		var triangles = geometry.Triangles.ToLookup(t => t.MaterialIndex);
		long total = 0;
		var unity = UnityMaterials(model, package);
		for (int i = 0; i < scene.MaterialCount; i++)
		{
			var m = scene.Materials[i];
			var color = m.HasColorDiffuse ? m.ColorDiffuse : Vector4.One;
			var reference = m.TextureDiffuse.FilePath ?? "";
			// A Unity material replaces the FBX one, so its color and base texture win.
			var assigned = unity.GetValueOrDefault(m.Name);
			if (assigned is not null) color = assigned.Color;
			if (assigned?.Texture is { } texturePath) reference = texturePath;
			var embedded = assigned?.Texture is null && reference.Length > 0 ? scene.GetEmbeddedTexture(reference) : null;
			var file = assigned?.Texture ?? (embedded is null && reference.Length > 0 ? package.ResolveTexture(reference, model) : null);
			if (assigned is { MissingTexture: true })
				diagnostics.Add(new("AVATAR_TEXTURE_MISSING", $"材质 {m.Name} 在 Unity 里指定的底色贴图未随包提供或格式不支持。"));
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
			if (IsDoubleSided(m)) vmt.AppendLine("\"$nocull\" \"1\"");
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

	private sealed record UnityMaterial(string? Texture, bool MissingTexture, Vector4 Color);

	/// <summary>FBX material name to the .mat the FBX importer settings assign to it.</summary>
	private static Dictionary<string, UnityMaterial> UnityMaterials(string model, AvatarPackage package)
	{
		var result = new Dictionary<string, UnityMaterial>(StringComparer.Ordinal);
		if (Text(model + ".meta") is not { } meta) return result;
		foreach (Match remap in Regex.Matches(meta,
			@"type: UnityEngine:Material\s+assembly: [^\r\n]*\s+name: ([^\r\n]*)\s+second: \{fileID: -?\d+, guid: (\w+)"))
		{
			if (package.PathOfGuid(remap.Groups[2].Value) is not { } path || Text(path) is not { } material) continue;
			var main = Regex.Match(material, @"- _MainTex:\s+m_Texture: \{fileID: -?\d+, guid: (\w+)");
			var texture = main.Success ? package.PathOfGuid(main.Groups[1].Value) : null;
			var tint = Regex.Match(material, @"- _Color: \{r: ([^,]+), g: ([^,]+), b: ([^,]+), a: ([^}]+)\}");
			float Channel(int i) => tint.Success &&
				float.TryParse(tint.Groups[i].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && float.IsFinite(v)
				? Math.Clamp(v, 0, 1) : 1;
			result[remap.Groups[1].Value.Trim().Trim('\'', '"')] =
				new(texture, main.Success && texture is null, new(Channel(1), Channel(2), Channel(3), Channel(4)));
		}
		return result;

		string? Text(string path) => package.Paths.Contains(path, StringComparer.OrdinalIgnoreCase)
			? Encoding.UTF8.GetString(package.Read(path)) : null;
	}
}
