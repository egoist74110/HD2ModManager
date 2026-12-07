using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;

namespace HD2SourceModel;

/// <summary>Read-only material assets and static character geometry from a self-contained GLB 2.0.</summary>
public sealed partial class GlbAssetArchive : ISourceAssetArchive
{
	private const int MaxFileBytes = 256 * 1024 * 1024;
	private const int MaxJsonBytes = 16 * 1024 * 1024;
	private const int MaxVertices = 2_000_000;
	private const int MaxTriangles = 4_000_000;
	private const uint JsonChunk = 0x4E4F534A;
	private const uint BinaryChunk = 0x004E4942;
	private const double MetresPerInch = 0.0254;
	private readonly Dictionary<string, MaterialEntry> _entries;
	private readonly IReadOnlyCollection<ISourceAssetEntry> _entryView;
	private readonly Lazy<SourceCharacter> _character;
	private volatile bool _disposed;

	private sealed record MaterialEntry(string Path, string FileName, string Extension, byte[] Data) : ISourceAssetEntry
	{
		public string Directory => "materials";
		public long TotalLength => Data.LongLength;
	}

	private GlbAssetArchive(
		string name, SourceGeometry geometry, IReadOnlyList<string> materialNames,
		Dictionary<string, MaterialEntry> entries, SourceModelDiagnostic[] diagnostics)
	{
		_entries = entries;
		_entryView = Array.AsReadOnly(entries.Values.Cast<ISourceAssetEntry>().ToArray());
		UnboundGeometry = geometry;
		_character = new Lazy<SourceCharacter>(() =>
		{
			var character = StaticHumanoidBinder.Bind(name, geometry, materialNames);
			return character with { Model = character.Model with { Diagnostics = [.. character.Model.Diagnostics, .. diagnostics] } };
		});
	}

	internal SourceGeometry UnboundGeometry { get; }

	public SourceCharacter Character
	{
		get
		{
			ObjectDisposedException.ThrowIf(_disposed, this);
			return _character.Value;
		}
	}

	public IReadOnlyCollection<ISourceAssetEntry> Entries => _entryView;

