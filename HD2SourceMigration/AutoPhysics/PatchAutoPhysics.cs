using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceMigration.Retarget;
using HD2SourceMigration.VpkConversion;
using HD2SourceModel;

namespace HD2SourceMigration.AutoPhysics;

internal sealed record PatchPhysicsInput(PatchTocEntry Entry, PatchEntryPayload Payload, UnitMeshModel Model,
	AnalysisUnit Geometry);

public sealed record AutoPhysicsLodResult(int Lod, int Vertices, int PreservedFullSlots, float MaxRestDisplacement,
	float MaxWeightSumError)
{
	public int WeightCandidates { get; init; }
	public int FullSlotCandidates { get; init; }
	public int FullSlotVertices { get; init; }
	public int RepackedVertices { get; init; }
	public int PreservedOverPoseLimit { get; init; }
	public float PoseLimit { get; init; }
	public float MaxPoseDisplacement { get; init; }
	public float P95PoseDisplacement { get; init; }
	public IReadOnlyList<AutoPhysicsWeightBin> NewChainWeights { get; init; } = [];
}
public sealed record AutoPhysicsWeightBin(float ProgressFrom, int Vertices, double Min, double Median, double Max);
public sealed record AutoPhysicsPartResult(string Id, PartCategory Category, int Chains, int Bones, int DrivenBones,
	int Vertices, IReadOnlyList<AutoPhysicsLodResult> Lods);
public sealed record AutoPhysicsSkip(string Id, string Reason);

public static partial class PatchAutoPhysics
{
	private const int BoneCapacity = 256;
	private sealed record UnitEdit(PatchPhysicsInput Input,
		IReadOnlyList<SourceJiggleBoneFact>[] Rigs, AutoPhysicsPartResult[] Parts, UnitMeshWriteResult Write,
		BodyCollision.Chain[] Collision);
	private sealed record WeightTarget(AutoSkinWeights.Influence[] Slots, GeometryChainBuilder.SkinPoint Point);
	private sealed record DonorChains(int Bone, int[][] Driven);
	private sealed record MeshWeights(UnitRawMeshData Raw, AnalysisMesh Mesh, AutoSkinWeights.Layout Encoding,
		Dictionary<int, WeightTarget> Targets);

