using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

internal static class HuddlePort
{
    // One-based lines of the original package, never of a re-formatted copy.
    const string Digest = "A57EBA0DFACE2770D17A60E79F572F19E4DE7413D9D3F81DC1F457AAFDE2DE23";
    public static string Build(string adapter)
    {
        var path = Environment.GetEnvironmentVariable("HUDDLE_ZIP") ??
            Directory.EnumerateFiles(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads"), "HUDdle 18108 0.9.3*.zip").FirstOrDefault();
        if (path == null) throw new FileNotFoundException("Set HUDDLE_ZIP to the original HUDdle 0.9.3 ZIP");
        using var input = File.OpenRead(path);
        if (Convert.ToHexString(SHA256.HashData(input)) != Digest)
            throw new InvalidDataException("HUDdle archive changed. Review the navigation ranges before building.");
        input.Position = 0;
        using var zip = new ZipArchive(input);
        string Read(string name)
        {
            using var reader = new StreamReader(zip.GetEntry(name)!.Open());
            return reader.ReadToEnd().Replace("\r\n", "\n");
        }
        // Match the audit's Python splitlines, including control bytes in the patch prefix.
        var lines = System.Text.RegularExpressions.Regex.Split(Read("core/plain/9ba626afa44a3aa3.patch_0"),
            @"[\n\r\v\f\x1c-\x1e\x85\u2028\u2029]");
        if (lines[2279] != "DATA.ids.uobj = {" || lines[32197] != "function X.uo_update(t)")
            throw new InvalidDataException("HUDdle source line mapping failed");
        var notice = Read("README.txt");
        var credits = notice[notice.LastIndexOf("\nCredits\n", StringComparison.Ordinal)..];
        if (credits.Contains("]====]", StringComparison.Ordinal)) throw new InvalidDataException();
        var core = new StringBuilder("--[====[ HUDdle 0.9.3 by rosensterner. Based on NarrowHUD by luka189.\n")
            .Append(credits).Append("\n]====]\n");
        foreach (var range in adapter.Split("-- HUDDLE_RANGES ")[1].Split('\n')[0].Trim().Split(' '))
        {
            var ab = range.Split('-').Select(int.Parse).ToArray();
            core.Append("-- upstream ").Append(range).Append('\n');
            for (int i = ab[0]; i <= ab[1]; i++) core.Append(lines[i-1]).Append('\n');
        }
        return adapter.Replace("-- HUDDLE_CORE", core.ToString(), StringComparison.Ordinal);
    }
}
