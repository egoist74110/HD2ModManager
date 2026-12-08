using System.Security.Cryptography;
using System.Text;

namespace HD2ModAdaptation.PatchReconstruction.Lua;

public static class LuaAssetKeys
{
	public const ulong LuaTypeId = 0xA14E8DFA2CD117E2;
	public const ulong BootFileId = 0xF476DF93691895FA;
	public const ulong BootArchiveId = 0x9BA626AFA44A3AA3;
	public static readonly AssetKey BootAssetKey = new(LuaTypeId, BootFileId);
	public static bool IsLuaType(AssetKey key) => key.TypeId == LuaTypeId;
	public static bool IsBoot(AssetKey key) => key == BootAssetKey;
}

// 资源载荷的前八字节是"长度 + 格式版本"。游戏原版 boot 使用 Lua 5.1 字节码。
// IAS 2.0 的 boot 使用源码资源，由同一个游戏 VM 编译执行。
public static class LuaResourceFormat
{
	public const int PrefixLength = 8;

	/// <summary>An eight-byte prefix followed by Lua 5.1 bytecode.</summary>
	public const uint BytecodeVersion = 1;

	/// <summary>An eight-byte prefix followed by UTF-8 Lua source.</summary>
	public const uint SourceVersion = 2;
}

public sealed class LuaPatchFormatException(string message) : Exception(message);

// 管理器自己的运行时在启动脚本里的那一段。合并功能已经删除，所以这里不再需要
// 用于重新解析的标记、head/body 分离、boot 返回值别名——只留"名字 + 正文"。
public sealed record LuaPatchBlock(string Name, string Body);

// 一份待投放的 Lua 启动脚本：重放游戏原始 boot 字节码，然后跑上面那些块。
// WrapperKind / Ledger / SourceText 这些字段随合并功能一起删掉了——它们原本只服务于
// "把多个 mod 的启动脚本拼起来再重新解析"。
public sealed record LuaPatchDocument(
	string SourcePatchPath,
	PatchTocEntry Entry,
	PatchEntryPayload Payload,
	byte[] HeaderTemplate,
	byte[] BootBytecode,
	IReadOnlyList<LuaPatchBlock> Blocks);

public sealed record LuaPatchComposition(byte[] HeaderTemplate, byte[] BootBytecode, string SourceText)
{
	public byte[] PayloadBytes => Encoding.UTF8.GetBytes(SourceText);
}
