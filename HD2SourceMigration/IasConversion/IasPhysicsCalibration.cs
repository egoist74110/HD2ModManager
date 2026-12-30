using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

/// <summary>一条链的试跑结果。Swing 是急停急转时末端的摆幅除以链长，Speed 是走路时末端的速度，相对同长度单摆。</summary>
public sealed record IasCalibrationMeasure(double Swing, double Speed, double Restless, double Clip);

public sealed record IasCalibratedChain(string Bone, string Kind, int Step, bool Solved,
	IasCalibrationMeasure Before, IasCalibrationMeasure After);

public sealed record IasPhysicsCalibration(int Chains, IReadOnlyList<IasCalibratedChain> Changes, int Trials)
{
	public int Adjusted => Changes.Count(c => c.Step > 0);
	public IReadOnlyList<IasCalibratedChain> Unsolved => Changes.Where(c => !c.Solved).ToArray();
}

public sealed partial class IasStandardConverter
{
	private sealed record CalibrationOutput(int Chains, IasCalibratedChain[] Changes, int Trials, string?[] Payloads);

	/// <param name="loosen">动态骨参数是作者给别的引擎配的：下垂长链只要摆不起来就放宽，不看自身限位。</param>
	/// <summary>
	/// 用已安装的 IAS 求解器试跑成品的每条头发和布料，太硬或乱飞的调到合格。只改物理定义。
	/// 同一条链可能分在多个部件里，所以所有部件放在一次请求里，各处改得一样。
	/// </summary>
	public static async Task<(IReadOnlyDictionary<string, string> Files, IasPhysicsCalibration Report)> CalibratePhysicsAsync(
		IReadOnlyList<string> files, string game, string gameData, string stage, CancellationToken ct,
		IProgress<string>? progress = null, bool loosen = false)
	{
		var none = new Dictionary<string, string>();
		var parts = (await ReadOutfitAsync(files, ct).ConfigureAwait(false))
			.Where(p => !p.IsOutfit && p.PhysicsEntry != null).ToArray();
		if (parts.Length == 0) return (none, new(0, [], 0));
		var walk = await IasFitMotion.ReadAsync(new GameDataPackageResolver(gameData), ct).ConfigureAwait(false);
		var members = new List<IasPreviewPart>();
		var units = new List<object>();
		foreach (var part in parts)
		{
			ct.ThrowIfCancellationRequested();
			var unit = await new PatchUnitMeshReader().ReadPreviewAsync(part.Data.Unit, part.Data.Entries, ct).ConfigureAwait(false);
			if (UnitSourceVisibilityClassifier.Classify(unit).IsHidden) continue;
			var surfaces = new List<IasFitMesh>();
			AddSurface(unit.Model, surfaces, ct);
			if (surfaces.Count == 0) continue;
			var bind = unit.Model.TransformInfo.Matrices.Select(m => Hd2RigReader.FromHd2RowVector(m.Values)).ToArray();
			members.Add(part);
			units.Add(new
			{
				unit = part.Id, profile = part.Data.Profile, rest = bind.Select(PreviewPose).ToArray(),
				poses = WalkPoses(walk, surfaces[0].SkinData!.Rig, bind, ct),
				weighted = surfaces.SelectMany(s => s.SkinData!.Weights).SelectMany(w => w)
					.Where(w => w.Weight > 0.001).Select(w => w.Slot + 1).Distinct().ToArray()
			});
		}
		if (units.Count == 0) return (none, new(0, [], 0));
		var output = await RunPhysicsWorkerAsync<CalibrationOutput>(new { game, calibrate = units, loosen }, ct, progress, physics: true)
			.ConfigureAwait(false);
		if (output.Payloads.Length != members.Count) throw new InvalidDataException("物理校准结果不完整。");
		var changes = members.Zip(output.Payloads).Where(p => p.Second != null).Select(p => (p.First, p.Second!)).ToArray();
		return (changes.Length == 0 ? none : await IasPhysicsScene.WriteProfilesAsync(changes, stage, ct).ConfigureAwait(false),
			new(output.Chains, output.Changes, output.Trials));
	}
}
