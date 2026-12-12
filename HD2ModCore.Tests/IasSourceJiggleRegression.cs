#if WINDOWS
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HD2GameItemAssets;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.Lua;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2ModCore.Ias;
using HD2SourceMigration.IasConversion;
using HD2SourceMigration.IasPackaging;
using HD2SourceModel;
using Xunit;
using Xunit.Abstractions;

namespace HD2ModCore.Tests;

// HD2_IAS_ARCHIVE_CONFIG supplies the same read-only SDK, client and game data as IasArchiveRegression.
// HD2_IAS_JIGGLE_SAMPLES points to a JSON array of {Name, Path, Model?, Layers, Expected, Body, Helmet, RequireContacts?}.
// Each run writes a fresh directory next to the sample list. No user library or game deployment.
public sealed class IasSourceJiggleRegression(ITestOutputHelper output)
{
	private const string Samples = "HD2_IAS_JIGGLE_SAMPLES";
	private sealed class LocalFactAttribute : FactAttribute
	{
		public LocalFactAttribute()
		{
			if (Environment.GetEnvironmentVariable(Samples) == null) Skip = "设置 HD2_IAS_JIGGLE_SAMPLES 验证原版 VPK。";
		}
	}

	private sealed record Sample(string Name, string Path, string[] Layers, int Expected, string Body, string Helmet,
		string? Model = null, bool RequireContacts = false);
	private sealed record Config(string GameData, string Sdk, string Client, string Version, string? BoneHashes);
	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { IncludeFields = true };
	private static string Hash(string path)
	{
		using var file = File.OpenRead(path);
		return Convert.ToHexString(SHA256.HashData(file));
	}

