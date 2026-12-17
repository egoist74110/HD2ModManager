using System.IO.Compression;

namespace HD2SourceMigration.IasPackaging;

internal sealed class IasPackagingWorkspace(string parent, List<string> warnings) : IDisposable
{
	// Keep output on the destination volume for Directory.Move. Native Python
	// modules need a short path independent of both the destination and retries.
	public string Staging { get; } = Directory.CreateDirectory(
		Path.Combine(parent, ".ias-pack-" + Path.GetRandomFileName())).FullName;
	private DirectoryInfo? worker;

	public string Attempt(IasBudgetPass pass) =>
		Directory.CreateDirectory(Path.Combine(Staging, pass.ToString())).FullName;

	public string ExtractWorkerOnce(string archive)
	{
		if (worker is null)
		{
			worker = Directory.CreateTempSubdirectory("ias-");
			ZipFile.ExtractToDirectory(archive, worker.FullName);
		}
		return worker.FullName;
	}

	public void Dispose()
	{
		foreach (var path in new[] { worker?.FullName, Staging })
		{
			if (path is null) continue;
			try { Directory.Delete(path, recursive: true); }
			catch (Exception error) when (error is IOException or UnauthorizedAccessException)
			{
				warnings.Add($"清理 IAS 暂存目录失败：{path}。{error.Message}");
			}
		}
	}
}
