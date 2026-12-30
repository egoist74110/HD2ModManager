using System.Text.Json;
using HD2SourceMigration.IasPackaging;

namespace HD2ModManager.Services.Ias;

public sealed partial class IasModuleService
{
    public IasPartMenuAsk? PartChooser { get; set; }

    internal static IReadOnlyList<IasPartPreset>? PartPresets(string? saved)
    {
        if (saved is null) return null;
        try { return JsonSerializer.Deserialize<IasPartPreset[]>(saved); }
        catch (JsonException) { return null; }
    }

    internal static string? SavedParts(IReadOnlyList<IasPartPreset>? parts) =>
        parts is null ? null : JsonSerializer.Serialize(parts);

    /// <summary>打包途中问部位菜单；几何记录或预览节点放不下时带原因再问一次。</summary>
    internal static async Task<IasPackagingResult> PackageWithPartMenuAsync(string name, IasPartMenuAsk? ask, PreviewSelection selection,
        Func<IasPartMenuChooser, Func<bool>, Task<IasPackagingResult>> package, CancellationToken ct)
    {
        var prompting = selection.KeepParts ? null : ask;
        bool pending = selection.Parts is null;
        string? problem = null;
        string? previous = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            bool shown = false;
            bool Handled() => prompting is not null && shown && selection.Parts is not null;
            var result = await package(async (request, token) =>
            {
                shown = true;
                if (!pending || prompting is null) return selection.Parts;
                var preview = request.LoadPreview is { } load ? await load(token).ConfigureAwait(false) : null;
                var picked = await prompting(new(name, request, selection.Parts ?? selection.Previous, problem)
                    { Preview = preview }, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                selection.Parts = picked;
                pending = false;
                return picked;
            }, Handled).ConfigureAwait(false);
            if (result.IsSuccess || !Handled() || selection.Parts!.Count == 0 || result.PreviewCapacity is not { } capacity ||
                !capacity.GetProperty("domains").EnumerateArray().Any(domain => domain.GetProperty("status").GetString() == "exceeded"))
                return result;
            // 原样交回来说明用户不打算再改，带着打包器的原因结束。
            var current = SavedParts(selection.Parts);
            if (current == previous) return result;
            previous = current;
            problem = result.Errors.FirstOrDefault();
            pending = true;
        }
    }
}
