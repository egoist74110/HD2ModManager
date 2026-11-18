using System.Buffers.Binary;
using System.Text;
using HD2SourceModel;
using Xunit;
using VpkAddonMetadataReader = HD2SourceMigration.VpkConversion.VpkAddonMetadataReader;

namespace HD2SourceMigration.Tests;

public sealed class VpkAddonMetadataReaderTests : IDisposable
{
	private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "hd2-vpkmeta-tests-" + Guid.NewGuid().ToString("N"));

	public VpkAddonMetadataReaderTests()
	{
		Directory.CreateDirectory(_tempDir);
		Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
	}

	public void Dispose()
	{
		if (Directory.Exists(_tempDir))
			Directory.Delete(_tempDir, recursive: true);
	}

	[Fact]
	public void Read_ParsesUtf8AddonInfoAndWorkshopUrl()
	{
		const string addonInfo = """
			"AddonInfo"
			{
				addonSteamAppID     550
				addontitle          "Bremerton Azur Lane [Rochelle]"
				addonversion        1.4
				addonauthor         "AzurPortAuthor"
				addonauthorSteamID  "76561198012345678"
				addonURL0           "https://steamcommunity.com/sharedfiles/filedetails/?id=2876543210"
				addonDescription    "Original model by Manjuu.
			Ported to L4D2 by AzurPortAuthor. Credit if redistributing."
			}
			""";

		var vpkPath = WriteVpkWithAddonInfo("custom_name.vpk", Encoding.UTF8.GetBytes(addonInfo));
		using var archive = VpkArchive.Open(vpkPath);
		var metadata = VpkAddonMetadataReader.Read(archive, vpkPath);

		Assert.Equal("Bremerton Azur Lane [Rochelle]", metadata.AddonTitle);
		Assert.Equal("AzurPortAuthor", metadata.AddonAuthor);
		Assert.Equal("76561198012345678", metadata.AddonAuthorSteamId);
		Assert.Equal("1.4", metadata.AddonVersion);
		Assert.Equal("2876543210", metadata.WorkshopId);
		Assert.Equal(VpkWorkshopEvidenceKind.FileDeclared, metadata.WorkshopEvidence);
		Assert.Null(metadata.CandidateWorkshopId);
		Assert.Equal("https://steamcommunity.com/sharedfiles/filedetails/?id=2876543210", metadata.SourceUrl);
		Assert.Equal(VpkWorkshopEvidenceKind.FileDeclared, metadata.UrlEvidence);
		Assert.Contains("Manjuu", metadata.AddonDescription);
	}

	[Fact]
	public void Read_DecodesGbkCp936ChineseAddonInfo()
	{
		const string addonInfo = """
			"AddonInfo"
			{
				"addonTitle"        "【碧蓝航线】布莱默顿 替换罗谢尔"
				"addonAuthor"       "中文作者名"
				"addonDescription"  "请勿用于商业用途，转载需保留原作者署名。"
			}
			""";

		var gbkBytes = Encoding.GetEncoding(936).GetBytes(addonInfo);
		var vpkPath = WriteVpkWithAddonInfo("gbk_sample.vpk", gbkBytes);
		var metadata = VpkAddonMetadataReader.TryReadFromFile(vpkPath);

		Assert.Equal("【碧蓝航线】布莱默顿 替换罗谢尔", metadata.AddonTitle);
		Assert.Equal("中文作者名", metadata.AddonAuthor);
		Assert.Equal("请勿用于商业用途，转载需保留原作者署名。", metadata.AddonDescription);
	}

	[Fact]
	public void Read_FiltersTemplatePlaceholdersAndBlocksUnsafeUriSchemes()
	{
		const string templateAddonInfo = """
			"AddonInfo"
			{
				addonTitle          "Untitled"
				addonAuthor         "Valve"
				addonVersion        "0.0"
				addonAuthorSteamID  "0"
				addonURL0           "http://www.example.com"
			}
			""";

		var meta = VpkAddonMetadataReader.ParseAddonInfoBytes(Encoding.UTF8.GetBytes(templateAddonInfo), "pack.vpk");
		Assert.Null(meta.AddonTitle);
		Assert.Equal("Untitled", meta.RawAddonTitle);
		Assert.Null(meta.AddonAuthor);
		Assert.Null(meta.AddonVersion);
		Assert.Null(meta.AddonAuthorSteamId);
		Assert.Null(meta.SourceUrl);

		Assert.Null(VpkAddonMetadataReader.SanitizeHttpUrl("javascript:alert(1)"));
		Assert.Null(VpkAddonMetadataReader.SanitizeHttpUrl("file:///C:/Windows/System32/cmd.exe"));
		Assert.Null(VpkAddonMetadataReader.SanitizeHttpUrl(@"\\192.168.1.1\share\payload.exe"));
		Assert.Null(VpkAddonMetadataReader.SanitizeHttpUrl("http://localhost:8080/test"));
		Assert.Equal("https://nexusmods.com/helldivers2/mods/123", VpkAddonMetadataReader.SanitizeHttpUrl("https://nexusmods.com/helldivers2/mods/123"));
	}

	[Theory]
	[InlineData(@"D:\SteamLibrary\steamapps\workshop\content\550\6543210\addon.vpk", "6543210")]
	[InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\Left 4 Dead 2\left4dead2\addons\workshop\2876543210.vpk", "2876543210")]
	[InlineData(@"addons/workshop/128765432109.vpk", "128765432109")]
	public void Read_ExtractsWorkshopIdFromStandardPaths_WithoutDigitLengthGate(string contextPath, string expectedId)
	{
		var meta = VpkAddonMetadataReader.ParseAddonInfoBytes(ReadOnlySpan<byte>.Empty, "temp.vpk", contextPath);
		Assert.Equal(expectedId, meta.WorkshopId);
		Assert.Equal(VpkWorkshopEvidenceKind.WorkshopPath, meta.WorkshopEvidence);
		Assert.Null(meta.CandidateWorkshopId);
		Assert.Equal($"https://steamcommunity.com/sharedfiles/filedetails/?id={expectedId}", meta.SourceUrl);
		Assert.Equal(VpkWorkshopEvidenceKind.WorkshopPath, meta.UrlEvidence);
	}

	[Theory]
	[InlineData("7654321.vpk", "7654321")]
	[InlineData("89451234.vpk", "89451234")]
	[InlineData("2876543210.vpk", "2876543210")]
	[InlineData("12876543210.vpk", "12876543210")]
	public void Read_TreatsIsolatedNumericFileNameOnlyAsUnverifiedCandidate(string fileName, string expectedCandidate)
	{
		var meta = VpkAddonMetadataReader.ParseAddonInfoBytes(ReadOnlySpan<byte>.Empty, Path.Combine(@"D:\Downloads", fileName));
		Assert.Null(meta.WorkshopId);
		Assert.Null(meta.SourceUrl);
		Assert.Equal(expectedCandidate, meta.CandidateWorkshopId);
		Assert.Equal(VpkWorkshopEvidenceKind.UnverifiedFilenameCandidate, meta.WorkshopEvidence);
	}

	[Theory]
	[InlineData("01.vpk")]
	[InlineData("1002.vpk")]
	[InlineData("00123456.vpk")]
	[InlineData("20261118.vpk")]
	[InlineData("pak01_000.vpk")]
	public void Read_ExcludesShortSerialsCalendarDatesAndVolumesFromCandidateId(string fileName)
	{
		var meta = VpkAddonMetadataReader.ParseAddonInfoBytes(ReadOnlySpan<byte>.Empty, Path.Combine(@"D:\Downloads", fileName));
		Assert.Null(meta.WorkshopId);
		Assert.Null(meta.CandidateWorkshopId);
		Assert.Null(meta.SourceUrl);
	}

	private string WriteVpkWithAddonInfo(string fileName, byte[] addonInfoBytes)
	{
		var path = Path.Combine(_tempDir, fileName);
		File.WriteAllBytes(path, BuildMinimalVpk(("txt", " ", "addoninfo", addonInfoBytes)));
		return path;
	}

	private static byte[] BuildMinimalVpk(params (string Extension, string Directory, string FileName, byte[] Payload)[] entries)
	{
		const int headerSize = 12;
		const int entrySize = 18;
		var payloads = new List<byte>();
		var tree = new List<byte>();

		foreach (var extGroup in entries.GroupBy(item => item.Extension))
		{
			WriteNullTerminatedAscii(tree, extGroup.Key);
			foreach (var dirGroup in extGroup.GroupBy(item => item.Directory))
			{
				WriteNullTerminatedAscii(tree, dirGroup.Key);
				foreach (var item in dirGroup)
				{
					var offset = payloads.Count;
					payloads.AddRange(item.Payload);
					WriteNullTerminatedAscii(tree, item.FileName);

					var header = new byte[entrySize];
					BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0), 0);
					BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), 0);
					BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), 0x7FFF);
					BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), (uint)offset);
					BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), (uint)item.Payload.Length);
					BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(16), 0xFFFF);
					tree.AddRange(header);
				}

				tree.Add(0);
			}

			tree.Add(0);
		}

		tree.Add(0);
		var output = new byte[headerSize + tree.Count + payloads.Count];
		BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(0), VpkArchive.Magic);
		BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(4), 1);
		BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(8), (uint)tree.Count);
		tree.CopyTo(output, headerSize);
		payloads.CopyTo(output, headerSize + tree.Count);
		return output;
	}

	private static void WriteNullTerminatedAscii(List<byte> buffer, string text)
	{
		buffer.AddRange(Encoding.ASCII.GetBytes(text));
		buffer.Add(0);
	}
}
