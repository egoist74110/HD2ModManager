using System.IO;
using System.Net.Http;
using HD2ModCore.Ias;
using HD2ModManager.Services.Ias;
using HD2SourceMigration.IasConversion;

namespace HD2ModCore.Tests;

public sealed class IasPythonEnvironmentTests(Xunit.Abstractions.ITestOutputHelper log)
{
    [Fact]
    public void SelectsPerCapability()
    {
        var partial = new IasPythonProbe("private","3.12",false,"");
        var full = new IasPythonProbe("global","3.12",true,"");
        var status = new IasPythonStatus(partial,full);
        Assert.Same(partial,status.Select(false));
        Assert.Same(full,status.Select(true));
        Assert.Null(new IasPythonStatus(partial,partial).Select(true));
        Assert.Same(full,new IasPythonStatus(full,partial).Select(true));
    }

    [Fact]
    public async Task RejectsUnownedDirectoryAndInvalidWheel()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var http = new HttpClient();
            var inst = new IasPythonInstaller(dir.FullName,http,()=>null);
            var bad = Path.Combine(dir.FullName,IasPythonInstaller.Wheel.Name);
            File.WriteAllText(bad,"bad");
            await Assert.ThrowsAsync<InvalidDataException>(()=>inst.InstallAsync([bad],new Progress<string>(),default));
            Assert.False(Directory.Exists(inst.Runtime));
            Directory.CreateDirectory(inst.Runtime);
            Assert.Throws<IOException>(inst.Uninstall);
            Assert.True(File.Exists(bad));
        }
        finally { dir.Delete(true); }
    }

    private sealed class SkipFirst : DelegatingHandler
    {
        internal bool Skipped;
        public SkipFirst() : base(new HttpClientHandler()) { }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host.Contains("tsinghua",StringComparison.Ordinal))
            {
                Skipped=true;
                throw new HttpRequestException("simulated mirror outage");
            }
            return base.SendAsync(request,ct);
        }
    }

    [Fact]
    public async Task IsolatedRealPackageInstallAndRemoval()
    {
        if (Environment.GetEnvironmentVariable("IAS_TEST_PYTHON_DOWNLOAD")!="1") return;
        var dir = Directory.CreateTempSubdirectory();
        using var handler = new SkipFirst();
        using var http = new HttpClient(handler);
        try
        {
            var global = await IasPreviewPython.DetectAsync(true,default);
            log.WriteLine(global.SystemPython.Status);
            var official = IasOfficialClient.Find()!;
            var worker = Path.Combine(Path.GetDirectoryName(IasOfficialClient.GamePackage(official.Directory!))!,"Worker.zip");
            Assert.True(File.Exists(worker));
            var installer = new IasPythonInstaller(dir.FullName,http,()=>worker);
            var progress = new Progress<string>(msg=>{ if (!msg.Contains('%')) log.WriteLine(msg); });
            await installer.InstallAsync(null,progress,default);
            Assert.True(handler.Skipped);
            var exe = Path.Combine(installer.Runtime,"python.exe");
            var first = await IasPreviewPython.ProbeAsync(exe,default);
            log.WriteLine(first.Status);
            Assert.True(first.Lua);
            Assert.True(first.Numpy);
            foreach (var path in Directory.GetDirectories(installer.Runtime,"numpy*")) Directory.Delete(path,true);
            var keep = Path.Combine(installer.Runtime,"preserve.txt");
            File.WriteAllText(keep,"keep");
            var old = await IasPreviewPython.ProbeAsync(exe,default);
            Assert.True(old.Lua);
            Assert.False(old.Numpy);
            await installer.InstallAsync([],progress,default);
            Assert.True((await IasPreviewPython.ProbeAsync(exe,default)).Numpy);
            Assert.Equal("keep",File.ReadAllText(keep));
            Assert.False(File.Exists(Path.Combine(dir.FullName,"packages",IasPythonInstaller.Embed.Name)));
            var fallback = new IasPythonInstaller(dir.FullName,http,()=>null);
            await fallback.InstallAsync(null,progress,default);
            var second = await IasPreviewPython.ProbeAsync(exe,default);
            log.WriteLine(second.Status);
            Assert.True(second.Lua);
            Assert.True(second.Numpy);
            var offline = new[]{ IasPythonInstaller.Embed.Name, IasPythonInstaller.Wheel.Name, IasPythonInstaller.Numpy.Name }.Select(name=>
            {
                var file=Path.Combine(dir.FullName,name);
                File.Copy(Path.Combine(dir.FullName,"packages",name),file);
                return file;
            }).ToArray();
            installer.Uninstall();
            Assert.False(File.Exists(exe));
            await fallback.InstallAsync(offline,progress,default);
            Assert.True((await IasPreviewPython.ProbeAsync(exe,default)).Lua);
            Assert.True((await IasPreviewPython.ProbeAsync(exe,default)).Numpy);
            fallback.Uninstall();
            Assert.True(File.Exists(worker));
            Assert.False(Directory.Exists(installer.Runtime));
        }
        finally { dir.Delete(true); }
    }
}