	private static UnitEdit? EditUnit(string sourceIdentity, AnalyzedUnit unit, IEnumerable<PartCandidate> selected,
		List<AutoPhysicsSkip> skipped, HashSet<uint> reservedNodes,
		BodyCollision.Capsule[] contacts, List<IasAutoChain>? iasChains = null, int sharedGuideBudget = BoneCapacity)
	{
		var input = unit.PatchInput!;
		var model = input.Model;
		var writer = new UnitMeshWriter(allowBoneInfoRelocation: true, allowTransformInfoRelocation: true);
		var rigs = new List<IReadOnlyList<SourceJiggleBoneFact>>();
		var collision = new List<BodyCollision.Chain>();
		var results = new List<AutoPhysicsPartResult>();
		var modified = new HashSet<(int Mesh, int Vertex)>();
		UnitMeshWriteResult? last = null;
		foreach (var candidate in selected)
		{
			try
			{
				AssertWritable(input);
				var capacity = BoneCapacity - model.TransformInfo.NameHashes.Count;
				capacity = Math.Min(capacity, candidate.Lods.Min(lod =>
				{
					var palette = model.BoneInfos[lod.Lod];
					return 1 + BoneCapacity - Math.Max(palette.RealIndices.Count, palette.Remaps.Max(remap => remap.FakeIndices.Count));
				}));
				var topology = GeometryChainBuilder.Build(input.Geometry, candidate, capacity);
				var iasStrip = iasChains is not null && IsIasHairStrip(candidate, topology);
				if (iasStrip) topology = AlignIasStrip(topology);
				var need = topology.Meshes.SelectMany(plan => plan.Skin.Keys.Select(i => (int.Parse(plan.Mesh.Mesh,
					System.Globalization.CultureInfo.InvariantCulture), i)));
				if (need.Any(modified.Contains)) throw new InvalidDataException("与本次另一部位的改写顶点重叠。");
				var donors = SelectDonors(input.Geometry, topology, model, capacity);
				// Skin-weight totals describe the hanging length, not where the hair grows.
				var braidAnchor = donors.Where(row => row.Name is "head" or "neck" or "chest" or "spine1")
					.OrderBy(row => row.Name switch { "head" => 0, "neck" => 1, "chest" => 2, _ => 3 })
					.FirstOrDefault();
				var iasGuide = iasChains is not null && candidate.Category == PartCategory.LongHair &&
					topology.Chains.Length == 1 && donors.Length > 1 && braidAnchor.Name is not null;
				// A broad drape can span several animated supports. Fit the shared
				// path once, then preserve their original skin contributions.
				if (iasGuide)
				{
					if (braidAnchor.Name is "head" or "neck")
					{
						topology = FitBraidGuide(topology, input.Geometry.Bones[braidAnchor.Bone].Origin);
						topology = FitUpperHair(topology, input.Geometry, capacity);
					}
					if (topology.HasUpperHair && sharedGuideBudget < topology.Chains.Sum(c => c.Points.Length))
						throw new InvalidDataException("共享骨架剩余空间不足，无法容纳完整披发链。");
					donors = topology.HasUpperHair
						? SelectDonors(input.Geometry, topology, model, capacity, minimumShare: 0.01f).Prepend(braidAnchor)
							.Distinct().Take(Math.Min(capacity, sharedGuideBudget) /
							topology.Chains.Sum(c => c.Points.Length)).ToArray()
						: [braidAnchor];
				}
				var hasContact = AutoPhysicsPresets.UsesSuspendedCenterline(candidate.Category) && contacts.Length > 0;
				var (extras, facts, driven) = BuildNodes(sourceIdentity, candidate, topology, model, donors, hasContact,
					buildLuaFacts: iasChains is null);
				if (extras.Select(bone => bone.NameHash).Distinct().Count() != extras.Length ||
					extras.Any(bone => reservedNodes.Contains(bone.NameHash)))
					throw new InvalidDataException("新节点名称哈希与本 Mod 的节点冲突。");
				var transform = UnitTransformInfoAppender.Append(model.TransformInfo, extras)!;
				UnitTransformInfoAppender.AssertLocalAndWorldAgree(transform, model.TransformInfo.NameHashes.Count);
				var (next, counts, touched, reskinned) = Rewrite(model, transform, topology, driven,
					hasContact || (iasChains is not null && candidate.Category == PartCategory.LongHair), iasStrip, iasGuide);
				var write = writer.Write(next, last?.TocData ?? input.Payload.TocData);
				var read = new UnitMeshReader().Read(write.TocData, write.GpuData);
				var first = model.TransformInfo.NameHashes.Count;
				var metrics = VerifyUnit(model, next, read, counts, extras.Select((bone, i) => (Node: first + i, bone.AnchorIndex))
					.ToDictionary(row => row.Node, row => row.AnchorIndex), iasGuide && !topology.HasUpperHair, reskinned);
				var partCollision = new List<BodyCollision.Chain>();
				var partIasChains = iasChains is null ? [] : DescribeIasChains(unit, candidate, topology, extras, driven, first, iasGuide);
				if (hasContact)
				{
					var scale = PartAnalysis.Frame.Create(input.Geometry.Bones)!.Scale;
					var radii = SectionRadii(topology, candidate.Category != PartCategory.LongHair, scale);
					var bind = Hd2RigReader.FromTransformInfo(input.Model.TransformInfo);
					foreach (var donor in driven)
					{
						var names = donor.Driven.Select(chain => extras[chain[0] - first].Name).ToArray();
						var links = LateralLinks(topology, names, candidate.Category == PartCategory.Skirt);
						for (var i = 0; i < names.Length; i++)
						{
							var centerline = topology.Chains[i].Points;
							var closestFirst = contacts.OrderBy(capsule =>
							{
								var origin = input.Geometry.Bones.First(bone => bone.Name == capsule.Bone).Origin;
								return centerline.Min(point => Vector3.DistanceSquared(point, origin));
							}).ToArray();
							partCollision.Add(new(names[i], topology.SeamTolerance, closestFirst, radii[i], links[i],
								BodyCollision.BindDepths(centerline, radii[i], closestFirst, input.Geometry, bind),
								extras[donor.Driven[i][^1] - first + 1].Name));
						}
					}
				}
				last = write;
				model = read;
				reservedNodes.UnionWith(extras.Select(bone => bone.NameHash));
				modified.UnionWith(touched);
				rigs.Add(facts);
				iasChains?.AddRange(partIasChains);
				collision.AddRange(partCollision);
				results.Add(new(candidate.Id, candidate.Category, driven.Sum(donor => donor.Driven.Length), extras.Length,
					driven.Sum(donor => donor.Driven.Sum(chain => chain.Length)),
					metrics.Sum(lod => lod.Vertices), metrics));
			}
			catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or OverflowException or ArgumentException or NotSupportedException)
			{
				skipped.Add(new(candidate.Id, ex.Message));
			}
		}
		return last is null ? null : new(input, rigs.ToArray(), results.ToArray(), last, collision.ToArray());
	}

	private static float[][] SectionRadii(GeometryChainBuilder.Result topology, bool sheet, float scale)
	{
		var samples = topology.Chains.Select(chain => chain.Points.Skip(1).Select(_ => new HashSet<Vector3>()).ToArray()).ToArray();
		foreach (var plan in topology.Meshes.Where(plan => plan.Mesh.Lod == 0))
		foreach (var (index, skin) in plan.Skin)
		{
			var p = plan.Mesh.Vertices[index].Position;
			var column = skin.Mix <= 0.5f ? skin.Chain : skin.Neighbor;
			if (skin.Span is { } span) column = span.Mix <= 0.5f ? span.ChainA : span.ChainB;
			var points = topology.Chains[column].Points;
			var segment = Enumerable.Range(0, points.Length - 1)
				.MinBy(i => BodyCollision.DistanceToSegment(p, points[i], points[i + 1]));
			samples[column][segment].Add(p);
		}
		return samples.Select((sections, index) =>
		{
			var points = topology.Chains[index].Points;
			var populated = Enumerable.Range(0, sections.Length).Where(i => sections[i].Count > 0).ToArray();
			return sections.Select((values, i) =>
			{
				var j = values.Count != 0 || populated.Length == 0 ? i : populated.MinBy(k => Math.Abs(k - i));
				var along = Vector3.Normalize(points[j + 1] - points[j]);
				// P75 实际截面。防止异常网格把接触包络撑过头部尺度。
				return BodyCollision.SectionRadius(sections[j].OrderBy(p => p.X).ThenBy(p => p.Y).ThenBy(p => p.Z)
					.Select(p => p - points[j]).ToArray(), along, sheet, topology.SeamTolerance, Math.Max(topology.SeamTolerance, scale * 0.10f));
			}).ToArray();
		}).ToArray();
	}

	private static List<BodyCollision.Lateral>[] LateralLinks(GeometryChainBuilder.Result topology, string[] roots, bool closed)
	{
		var links = roots.Select(_ => new List<BodyCollision.Lateral>()).ToArray();
		var pairs = roots.Length - 1 + (closed && roots.Length > 2 ? 1 : 0);
		for (var a = 0; a < pairs; a++)
		{
			var b = (a + 1) % roots.Length;
			var left = topology.Chains[a];
			var right = topology.Chains[b];
			var used = new HashSet<int>();
			for (var i = 1; i < left.Points.Length; i++)
			{
				var j = Enumerable.Range(1, right.Points.Length - 1).MinBy(j => Math.Abs(left.Fractions[i] - right.Fractions[j]));
				if (Math.Abs(left.Fractions[i] - right.Fractions[j]) > 0.15f || !used.Add(j)) continue;
				var distance = Vector3.Distance(left.Points[i], right.Points[j]);
				if (distance <= topology.SeamTolerance) continue;
				links[a].Add(new(i - 1, roots[b], j - 1, distance));
				links[b].Add(new(j - 1, roots[a], i - 1, distance));
			}
		}
		return links;
	}

	internal static void AssertWritable(PatchPhysicsInput input)
	{
		if (input.Model.StreamInfoOffset == 0 || BinaryPrimitives.ReadUInt32LittleEndian(input.Payload.TocData.AsSpan(0x5c)) == 0)
			throw new InvalidDataException("Composite-backed BoneInfo 或非内联的 Unit 网格不支持增骨。");
		if (input.Model.BoneInfos.Count == 0)
			throw new InvalidDataException("Unit 没有可写的 LOD BoneInfo。");
	}

	internal static (RetargetExtraBone[] Extras, SourceJiggleBoneFact[] Rig, int[][] Driven) BuildNodes(
		string sourceIdentity, PartCandidate candidate, GeometryChainBuilder.Result geometry, UnitMeshModel model, string anchorName)
	{
		var result = BuildNodes(sourceIdentity, candidate, geometry, model, [(candidate.AnchorIndex, anchorName)]);
		return (result.Extras, result.Rig, result.Driven[0].Driven);
	}

	private static (int Bone, string Name)[] SelectDonors(AnalysisUnit unit, GeometryChainBuilder.Result geometry,
		UnitMeshModel model, int capacity, float minimumShare = 0)
	{
		var lods = geometry.Meshes.GroupBy(plan => plan.Mesh.Lod).ToArray();
		var counts = lods.Select(lod => lod.SelectMany(plan => plan.Skin.Where(point => point.Value.Takeover > 0)
				.SelectMany(point => plan.Mesh.Vertices[point.Key].Weights))
			.GroupBy(weight => weight.Bone).ToDictionary(group => group.Key, group => group.Sum(weight => weight.Weight))).ToArray();
		var maxDonors = capacity / geometry.Chains.Sum(chain => chain.Points.Length);
		var minimumWeight = Math.Max(1, counts[0].Values.Sum() * minimumShare);
		var donors = counts[0].Where(row => row.Value >= minimumWeight &&
				Hd2NameHash.Of(unit.Bones[row.Key].Name) == model.TransformInfo.NameHashes[row.Key] &&
				lods.All(lod => model.BoneInfos[lod.Key].RealIndices.Count(index => index == (uint)row.Key) == 1) &&
				counts.All(count => count.ContainsKey(row.Key)))
			.OrderByDescending(row => row.Value).ThenBy(row => row.Key).Take(maxDonors)
			.Select(row => (row.Key, unit.Bones[row.Key].Name)).ToArray();
		if (donors.Length == 0 && minimumShare == 0) throw new InvalidDataException("没有可命名绑定且在各 LOD 都带权的原骨，无法保留原件动画。");
		return donors;
	}

	private static (RetargetExtraBone[] Extras, SourceJiggleBoneFact[] Rig, DonorChains[] Driven) BuildNodes(
		string sourceIdentity, PartCandidate candidate, GeometryChainBuilder.Result geometry, UnitMeshModel model,
		IReadOnlyList<(int Bone, string Name)> donors, bool contact = false, bool buildLuaFacts = true)
	{
		var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{sourceIdentity}\n{candidate.Id}")))[..24].ToLowerInvariant();
		var first = model.TransformInfo.NameHashes.Count;
		var extras = new List<RetargetExtraBone>();
		var facts = new List<SourceJiggleBoneFact>();
		var driven = new List<DonorChains>();
		var chainNumber = 0;
		foreach (var (anchor, anchorName) in donors)
		{
			if (Hd2NameHash.Of(anchorName) != model.TransformInfo.NameHashes[anchor])
				throw new InvalidDataException("锚骨的实际节点名无法解析，无法绑定链根。");
			var donor = new List<int[]>();
			foreach (var chain in geometry.Chains)
			{
				var indices = new int[chain.Points.Length - 1];
				for (var i = 0; i < chain.Points.Length; i++)
				{
					var name = GeneratedPhysicsIdentity.Name(identity, candidate.Category, chainNumber, i);
					var index = first + extras.Count;
					var root = i == 0;
					var parent = root ? anchor : index - 1;
					var parentName = root ? anchorName : extras[^1].Name;
					var p = chain.Points[i];
					var point = new Vec3(p.X, p.Y, p.Z);
					extras.Add(new(name, Hd2NameHash.Of(name), parent, point, anchor));
					if (i == indices.Length) continue; // 末端提供几何长度，保持零权重。
					var length = Vector3.Distance(p, chain.Points[i + 1]);
					if (length <= geometry.SeamTolerance) throw new InvalidDataException("中心线分段长度退化。");
					indices[i] = index;
					if (!buildLuaFacts) continue;
					// Lua 以相邻 bind 节点的方向为目标，圆锥围绕该方向随父节旋转。
					var limit = contact ? AutoPhysicsPresets.ContactLimit(candidate.Category, root) :
						AutoPhysicsPresets.ConeLimit(candidate.Category, chain.AngleLimit, root);
					var parameters = AutoPhysicsPresets.Create(candidate.Category, length, limit, indices.Length, contact);
					facts.Add(new(index, name, parent, parentName, parameters.Flags, [], point, parameters));
				}
				donor.Add(indices);
				chainNumber++;
			}
			driven.Add(new(anchor, donor.ToArray()));
		}
		return (extras.ToArray(), facts.ToArray(), driven.ToArray());
	}

	private static (UnitMeshModel Model, Dictionary<int, AutoPhysicsLodResult> Counts, HashSet<(int Mesh, int Vertex)> Touched, HashSet<(int Mesh, int Vertex)> Reskinned)
		Rewrite(UnitMeshModel model, UnitTransformInfo transform, GeometryChainBuilder.Result topology, DonorChains[] donors,
			bool contact, bool iasStrip, bool iasGuide)
	{
		var plans = topology.Meshes.ToDictionary(plan => int.Parse(plan.Mesh.Mesh, System.Globalization.CultureInfo.InvariantCulture));
		var palettes = model.BoneInfos.ToArray();
		var counts = new Dictionary<int, AutoPhysicsLodResult>();
		var touched = new HashSet<(int Mesh, int Vertex)>();
		var reskinned = new HashSet<(int Mesh, int Vertex)>();
		int[][]? Guides(string name) => donors.FirstOrDefault(d => model.TransformInfo.NameHashes[d.Bone] == Hd2NameHash.Of(name))?.Driven;
		var head = topology.HasUpperHair ? Guides("head") : null;
		var chest = topology.HasUpperHair ? Guides("chest") : null;
		var flat = donors.SelectMany(donor => donor.Driven.SelectMany(indices => indices).Select(index => (Index: index, donor.Bone))).ToArray();
		var position = flat.Select((bone, index) => (bone.Index, Slot: index)).ToDictionary(pair => pair.Index, pair => pair.Slot);
		var edits = new Dictionary<int, UnitRawMeshData>();
		var planned = model.RawMeshData.Where(raw => plans.ContainsKey(raw.MeshInfoIndex)).GroupBy(raw => raw.LodIndex);
		foreach (var group in planned)
		{
			var lod = group.Key;
			var palette = model.BoneInfos[lod];
			var donorSlots = donors.ToDictionary(donor => donor.Bone,
				donor => Enumerable.Range(0, palette.RealIndices.Count).Single(slot => palette.RealIndices[slot] == (uint)donor.Bone));
			var fakeStart = palette.Remaps.Max(remap => remap.FakeIndices.Count);
			if (fakeStart + flat.Length > BoneCapacity || palette.RealIndices.Count + flat.Length > BoneCapacity)
				throw new InvalidDataException($"LOD {lod} 的材质 remap 或 BoneInfo 容量不足。");
			var newInverses = flat.Select(bone =>
			{
				var inverse = MemoryMarshal.Read<Matrix4x4>(palette.BoneMatrices[donorSlots[bone.Bone]]);
				return Bytes(NewInverseBind(inverse, Matrix(model.TransformInfo.Matrices[bone.Bone].Values),
					Matrix(transform.Matrices[bone.Index].Values)));
			});
			palettes[lod] = palette with
			{
				NumBones = checked(palette.NumBones + (uint)flat.Length),
				RealIndices = [.. palette.RealIndices, .. flat.Select(bone => (uint)bone.Index)],
				BoneMatrices = [.. palette.BoneMatrices, .. newInverses],
				Remaps = palette.Remaps.Select(remap => remap with
				{
					FakeIndices = [.. remap.FakeIndices, .. Enumerable.Repeat(0u, fakeStart - remap.FakeIndices.Count),
						.. Enumerable.Range((int)palette.NumBones, flat.Length).Select(slot => (uint)slot)]
				}).ToArray()
			};
			var meshes = group.Select(raw =>
			{
				var plan = plans[raw.MeshInfoIndex];
				var materials = MapMaterials(raw);
				var targets = new Dictionary<int, WeightTarget>();
				foreach (var (i, originalPoint) in plan.Skin)
				{
					var point = originalPoint;
					if (!materials.ContainsKey(i)) continue;
					var original = AutoSkinWeights.Read(raw.Vertices[i]);
					if (original.Length == 0) continue;
					if (contact)
					{
						// 同一截面上的顶点共享纵向坐标，避免绕三角面的测地路径把相邻点分到不相邻的骨段。
						var position = plan.Mesh.Vertices[i].Position;
						var a = Longitudinal(topology.Chains[point.Chain], position);
						var b = Longitudinal(topology.Chains[point.Neighbor], position);
						point = point with { GeometricProgress = a + (b - a) * point.Mix };
					}
					targets.Add(i, new(original, point));
				}
				return new MeshWeights(raw, plan.Mesh, AutoSkinWeights.Layout.Read(model.Streams[(int)raw.StreamIndex]), targets);
			}).ToArray();
			counts.Add(lod, RewriteLod(meshes, topology, donors.ToDictionary(donor => donor.Bone, donor => donor.Driven),
				bone => checked((uint)(fakeStart + position[bone])),
				fakeStart, edits, touched, iasStrip, iasGuide ? donors[0].Driven : null, head, chest, reskinned));
		}
		return (model with
		{
			TransformInfo = transform, TransformNameHashes = transform.NameHashes, BoneInfos = palettes,
			RawMeshData = model.RawMeshData.Select(raw => edits.GetValueOrDefault(raw.MeshInfoIndex, raw)).ToArray()
		}, counts, touched, reskinned);
	}

	private static float Longitudinal(GeometryChainBuilder.Chain chain, Vector3 point)
	{
		var axis = chain.Points[^1] - chain.Points[0];
		return Math.Clamp(Vector3.Dot(point - chain.Points[0], axis) / axis.LengthSquared(), 0, 1);
	}

	private static AutoPhysicsLodResult RewriteLod(MeshWeights[] meshes, GeometryChainBuilder.Result topology,
		IReadOnlyDictionary<int, int[][]> driven, Func<int, uint> fake, int fakeStart,
		Dictionary<int, UnitRawMeshData> output, HashSet<(int Mesh, int Vertex)> touched, bool iasStrip, int[][]? guide,
		int[][]? head, int[][]? chest, HashSet<(int Mesh, int Vertex)> reskinned)
	{
		var seams = new SeamLookup<(int Mesh, int Vertex)>(topology.SeamTolerance);
		foreach (var (mesh, m) in meshes.Select((mesh, m) => (mesh, m)))
		foreach (var i in mesh.Targets.Keys.Order())
			seams.Add(mesh.Mesh.Vertices[i].Position, (m, i));
		var groups = new List<(int Mesh, int Vertex)[]>();
		var visited = new HashSet<(int Mesh, int Vertex)>();
		foreach (var (mesh, m) in meshes.Select((mesh, m) => (mesh, m)))
		foreach (var i in mesh.Targets.Keys.Order())
		{
			if (!visited.Add((m, i))) continue;
			var group = new List<(int Mesh, int Vertex)> { (m, i) };
			for (var j = 0; j < group.Count; j++)
			{
				var vertex = Vertex(group[j]);
				foreach (var other in seams.Find(vertex.Position))
					if (PartAnalysis.Compatible(vertex, Vertex(other)) && visited.Add(other)) group.Add(other);
			}
			groups.Add(group.Order().ToArray());
		}
		var written = meshes.Select(mesh => mesh.Raw.Vertices.ToArray()).ToArray();
		var observations = new List<(float Progress, float Amount, double Actual)>();
		var changed = 0;
		var full = 0;
		var used = new HashSet<uint>();
		foreach (var group in groups)
		{
			var point = Target(group[0]).Point;
			var amount = group.Min(key => Target(key).Point.Takeover);
			var progress = point.Progress + (point.NeighborProgress - point.Progress) * point.Mix;
			if (guide is not null)
				amount = point.GuideTakeover.HasValue ? group.Min(key => Target(key).Point.GuideTakeover!.Value) :
					AutoSkinWeights.GuideTakeover(progress, amount);
			foreach (var key in group)
			{
				var mesh = meshes[key.Mesh];
				var original = Target(key).Slots;
				var bones = Vertex(key).Weights;
				if (original.Length != bones.Count)
					throw new InvalidDataException("顶点真实骨与原权重槽数量不一致。");
				// 逐原骨转移权重。在无物理旋转时，新链沿各自原骨施加完全相同的动画。
				AutoSkinWeights.Influence[] result;
				if (point.Span is { } span)
				{
					var pairs = bones.Select((w, i) => driven.TryGetValue(w.Bone, out var g)
						? (fake(g[span.ChainA][span.NodeA]), fake(g[span.ChainB][span.NodeB]))
						: (original[i].Index, original[i].Index)).ToArray();
					result = AutoSkinWeights.InterpolateSupports(original, pairs, span.Mix, mesh.Encoding);
					if (point.SupportBlend > 0 && head is not null && chest is not null)
					{
						var h = point.HeadShare;
						var t = span.Mix;
						AutoSkinWeights.Influence[] upper = [
							new(fake(head[span.ChainA][span.NodeA]), h * (1 - t)), new(fake(head[span.ChainB][span.NodeB]), h * t),
							new(fake(chest[span.ChainA][span.NodeA]), (1 - h) * (1 - t)), new(fake(chest[span.ChainB][span.NodeB]), (1 - h) * t)];
						result = AutoSkinWeights.BlendGuide(result, upper, point.SupportBlend, mesh.Encoding);
						reskinned.Add((mesh.Raw.MeshInfoIndex, key.Vertex));
					}
				}
				else result = guide is not null
					? AutoSkinWeights.BlendGuide(original, SkinBasis(topology, guide, fake, point, false), amount, mesh.Encoding)
					: amount == 0 ? original : AutoSkinWeights.Donate(original, bones.Select(weight =>
						driven.TryGetValue(weight.Bone, out var chains) ? SkinBasis(topology, chains, fake, point with { Takeover = amount }, iasStrip) : []).ToArray(),
						amount, mesh.Encoding);
				var newWeights = result.Where(slot => slot.Index >= fakeStart).ToArray();
				var actual = newWeights.Sum(slot => (double)slot.Weight);
				observations.Add((progress, point.Span.HasValue ? 1f : amount, actual));
				if (actual == 0) continue;
				used.UnionWith(newWeights.Select(slot => slot.Index));
				var vertex = written[key.Mesh][key.Vertex];
				written[key.Mesh][key.Vertex] = vertex with { Data = mesh.Encoding.Write(vertex.Data, result) };
				touched.Add((mesh.Raw.MeshInfoIndex, key.Vertex));
				changed++;
				if (original.Length == 4) full++;
			}
		}
		foreach (var (mesh, m) in meshes.Select((mesh, m) => (mesh, m)))
			output.Add(mesh.Raw.MeshInfoIndex, mesh.Raw with { Vertices = written[m] });
		if (used.Count == 0)
			throw new InvalidDataException("至少一个 LOD 没有可安全转移的权重。");
		return new(meshes[0].Raw.LodIndex, changed, 0, 0, 0)
		{
			WeightCandidates = observations.Count(row => row.Amount > 0),
			FullSlotCandidates = meshes.Sum(mesh => mesh.Targets.Values.Count(target => target.Point.Takeover > 0 && target.Slots.Length == 4)),
			FullSlotVertices = full,
			NewChainWeights = Enumerable.Range(0, 10).Select(bin =>
			{
				var weights = observations.Where(row => Math.Min(9, (int)(10 * row.Progress)) == bin)
					.Select(row => row.Actual).Order().ToArray();
				return new AutoPhysicsWeightBin(bin / 10f, weights.Length, weights.FirstOrDefault(),
					weights.Length == 0 ? 0 : weights[weights.Length / 2], weights.LastOrDefault());
			}).ToArray()
		};

		WeightTarget Target((int Mesh, int Vertex) key) => meshes[key.Mesh].Targets[key.Vertex];
		AnalysisVertex Vertex((int Mesh, int Vertex) key) => meshes[key.Mesh].Mesh.Vertices[key.Vertex];
	}

	private static AutoSkinWeights.Influence[] SkinBasis(GeometryChainBuilder.Result topology, int[][] driven,
		Func<int, uint> fake, GeometryChainBuilder.SkinPoint point, bool iasStrip)
	{
		var left = driven[point.Chain];
		var leftFractions = topology.Chains[point.Chain].Fractions;
		if (topology.Chains.Length == 1 || topology.HasUpperHair)
		{
			var (a, b, mix) = Basis(leftFractions, point.GeometricProgress ?? point.Progress, linear: point.GuideTakeover.HasValue);
			return mix == 0 ? [new(fake(left[a]), 1)] : [new(fake(left[a]), 1 - mix), new(fake(left[b]), mix)];
		}
		var right = driven[point.Neighbor];
		var lateral = point.Mix;
		// 过渡带保留两个旧槽。完全接管后用条带三角形插值，保留一个精确补差槽。
		if (point.Takeover < 1)
		{
			var mix = iasStrip ? lateral : AutoSkinWeights.Smooth(lateral);
			return left == right || mix == 0 ? [new(fake(left[0]), 1)] :
				[new(fake(left[0]), 1 - mix), new(fake(right[0]), mix)];
		}
		var progress = point.Progress + (point.NeighborProgress - point.Progress) * lateral;
		var longitudinal = Math.Clamp((progress - point.TransitionEnd) / (1 - point.TransitionEnd), 0, 1);
		if (point.GeometricProgress is { } projected)
		{
			// 接管完成前各列只用根骨。先从同一根骨位置逐渐引入几何坐标，避免满权时跳到后面的节。
			var geometry = Math.Clamp((projected - point.TransitionEnd) / (1 - point.TransitionEnd), 0, 1);
			longitudinal += (geometry - longitudinal) * AutoSkinWeights.Smooth(Math.Clamp(longitudinal / 0.20f, 0, 1));
		}
		if (left == right || lateral == 0)
		{
			var (a, b, mix) = Basis(leftFractions, longitudinal);
			return mix == 0 ? [new(fake(left[a]), 1)] : [new(fake(left[a]), 1 - mix), new(fake(left[b]), mix)];
		}
		if (iasStrip)
			return IasStripBasis(left.Select(fake).ToArray(), right.Select(fake).ToArray(), leftFractions, lateral, longitudinal);
		return StripBasis(left.Select(fake).ToArray(), right.Select(fake).ToArray(), leftFractions,
			topology.Chains[point.Neighbor].Fractions, lateral, longitudinal);
	}

	internal static AutoSkinWeights.Influence[] StripBasis(uint[] left, uint[] right, float[] a, float[] b, float u, float t)
	{
		var i = 0;
		var j = 0;
		var lower = 0f;
		while (i < left.Length || j < right.Length)
		{
			var advanceLeft = j == right.Length || i < left.Length && a[i + 1] <= b[j + 1];
			var upper = advanceLeft ? a[i + 1] * (1 - u) + b[j] * u : a[i] * (1 - u) + b[j + 1] * u;
			if (t <= upper && upper > lower)
			{
				var high = (t - lower) / (upper - lower) * (advanceLeft ? 1 - u : u);
				var z = advanceLeft ? left[Math.Min(i + 1, left.Length - 1)] : right[Math.Min(j + 1, right.Length - 1)];
				var slots = new AutoSkinWeights.Influence[]
				{
					new(left[Math.Min(i, left.Length - 1)], advanceLeft ? 1 - u - high : 1 - u),
					new(right[Math.Min(j, right.Length - 1)], advanceLeft ? u : u - high),
					new(z, high)
				}.Where(slot => slot.Weight > 0).GroupBy(slot => slot.Index).Select(g => new AutoSkinWeights.Influence(g.Key,
					AutoSkinWeights.Smooth(Math.Clamp(g.Sum(slot => slot.Weight), 0, 1)))).ToArray();
				var total = slots.Sum(slot => slot.Weight);
				return slots.Select(slot => slot with { Weight = slot.Weight / total }).ToArray();
			}
			lower = upper;
			if (advanceLeft) i++;
			else j++;
		}
		var end = AutoSkinWeights.Smooth(u);
		return [new(left[^1], 1 - end), new(right[^1], end)];
	}

	private static (int Left, int Right, float Mix) Basis(float[] fractions, float progress, bool linear = false)
	{
		var last = fractions.Length - 2;
		for (var i = 1; i <= last; i++)
		{
			if (progress >= fractions[i]) continue;
			var mix = Math.Clamp((progress - fractions[i - 1]) / (fractions[i] - fractions[i - 1]), 0, 1);
			return (i - 1, i, linear ? mix : AutoSkinWeights.Smooth(mix));
		}
		return (last, last, 0);
	}

	private static Dictionary<int, uint[]> MapMaterials(UnitRawMeshData raw) => raw.Sections
		.SelectMany(section => section.Triangles.SelectMany(triangle => new[] { triangle.A, triangle.B, triangle.C })
			.Distinct().Select(index => (Index: (int)index, Material: section.MaterialIndex)))
		.GroupBy(pair => pair.Index).ToDictionary(group => group.Key, group => group.Select(pair => pair.Material).Distinct().ToArray());

	internal static Matrix4x4 Matrix(IReadOnlyList<float> a) => new(a[0], a[1], a[2], a[3], a[4], a[5], a[6], a[7],
		a[8], a[9], a[10], a[11], a[12], a[13], a[14], a[15]);

	internal static Matrix4x4 NewInverseBind(Matrix4x4 anchorInverse, Matrix4x4 anchorWorld, Matrix4x4 newWorld)
	{
		if (!Matrix4x4.Invert(newWorld, out var inverse)) throw new InvalidDataException("新节点 bind 不可逆。");
		// 行向量从网格经 inverse bind 到关节局部，再乘 world 回到蒙皮空间。
		return anchorInverse * anchorWorld * inverse;
	}

	private static byte[] Bytes(Matrix4x4 matrix) => MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref matrix, 1)).ToArray();
}
