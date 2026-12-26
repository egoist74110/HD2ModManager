using System.Text;
using HD2ModAdaptation.PatchReconstruction.Lua;
using HD2ModCore.Ias;

namespace HD2ModCore.Tests;

public class IasMorphGuardTests
{
	private const string Prefix = "-- HD2-Addon: mods/ias_port/test\nlocal model = {[\"schema\"]=1,[\"morph\"]={[\"backend\"]=\"native_vertex_morph_v1\",[\"blink\"]=\"eyes\"}";
	private const string Sockets = ",[\"equipmentSockets\"]={[\"123456789abcdef0\"]={[\"support\"]={\"chest\",{1,-1.3e-5}}}}";
	private const string Tail = "}\nreturn model";

	[Fact]
	public void OnlyOneTopLevelSocketFieldCanChange()
	{
		static bool Allowed(string a, string b) => IasMorphGuard.OnlySockets(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
		var original = Prefix + Tail;
		var edited = Prefix + Sockets + Tail;
		Assert.True(Allowed(original, edited));
		Assert.True(Allowed(edited, edited.Replace("support", "pistol")));
		Assert.False(Allowed(original, edited.Replace("eyes", "mouth")));
		Assert.False(Allowed(original, edited + " -- changed"));
		Assert.False(Allowed(original, Prefix + Sockets + Sockets + Tail));
		Assert.False(Allowed(original, Prefix[..^1] + Sockets + "}" + Tail));
		Assert.False(Allowed(original, edited.Replace("chest", "chest\\\"")));
	}

	[Fact]
	public async Task AnyGpuOrMorphChangeRejectsTheStagedArchive()
	{
		using var root = new TemporaryArchive();
		var stage = Directory.CreateDirectory(Path.Combine(root.Path, "stage")).FullName;
		var source = Path.Combine(root.Path, "9ba626afa44a3aa3.patch_0");
		var candidate = Path.Combine(stage, Path.GetFileName(source));
		var files = new Dictionary<string,string> { [source] = candidate, [source+".gpu_resources"] = candidate+".gpu_resources" };
		Task Verify() => IasMorphGuard.VerifySocketsAsync([source], files, stage, default);
		Write(source, Prefix + Tail, 7);
		Write(candidate, Prefix + Sockets + Tail, 7);
		await Verify();
		Write(candidate, Prefix + Sockets + Tail, 8);
		await Assert.ThrowsAsync<InvalidOperationException>(Verify);
		Write(candidate, Prefix.Replace("eyes", "mouth") + Sockets + Tail, 7);
		await Assert.ThrowsAsync<InvalidOperationException>(Verify);
		Assert.Equal((byte)7, File.ReadAllBytes(source + ".gpu_resources")[0]);
	}

	private sealed class TemporaryArchive : IDisposable
	{
		public string Path { get; } = Directory.CreateTempSubdirectory().FullName;
		public void Dispose() => Directory.Delete(Path, recursive:true);
	}

	private static void Write(string path, string owner, byte gpu)
	{
		var bytes = Encoding.UTF8.GetBytes(owner);
		using var writer = new BinaryWriter(File.Create(path));
		writer.Write(4026531857u);
		writer.Write(1);
		writer.Write(1);
		writer.BaseStream.Position = 72 + 8;
		writer.Write(LuaAssetKeys.LuaTypeId);
		writer.Write(1L);
		writer.Write(0x4000000010L);
		writer.Write(1L);
		writer.Write(LuaAssetKeys.LuaTypeId);
		writer.Write(184L);
		writer.BaseStream.Position = 104 + 56;
		writer.Write(bytes.Length + 8);
		writer.Write(0);
		writer.Write(1);
		writer.BaseStream.Position = 184;
		writer.Write(bytes.Length);
		writer.Write(LuaResourceFormat.LegacySourceVersion);
		writer.Write(bytes);
		File.WriteAllBytes(path + ".gpu_resources", [gpu]);
	}
}
