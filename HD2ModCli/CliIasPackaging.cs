using HD2ModCore.Infrastructure;
using HD2SourceMigration.IasPackaging;
using HD2SourceModel;

namespace HD2ModCli;

public sealed record IasPackArguments
{
	public string? Generator { get; init; }
	public string? AqSdk { get; init; }
	public string? Texconv { get; init; }
	public string? RigGender { get; init; }
	public string? ModelId { get; init; }
	public string? L4d2Directory { get; init; }
	public IReadOnlyList<string> MaterialVpkPaths { get; init; } = [];
	public string? ModelStem { get; init; }
	public string? JiggleChains { get; init; }
	public string? MeshSwitches { get; init; }
	public string? TwoSidedMaterials { get; init; }
	public IReadOnlyList<IasPmxAccessory> PmxAccessories { get; init; } = [];
	public string? PhysicsRegions { get; init; }
	public string? BodyArchive { get; init; }
	public string? HelmetArchive { get; init; }
	public bool WithPhysics { get; init; } = true;
	public bool FullPhysics { get; init; }
	public bool AutoPhysics { get; init; }
	public bool EyeSlot { get; init; }
	public bool WingSlot { get; init; }
	public IasPmxPhysicsTrial PmxPhysicsTrial { get; init; } = IasPmxPhysicsTrial.Automatic;

	/// <summary>只设置了 --id（ias review 只用它）。</summary>
	internal bool IsReviewOnly => !EyeSlot && !WingSlot && Generator is null && AqSdk is null && Texconv is null && RigGender is null &&
		L4d2Directory is null && MaterialVpkPaths.Count == 0 && ModelStem is null && JiggleChains is null && MeshSwitches is null && TwoSidedMaterials is null && BodyArchive is null &&
		HelmetArchive is null && WithPhysics && !FullPhysics && !AutoPhysics && PmxPhysicsTrial == IasPmxPhysicsTrial.Automatic && PmxAccessories.Count == 0 && PhysicsRegions is null;

	internal IasPackArguments WithValue(string option, string value)
	{
		return option switch
		{
			"--ias" => this with { Generator = value },
			"--aqsdk" => this with { AqSdk = value },
			"--texconv" => this with { Texconv = value },
			"--rig-gender" => this with { RigGender = value },
			"--id" => this with { ModelId = value },
			"--l4d2-root" => this with { L4d2Directory = value },
			"--material-vpk" => this with { MaterialVpkPaths = [.. MaterialVpkPaths, value] },
			"--model-stem" => this with { ModelStem = value },
			"--jiggle-chains" => this with { JiggleChains = value },
			"--mesh-switches" => this with { MeshSwitches = value },
			"--two-sided-materials" => this with { TwoSidedMaterials = value },
			"--pmx-accessory" => this with { PmxAccessories = [.. PmxAccessories, ReadAccessory(value)] },
			"--physics-regions" => this with { PhysicsRegions = value },
			"--body-archive" => this with { BodyArchive = value },
			"--helmet-archive" => this with { HelmetArchive = value },
			"--pmx-physics-trial" => this with { PmxPhysicsTrial = value switch
			{
				"contacts" => IasPmxPhysicsTrial.Contacts,
				"strips" => IasPmxPhysicsTrial.Strips,
				_ => throw new CliUserException("InvalidPmxPhysicsTrial", "--pmx-physics-trial 必须是 contacts 或 strips。"),
			} },
			_ => throw new CliUserException("UnknownOption", $"不支持的参数：{option}"),
		};
	}

	private static IasPmxAccessory ReadAccessory(string value)
	{
		int split = value.IndexOf('=');
		if (split <= 0 || split == value.Length - 1 ||
			!Enum.TryParse<IasAccessoryMount>(value[..split], true, out var mount) || !Enum.IsDefined(mount))
			throw new CliUserException("InvalidPmxAccessory", "--pmx-accessory 需要 Back|Waist|Head|LeftHand|RightHand=PMX 包内路径。");
		return new(value[(split + 1)..], mount);
	}
}

