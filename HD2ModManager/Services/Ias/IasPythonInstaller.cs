using System.IO;
using System.IO.Compression;
using System.Net.Http;
using HD2ModCore.Ias;
using HD2ModCore.Updates;
using HD2SourceMigration.IasConversion;
using HD2ModCore.Localization;

namespace HD2ModManager.Services.Ias;

internal sealed class IasPythonInstaller(string root, HttpClient http, Func<string?> findWorker)
{
    private const string WheelName = "lupa-2.8-cp312-cp312-win_amd64.whl";
    private const string EmbedName = "python-3.12.10-embed-amd64.zip";
    private const string WheelPath = "packages/0c/27/05f950d15b8ab120b39c43588b438ff3ace70c1b1b0225a960393a497483/" + WheelName;
    private const string EmbedPath = "3.12.10/" + EmbedName;
    private const string NumpyName = "numpy-2.2.6-cp312-cp312-win_amd64.whl";
    private const string NumpyPath = "packages/36/fa/8c9210162ca1b88529ab76b41ba02d433fd54fecaf6feb70ef9f124683f1/" + NumpyName;
    internal static readonly ReleaseAsset Numpy = new(NumpyName, "https://files.pythonhosted.org/"+NumpyPath,
        "sha256:c1f9540be57940698ed329904db803cf7a402f3fc200bfe599334c9bd84a40b2",12614190);
    internal static readonly ReleaseAsset Wheel = new(WheelName, "https://files.pythonhosted.org/"+WheelPath,
        "sha256:281bedc5deb92d31e649a3552edd662449365a635904fa4d5cb4509c7245e34e",1941809);
    internal static readonly ReleaseAsset Embed = new(EmbedName, "https://www.python.org/ftp/python/"+EmbedPath,
        "sha256:4acbed6dd1c744b0376e3b1cf57ce906f9dc9e95e68824584c8099a63025a3c3",11133606);

    private static readonly HttpClient Client = new() { Timeout=Timeout.InfiniteTimeSpan };
    public static IasPythonInstaller Default { get; } = new(IasPreviewPython.Root,Client,OfficialWorker);
    internal string Runtime => Path.Combine(root,"runtime");
    private string Cache => Path.Combine(root,"packages");
    private const string Marker = ".hd2-managed-python";

    private static string? OfficialWorker()
    {
        try
        {
            if (IasOfficialClient.Find()?.Directory is not { } dir) return null;
            var file = Path.Combine(Path.GetDirectoryName(IasOfficialClient.GamePackage(dir))!,"Worker.zip");
            using var zip = ZipFile.OpenRead(file);
            return zip.GetEntry("runtime/python312.dll") != null && zip.GetEntry("runtime/python312.zip") != null &&
                zip.GetEntry("runtime/python.exe") != null ? file : null;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.SecurityException)
        { return null; }
    }

    public string Plan() => findWorker() != null
        ? L.T("优先复用本机 IAS 的 Python 和 NumPy，另需约 1.9 MB 的 lupa。不兼容时改用独立包。")
        : L.T("未找到兼容的 IAS 运行时，下载 Python、NumPy 和 lupa 共约 25 MB。");

    private static void RejectLink(string path)
    {
        if (new DirectoryInfo(path).LinkTarget != null)
            throw new IOException(L.T("环境目录是链接，已停止操作。"));
    }