	[LocalFact]
	public async Task ConvertVpkAndReadPublishedProfiles()
	{
		var file = Path.GetFullPath(Environment.GetEnvironmentVariable(Samples)!);
		var config = JsonSerializer.Deserialize<Config>(File.ReadAllText(Environment.GetEnvironmentVariable("HD2_IAS_ARCHIVE_CONFIG")!), Json)!;
		var samples = JsonSerializer.Deserialize<Sample[]>(File.ReadAllText(file), Json)!;
		Assert.True(samples.Count(s => s.Expected > 0) >= 2);
		Assert.Contains(samples, s => s.Expected == 0);
		Assert.Distinct(samples.Select(s => s.Name.ToLowerInvariant()));
		Assert.False(string.IsNullOrWhiteSpace(config.Version));
		Assert.Equal(config.Version, IasDeploymentService.ReadClientVersion(config.Client));
		var root = Path.Combine(Path.GetDirectoryName(file)!, $"run-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
		Directory.CreateDirectory(root);
		output.WriteLine(root);
		var inputs = new
		{
			config.Version, Worker = Hash(Path.Combine(config.Client, "app", "Assets", "Patch", "Worker.zip")),
			Packager = Hash(typeof(IasPackagingService).Assembly.Location),
			Reader = Hash(typeof(SourceModelInspector).Assembly.Location), Samples = samples
		};
		File.WriteAllText(Path.Combine(root, "inputs.json"), JsonSerializer.Serialize(inputs, Json));
		var table = Path.Combine(root, "summary.tsv");
		File.WriteAllText(table, "sample\tstatus\tsource\tweighted\tprofiles\tchains\tjoints\tcolliders\tmessage\n");
		var errors = new List<string>();
		var models = new HashSet<int>();
		foreach (var sample in samples)
		{
			Assert.Matches("^[a-zA-Z0-9_-]+$", sample.Name);
			var dir = Directory.CreateDirectory(Path.Combine(root, sample.Name)).FullName;
			void Log(string message) => File.AppendAllText(Path.Combine(dir, "report.txt"), message + "\n");
			using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(15));
			var token = limit.Token;
			var work = Directory.CreateTempSubdirectory("h2j-");
			var profiles = new List<IasPhysicsSource>();
			int sourceCount = 0, weighted = 0;
			string? failure = null;
			try
			{
				var source = SourceModelInspector.Inspect(sample.Path, sample.Model);
				sourceCount = source.JiggleBoneCount;
				weighted = source.JiggleWeights.Count(w => w.VertexCount > 0);
				Log($"{source.ModelPath} source={sourceCount} weighted={weighted}");
				File.WriteAllText(Path.Combine(dir, "source.json"), JsonSerializer.Serialize(new
				{
					source.ModelPath, source.BoneCount, source.Checksum, source.JiggleBones, source.JiggleWeights,
					Hashes = sample.Layers.Prepend(sample.Path).Select(p => new { Path = p, Sha256 = Hash(p) })
				}, Json));
				Assert.Equal(sample.Expected, sourceCount);
				if (sourceCount > 0)
				{
					Assert.True(weighted > 0);
					models.Add(source.Checksum);
				}
				var options = new IasPackagingOptions(Path.Combine(work.FullName, "output"), config.GameData)
				{
					GeneratorDirectory = config.Client, AqSdkDirectory = config.Sdk, BoneHashPath = config.BoneHashes,
					Name = sample.Name, MaterialVpkPaths = sample.Layers, ModelStem = sample.Model,
					BodyArchive = sample.Body, HelmetArchive = sample.Helmet,
					WithIasPhys = true, AutoIasPhysics = false
				};
				var result = await new IasPackagingService().ConvertL4d2VpkAsync(sample.Path, options, ct: token);
				foreach (var warning in result.Warnings) Log(warning);
				Assert.True(result.IsSuccess, string.Join("; ", result.Errors));
				var main = Path.Combine(dir, "IAS_MainMod.zip");
				var companion = Path.Combine(dir, "IAS_Companion.hd2irpack.zip");
				File.Copy(result.MainModZip!, main);
				File.Copy(result.CompanionZip!, companion);
				using (var zip = ZipFile.OpenRead(companion))
				{
					foreach (var entry in zip.Entries.Where(e => e.Name.EndsWith(".hd2phys", StringComparison.OrdinalIgnoreCase)))
					{
						using var stream = entry.Open();
						using var bytes = new MemoryStream();
						await stream.CopyToAsync(bytes, token);
						var physics = IasPhysicsReader.Read(bytes.ToArray());
						profiles.Add(physics);
						Log($"{entry.FullName}: {physics.Chains.Count} chains, {physics.Colliders.Count} colliders, dt={physics.FixedStep}");
					}
				}
				File.WriteAllText(Path.Combine(dir, "physics.json"), JsonSerializer.Serialize(profiles, Json));
				var names = profiles.SelectMany(p => p.Chains).SelectMany(c => c.Joints)
					.Select(joint => joint.Name).ToHashSet(StringComparer.Ordinal);
				var missing = source.JiggleWeights.Where(w => w.VertexCount > 0 && !names.Contains(w.BoneName)).ToArray();
				File.WriteAllText(Path.Combine(dir, "bindings.json"), JsonSerializer.Serialize(new
				{
					missing, Profiles = profiles.Select(p => new
					{
						p.UnitId, p.FixedStep, p.SkeletonFingerprint, p.Colliders, p.Links,
						Chains = p.Chains.Select(c => new
						{
							c.Name, c.RootSwing, c.LocalBend, c.GroupMask, c.CollisionMask, c.SegmentContacts,
							Joints = c.Joints.Select(j => new { j.Name, j.Axis, j.Frame, j.Direction,
								j.ReferenceMode, j.RestHead, j.GroupMask, j.CollisionMask })
						})
					})
				}, Json));
				Log($"有权源骨 {weighted}，配套未找到 {missing.Length}：{string.Join(", ", missing.Select(w => w.BoneName))}");
				var worker = new IasProcessWorker(IasProcessWorker.Locate(AppContext.BaseDirectory), work.FullName) { Diagnostics = Log };
				var official = Path.Combine(dir, "official.zip");
				var response = await worker.RunAsync(new IasWorkerRequest("convert-official-role",
					Directory.GetParent(Path.TrimEndingDirectorySeparator(config.GameData))!.FullName, config.Client,
					"", work.FullName, official, "", config.Version) { NativeRole = new(main, companion) }, token);
				Assert.True(response.Success, response.Error);
				await IasPublishedPackage.CheckAsync(main, companion, official, Log, token);
				await CheckPublishedPhysics(official, profiles, sample.RequireContacts, work.FullName, Log, token);
				Assert.Empty(missing);
				if (sourceCount == 0) Assert.Empty(profiles);
				else Assert.NotEmpty(profiles);
			}
			catch (Exception e)
			{
				Log(e.ToString());
				failure = e.Message.ReplaceLineEndings(" ").Replace('\t', ' ');
				errors.Add($"{sample.Name} {failure}");
			}
			finally { work.Delete(recursive: true); }
			var chains = profiles.SelectMany(p => p.Chains).ToArray();
			File.AppendAllText(table, $"{sample.Name}\t{(failure == null ? "PASS" : "FAIL")}\t{sourceCount}\t{weighted}\t" +
				$"{profiles.Count}\t{chains.Length}\t{chains.Sum(c => c.Joints.Count)}\t{profiles.Sum(p => p.Colliders.Count)}\t{failure}\n");
		}
		Assert.True(errors.Count == 0, table + "\n" + string.Join("\n", errors));
		Assert.True(models.Count >= 2);
	}

