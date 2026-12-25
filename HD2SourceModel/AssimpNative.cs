using System.Runtime.InteropServices;
using Assimp.Unmanaged;

namespace HD2SourceModel;

// 作用：加载 assimp 原生库。单文件发布时 assimp.dll 解压在临时目录，AssimpNetter 自己找不到（只查程序目录和 NuGet 缓存），
// 所以先让 .NET 按它的原生库搜索目录载入，之后 AssimpNetter 按文件名就能拿到已载入的模块。
// Purpose: Preloads assimp through the .NET loader, which knows the single-file extraction directory.
public static class AssimpNative
{
	public static void Load()
	{
		NativeLibrary.TryLoad("assimp", typeof(AssimpLibrary).Assembly, null, out _);
		AssimpLibrary.Instance.LoadLibrary();
	}
}