    private FileStream Lock()
    {
        RejectLink(root);
        Directory.CreateDirectory(root);
        RejectLink(Runtime);
        RejectLink(Cache);
        if (Directory.Exists(Runtime) && !File.Exists(Path.Combine(Runtime,Marker)))
            throw new IOException(L.T("此目录没有管理器安装标记，无法替换或移除。"));
        return File.Open(Path.Combine(root,"install.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
    }

    public void Uninstall()
    {
        using var lease = Lock();
        if (Directory.Exists(Runtime))
        {
            var retiring = Path.Combine(root,"remove-"+Guid.NewGuid().ToString("N"));
            Directory.Move(Runtime,retiring);
            try { Directory.Delete(retiring,true); }
            catch { if (Directory.Exists(retiring)) Directory.Move(retiring,Runtime); throw; }
        }
        if (Directory.Exists(Cache) && File.Exists(Path.Combine(Cache,Marker))) Directory.Delete(Cache,true);
    }

    internal static string[] Sources(ReleaseAsset asset)
    {
        if (asset == Embed) return ["https://mirrors.huaweicloud.com/python/"+EmbedPath,
           "https://registry.npmmirror.com/-/binary/python/"+EmbedPath, Embed.Url];
        var path = asset == Numpy ? NumpyPath : WheelPath;
        return ["https://mirrors.tuna.tsinghua.edu.cn/pypi/web/"+path,
           "https://mirrors.aliyun.com/pypi/"+path,
           "https://mirrors.cloud.tencent.com/pypi/"+path,
           "https://repo.huaweicloud.com/repository/pypi/"+path, asset.Url];
    }

    private async Task<string> AcquireAsync(ReleaseAsset asset,string[]? offline,IProgress<string> report,CancellationToken ct)
    {
        var file = Path.Combine(Cache,asset.Name);
        async Task<bool> Valid(string path) => File.Exists(path) && new FileInfo(path).Length == asset.Size &&
            await UpdateDownloader.Sha256FileAsync(path,ct).ConfigureAwait(false) == asset.Digest![7..];
        if (await Valid(file)) return file;
        if (offline != null)
        {
            var input = offline.FirstOrDefault(f=>Path.GetFileName(f).Equals(asset.Name,StringComparison.OrdinalIgnoreCase));
            if (input == null || !await Valid(input))
                throw new InvalidDataException(L.F($"缺少文件或校验失败，请选择 {asset.Name}。"));
            File.Copy(input,file,true);
            if (!await Valid(file)) throw new InvalidDataException(L.T("复制后的组件未通过 SHA-256 校验。"));
            return file;
        }

        async Task<HttpResponseMessage> Fetch(string url,IReadOnlyDictionary<string,string>? headers,CancellationToken token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,url);
            request.Headers.UserAgent.ParseAdd("HD2ModManager/1.0");
            if (headers != null) foreach (var h in headers) request.Headers.TryAddWithoutValidation(h.Key,h.Value);
            return await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
        }
        foreach (var url in Sources(asset))
        {
            ct.ThrowIfCancellationRequested();
            var host = new Uri(url).Host;
            report.Report(L.F($"正在连接 {host} …"));
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(45));
            try
            {
                int last = -1;
                await UpdateDownloader.DownloadAsync(Fetch,asset with { Url=url },file,limit.Token,new DownloadOptions
                {
                    RetryDelays=[], StallTimeout=TimeSpan.FromSeconds(6),
                    OnProgress=(n,total)=>
                    {
                        int percent = (int)(100*n/asset.Size!.Value);
                        if (percent != last) report.Report($"{host} · {asset.Name} · {percent}%");
                        last = percent;
                    }
                }).ConfigureAwait(false);
                report.Report($"{host} SHA-256 OK");
                return file;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (UpdateException e) when (e.Code != UpdateErrorCode.DiskSpace) { }
        }
        ct.ThrowIfCancellationRequested();
        throw new IOException(L.F($"下载未完成，请重试或离线导入 {asset.Name}。"));
    }

    private enum Component { Worker, Embed, Lupa, Numpy }

    private static void Extract(string zipPath,string dir,Component component,CancellationToken ct)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        long budget = 96*1024*1024;
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var name = entry.FullName;
            if (component == Component.Worker && !name.StartsWith("runtime/",StringComparison.Ordinal)) continue;
            if (component == Component.Worker) name = name[8..];
            if (component == Component.Lupa)
            {
                if (name is not ("lupa/__init__.py" or "lupa/luajit21.cp312-win_amd64.pyd" or "lupa/version.py")
                    && !name.StartsWith("lupa-2.8.dist-info/licenses/",StringComparison.Ordinal)) continue;
            }
            else if (component == Component.Numpy || (component == Component.Worker && name.StartsWith("site-packages/",StringComparison.Ordinal)))
            {
                if (component == Component.Worker) name = name["site-packages/".Length..];
                if (!name.StartsWith("numpy/",StringComparison.Ordinal) && !name.StartsWith("numpy.libs/",StringComparison.Ordinal)
                    && !(name.StartsWith("numpy-",StringComparison.Ordinal) && name.Contains(".dist-info/licenses/",StringComparison.Ordinal))) continue;
            }
            else if (name.Contains('/') || name.EndsWith("._pth",StringComparison.OrdinalIgnoreCase)) continue;
            if (entry.Name.Length == 0) continue;
            if (name.Contains('\\') || name.Contains(':') || name.Split('/').Any(s=>s is "." or ".." or "") ||
                (budget-=entry.Length)<0) throw new InvalidDataException(L.T("组件路径或大小无效。"));
            var dest = Path.Combine(dir,name);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            entry.ExtractToFile(dest);
        }
    }

    // Older managed installs have a working Python and lupa but no NumPy.
    // Publish the package last, after its native libraries. Never merge partial installs.
    private async Task<bool> TryAddNumpyAsync(string stage,CancellationToken ct)
    {
        if (!Directory.Exists(Runtime) || Directory.EnumerateFileSystemEntries(Runtime,"numpy*").Any()) return false;
        var exe = Path.Combine(Runtime,"python.exe");
        var current = await IasPreviewPython.ProbeAsync(exe,ct).ConfigureAwait(false);
        if (!current.Lua || current.Numpy || current.Version?.StartsWith("3.12.",StringComparison.Ordinal) != true) return false;
        var moved = new Stack<string>();
        try
        {
            foreach (var source in Directory.GetDirectories(stage,"numpy*").OrderBy(p=>Path.GetFileName(p)=="numpy"))
            {
                ct.ThrowIfCancellationRequested();
                Directory.Move(source,Path.Combine(Runtime,Path.GetFileName(source)));
                moved.Push(source);
            }
            var result = await IasPreviewPython.ProbeAsync(exe,ct).ConfigureAwait(false);
            if (!result.Lua || !result.Numpy) return false;
            moved.Clear();
            return true;
        }
        finally
        {
            foreach (var source in moved)
                Directory.Move(Path.Combine(Runtime,Path.GetFileName(source)),source);
        }
    }

    public async Task InstallAsync(string[]? offline,IProgress<string> progress,CancellationToken ct)
    {
        using var lease = Lock();
        if (Directory.Exists(Cache) && !File.Exists(Path.Combine(Cache,Marker)))
            throw new IOException(L.T("组件缓存目录缺少管理器标记。"));
        Directory.CreateDirectory(Cache);
        File.WriteAllText(Path.Combine(Cache,Marker),"HD2ModManager");
        var wheel = await AcquireAsync(Wheel,offline,progress,ct).ConfigureAwait(false);
        var worker = findWorker();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var python = worker ?? await AcquireAsync(Embed,offline,progress,ct).ConfigureAwait(false);
            var numpy = worker == null ? await AcquireAsync(Numpy,offline,progress,ct).ConfigureAwait(false) : null;
            var stage = Directory.CreateDirectory(Path.Combine(root,"prepare-"+Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                progress.Report(L.T("正在准备独立环境并验证 LuaJIT 和 NumPy…"));
                try
                {
                    Extract(python,stage,worker!=null ? Component.Worker : Component.Embed,ct);
                    Extract(wheel,stage,Component.Lupa,ct);
                    if (numpy != null) Extract(numpy,stage,Component.Numpy,ct);
                    File.WriteAllText(Path.Combine(stage,"python312._pth"),"python312.zip\n.\n");
                    var probe = await IasPreviewPython.ProbeAsync(Path.Combine(stage,"python.exe"),ct).ConfigureAwait(false);
                    if (!probe.Lua) throw new InvalidDataException(L.T("Python 或 LuaJIT 自检失败。"));
                    if (!probe.Numpy) throw new InvalidDataException(L.T("NumPy 运算库自检失败。"));
                }
                catch (Exception e) when (worker!=null && e is (IOException or InvalidDataException or UnauthorizedAccessException))
                {
                    worker = null;
                    continue;
                }
                ct.ThrowIfCancellationRequested();
                if (await TryAddNumpyAsync(stage,ct).ConfigureAwait(false)) return;
                File.WriteAllText(Path.Combine(stage,Marker),"HD2ModManager");
                var old = Path.Combine(root,"previous-"+Guid.NewGuid().ToString("N"));
                if (Directory.Exists(Runtime)) Directory.Move(Runtime,old);
                try { Directory.Move(stage,Runtime); }
                catch { if (Directory.Exists(old)) Directory.Move(old,Runtime); throw; }
                if (Directory.Exists(old)) Directory.Delete(old,true);
                return;
            }
            finally { if (Directory.Exists(stage)) Directory.Delete(stage,true); }
        }
    }
}
