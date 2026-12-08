using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.Json;
using SkiaSharp;

namespace HD2SourceModel;

public sealed partial class GlbAssetArchive
{
	private sealed partial class Document
	{
		private const long MaxRetainedPixelBytes = 256 * 1024 * 1024;
		private readonly Dictionary<string, MaterialEntry> _assets = new(StringComparer.OrdinalIgnoreCase);
		private readonly Dictionary<int, (int Slot, bool Textured)> _materialSlots = [];
		private readonly Dictionary<int, SourceRgbaImage> _images = [];
		private readonly Dictionary<int, Func<SourceRgbaImage>> _resizedOriginals = [];
		private readonly Dictionary<TextureVariant, string> _textureNames = [];
		private readonly List<SourceModelDiagnostic> _diagnostics = [];
		private readonly List<string> _materialNames = [];
		private long _pixelBytes;

		private readonly record struct TextureVariant(int ImageIndex, Vector4 Factor, string AlphaMode, float Cutoff);

		private (int Slot, bool Textured) GetMaterial(int index)
		{
			if (_materialSlots.TryGetValue(index, out var existing))
				return existing;

			var material = index == -1 ? default : At(Field(root, "materials"), index, "材质");
			var pbr = material.ValueKind == JsonValueKind.Undefined ? default : Field(material, "pbrMetallicRoughness");
			var factor = pbr.ValueKind == JsonValueKind.Undefined ? [1f, 1f, 1f, 1f] : Vector(pbr, "baseColorFactor", 1, 1, 1, 1);
			if (factor.Any(channel => channel is < 0 or > 1))
				throw Invalid($"材质 {index} 的 baseColorFactor 超出 0–1");

			var alphaMode = material.ValueKind == JsonValueKind.Undefined ? "OPAQUE" : String(material, "alphaMode", "OPAQUE");
			if (alphaMode is not ("OPAQUE" or "MASK" or "BLEND"))
				throw Invalid($"材质 {index} 的 alphaMode {alphaMode} 无效");
			var cutoff = alphaMode == "MASK" && Has(material, "alphaCutoff") ? FiniteFloat(Field(material, "alphaCutoff")) : 0.5f;
			if (cutoff < 0)
				throw Invalid($"材质 {index} 的 alphaCutoff 小于零");
			if (alphaMode == "BLEND")
				AddWarning("GLB_ALPHA_BLEND", "GLB BLEND 已映射为 Source 半透明意图，目标着色器仍决定最终表现。");

			var baseColorTexture = pbr.ValueKind == JsonValueKind.Undefined ? default : Field(pbr, "baseColorTexture");
			var imageIndex = baseColorTexture.ValueKind == JsonValueKind.Undefined ? -1 : GetImageIndex(baseColorTexture);
			var variant = new TextureVariant(imageIndex, new Vector4(factor[0], factor[1], factor[2], factor[3]), alphaMode, cutoff);
			var slot = _materialNames.Count;
			var stem = $"glb_{hash}_m{slot}";
			if (!_textureNames.TryGetValue(variant, out var textureName))
			{
				textureName = $"glb_{hash}_t{_textureNames.Count}";
				AddMaterialEntry(textureName, "vtf", BuildBaseTexture(variant));
				_textureNames.Add(variant, textureName);
			}

			var vmt = new StringBuilder().AppendLine("\"VertexLitGeneric\"").AppendLine("{")
				.Append("\t\"$basetexture\" \"").Append(textureName).AppendLine("\"");
			if (alphaMode == "MASK")
				vmt.AppendLine("\t\"$alphatest\" \"1\"").AppendLine("\t\"$alphatestreference\" \"0.5\"");
			if (alphaMode == "BLEND")
				vmt.AppendLine("\t\"$translucent\" \"1\"");

			if (material.ValueKind != JsonValueKind.Undefined)
			{
				if (Has(material, "doubleSided") && Field(material, "doubleSided").GetBoolean())
					vmt.AppendLine("\t\"$nocull\" \"1\"");
				if (Has(material, "normalTexture") || Has(material, "occlusionTexture") ||
					Has(material, "emissiveTexture") || Has(material, "emissiveFactor") ||
					Has(material, "extensions") || (pbr.ValueKind != JsonValueKind.Undefined &&
					(Has(pbr, "metallicRoughnessTexture") || Has(pbr, "metallicFactor") || Has(pbr, "roughnessFactor"))))
					AddWarning("GLB_BASE_COLOR_ONLY", "GLB 材质仅转换基础色及 alpha。金属度、粗糙度、法线、遮蔽、自发光及材质扩展未映射。");
			}

			vmt.AppendLine("}");
			AddMaterialEntry(stem, "vmt", Encoding.UTF8.GetBytes(vmt.ToString()));
			_materialNames.Add(stem);
			var result = (slot, imageIndex >= 0);
			_materialSlots.Add(index, result);
			return result;
		}

		private int GetImageIndex(JsonElement textureInfo)
		{
			if (Int(textureInfo, "texCoord", 0) != 0 || Has(textureInfo, "extensions"))
				throw Invalid("底色纹理只支持未变换的 TEXCOORD_0");
			var textureIndex = Int(textureInfo, "index");
			var texture = At(Field(root, "textures"), textureIndex, "纹理");
			if (!Has(texture, "source"))
				throw Invalid($"纹理 {textureIndex} 缺少标准 PNG/JPEG source");
			if (Has(texture, "sampler"))
			{
				var sampler = At(Field(root, "samplers"), Int(texture, "sampler"), "采样器");
				if (Int(sampler, "wrapS", 10497) != 10497 || Int(sampler, "wrapT", 10497) != 10497 ||
					Has(sampler, "magFilter") || Has(sampler, "minFilter"))
					AddWarning("GLB_SAMPLER", "GLB 纹理采样器采用目标格式默认的包裹和过滤。");
			}
			var index = Int(texture, "source");
			_ = At(Field(root, "images"), index, "图像");
			return index;
		}

