using System.Text.Json;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

/// <summary>
/// 按数据文件给来源骨链补摆动参数：链根及其全部子骨。来源格式自带的动骨尚未读取时用它手工指定。
/// </summary>
internal static class IasJiggleChains
{
	internal sealed record Chain(string Root, float Stiffness, float Damping, float AngleDegrees);

	internal static SourceModelDocument Apply(SourceModelDocument model, string path)
	{
		var chains = JsonSerializer.Deserialize<Chain[]>(File.ReadAllText(path),
			new JsonSerializerOptions(JsonSerializerDefaults.Web));
		if (chains is null || chains.Length == 0)
			throw new InvalidDataException("摆动链文件为空。");
		var bones = model.Bones.ToArray();
		foreach (var chain in chains)
		{
			var roots = bones.Where(bone => string.Equals(bone.OriginalName ?? bone.Name, chain.Root, StringComparison.Ordinal)).ToArray();
			if (roots.Length != 1)
				throw new InvalidDataException($"摆动链根 {chain.Root} 不存在或不唯一。");
			if (!(chain.Stiffness > 0 && chain.Damping > 0 && chain.AngleDegrees > 0 && chain.AngleDegrees <= 80))
				throw new InvalidDataException($"摆动链 {chain.Root} 的参数超出范围。");
			var members = new HashSet<int> { roots[0].Index };
			foreach (var bone in bones.OrderBy(bone => bone.Index))
				if (members.Contains(bone.ParentIndex))
					members.Add(bone.Index);
			foreach (var index in members)
			{
				var at = Array.FindIndex(bones, bone => bone.Index == index);
				var origin = bones[at].WorldBind.Origin;
				var child = bones.FirstOrDefault(bone => bone.ParentIndex == index);
				var parent = bones.FirstOrDefault(bone => bone.Index == bones[at].ParentIndex);
				var length = (float)(child is not null ? (child.WorldBind.Origin - origin).Length
					: parent is not null ? (origin - parent.WorldBind.Origin).Length : 1);
				bones[at] = bones[at] with
				{
					Jiggle = new SourceJiggleBone(SourceJiggleBone.Flexible | SourceJiggleBone.AngleConstrained,
						length, 0, chain.Stiffness, chain.Damping, chain.Stiffness, chain.Damping, 100, 0,
						chain.AngleDegrees * MathF.PI / 180,
						0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
				};
			}
		}
		return model with { Bones = bones };
	}
}