	public static GlbAssetArchive Open(string path)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		using var stream = File.OpenRead(path);
		if (stream.Length is < 20 or > MaxFileBytes)
			throw Invalid("文件长度超出范围（最大 256 MiB）");
		try
		{
			using var reader = new BinaryReader(stream);
			if (reader.ReadUInt32() != 0x46546C67 || reader.ReadUInt32() != 2 || reader.ReadUInt32() != stream.Length)
				throw Invalid("文件头不是有效的 GLB 2.0，或声明长度与文件不符");
			var jsonLength = ReadChunkLength(reader, out var firstType);
			if (firstType != JsonChunk || jsonLength is 0 or > MaxJsonBytes)
				throw Invalid("首块必须为 JSON，且最多 16 MiB");
			var jsonBytes = reader.ReadBytes(jsonLength);
			using var json = JsonDocument.Parse(jsonBytes);
			byte[]? binary = null;
			var afterJson = true;
			while (stream.Position < stream.Length)
			{
				var length = ReadChunkLength(reader, out var type);
				if (type == BinaryChunk)
				{
					if (!afterJson)
						throw Invalid("BIN 块必须紧接 JSON 且只出现一次");
					binary = reader.ReadBytes(length);
				}
				else if (type == JsonChunk)
					throw Invalid("JSON 块重复");
				else
					stream.Position += length; // glTF requires unknown chunk types to be ignored.
				afterJson = false;
			}
			if (binary is null)
				throw Invalid("缺少内嵌 BIN 块");
			using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
			hash.AppendData(jsonBytes);
			hash.AppendData(binary);
			var prefix = Convert.ToHexString(hash.GetHashAndReset().AsSpan(0, 8)).ToLowerInvariant();
			return new Document(json.RootElement, binary, prefix).Read(Path.GetFileNameWithoutExtension(path));
		}
		catch (Exception exception) when (exception is EndOfStreamException or JsonException or InvalidOperationException or FormatException)
		{
			throw Invalid("GLB 数据被截断或 JSON 字段类型无效", exception);
		}
	}

	private static int ReadChunkLength(BinaryReader reader, out uint type)
	{
		var count = reader.ReadUInt32();
		type = reader.ReadUInt32();
		if (count % 4 != 0 || count > reader.BaseStream.Length - reader.BaseStream.Position)
			throw Invalid("块长度未对齐或越出文件");
		return (int)count;
	}

	public ISourceAssetEntry? Find(string path)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		return _entries.GetValueOrDefault(path.Replace('\\', '/').TrimStart('/'));
	}

	public IEnumerable<ISourceAssetEntry> WithExtension(string extension)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentException.ThrowIfNullOrWhiteSpace(extension);
		var wanted = extension.TrimStart('.');
		return _entryView.Where(entry => string.Equals(entry.Extension, wanted, StringComparison.OrdinalIgnoreCase));
	}

	public bool TryRead(ISourceAssetEntry entry, out byte[] data)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentNullException.ThrowIfNull(entry);
		if (entry is MaterialEntry owned && ReferenceEquals(_entries.GetValueOrDefault(owned.Path), owned))
		{
			data = (byte[])owned.Data.Clone();
			return true;
		}
		data = [];
		return false;
	}

	public byte[] Read(ISourceAssetEntry entry) =>
		TryRead(entry, out var bytes) ? bytes : throw Invalid("材质条目不属于此 GLB");

	public void Dispose() => _disposed = true;

	private static InvalidDataException Invalid(string message, Exception? inner = null) => new($"GLB：{message}。", inner);

	private static JsonElement Field(JsonElement item, string key) =>
		item.TryGetProperty(key, out var value) ? value : default;

	private static bool Has(JsonElement item, string key) => Field(item, key).ValueKind != JsonValueKind.Undefined;

	private static int Int(JsonElement item, string key, int? fallback = null)
	{
		var value = Field(item, key);
		if (value.ValueKind == JsonValueKind.Undefined && fallback is { } supplied)
			return supplied;
		if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var result))
			throw Invalid($"{key} 必须是整数");
		return result;
	}

	private static string String(JsonElement item, string key, string? fallback = null)
	{
		var value = Field(item, key);
		if (value.ValueKind == JsonValueKind.Undefined && fallback is not null)
			return fallback;
		if (value.ValueKind != JsonValueKind.String)
			throw Invalid($"{key} 必须是字符串");
		return value.GetString()!;
	}

	private static int Count(JsonElement array) =>
		array.ValueKind == JsonValueKind.Undefined ? 0 : array.GetArrayLength();

	private static JsonElement At(JsonElement array, int index, string description)
	{
		if (index < 0 || index >= Count(array))
			throw Invalid($"{description} 索引 {index} 越界");
		return array[index];
	}

	private static float FiniteFloat(JsonElement value)
	{
		var number = value.GetSingle();
		if (!float.IsFinite(number))
			throw Invalid("数值必须有限");
		return number;
	}

	private static float[] Vector(JsonElement item, string key, params float[] defaults)
	{
		var values = Field(item, key);
		if (values.ValueKind == JsonValueKind.Undefined)
			return defaults;
		if (Count(values) != defaults.Length)
			throw Invalid($"{key} 的元素个数不正确");
		return values.EnumerateArray().Select(FiniteFloat).ToArray();
	}

	private sealed partial class Document(JsonElement root, byte[] binary, string hash)
	{
		private readonly List<SourceVertex> _vertices = [];
		private readonly List<SourceTriangle> _triangles = [];
		private readonly List<SourceGeometryPart> _parts = [];
		private int _bufferLength;
		private int _recoveredNormals;
		private int _fallbackNormals;

		public GlbAssetArchive Read(string name)
		{
			var asset = Field(root, "asset");
			if (asset.ValueKind != JsonValueKind.Object || String(asset, "version") != "2.0" ||
				String(asset, "minVersion", "2.0") != "2.0")
				throw Invalid("只支持 glTF 2.0");
			if (Count(Field(root, "skins")) != 0 || Count(Field(root, "animations")) != 0)
				throw Invalid("已绑骨或含动画的模型不适用于静态绑定");
			var extensions = Field(root, "extensionsRequired");
			if (Count(extensions) != 0)
				throw Invalid($"当前不支持必需扩展 {string.Join(", ", extensions.EnumerateArray().Select(extension => extension.GetString()))}");

			var buffers = Field(root, "buffers");
			if (Count(buffers) != 1 || Has(buffers[0], "uri"))
				throw Invalid("只支持单个内嵌 BIN 缓冲区");
			_bufferLength = Int(buffers[0], "byteLength");
			if (_bufferLength <= 0 || _bufferLength > binary.Length || binary.Length - _bufferLength > 3)
				throw Invalid("BIN 缓冲区声明长度无效");

			var images = Field(root, "images");
			for (var i = 0; i < Count(images); i++)
			{
				if (Has(images[i], "uri"))
					throw Invalid($"图像 {i} 必须通过内嵌 bufferView 提供");
			}

			ReadScene();
			if (_triangles.Count == 0)
				throw Invalid("活动场景中没有三角形");
			if (_recoveredNormals + _fallbackNormals > 0)
				AddWarning("GLB_NORMALS_REPAIRED",
					$"GLB 提供的法线中，{_recoveredNormals} 个由相邻三角形恢复，{_fallbackNormals} 个无法从邻面恢复，使用朝上的法线。");
			return new GlbAssetArchive(name, new SourceGeometry(_vertices.AsReadOnly(), _triangles.AsReadOnly(), _parts.AsReadOnly()),
				_materialNames.AsReadOnly(), _assets, _diagnostics.ToArray());
		}

		private void ReadScene()
		{
			var nodes = Field(root, "nodes");
			var meshes = Field(root, "meshes");
			var scene = At(Field(root, "scenes"), Int(root, "scene", 0), "场景");
			var queue = new Stack<(int Index, Matrix4x4 Parent)>();
			PushChildren(queue, Field(scene, "nodes"), Matrix4x4.Identity, Count(nodes));
			var visited = new HashSet<int>();
			while (queue.TryPop(out var item))
			{
				var node = At(nodes, item.Index, "节点");
				if (!visited.Add(item.Index))
					throw Invalid($"节点 {item.Index} 在活动场景中重复出现或形成环");
				if (Has(node, "skin") || Has(node, "weights"))
					throw Invalid($"节点 {item.Index} 使用蒙皮或形变目标");
				if (Field(node, "extensions") is { ValueKind: JsonValueKind.Object } extensions &&
					Has(extensions, "EXT_mesh_gpu_instancing"))
					throw Invalid("当前不支持 EXT_mesh_gpu_instancing");
				var world = LocalTransform(node) * item.Parent;
				if (Has(node, "mesh"))
				{
					var meshIndex = Int(node, "mesh");
					var mesh = At(meshes, meshIndex, "网格");
					if (Has(mesh, "weights"))
						throw Invalid($"网格 {meshIndex} 使用形变目标");
					var primitives = Field(mesh, "primitives");
					for (var i = 0; i < Count(primitives); i++)
						ReadPrimitive(primitives[i], world, $"node_{item.Index}/mesh_{meshIndex}/primitive_{i}");
				}
				PushChildren(queue, Field(node, "children"), world, Count(nodes));
			}
		}

		private static void PushChildren(Stack<(int Index, Matrix4x4 Parent)> queue, JsonElement children, Matrix4x4 world, int nodeCount)
		{
			if (Count(children) > nodeCount - queue.Count)
				throw Invalid("活动场景的节点引用数量超出节点总数");
			for (var i = Count(children) - 1; i >= 0; i--)
				queue.Push((children[i].GetInt32(), world));
		}

		private static Matrix4x4 LocalTransform(JsonElement node)
		{
			if (Has(node, "matrix"))
			{
				if (Has(node, "translation") || Has(node, "rotation") || Has(node, "scale"))
					throw Invalid("节点不能同时提供 matrix 和 TRS");
				var m = Vector(node, "matrix", new float[16]);
				if (m[3] != 0 || m[7] != 0 || m[11] != 0 || m[15] != 1)
					throw Invalid("节点矩阵必须是仿射变换");
				// glTF's column-major column-vector matrix transposes into Numerics' row-vector convention.
				return new Matrix4x4(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7],
					m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15]);
			}

			var t = Vector(node, "translation", 0, 0, 0);
			var s = Vector(node, "scale", 1, 1, 1);
			var r = Vector(node, "rotation", 0, 0, 0, 1);
			var rotation = new Quaternion(r[0], r[1], r[2], r[3]);
			if (MathF.Abs(rotation.LengthSquared() - 1) > 0.001f)
				throw Invalid("节点 rotation 必须是单位四元数");
			return Matrix4x4.CreateScale(s[0], s[1], s[2]) *
				Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(rotation)) *
				Matrix4x4.CreateTranslation(t[0], t[1], t[2]);
		}

		private void ReadPrimitive(JsonElement primitive, Matrix4x4 world, string name)
		{
			if (Int(primitive, "mode", 4) != 4 || Has(primitive, "targets"))
				throw Invalid($"{name} 只支持无形变的 TRIANGLES");
			var attributes = Field(primitive, "attributes");
			foreach (var attribute in attributes.EnumerateObject())
			{
				if (attribute.Name.StartsWith("JOINTS_", StringComparison.Ordinal) ||
					attribute.Name.StartsWith("WEIGHTS_", StringComparison.Ordinal))
					throw Invalid($"{name} 包含蒙皮权重");
				if (attribute.Name.StartsWith("COLOR_", StringComparison.Ordinal))
					AddWarning("GLB_VERTEX_COLOR", "GLB 的顶点颜色不参与材质适配。");
			}
			var positions = ReadAccessor(Int(attributes, "POSITION"), "VEC3", AccessorUse.Vector);
			var normals = Has(attributes, "NORMAL") ? ReadAccessor(Int(attributes, "NORMAL"), "VEC3", AccessorUse.Vector) : default;
			var uv = Has(attributes, "TEXCOORD_0") ? ReadAccessor(Int(attributes, "TEXCOORD_0"), "VEC2", AccessorUse.Uv) : default;
			var indices = Has(primitive, "indices") ? ReadAccessor(Int(primitive, "indices"), "SCALAR", AccessorUse.Index) : default;
			if ((normals.Count != 0 && normals.Count != positions.Count) || (uv.Count != 0 && uv.Count != positions.Count))
				throw Invalid($"{name} 的顶点属性数量不一致");
			var indexCount = indices.Count == 0 ? positions.Count : indices.Count;
			if (indexCount % 3 != 0)
				throw Invalid($"{name} 的索引数不能构成完整三角形");
			if (positions.Count > MaxVertices - _vertices.Count || indexCount / 3 > MaxTriangles - _triangles.Count)
				throw Invalid("活动场景超过 200 万顶点或 400 万三角形");
			var determinant = world.GetDeterminant();
			if (!float.IsFinite(determinant) || determinant == 0 || !Matrix4x4.Invert(world, out var inverse))
				throw Invalid($"{name} 的世界变换不可逆");
			var normalMatrix = Matrix4x4.Transpose(inverse);
			var sourceMaterial = Int(primitive, "material", -1);
			if (sourceMaterial < 0 && Has(primitive, "material"))
				throw Invalid($"{name} 的材质索引越界");
			var (materialIndex, textured) = GetMaterial(sourceMaterial);
			if (textured && uv.Count == 0)
				throw Invalid($"{name} 的底色纹理缺少 TEXCOORD_0");

			var vertexStart = _vertices.Count;
			var triangleStart = _triangles.Count;
			var sourcePositions = new Vec3[positions.Count];
			var sourceNormals = new Vec3[positions.Count];
			var generateAllNormals = normals.Count == 0;
			bool[]? repairNormal = null;
			for (var i = 0; i < positions.Count; i++)
			{
				var position = Vector3.Transform(positions.Vector3(i), world);
				if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z))
					throw Invalid($"{name} 的世界坐标包含非有限数值");
				sourcePositions[i] = Reorient(position, 1 / MetresPerInch);
				if (generateAllNormals)
					continue;
				sourceNormals[i] = UnitOrZero(Reorient(Vector3.TransformNormal(normals.Vector3(i), normalMatrix)));
				if (sourceNormals[i] == Vec3.Zero)
				{
					repairNormal ??= new bool[positions.Count];
					repairNormal[i] = true;
				}
			}

			for (var i = 0; i < indexCount; i += 3)
			{
				var a = ReadIndex(indices, i, positions.Count);
				var b = ReadIndex(indices, i + 1, positions.Count);
				var c = ReadIndex(indices, i + 2, positions.Count);
				if (determinant < 0)
					(b, c) = (c, b);
				// The shared retargeter expects the inward winding of Source VTX. Normals
				// generated below still use glTF's outward-facing order.
				_triangles.Add(new SourceTriangle(vertexStart + a, vertexStart + c, vertexStart + b, materialIndex));
				if (generateAllNormals || (repairNormal is not null && (repairNormal[a] || repairNormal[b] || repairNormal[c])))
				{
					// The cross product weights each adjacent face by its area and is zero for degenerate faces.
					var faceNormal = Vec3.Cross(sourcePositions[b] - sourcePositions[a], sourcePositions[c] - sourcePositions[a]);
					if (generateAllNormals || repairNormal![a]) sourceNormals[a] += faceNormal;
					if (generateAllNormals || repairNormal![b]) sourceNormals[b] += faceNormal;
					if (generateAllNormals || repairNormal![c]) sourceNormals[c] += faceNormal;
				}
			}

			for (var i = 0; i < positions.Count; i++)
			{
				var normal = sourceNormals[i];
				var repaired = repairNormal?[i] == true;
				if (generateAllNormals || repaired)
				{
					normal = UnitOrZero(normal);
					if (normal == Vec3.Zero)
					{
						normal = new Vec3(0, 0, 1);
						if (repaired) _fallbackNormals++;
					}
					else if (repaired)
						_recoveredNormals++;
				}
				// glTF UVs start at the top, while the shared Source sampler uses row = (1 - V) * (height - 1).
				// Keep image rows in their original order and normalize V once here.
				var u = uv.Count == 0 ? 0 : uv.Float(i, 0);
				var v = uv.Count == 0 ? 0 : 1 - uv.Float(i, 1);
				_vertices.Add(new SourceVertex(sourcePositions[i], normal, u, v, default, default, default));
			}
			_parts.Add(new SourceGeometryPart("GLB", name, vertexStart, positions.Count, triangleStart, indexCount / 3)
			{
				BodyPartIndex = _parts.Count,
				ModelIndex = 0,
			});
		}

		private static Vec3 Reorient(Vector3 vector, double scale = 1) =>
			new(vector.X * scale, -vector.Z * scale, vector.Y * scale);

		private static Vec3 UnitOrZero(Vec3 value)
		{
			var length = value.Length;
			return length > 0 && double.IsFinite(length) ? value / length : Vec3.Zero;
		}

		private static int ReadIndex(Accessor accessor, int index, int vertexCount)
		{
			var value = accessor.Count == 0 ? (uint)index : accessor.Unsigned(index, 0);
			if (value >= vertexCount)
				throw Invalid($"三角形顶点索引 {value} 越界");
			return (int)value;
		}

		private enum AccessorUse { Vector, Index, Uv }

		private readonly record struct BufferView(int Start, int Length, int Stride);

		private BufferView ReadView(int index)
		{
			var view = At(Field(root, "bufferViews"), index, "缓冲区视图");
			if (Int(view, "buffer") != 0)
				throw Invalid("bufferView 必须引用内嵌 BIN");
			if (Field(view, "extensions") is { ValueKind: JsonValueKind.Object } extensions &&
				Has(extensions, "EXT_meshopt_compression"))
				throw Invalid("当前不支持 EXT_meshopt_compression");
			var start = Int(view, "byteOffset", 0);
			var length = Int(view, "byteLength");
			var stride = Int(view, "byteStride", 0);
			if (start < 0 || length <= 0 || length > _bufferLength - start ||
				(Has(view, "byteStride") && (stride < 4 || stride > 252 || stride % 4 != 0)))
				throw Invalid($"bufferView {index} 越界或步长无效");
			return new BufferView(start, length, stride);
		}

		private Accessor ReadAccessor(int index, string type, AccessorUse use)
		{
			var accessor = At(Field(root, "accessors"), index, "accessor");
			if (Has(accessor, "sparse") || !Has(accessor, "bufferView"))
				throw Invalid($"accessor {index} 必须使用非稀疏 bufferView");
			if (String(accessor, "type") != type)
				throw Invalid($"accessor {index} 必须是 {type}");
			var component = Int(accessor, "componentType");
			var normalized = Has(accessor, "normalized") && Field(accessor, "normalized").GetBoolean();
			var componentSize = component switch
			{
				5126 when use != AccessorUse.Index && !normalized => 4,
				5125 when use == AccessorUse.Index && !normalized => 4,
				5123 when (use == AccessorUse.Index && !normalized) || (use == AccessorUse.Uv && normalized) => 2,
				5121 when (use == AccessorUse.Index && !normalized) || (use == AccessorUse.Uv && normalized) => 1,
				_ => throw Invalid($"accessor {index} 的分量类型或归一化模式不受支持")
			};
			var count = Int(accessor, "count");
			var offset = Int(accessor, "byteOffset", 0);
			var view = ReadView(Int(accessor, "bufferView"));
			var elementSize = componentSize * (type == "VEC3" ? 3 : type == "VEC2" ? 2 : 1);
			var stride = view.Stride == 0 ? elementSize : view.Stride;
			if (count <= 0 || offset < 0 || offset % componentSize != 0 || ((long)view.Start + offset) % componentSize != 0 ||
				stride < elementSize || (use == AccessorUse.Index && view.Stride != 0) ||
				(long)offset + (long)(count - 1) * stride + elementSize > view.Length)
				throw Invalid($"accessor {index} 越出缓冲区或对齐无效");
			return new Accessor(binary, view.Start + offset, count, stride, component, componentSize);
		}

		private readonly record struct Accessor(byte[] Data, int Offset, int Count, int Stride, int Component, int Size)
		{
			private ReadOnlySpan<byte> Bytes(int item, int component) => Data.AsSpan(Offset + item * Stride + component * Size, Size);

			public uint Unsigned(int item, int component) => Component switch
			{
				5121 => Bytes(item, component)[0],
				5123 => BinaryPrimitives.ReadUInt16LittleEndian(Bytes(item, component)),
				5125 => BinaryPrimitives.ReadUInt32LittleEndian(Bytes(item, component)),
				_ => throw Invalid("索引必须是无符号整数")
			};

			public float Float(int item, int component)
			{
				var value = Component == 5126
					? BinaryPrimitives.ReadSingleLittleEndian(Bytes(item, component))
					: Unsigned(item, component) / (Size == 1 ? 255f : 65535f);
				if (!float.IsFinite(value))
					throw Invalid("accessor 包含非有限浮点数");
				return value;
			}

			public Vector3 Vector3(int item) => new(Float(item, 0), Float(item, 1), Float(item, 2));
		}
	}
}
