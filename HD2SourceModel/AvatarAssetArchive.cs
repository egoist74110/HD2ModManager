using System.Numerics;
using System.Security.Cryptography;
using Assimp;
using Assimp.Configs;

namespace HD2SourceModel;

public sealed partial class AvatarAssetArchive : EmbeddedCharacterArchive
{
	// A few exporter omissions can follow the owning node. Above one vertex in twenty,
	// rigid fallback would replace a substantial portion of a mesh's authored deformation.
	private const double MaxUnweightedVertexFraction = .05;
	// Exporters can leave rounding noise just below zero. Anything further negative is damaged data.
	private const float NegativeWeightNoise = 1e-6f;

	private readonly SourceCharacter character;
	private readonly Dictionary<string, SourceBaseImage> originals;
	public string ModelPath { get; }
	public override SourceCharacter Character { get { ObjectDisposedException.ThrowIf(Disposed, this); return character; } }
	public override SourceBaseImage? ReadOriginalBaseImage(string textureStem)
	{
		ObjectDisposedException.ThrowIf(Disposed, this);
		return originals.GetValueOrDefault(textureStem);
	}
	private AvatarAssetArchive(string path, SourceCharacter result, Dictionary<string, MaterialEntry> entries,
		Dictionary<string, SourceBaseImage> images) : base(entries) => (ModelPath, character, originals) = (path, result, images);

	public IReadOnlyList<int> DoubleSidedPanels { get; private init; } = [];

	internal static AvatarAssetArchive Import(string path, byte[] bytes, AvatarPackage package, string[]? panels = null, bool kkbp = false)
	{
		var roles = AvatarHumanoid.ReadRoles(path, bytes, package, out var hasSprings);
		bool gltf = path.EndsWith(".vrm", StringComparison.OrdinalIgnoreCase) || SourceAssetArchive.IsGlbPath(path) || SourceAssetArchive.IsBlendPath(path);
		try { AssimpNative.Load(); }
		catch (AssimpException ex) { throw new InvalidDataException($"无法加载模型读取组件 assimp：{ex.Message}", ex); }
		using var context = new AssimpContext();
		context.SetConfig(new FBXPreservePivotsConfig(false));
		using var input = new MemoryStream(bytes, writable: false);
		Scene scene;
		try
		{
			scene = context.ImportFileFromStream(input, PostProcessSteps.Triangulate | PostProcessSteps.JoinIdenticalVertices |
				PostProcessSteps.GenerateSmoothNormals, gltf ? "glb" : "fbx");
		}
		catch (AssimpException ex) { throw new InvalidDataException($"无法读取 VRChat 模型 {path}：{ex.Message}", ex); }
		if (scene.RootNode is null || !scene.Meshes.Any(m => m.HasBones)) throw new InvalidDataException("VRChat 模型缺少已蒙皮网格。");
		var diagnostics = new List<SourceModelDiagnostic>();
		var (bones, geometry) = ReadRig(scene, roles, gltf, diagnostics);
		if (kkbp && !geometry.Vertices.Any(v => v.BlinkDelta.Length > 1e-7))
			diagnostics.Add(new("KKBP_BLINK_MISSING", "恋活模型没有可用的双眼闭合形态键，已保留静态表情。"));
		string prefix = "avatar_" + Convert.ToHexString(SHA256.HashData(bytes).AsSpan(0, 8)).ToLowerInvariant();
		var entries = new Dictionary<string, MaterialEntry>(StringComparer.OrdinalIgnoreCase);
		var images = new Dictionary<string, SourceBaseImage>(StringComparer.OrdinalIgnoreCase);
		var materials = ReadMaterials(scene, path, package, geometry, prefix, entries, images, diagnostics);
		var prefab = SelectPrefab(scene, path, package, diagnostics);
		(geometry, var switches) = PrefabSwitches(prefab, geometry, materials, diagnostics);
		var (springs, colliders) = PrefabPhysics(prefab, bones, diagnostics);
		var parts = geometry.Parts.Select(p => new SourceBodyPart(p.BodyPart, [new(p.Model, p.VertexCount, p.VertexStart, [])])).ToArray();
		var model = new SourceModelDocument(1, Path.GetFileNameWithoutExtension(path), 0, bones, parts, materials, diagnostics)
		{
			MaterialRefs = materials.Select(m => new SourceMaterialRef(m, "", 0)).ToArray(),
			VisibilityOptions = switches,
			SpringChains = springs,
			SpringColliders = colliders
		};
		if (hasSprings) diagnostics.Add(new("AVATAR_SPRINGS_UNMAPPED", "VRM 声明了弹簧骨，当前只转换人形蒙皮。"));
		return new(path, new SourceCharacter(model, geometry, geometry.Vertices.Count, false) { HasAuthoredPhysics = hasSprings }, entries, images)
		{
			DoubleSidedPanels = panels is not { Length: > 0 } ? [] : scene.Materials
				.Select((m, i) => (m, i)).GroupBy(x => x.m.Name, StringComparer.Ordinal)
				.Where(g => panels.Contains(g.Key, StringComparer.Ordinal) && g.Count() == 1 && IsDoubleSided(g.First().m))
				.Select(g => g.First().i).ToArray()
		};
	}

