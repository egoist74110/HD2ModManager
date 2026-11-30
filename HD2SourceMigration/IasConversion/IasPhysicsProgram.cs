using System.Text;
using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

internal sealed partial class IasPhysicsMigration
{
	private readonly double modelScale;
	private readonly double headScale;
	private readonly HashSet<uint> colliderBoneHashes = [];

	// All vectors in the program are metres or unit directions in the indicated target anchor's bind space.
	// Simulated points may be virtual: a shared consumer can render one chain while its links depend on another.
	internal PhysBoneContainer.Entry? BuildProgram(Hd2Rig target, ulong published, ISet<string> notes,
		ISet<IasPhysicsChain>? simulatedChains = null, ISet<IasPoseRule>? poseOutputs = null, string? equipmentKey = null)
	{
		if (extras.Length == 0) return null;
		var output = extras.Select(bone => bone.Name).ToHashSet(StringComparer.Ordinal);
		var bySlot = canonical.Nodes.Select((node, index) => (node.Slot, index)).ToDictionary();
		var consumer = profile.Nodes.ToDictionary(node => node.Name, StringComparer.Ordinal);
		var bones = canonical.Nodes.Select((n, i) => new Hd2RigBone(i, n.Name, n.Parent,
			IasModelFit.ScaleBind(consumer.GetValueOrDefault(n.Name, n).World, modelScale))).ToArray();
		var head = new IasHeadFit(bones, headScale);
		var poseTargets = pose?.Rules.Select(rule => rule.Target).ToHashSet(StringComparer.Ordinal) ?? [];
		var selected = source.Chains.Select(c => c.Joints.Any(j => output.Contains(BoneName(j)))).ToArray();
		var dynamicSlots = new HashSet<int>();
		foreach (var shape in source.Colliders.Where(c => (c.Flags & 2) != 0))
		{
			dynamicSlots.Add(shape.Slot);
			if (shape.SlotB is { } second) dynamicSlots.Add(second);
		}
		for (var i = 0; i < selected.Length; i++)
			selected[i] |= source.Chains[i].Joints.Any(j => dynamicSlots.Contains(j.Slot));
		bool changed;
		do
		{
			changed = false;
			foreach (var link in source.Links)
			{
				if (selected[link.ChainA] == selected[link.ChainB]) continue;
				selected[link.ChainA] = selected[link.ChainB] = true;
				changed = true;
			}
		} while (changed);

		using var stream = new MemoryStream();
		using var w = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
		w.Write(equipmentKey is null ? "IASGRF01"u8 : "IASGRF02"u8);
		if (equipmentKey is not null)
		{
			WriteName(equipmentKey);
			WriteName(source.UnitId.ToString("x16"));
			WriteName(published.ToString("x16"));
		}
		w.Write(step);
		w.Write(selected.Count(value => value));
		var remap = new Dictionary<int, int>();
		for (var i = 0; i < selected.Length; i++)
		{
			if (!selected[i]) continue;
			var chain = source.Chains[i];
			simulatedChains?.Add(chain);
			remap.Add(i, remap.Count + 1);
			var root = bySlot[chain.Joints[0].Slot];
			var anchor = Anchor(root);
			var inverse = Inverse(anchor.WorldBind);
			WriteName(anchor.DisplayName);
			w.Write(chain.RootSwing);
			w.Write(chain.LocalBend);
			w.Write(chain.SegmentContacts);
			w.Write(chain.SelfContacts);
			WriteVector(chain.Gravity + chain.Wind);
			w.Write(chain.Stiffness);
			w.Write(chain.Damping);
			w.Write(chain.Joints.Count);
			for (var j = 0; j < chain.Joints.Count; j++)
			{
				var joint = chain.Joints[j];
				var index = bySlot[joint.Slot];
				var parent = j == 0 ? root : bySlot[chain.Joints[j - 1].Slot];
				var basis = inverse * bones[parent].WorldBind;
				WriteName(output.Contains(BoneName(joint)) ? BoneName(joint) : string.Empty);
				w.Write(joint.Slot);
				WriteVector(inverse.TransformPoint(head.Position(bones[index].WorldOrigin, index)));
				w.Write((float)(joint.Radius * Scale(index)));
				w.Write(joint.GroupMask == 0 ? chain.GroupMask : joint.GroupMask);
				w.Write(joint.GroupMask == 0 ? chain.CollisionMask : joint.CollisionMask);
				w.Write(joint.StiffnessScale);
				w.Write(joint.DampingScale);
				w.Write((byte)joint.Limit);
				w.Write(joint.Angle);
				w.Write(joint.SecondAngle);
				w.Write(joint.ReferenceMode);
				var direction = joint.Direction;
				var axis = joint.Axis;
				if (joint.ReferenceMode == 3)
				{
					if (joint.Frame.LengthSquared() < 1e-10f) throw new InvalidDataException($"Invalid reference frame on {joint.Name}.");
					var frame = System.Numerics.Quaternion.Normalize(joint.Frame);
					var v = System.Numerics.Vector3.Transform(System.Numerics.Vector3.UnitY, frame);
					direction = new(v.X, v.Y, v.Z);
					var a = System.Numerics.Vector3.Transform(new((float)axis.X, (float)axis.Y, (float)axis.Z), frame);
					axis = new(a.X, a.Y, a.Z);
				}
				WriteVector(Direction(basis, direction));
				WriteVector(Direction(basis, axis));
				WriteName(PoseAncestor(canonical, index));
			}
			if (chain.SegmentContacts || chain.SelfContacts)
				notes.Add($"{published:x16} / {chain.Name}：旧版段接触采样段中点，自接触检测非相邻段；高速动作和段间擦碰可能漏检。");
			if (chain.Joints.Any(j => j.Limit is IasLimit.Hinge or IasLimit.Spherical))
				notes.Add($"{published:x16} / {chain.Name}：铰链或椭圆球面按作者轴和半角投影，极端转角与 IAS 的轨迹未逐帧对齐。");
		}

		w.Write(source.Colliders.Count);
		foreach (var shape in source.Colliders)
		{
			w.Write((byte)shape.Kind);
			w.Write((byte)shape.Flags);
			w.Write(shape.GroupMask);
			w.Write(shape.CollisionMask);
			if (shape.Slot >= 0 && (!bySlot.TryGetValue(shape.Slot, out var at) || canonical.Nodes[at].Name != shape.Bone) ||
				shape.SlotB is { } secondSlot && !bySlot.ContainsKey(secondSlot))
				throw new InvalidDataException($"IAS {published:x16}: invalid collider binding for {shape.Name}.");
			var index = shape.Slot < 0 ? -1 : bySlot[shape.Slot];
			w.Write((float)(shape.Radius * Scale(index)));
			Endpoint(index, shape.A, false);
			Endpoint(shape.SlotB is { } second ? bySlot[second] : index, shape.B, shape.Kind == 2);
		}
		var links = source.Links.Where(link => selected[link.ChainA]).ToArray();
		w.Write(links.Length);
		foreach (var link in links)
		{
			notes.Add($"{published:x16} / {source.Chains[link.ChainA].Name} ↔ {source.Chains[link.ChainB].Name}：保留权威链间连接，横段接触与 IAS 的迭代次序可能产生差异。");
			w.Write(remap[link.ChainA]);
			w.Write(remap[link.ChainB]);
			w.Write(link.Coupling);
			w.Write((float)(link.MaxCorrection * modelScale));
			w.Write(link.Strip);
			w.Write(link.Contacts.Count);
			foreach (var contact in link.Contacts)
			{
				w.Write(contact.Joint + 1);
				w.Write(contact.Group);
				w.Write(contact.Mask);
				w.Write((float)(contact.Radius * modelScale));
			}
		}
		w.Write(pose?.Rules.Count ?? 0);
		if (pose is not null)
		{
			notes.Add($"{published:x16}：衣物曲线使用普通骨架的动画输入；IAS 独立骨、动画层和中立姿态的差异会改变响应角度。");
			var pr = pose.Profile;
			var poseHead = ReferenceEquals(pr, canonical) ? head : new IasHeadFit(pr.Nodes.Select((n, i) =>
				new Hd2RigBone(i, n.Name, n.Parent, IasModelFit.ScaleBind(consumer.GetValueOrDefault(n.Name, n).World, modelScale))).ToArray(), headScale);
			var indices = pr.Nodes.Select((n, index) => (n.Name, index)).ToDictionary();
			foreach (var rule in pose.Rules.OrderBy(r => indices[r.Target]))
			{
				var i = indices[rule.Target];
				var targetNode = pr.Nodes[i];
				var anchor = PoseAnchor(i);
				var bind = consumer.GetValueOrDefault(rule.Target, targetNode).World;
				var inverse = Inverse(anchor.WorldBind);
				WriteName(rule.Target);
				if (output.Contains(prefix + rule.Target)) poseOutputs?.Add(rule);
				WriteName(output.Contains(prefix + rule.Target) ? prefix + rule.Target : "");
				WriteName(PoseAncestor(pr, targetNode.Parent));
				WriteName(anchor.DisplayName);
				var pivot = poseHead.Position(bind.Origin * modelScale, i);
				WriteVector(inverse.TransformPoint(pivot));
				WriteRotation(inverse * bind);
				w.Write((byte)rule.Mode);
				w.Write(rule.Influence);
				Input(rule.Primary);
				if (rule.Secondary is { } secondary) Input(secondary);
				foreach (var axis in rule.Axes)
				{
					w.Write((byte)axis.Flags);
					w.Write((byte)axis.SecondaryAxis);
					w.Write(axis.Curve.Count);
					foreach (var v in axis.Curve) { w.Write(v.X); w.Write(v.Y); w.Write(v.Z); w.Write(v.W); }
				}
			}

			Hd2RigBone PoseAnchor(int index)
			{
				var key = pr.Nodes[pr.ResolveSemanticNode(index)].Name;
				var ret = target.Find(key) ?? throw new InvalidDataException($"Missing IAS pose anchor {key}.");
				colliderBoneHashes.Add(Hd2NameHash.Of(key));
				return ret;
			}
			void SourceBasis(string name)
			{
				var index = indices[name];
				var anchor = PoseAnchor(index);
				WriteName(anchor.DisplayName);
				WriteRotation(Inverse(anchor.WorldBind) * pr.Nodes[index].World);
			}
			void Input(IasPoseInput input)
			{
				SourceBasis(input.Bone);
				w.Write(input.Reference is not null);
				if (input.Reference is { } reference) SourceBasis(reference);
				else WriteRotation(pose.Basis);
				var q = input.Neutral;
				w.Write(q.X); w.Write(q.Y); w.Write(q.Z); w.Write(q.W);
			}
		}
		notes.Add($"{published:x16}：写入 {output.Count} 根输出骨、{remap.Count} 条模拟链、{source.Colliders.Count} 个碰撞体、{links.Length} 个链间连接、{pose?.Rules.Count ?? 0} 条姿态规则。");
		if (source.Colliders.Count > 0)
			notes.Add($"{published:x16}：{string.Join("、", source.Colliders.Select(s => s.Name))} 按作者代理做离散投影；多个接触争用时仍可能穿透或改变段长。");
		return new($"ias_graph_{published:x16}.bin", stream.ToArray());

		void Endpoint(int index, Vec3 local, bool normal)
		{
			var anchor = index < 0 ? target.Bones[0] : Anchor(index);
			var bind = index < 0 ? Mat4.Identity : bones[index].WorldBind;
			var inverse = Inverse(anchor.WorldBind);
			WriteName(anchor.Name ?? string.Empty);
			w.Write(index < 0 ? -1 : canonical.Nodes[index].Slot);
			var point = bind.TransformPoint(local * modelScale);
			WriteVector(normal ? Direction(inverse * bind, local) :
				inverse.TransformPoint(index < 0 ? point : head.Position(point, index)));
			WriteName(PoseAncestor(canonical, index));
		}
		string PoseAncestor(IasRigProfile rig, int index)
		{
			for (var i = index; i >= 0; i = rig.Nodes[i].Parent)
				if (poseTargets.Contains(rig.Nodes[i].Name)) return rig.Nodes[i].Name;
			return string.Empty;
		}
		void WriteRotation(Mat4 m)
		{
			// System.Numerics uses row vectors; transpose the rotation from our column-vector bind.
			var rotation = new System.Numerics.Matrix4x4((float)m.M11,(float)m.M21,(float)m.M31,0,
				(float)m.M12,(float)m.M22,(float)m.M32,0,(float)m.M13,(float)m.M23,(float)m.M33,0,0,0,0,1);
			var q = System.Numerics.Quaternion.Normalize(System.Numerics.Quaternion.CreateFromRotationMatrix(rotation));
			w.Write(q.X); w.Write(q.Y); w.Write(q.Z); w.Write(q.W);
		}
		Hd2RigBone Anchor(int index)
		{
			var semantic = canonical.Nodes[canonical.ResolveSemanticNode(index)].Name;
			var anchor = target.Find(semantic) ?? throw new InvalidDataException($"IAS {published:x16}: missing anchor {semantic}.");
			colliderBoneHashes.Add(Hd2NameHash.Of(semantic));
			return anchor;
		}
		double Scale(int index) => index < 0 ? modelScale : modelScale * head.LengthScale(index);
		void WriteName(string name)
		{
			var bytes = Encoding.UTF8.GetBytes(name);
			w.Write(checked((ushort)bytes.Length));
			w.Write(bytes);
		}
		void WriteVector(Vec3 value)
		{
			w.Write((float)value.X); w.Write((float)value.Y); w.Write((float)value.Z);
		}
	}

	private static Vec3 Direction(Mat4 transform, Vec3 vector) => (transform.TransformPoint(vector) - transform.Origin).Normalized();

	private static Mat4 Inverse(Mat4 matrix) => matrix.TryInvert(out var inverse) ? inverse :
		throw new InvalidDataException("IAS physics anchor has a singular bind transform.");
}