	// Read the official generator's literal tables as data. Never execute packaged Lua.
	private static async Task CheckPublishedPhysics(string official, List<IasPhysicsSource> profiles,
		bool requireContacts, string work, Action<string> log, CancellationToken token)
	{
		var folder = Path.Combine(work, "published");
		ZipFile.ExtractToDirectory(official, folder);
		var scanner = new PatchTocScanner();
		var entries = new Dictionary<AssetKey, PatchTocEntry>();
		foreach (var path in Directory.GetFiles(Path.Combine(folder, "Addon"), "*.patch_*")
			.Where(p => int.TryParse(Path.GetExtension(p).AsSpan(7), out _))
			.OrderBy(p => int.Parse(Path.GetExtension(p).AsSpan(7), CultureInfo.InvariantCulture)))
		foreach (var entry in await scanner.ScanEntriesAsync(path, token))
			entries[entry.AssetKey] = entry;

		var payloads = new PatchEntryPayloadReader();
		var expected = new HashSet<(double Stiffness, double Damping, double Radius)>();
		foreach (var profile in profiles)
		{
			Assert.Equal(1.0 / 60, profile.FixedStep, 7);
			foreach (var chain in profile.Chains)
			foreach (var joint in chain.Joints.Skip(1))
				expected.Add(Key(1 - Math.Exp(-chain.Stiffness * (double)joint.StiffnessScale / 60),
					Math.Min(.999, chain.Damping * (double)joint.DampingScale), joint.Radius));
		}
		var observed = new HashSet<(double, double, double)>();
		var hashes = new List<string>();
		int published = 0, contacts = 0;
		foreach (var (key, entry) in entries.Where(p => LuaAssetKeys.IsLuaType(p.Key)))
		{
			var bytes = (await payloads.ReadPayloadAsync(entry, token)).TocData;
			var lua = Encoding.UTF8.GetString(bytes.AsSpan(LuaResourceFormat.PrefixLength));
			var id = Regex.Match(lua, """\["unit"\]="([0-9a-f]{16})",\["definition"\]=""");
			if (!id.Success) continue;
			var unit = id.Groups[1].Value;
			hashes.Add(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(lua[(id.Index + id.Length)..]))));
			Assert.Equal(StingrayHash.Murmur64A("mods/lc/ias_patch_physics/profiles/v1/" + unit), key.FileId);
			Assert.True(entries.ContainsKey(new(PatchUnitMeshReader.UnitTypeId, Convert.ToUInt64(unit, 16))));
			var joints = Regex.Matches(lua, @"\{\{\d+\},([^,]+),([^,]+),[^,]+,[^,]+,([^,]+),\{([\d,]*)\}");
			Assert.NotEmpty(joints);
			foreach (Match joint in joints)
			{
				double Read(int i) => double.Parse(joint.Groups[i].Value, CultureInfo.InvariantCulture);
				if (Read(3) == 0) continue;
				observed.Add(Key(Read(1), Read(2), Read(3)));
				if (joint.Groups[4].Length == 0) continue;
				Assert.Contains("""["cols"]={{""", lua);
				contacts++;
			}
			published++;
		}
		File.WriteAllLines(Path.Combine(Path.GetDirectoryName(official)!, "definitions.sha256"), hashes.Order(StringComparer.Ordinal));
		log($"官方成品物理配置 {published}，带碰撞引用的非零半径关节 {contacts}，刚度、阻尼与半径组合 {observed.Count}");
		Assert.Equal(profiles.Count == 0, published == 0);
		Assert.Equal(expected, observed);
		if (requireContacts) Assert.True(contacts > 0);

		static (double, double, double) Key(double k, double d, double radius) =>
			(Math.Round(k, 7), Math.Round(d, 7), Math.Round(radius, 7));
	}
}
#endif