	/// <summary>True for a skinned humanoid. Unreadable files stay candidates so their own error is reported.</summary>
	internal static bool LooksLikeCharacter(string path, byte[] bytes, AvatarPackage package)
	{
		var roles = AvatarHumanoid.ReadRoles(path, bytes, package, out _);
		if (roles.Count > 0) return true;
		AssimpNative.Load();
		using var context = new AssimpContext();
		using var input = new MemoryStream(bytes, writable: false);
		Scene scene;
		try { scene = context.ImportFileFromStream(input, PostProcessSteps.None, "fbx"); }
		catch (AssimpException) { return true; }
		if (scene.RootNode is null || !scene.Meshes.Any(m => m.HasBones)) return false;
		var names = new Stack<Node>([scene.RootNode]);
		var found = new HashSet<string?>();
		while (names.TryPop(out var node))
		{
			found.Add(AvatarHumanoid.Canonical(node.Name));
			foreach (var child in node.Children) names.Push(child);
		}
		return found.Contains(SourceRigRecognition.Prefix + "L_Thigh") && found.Contains(SourceRigRecognition.Prefix + "R_Thigh");
	}

	private sealed record Joint(Node Node, int Parent, Matrix4x4 World, string? Role);

	private static (SourceBone[], SourceGeometry) ReadRig(Scene scene, Dictionary<string, string> roles, bool gltf,
		List<SourceModelDiagnostic> diagnostics)
	{
		var nodes = new List<Joint>();
		var queue = new Stack<(Node Node, int Parent)>();
		queue.Push((scene.RootNode, -1));
		while (queue.TryPop(out var next))
		{
			if (nodes.Count >= 16384) throw new InvalidDataException("VRChat 骨架节点过多。");
			int index = nodes.Count;
			var n = next.Node;
			// Assimp stores translation in the fourth column. Numerics uses row vectors.
			var world = Matrix4x4.Transpose(n.Transform) * (next.Parent < 0 ? Matrix4x4.Identity : nodes[next.Parent].World);
			var role = roles.GetValueOrDefault(n.Name) ?? (roles.Count == 0 ? AvatarHumanoid.Canonical(n.Name) : null);
			nodes.Add(new(n, next.Parent, world, role));
			for (int i = n.ChildCount - 1; i >= 0; i--) queue.Push((n.Children[i], index));
		}
		var byName = nodes.Select((n, i) => (n.Node.Name, Index: i)).ToLookup(p => p.Name, p => p.Index, StringComparer.Ordinal);
		bool rebound = !gltf && SelectWeightedAliases(scene, nodes);
		// Filter inferred roles before choosing the lateral axis. Keep explicit humanoid
		// mappings, original bone names, transforms, parent indices and skin weights.
		if (roles.Count == 0)
		{
			var extra = SourceRigRecognition.AccessoryAliases(nodes.Select(n => (n.Parent, n.Role)).ToArray());
			int count = 0;
			for (int i = 0; i < nodes.Count; i++)
			{
				if (!extra[i]) continue;
				string original = nodes[i].Node.Name;
				nodes[i] = nodes[i] with { Role = original.StartsWith(SourceRigRecognition.Prefix, StringComparison.OrdinalIgnoreCase)
					? $"source_extra_{i}" : original };
				count++;
			}
			if (count > 0) diagnostics.Add(new("AVATAR_ACCESSORY_ALIASES",
				$"已从人形骨架识别中排除 {count} 个附属骨链上的重复候选，保留原始骨骼和蒙皮。"));
		}
		var weightedBones = scene.Meshes.SelectMany(m => m.Bones).Where(b => b.VertexWeights.Any(w => w.Weight > 0))
			.Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
		var redundant = SourceRigRecognition.DuplicateAliases(nodes.Select(n =>
			(n.Parent, n.Role, weightedBones.Contains(n.Node.Name))).ToArray());
		if (redundant.Count > 0)
		{
			var ignored = string.Join("、", redundant.Order().Select(i => $"{nodes[i].Node.Name}[{i}]"));
			foreach (var i in redundant)
				nodes[i] = nodes[i] with { Role = $"source_extra_{i}" };
			diagnostics.Add(new("AVATAR_DUPLICATE_ALIASES", $"已按蒙皮和骨链排除重复关节候选：{ignored}。"));
		}
		var unit = !gltf && scene.Metadata.TryGetValue("UnitScaleFactor", out var u) ? Convert.ToSingle(u.Data) / 100f : 1f;
		if (!(unit > 0 && float.IsFinite(unit))) throw new InvalidDataException("VRChat 模型长度单位无效。");

		// Assimp normalizes file up to +Y. Turn author left into Source +X for both +Z and -Z facing avatars.
		var left = FindSide("L_Thigh");
		var right = FindSide("R_Thigh");
		var lateral = left is not null && right is not null ? left.World.Translation - right.World.Translation : Vector3.UnitX;
		lateral.Y = 0;
		if (lateral.LengthSquared() < 1e-10f) throw new InvalidDataException("VRChat 左右髋重合，无法确定朝向。");
		lateral = Vector3.Normalize(lateral);
		var depth = Vector3.Cross(Vector3.UnitY, lateral);
		Vec3 Orient(Vector3 v) => new(Vector3.Dot(v, lateral), Vector3.Dot(v, depth), v.Y);
		var scale = unit / 0.0254;
		var bones = nodes.Select((j, i) =>
		{
			var start = Orient(j.World.Translation) * scale;
			var x = Orient(Vector3.TransformNormal(Vector3.UnitX, j.World));
			var y = Orient(Vector3.TransformNormal(Vector3.UnitY, j.World));
			var z = Orient(Vector3.TransformNormal(Vector3.UnitZ, j.World));
			var bind = new Mat4(x.X, y.X, z.X, start.X, x.Y, y.Y, z.Y, start.Y, x.Z, y.Z, z.Z, start.Z, 0, 0, 0, 1);
			return new SourceBone(i, j.Role ?? j.Node.Name, j.Parent, bind.Inverse(), bind, null) { OriginalName = j.Node.Name };
		}).ToArray();
		var drivers = HumanoidDrivers(nodes);
		// Separate body and clothing skeletons sometimes put the matching twist
		// on two parallel branches. Collapse that family before truncating weights.
		bool pairedSkeleton = nodes.Where((n, i) => n.Parent >= 0 && drivers[i] != i && weightedBones.Contains(n.Node.Name) &&
			n.Node.Name.Contains("twist", StringComparison.OrdinalIgnoreCase)).Any(n =>
			nodes[n.Parent].Node.Name.StartsWith(nodes[drivers[n.Parent]].Node.Name + "_", StringComparison.Ordinal) &&
			nodes[drivers[n.Parent]].Node.Children.Any(sibling => weightedBones.Contains(sibling.Name) &&
				n.Node.Name.StartsWith(sibling.Name + "_", StringComparison.Ordinal)));
		var vertices = new List<SourceVertex>();
		var fourthWeights = new Dictionary<int, (SourceVertex, SourceVertexWeight)>();
		var knees = new List<(Vec3 Center, double Radius)>();
		foreach (var side in new[] { "L_", "R_" })
			if (FindSide(side + "Calf") is { } calf && FindSide(side + "Thigh") is { } thigh)
			{
				var center = Orient(calf.World.Translation) * scale;
				knees.Add((center, .35 * Vec3.Distance(center, Orient(thigh.World.Translation) * scale)));
			}
		var triangles = new List<SourceTriangle>();
		var parts = new List<SourceGeometryPart>();
		int truncated = 0;
		var footwear = gltf ? [] : FootwearBindPoses(scene, nodes, byName, drivers);
		foreach (var (owner, ownerIndex) in nodes.Select((node, index) => (node, index)))
		foreach (int mi in owner.Node.MeshIndices)
		{
			var mesh = scene.Meshes[mi];
			if (!mesh.HasNormals || !mesh.HasFaces) throw new InvalidDataException($"VRChat 网格 {owner.Node.Name} 缺少可用三角面或法线。");
			if (mesh.VertexCount > 2_000_000 - vertices.Count || mesh.FaceCount > 4_000_000 - triangles.Count)
				throw new InvalidDataException("VRChat 模型超过网格预算。");
			int start = vertices.Count, first = triangles.Count;
			var influences = new List<SourceVertexWeight>?[mesh.VertexCount];
			var positions = new Vector3[mesh.VertexCount];
			var blink = mesh.MeshAnimationAttachments.FirstOrDefault(a =>
				a.Name == "HD2MM_KK_Blink" && a.Vertices.Count == mesh.VertexCount);
			var deltas = blink is null ? null : new Vector3[mesh.VertexCount];
			var normals = new Vector3[mesh.VertexCount];
			foreach (var bone in mesh.Bones)
			{
				if (!bone.VertexWeights.Any(w => w.Weight > 0)) continue;
				var candidates = byName[bone.Name].Where(i => !nodes[i].Node.HasMeshes).ToArray();
				if (candidates.Length != 1) throw new InvalidDataException($"蒙皮骨 {bone.Name} 匹配了 {candidates.Length} 个骨架节点。");
				int index = candidates[0];
				// Bring this mesh's bind coordinates to the author's default pose using its own inverse bind.
				var offset = footwear.TryGetValue(mi, out var alternative) ? alternative[bone.Name] : bone.OffsetMatrix;
				var bind = Matrix4x4.Transpose(offset) * nodes[index].World;
				var normalMatrix = NormalMatrix(bind);
				foreach (var weight in bone.VertexWeights)
				{
					if (!float.IsFinite(weight.Weight) || weight.Weight < -NegativeWeightNoise || (uint)weight.VertexID >= mesh.VertexCount)
						throw new InvalidDataException($"VRChat 蒙皮权重越界：{bone.Name}");
					if (weight.Weight <= 0) continue;
					int v = weight.VertexID;
					var skin = influences[v] ??= [];
					int driver = pairedSkeleton ? drivers[index] : index;
					int existing = skin.FindIndex(w => w.BoneIndex == driver);
					if (existing < 0) skin.Add(new(driver, weight.Weight));
					else skin[existing] = new(driver, skin[existing].Weight + weight.Weight);
					positions[v] += Vector3.Transform(mesh.Vertices[v], bind) * weight.Weight;
					if (blink is not null)
						deltas![v] += Vector3.TransformNormal(blink.Vertices[v] - mesh.Vertices[v], bind) * weight.Weight;
					normals[v] += Vector3.TransformNormal(mesh.Normals[v], normalMatrix) * weight.Weight;
				}
			}
			if (mesh.HasBones)
			{
				int unweighted = influences.Count(weights => weights is null);
				if (unweighted > mesh.VertexCount * MaxUnweightedVertexFraction)
					throw new InvalidDataException($"VRChat 网格 {owner.Node.Name}/{mi} 有 {unweighted}/{mesh.VertexCount} 个无权重顶点（上限 {MaxUnweightedVertexFraction:P0}）。");
				if (unweighted > 0)
					diagnostics.Add(new("AVATAR_UNWEIGHTED_VERTICES",
						$"VRChat 网格 {owner.Node.Name}/{mi} 的 {unweighted}/{mesh.VertexCount} 个无权重顶点已绑定到所属节点 {owner.Node.Name}。"));
			}
			var skirtPanels = FindSkirtPanels(mesh, nodes, byName, drivers);

			var ownerNormal = NormalMatrix(owner.World);
			for (int v = 0; v < mesh.VertexCount; v++)
			{
				var weights = influences[v];
				if (weights is null)
				{
					weights = [new(ownerIndex, 1)];
					positions[v] = Vector3.Transform(mesh.Vertices[v], owner.World);
					if (blink is not null)
						deltas![v] = Vector3.TransformNormal(blink.Vertices[v] - mesh.Vertices[v], owner.World);
					normals[v] = Vector3.TransformNormal(mesh.Normals[v], ownerNormal);
				}
				else
				{
					positions[v] /= weights.Sum(w => w.Weight);
					if (deltas is not null) deltas[v] /= weights.Sum(w => w.Weight);
					if (skirtPanels.Count != 0) weights = ResolvePanelWeights(weights, positions[v], skirtPanels);
				}
				if (!float.IsFinite(positions[v].LengthSquared()) || !float.IsFinite(normals[v].LengthSquared()))
					throw new InvalidDataException($"VRChat 网格 {owner.Node.Name} 含非有限坐标。");
				weights.Sort((a,b) => b.Weight.CompareTo(a.Weight));
				if (weights.Count > SourceVertex.MaxInfluences) truncated++;
				var total = weights.Take(SourceVertex.MaxInfluences).Sum(w => w.Weight);
				SourceVertexWeight W(int j) => j < weights.Count ? weights[j] with { Weight = weights[j].Weight / total } : default;
				var uv = mesh.HasTextureCoords(0) ? mesh.TextureCoordinateChannels[0][v] : Vector3.Zero;
				vertices.Add(new(Orient(positions[v]) * scale, Orient(normals[v]).Normalized(), uv.X, uv.Y, W(0), W(1), W(2))
				{
					BlinkDelta = deltas is null ? default : Orient(deltas[v]) * scale,
				});
				if (weights.Count == 4)
					foreach (var knee in knees)
						if (Vec3.Distance(vertices[^1].Position, knee.Center) <= knee.Radius)
						{
							// Same denominator as the first three. PackWeights normalizes the merged result.
							fourthWeights[vertices.Count - 1] = (vertices[^1], W(3));
							break;
						}
			}
			foreach (var face in mesh.Faces)
			{
				if (face.IndexCount != 3) throw new InvalidDataException("VRChat 网格含非三角面。");
				var ix = face.Indices;
				if (ix.Any(i => (uint)i >= mesh.VertexCount)) throw new InvalidDataException("VRChat 三角形越界。");
				var a = start + ix[0]; var b = start + ix[1]; var c = start + ix[2];
				if (owner.World.GetDeterminant() < 0) (b, c) = (c, b);
				triangles.Add(new(a,c,b,mesh.MaterialIndex));
			}
			parts.Add(new(owner.Node.Name, $"{owner.Node.Name}/{mi}", start, mesh.VertexCount, first, mesh.FaceCount)
				{ BodyPartIndex = parts.Count, ModelIndex = 0 });
		}
		var geometry = new SourceGeometry(vertices, triangles, parts)
		{
			FourthWeights = fourthWeights.Count == 0 ? null : fourthWeights,
		};
		if (truncated > 0) diagnostics.Add(new("AVATAR_WEIGHTS_REDUCED", $"{truncated} 个顶点按 Source 上限保留三个最大权重并归一化。"));
		if (rebound)
		{
			var report = SourceRigRecognition.Analyze(bones, vertices.SelectMany((v, i) => v.Influences().Select(w => (i, w))), b => b.Name);
			report.ThrowIfLowConfidence();
			bones = SourceRigRecognition.ApplySelection(bones, report);
			diagnostics.Add(new("AVATAR_DEFORM_CHAIN", "按实际顶点权重和公共骨链验证选取了带前缀的变形骨。"));
		}
		return (bones, geometry);

		Joint? FindSide(string role) => nodes.FirstOrDefault(n => n.Role == SourceRigRecognition.Prefix + role);
	}