internal static class CliIasPackaging
{
	internal static async Task<int> RunAsync(string[] command, CliInvocation invocation)
	{
		const string usage = "hd2mod ias pack hd2|l4d2|source <输入>（l4d2 与 source 等价：VPK/GMA/GLB/FBX/VRM/Unity 包/VRChat ZIP/PMX 文件、目录或 ZIP/RAR/7z） --game-data <目录> --output <新目录> --ias <Generator目录> --aqsdk <目录> [--texconv <exe>] [--name <名称>] [--rig-gender female|male] [--id <UUID>] [--no-ias-phys] [--full-physics]（PMX 高质量物理，更耗性能） [--auto-ias-physics] [--pmx-physics-trial contacts|strips] [--bone-hash <文件>] [--l4d2-root <目录>（仅 .vpk/.gma）] [--material-vpk <文件>（l4d2/source，仅 .vpk/.gma，可重复）] [--ias-eye-slot] [--ias-wing-slot]（实验，仅 VPK，独立配饰随护甲切换） [--model-stem <路径>（PMX 用完整包内路径）] [--jiggle-chains <JSON>（手工摆动链，非 PMX）] [--two-sided-materials <材质名;…>] [--mesh-switches <JSON>] [--pmx-accessory <挂点=PMX 包内路径>（可重复）] [--physics-regions <JSON>（按选区生成物理，仅 PMX）] [--body-archive <归档> --helmet-archive <归档>（l4d2/source）] [--json]";
		if (command.Length == 3 && command[2] == "help")
		{
			if (invocation.Options.Json) CliOutput.WriteJson(new { help = usage });
			else Console.WriteLine(usage);
			return 0;
		}
		var global = invocation.Options;
		if (command.Length != 4 || command[2] is not ("hd2" or "l4d2" or "source")
			|| string.IsNullOrWhiteSpace(global.Output) || string.IsNullOrWhiteSpace(global.GameData))
			throw new CliUserException("InvalidIasPackArguments", usage);

		var pack = global.IasPack ?? new();
		if (command[2] == "hd2" && pack.MaterialVpkPaths.Count != 0)
			throw new CliUserException("InvalidIasPackArguments", "--material-vpk 仅用于 l4d2 / source。");
		if (command[2] == "hd2" && (pack.BodyArchive is not null || pack.HelmetArchive is not null))
			throw new CliUserException("InvalidIasPackArguments", "底子护甲和头盔参数仅用于 l4d2 / source。普通 Mod 按自身归档匹配。");
		var gender = pack.RigGender?.ToLowerInvariant() switch
		{
			null or "female" => IasRigGender.Female,
			"male" => IasRigGender.Male,
			_ => throw new CliUserException("InvalidIasRigGender", "--rig-gender 必须是 female 或 male。"),
		};
		Guid? modelId = null;
		if (pack.ModelId is not null)
		{
			if (!Guid.TryParse(pack.ModelId, out var id) || id == Guid.Empty)
				throw new CliUserException("InvalidIasModelId", "--id 必须是非全零的 UUID。");
			modelId = id;
		}
		var options = new IasPackagingOptions(global.Output, global.GameData)
		{
			GeneratorDirectory = pack.Generator,
			AqSdkDirectory = pack.AqSdk,
			TexconvPath = pack.Texconv,
			TextureEncodingDevice = command[2] != "hd2" ? CliWorkspace.Open(global).Settings?.TextureEncodingDevice : null,
			Name = global.Name,
			RigGender = gender,
			WithIasPhys = pack.WithPhysics,
			FullPhysics = pack.FullPhysics,
			AutoIasPhysics = pack.AutoPhysics,
			TwoSidedMaterials = pack.TwoSidedMaterials,
			MeshSwitchesPath = pack.MeshSwitches is null ? null : Path.GetFullPath(pack.MeshSwitches),
			JiggleChainsPath = pack.JiggleChains is null ? null : Path.GetFullPath(pack.JiggleChains),
			UseSpareEyeSlot = pack.EyeSlot,
			UseSpareWingSlot = pack.WingSlot,
			PmxPhysicsTrial = pack.PmxPhysicsTrial,
			ModelId = modelId,
			BoneHashPath = global.BoneHash,
			L4d2Directory = pack.L4d2Directory,
			MaterialVpkPaths = pack.MaterialVpkPaths,
			ModelStem = pack.ModelStem,
			PmxAccessories = pack.PmxAccessories,
			PhysicsRegions = pack.PhysicsRegions is null ? [] : System.Text.Json.JsonSerializer.Deserialize<IasPhysicsRegion[]>(File.ReadAllText(pack.PhysicsRegions)) ?? [],
			BodyArchive = pack.BodyArchive,
			HelmetArchive = pack.HelmetArchive,
			RecordTiming = (stage, elapsed) => Console.Error.WriteLine($"IAS 计时\t{stage}\t{elapsed.TotalMilliseconds:F0}ms"),
		};
		var service = new IasPackagingService();
		using var cancellation = new CancellationTokenSource();
		ConsoleCancelEventHandler cancel = (_, args) => { args.Cancel = true; cancellation.Cancel(); };
		Console.CancelKeyPress += cancel;
		IasPackagingResult result;
		try
		{
			var input = invocation.Command[3];
			if (command[2] == "hd2")
				result = await service.ConvertPatchModAsync(input, options, ct: cancellation.Token).ConfigureAwait(false);
			else
			{
				using var pmx = await PmxSourcePackage.TryOpenAsync(input, cancellation.Token).ConfigureAwait(false);
				if (pmx is not null && pmx.Models.Count > 1 && pack.ModelStem is null)
				{
					var models = PmxAssetArchive.ListCharacterModels(pmx.ZipPath, cancellation.Token);
					models = PmxAssetArchive.IasCharacterChoices(pmx.ZipPath, models, cancellation.Token);
					if (models.Count != 1) throw PmxAssetArchive.ModelSelectionRequired(models);
					options = options with { ModelStem = models[0] };
				}
				result = await service.ConvertSourceAsync(pmx?.ZipPath ?? input, options, ct: cancellation.Token).ConfigureAwait(false);
			}
		}
		catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
		{
			throw new CliUserException("IasSourcePackageReadFailed", error.Message);
		}
		finally { Console.CancelKeyPress -= cancel; }

		if (global.Json)
			CliOutput.WriteJson(result);
		else
		{
			if (result.IsSuccess)
			{
				Console.WriteLine($"{result.Name} ({result.ModelId})");
				Console.WriteLine(result.MainModZip);
				Console.WriteLine(result.CompanionZip);
			}
			foreach (var warning in result.Warnings)
				Console.Error.WriteLine($"警告：{warning}");
			if (result.AutoPhysics is { } physics)
			{
				foreach (var part in physics.Added)
					Console.WriteLine($"自动补物理：{part.Id}（{part.Category}，{part.Chains} 条链）");
				foreach (var skip in physics.Skipped)
					Console.WriteLine($"自动补物理跳过：{skip.Id} {skip.Reason}");
			}
			foreach (var error in result.Errors)
				Console.Error.WriteLine($"错误：{error}");
		}
		return result.IsSuccess ? 0 : 2;
	}
}
