using HD2ModCli;

HD2SourceModel.BlenderLocator.SteamLibraries = HD2ModCore.Infrastructure.GameDataLocator.DiscoverCandidateLibraries;
Console.OutputEncoding = System.Text.Encoding.UTF8;
// 发布脚本用：确认成品里的原生库能加载。不是给用户的命令。
if (args is ["--check-assimp"])
{
	HD2SourceModel.AssimpNative.Load();
	Console.WriteLine("assimp ok");
	return 0;
}
return await CliApplication.RunAsync(args);