	// Some Unity rigs ship an unweighted humanoid control armature and a separately weighted
	// skeleton with the same joint names under a common namespace. Match complete limb families.
	private static bool SelectWeightedAliases(Scene scene, List<Joint> nodes)
	{
		var weighted = scene.Meshes.SelectMany(m => m.Bones).Where(b => b.VertexWeights.Any(w => w.Weight > 0))
			.Select(b => b.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
		var controls = nodes.Where(n => n.Role != null && !weighted.Contains(n.Node.Name))
			.ToLookup(n => n.Node.Name, StringComparer.OrdinalIgnoreCase);
		var candidates = new List<(int Index, string Prefix, Joint Control)>();
		for (int i = 0; i < nodes.Count; i++)
		{
			var node = nodes[i];
			if (node.Role is not null || !weighted.Contains(node.Node.Name)) continue;
			for (int k = node.Node.Name.IndexOf('_'); k >= 0; k = node.Node.Name.IndexOf('_', k + 1))
				foreach (var control in controls[node.Node.Name[(k + 1)..]])
					candidates.Add((i, node.Node.Name[..k], control));
		}
		bool changed = false;
		foreach (var group in candidates.GroupBy(c => c.Prefix, StringComparer.OrdinalIgnoreCase))
		{
			var roles = group.Select(c => c.Control.Role!).ToHashSet();
			bool paired = new[] { "UpperArm", "Thigh" }.Any(segment =>
				roles.Contains(SourceRigRecognition.Prefix + "L_" + segment) && roles.Contains(SourceRigRecognition.Prefix + "R_" + segment));
			if (!paired) continue;
			foreach (var candidate in group)
			{
				nodes[candidate.Index] = nodes[candidate.Index] with { Role = candidate.Control.Role };
				changed = true;
			}
			// A finger has no independent selector in P1. Keep its canonical name on the sole weighted joint.
			foreach (var name in roles.Where(r => r.Contains("Finger", StringComparison.Ordinal) || r.EndsWith("Toe0", StringComparison.Ordinal)))
			{
				if (nodes.Count(n => n.Role == name && weighted.Contains(n.Node.Name)) != 1)
					throw new InvalidDataException($"手指或脚趾映射不唯一：{name}");
				for (int i = 0; i < nodes.Count; i++)
					if (nodes[i].Role == name && !weighted.Contains(nodes[i].Node.Name)) nodes[i] = nodes[i] with { Role = null };
			}
		}
		return changed;
	}

	// A weighted joint copy uses its own inverse bind for the source position,
	// but inherits the humanoid driver. Twist helpers follow their segment in flexion.
	private static int[] HumanoidDrivers(List<Joint> nodes)
	{
		var drivers = Enumerable.Range(0, nodes.Count).ToArray();
		for (int i = 0; i < nodes.Count; i++)
		{
			var joint = nodes[i];
			if (joint.Role != null || joint.Parent < 0) continue;
			var parent = nodes[joint.Parent];
			string name = joint.Node.Name;
			int suffix = name.LastIndexOf('_');
			if (suffix > 0 && int.TryParse(name.AsSpan(suffix + 1), out _) &&
				string.Equals(name[..suffix], parent.Node.Name, StringComparison.Ordinal))
			{
				drivers[i] = drivers[joint.Parent];
				continue;
			}
			if (!name.Contains("twist", StringComparison.OrdinalIgnoreCase) &&
				!name.Contains("roll", StringComparison.OrdinalIgnoreCase)) continue;
			var ancestor = drivers[joint.Parent];
			if (nodes[ancestor].Role is { } role &&
				(role.EndsWith("_UpperArm", StringComparison.Ordinal) || role.EndsWith("_Forearm", StringComparison.Ordinal)))
				drivers[i] = ancestor;
		}
		return drivers;
	}

	private static Matrix4x4 NormalMatrix(Matrix4x4 world) => Matrix4x4.Invert(world, out var inverse)
		? Matrix4x4.Transpose(inverse) : throw new InvalidDataException("VRChat 绑定变换不可逆。");
}
