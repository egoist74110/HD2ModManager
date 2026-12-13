#if WINDOWS
using System.Security.Cryptography;
using System.Text.Json;
using HD2ModCore.Ias;

namespace HD2ModCore.Tests;

internal static class IasDifferential
{
    private sealed record Run(string Status, string? Error, SortedDictionary<string, string>? Assets = null, string? Warning = null);

    internal static async Task<IasWorkerResponse> CompareAsync(IIasWorker worker, IasWorkerRequest request,
        string artifacts, string reports, Action<string> log, CancellationToken token, bool checkLegParents = false)
    {
        var inputs = request.NativeRole!;
        var report = Path.Combine(Directory.CreateDirectory(reports).FullName, "differential.json");
        var version = IasDeploymentService.ReadClientVersion(request.Components);
        string main, companion;
        try
        {
            main = Hash(inputs.Model);
            companion = Hash(inputs.Companion!);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            File.WriteAllText(report, JsonSerializer.Serialize(new
            {
                status = "input_unverified", version, model = inputs.Model, error = e.ToString(),
                baseline = new { status = "not_run" }, adapted = new { status = "not_run" }, differences = Array.Empty<string>()
            }));
            return new(false, Error: $"input_unverified {e.Message} {report}");
        }
        var expected = new Dictionary<string, string>();
        var baseline = await ConvertAsync(true, Path.Combine(artifacts, "baseline.zip"));
        var adapted = await ConvertAsync(false, request.Export);
        var differences = baseline.Assets is { } left && adapted.Assets is { } right
            ? Differences(left, right) : Array.Empty<string>();
        var parentMapping = expected.Count == 1 && differences.Length == 1 && expected.TryGetValue(differences[0], out var hash)
            && adapted.Assets![differences[0]] == hash + "/-/-" && baseline.Assets![differences[0]].EndsWith("/-/-", StringComparison.Ordinal);
        var status = adapted.Status != "verified" ? "adapted_failed"
            : baseline.Status != "verified" ? "baseline_unverified"
            : parentMapping ? "verified_parent_mapping"
            : differences.Length != 0 || expected.Count != 0 ? "mismatch" : "matched";
        File.WriteAllText(report, JsonSerializer.Serialize(new
        {
            status, version, inputs.Model, mainSha256 = main, companionSha256 = companion,
            inputs.Branches, baseline, adapted, differences
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        log($"IAS {status} {report}");
        token.ThrowIfCancellationRequested();
        return status is "matched" or "verified_parent_mapping" ? new(true, adapted.Warning) : new(false,
            Error: $"{status} baseline={baseline.Error} adapted={adapted.Error} {string.Join(", ", differences.Take(5))} {report}");

        async Task<Run> ConvertAsync(bool raw, string export)
        {
            var phase = "worker_exception";
            try
            {
                token.ThrowIfCancellationRequested();
                log(raw ? "IAS baseline" : "IAS adapted");
                if (File.Exists(export)) throw new IOException($"Output already exists: {export}");
                var response = await worker.RunAsync(request with { DisableLegacyRoleAdaptation = raw, Export = export }, token);
                if (!response.Success) return new("worker_failed", $"{response.ErrorKind} {response.Error}");
                phase = "invalid_package";
                if (Hash(inputs.Model) != main || Hash(inputs.Companion!) != companion)
                    return new("input_changed", "IAS input changed during comparison");
                var assets = await IasPublishedPackage.CheckAsync(inputs.Model, inputs.Companion!, export, log, token,
                    Path.Combine(request.GameRoot, "data"), raw && checkLegParents ? (key, bytes) =>
                    {
                        if (ExpectedParentMapping(bytes) is { } digest) expected.Add(key, digest);
                    } : null);
                return new("verified", null, assets, response.Value);
            }
            catch (Exception e) { return new(token.IsCancellationRequested ? "cancelled" : phase, e.ToString()); }
        }

        static string Hash(string path)
        {
            using var file = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(file));
        }
    }

    // Predict an exact payload from the unmodified official export. Nothing
    // outside the numeric gait table and its byte count may change.
    internal static string? ExpectedParentMapping(byte[] bytes)
    {
        var text = System.Text.Encoding.UTF8.GetString(bytes, 8, bytes.Length - 8);
        const string start = "[\"GAIT_RIG\"]={";
        var offset = text.IndexOf(start, StringComparison.Ordinal);
        if (offset < 0 || !text.Contains("[\"rig\"]=\"pose164\"", StringComparison.Ordinal)) return null;
        offset += start.Length;
        var end = text.IndexOf("},[\"authorGrips\"]", offset, StringComparison.Ordinal);
        var rest = text.IndexOf("[\"poseRest\"]={", StringComparison.Ordinal);
        if (end <= offset || rest <= end || !text.Contains("[\"unitPose\"]={}", StringComparison.Ordinal)) return null;
        foreach (var side in new[] { "l_", "r_" })
        {
            var name = "[\"" + side + "thigh\"]={{";
            var row = text.IndexOf(name, rest, StringComparison.Ordinal);
            if (row < 0 || !text.AsSpan(offset, end - offset).Contains(name, StringComparison.Ordinal)) return null;
            var parent = text.IndexOf("},[\"", row, StringComparison.Ordinal);
            if (parent < 0 || !text.AsSpan(row, parent - row).EndsWith(",\"spine1\"", StringComparison.Ordinal)) return null;
        }
        var body = System.Text.Encoding.UTF8.GetBytes(text.Remove(offset, end - offset));
        var payload = new byte[body.Length + 8];
        bytes.AsSpan(0, 8).CopyTo(payload);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(payload, body.Length);
        body.CopyTo(payload, 8);
        return Convert.ToHexString(SHA256.HashData(payload));
    }

    internal static string[] Differences(IReadOnlyDictionary<string, string> left, IReadOnlyDictionary<string, string> right)
        => left.Keys.Union(right.Keys).Where(k => left.GetValueOrDefault(k) != right.GetValueOrDefault(k))
            .Order(StringComparer.Ordinal).ToArray();
}
#endif
