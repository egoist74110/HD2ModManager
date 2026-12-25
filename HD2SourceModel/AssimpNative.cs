using Assimp.Unmanaged;

namespace HD2SourceModel;

// 作用：加载 assimp 原生库。
// Purpose: Loads the native assimp library.
public static class AssimpNative
{
	public static void Load()
	{
		AssimpLibrary.Instance.LoadLibrary();
	}
}
