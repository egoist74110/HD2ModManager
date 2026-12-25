using HD2ModCore.Ias;

namespace HD2ModCore.Tests;

internal static class TestDirectory
{
	/// <summary>删测试用的临时目录。CI 上偶尔还有句柄或刚写出的文件没放开，重试几次再报错。</summary>
	public static void Delete(string path)
	{
		for (var attempt = 1; ; attempt++)
		{
			try
			{
				IasFileTree.Delete(path);
				return;
			}
			catch (Exception e) when (attempt < 10 && e is IOException or UnauthorizedAccessException)
			{
				Thread.Sleep(100 * attempt);
			}
		}
	}
}