		private SourceRgbaImage ReadImage(int index)
		{
			if (_images.TryGetValue(index, out var existing))
				return existing;

			var image = At(Field(root, "images"), index, "图像");
			var view = ReadView(Int(image, "bufferView"));
			if (view.Stride != 0)
				throw Invalid($"图像 {index} 的 bufferView 不应有步长");
			var mime = String(image, "mimeType");
			ReadOnlySpan<byte> bytes = binary.AsSpan(view.Start, view.Length);
			var format = mime switch
			{
				"image/png" when bytes.StartsWith<byte>([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) => SKEncodedImageFormat.Png,
				"image/jpeg" when bytes.StartsWith<byte>([0xFF, 0xD8, 0xFF]) => SKEncodedImageFormat.Jpeg,
				_ => throw Invalid($"图像 {index} 的内容与内嵌 PNG/JPEG 类型不符"),
			};

			var bytesInGlb = binary;
			var result = DecodeImage(bytesInGlb, view.Start, view.Length, format, index);
			var (width, height) = (result.Width, result.Height);
			while (Math.Max(result.Width, result.Height) > SourceRgbaImage.MaxSide)
				result = result.HalfSize();
			if (width != result.Width || height != result.Height)
			{
				_resizedOriginals.Add(index, () => DecodeImage(bytesInGlb, view.Start, view.Length, format, index));
				_diagnostics.Add(new("GLB_TEXTURE_RESIZED", $"images[{index}]：{width}×{height} → {result.Width}×{result.Height}"));
			}
			ReservePixels((long)result.Width * result.Height * 4);
			_images.Add(index, result);
			return result;
		}

		private static SourceRgbaImage DecodeImage(byte[] binary, int offset, int length, SKEncodedImageFormat format, int index)
		{
			using var stream = new MemoryStream(binary, offset, length, writable: false);
			using var codec = SKCodec.Create(stream);
			if (codec is null || codec.EncodedFormat != format)
				throw Invalid($"图像 {index} 无法读取 PNG/JPEG 标头");
			var info = codec.Info;
			SourceRgbaImage.ValidateSize(info.Width, info.Height, $"GLB 图像 {index}");
			var rgba = new SKImageInfo(info.Width, info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
			if (codec.GetPixels(rgba, out var pixels) != SKCodecResult.Success || pixels.Length != info.Width * info.Height * 4)
				throw Invalid($"图像 {index} 无法完整解码为 RGBA");
			return new(info.Width, info.Height, pixels);
		}

		private byte[] BuildBaseTexture(TextureVariant variant)
		{
			var image = variant.ImageIndex < 0 ? null : ReadImage(variant.ImageIndex);
			var width = image?.Width ?? 1;
			var height = image?.Height ?? 1;
			ReservePixels((long)width * height * 4);
			var vtf = CreateRgbaVtf(width, height);
			var pixels = vtf.AsSpan(64);
			var r = RgbLookup(variant.Factor.X);
			var g = RgbLookup(variant.Factor.Y);
			var b = RgbLookup(variant.Factor.Z);
			var alpha = AlphaLookup(variant);
			if (image is null)
			{
				pixels[0] = r[255];
				pixels[1] = g[255];
				pixels[2] = b[255];
				pixels[3] = alpha[255];
			}
			else
			{
				var source = image.Pixels;
				for (var i = 0; i < pixels.Length; i += 4)
				{
					pixels[i] = r[source[i]];
					pixels[i + 1] = g[source[i + 1]];
					pixels[i + 2] = b[source[i + 2]];
					pixels[i + 3] = alpha[source[i + 3]];
				}
			}
			return vtf;
		}

		private static byte[] RgbLookup(float factor)
		{
			var values = new byte[256];
			for (var i = 0; i < values.Length; i++)
			{
				var srgb = i / 255.0;
				var linear = srgb <= 0.04045 ? srgb / 12.92 : Math.Pow((srgb + 0.055) / 1.055, 2.4);
				linear *= factor;
				var result = linear <= 0.0031308 ? linear * 12.92 : 1.055 * Math.Pow(linear, 1 / 2.4) - 0.055;
				values[i] = (byte)Math.Clamp(Math.Round(result * 255), 0, 255);
			}
			return values;
		}

		private static byte[] AlphaLookup(TextureVariant variant)
		{
			var values = new byte[256];
			for (var i = 0; i < values.Length; i++)
			{
				var value = i / 255f * variant.Factor.W;
				values[i] = variant.AlphaMode switch
				{
					"OPAQUE" => 255,
					// The shared cutout pipeline thresholds at 0.5; bake MASK coverage in glTF units.
					"MASK" => value >= variant.Cutoff ? (byte)255 : (byte)0,
					_ => (byte)MathF.Round(value * 255),
				};
			}
			return values;
		}

		private void AddMaterialEntry(string name, string extension, byte[] bytes)
		{
			var path = $"materials/{name}.{extension}";
			_assets.Add(path, new MaterialEntry(path, name, extension, bytes));
		}

		private void ReservePixels(long bytes)
		{
			if (bytes > MaxRetainedPixelBytes - _pixelBytes)
				throw Invalid("解码后的基础色贴图合计超过 256 MiB");
			_pixelBytes += bytes;
		}

		private void AddWarning(string code, string message)
		{
			if (!_diagnostics.Any(diagnostic => diagnostic.Code == code))
				_diagnostics.Add(new SourceModelDiagnostic(code, message));
		}
	}
}
