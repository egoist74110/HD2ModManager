using System.IO.Compression;
using System.Security.Cryptography;
using HD2ModCore.Domain;
using HD2ModCore.Infrastructure;

internal static class InstallTest
{
    public static async Task Run(string archive)
    {
        var temp = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(archive))!,
            "EousInstall-" + Guid.NewGuid().ToString("N")));
        Console.WriteLine(temp.FullName);
        try
        {
            var paths = new StoragePaths(Path.Combine(temp.FullName, "manager"));
            var data = temp.CreateSubdirectory("game/data").FullName;
            await using var reader = CoreServices.CreateModInformationReader();
            await using var center = CoreServices.CreateModInformationCenter(paths, reader);
            var importer = CoreServices.CreateModLibraryImporter(paths, center, reader);
            var result = await importer.ImportArchiveAsync(Path.GetFullPath(archive));
            var manager = CoreServices.CreateModLibraryManager(paths);
            await using var deployment = CoreServices.CreateModInformationCenter(paths, reader);
            var apply = new ProfileApplyService(deployment, CoreServices.CreateApplyPlanner(),
                CoreServices.CreateApplyExecutor(), paths: paths,
                luaDeploymentService: new LuaDeploymentService(kitInstanceRegistryRoot: temp.CreateSubdirectory("rules").FullName));
            var profile = new Profile(ProfileId.New(), "Test", DateTimeOffset.UtcNow, null,
                [new ProfileEntry(result.ImportedRootId, 0)]);
            async Task Apply(Profile p)
            {
                var snapshot = await manager.UpsertProfileAsync(p);
                var run = await apply.ApplyAsync(p, snapshot, paths.ModsDirectory, data);
                if (!run.Success) throw new IOException(string.Join(" | ", run.Issues));
            }
            await Apply(profile);
            using var zip = ZipFile.OpenRead(archive);
            var files = Directory.GetFiles(data, "*.patch_*");
            if (files.Length != 3) throw new IOException($"Expected three files, found {files.Length}");
            foreach (var file in files)
            {
                using var installed = File.OpenRead(file);
                using var original = zip.Entries.Single(e => e.Name == Path.GetFileName(file)).Open();
                if (!SHA256.HashData(installed).SequenceEqual(SHA256.HashData(original)))
                    throw new IOException("Deployment mismatch");
            }
            if (zip.GetEntry("icon.png") is not null &&
                !result.Snapshot.Nodes.Values.Any(n => ModIconLocator.TryResolve(
                    Path.Combine(paths.ModsDirectory, n.RelativePath)) is not null))
                throw new IOException("Cover missing");
            await Apply(profile with { Entries = [], Revision = 1 });
            if (Directory.EnumerateFiles(data, "*.patch_*").Any()) throw new IOException("Residual patch");
            await CoreServices.CreateModLibraryManager(paths).DeleteNodeAsync(result.ImportedRootId, true);
            Console.WriteLine($"PASS manager import, apply, readback and removal: {archive}");
        }
        finally
        {
            try
            {
                foreach (var file in temp.EnumerateFiles("*", SearchOption.AllDirectories))
                    if (file.IsReadOnly) file.IsReadOnly = false;
                temp.Delete(recursive: true);
            }
            catch (IOException ex) { Console.Error.WriteLine(ex.Message); Environment.ExitCode = 1; }
            catch (UnauthorizedAccessException ex) { Console.Error.WriteLine(ex.Message); Environment.ExitCode = 1; }
        }
    }
}
