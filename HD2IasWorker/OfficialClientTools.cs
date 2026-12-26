using System.Reflection;
using System.Text.Json;
using HD2ModCore.Ias;

internal static class OfficialClientTools
{
    internal static async Task<IasWorkerResponse> RunAsync(Assembly client, IasWorkerRequest request)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
        InvalidOperationException Incompatible() => new("当前 IAS 客户端未提供兼容的官方接口，请使用官方客户端操作。");
        MethodInfo Method(Type type, string name, Type result, params Type[] parameters)
        {
            var method = type.GetMethod(name, flags, null, parameters, null);
            return method?.ReturnType == result ? method : throw Incompatible();
        }

        if (request.Command == "export-official-bootstrap")
        {
            var package = client.GetType("IAS.PatchClient.GamePackage") ?? throw Incompatible();
            var kind = client.GetType("IAS.PatchClient.PatchPackage") ?? throw Incompatible();
            if (!kind.IsEnum || !Enum.TryParse(kind, request.Enabled ? "Mdl" : "Bootstrap", out var variant))
                throw Incompatible();
            var export = Method(package, "Export", typeof(Task), typeof(string), typeof(bool),
                typeof(CancellationToken), kind, typeof(DateTimeOffset));
            await (Task)export.Invoke(null, [request.Export, false, CancellationToken.None, variant, DateTimeOffset.Now])!;
            return new(true);
        }

        var updates = client.GetType("HD2RuntimeManager.PatchUpdates") ?? throw Incompatible();
        var release = client.GetType("HD2RuntimeManager.ManagerRelease") ?? throw Incompatible();
        var inspect = Method(updates, "InspectOfflineAsync", typeof(Task<>).MakeGenericType(release),
            typeof(string), typeof(CancellationToken));
        var stage = Method(updates, "StageOfflineAsync", typeof(Task<string>), typeof(string), release, typeof(CancellationToken));
        var start = Method(updates, "StartHelperAsync", typeof(Task), typeof(string));
        var check = (Task)inspect.Invoke(null, [request.Argument, CancellationToken.None])!;
        await check;
        var selected = check.GetType().GetProperty("Result")?.GetValue(check) ?? throw Incompatible();
        string Read(string name) => release.GetProperty(name)?.GetValue(selected) is string { Length: > 0 } text
            ? text : throw Incompatible();
        var info = new IasOfflineUpdate(Read("version"), Read("offline_source_sha256"));
        if (request.Command == "inspect-official-update") return new(true, JsonSerializer.Serialize(info));
        if (info != request.ConfirmedUpdate)
            throw new InvalidDataException("离线包已变化，请重新选择并确认。");
        // 由官方更新器重复校验来源、生成更新计划并启动独立助手。
        var plan = await (Task<string>)stage.Invoke(null, [request.Argument, selected, CancellationToken.None])!;
        await (Task)start.Invoke(null, [plan])!;
        return new(true);
    }
}
