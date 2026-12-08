using System.IO;
using HD2ModCore.Domain;
using HD2ModCore.Infrastructure;

namespace HD2ModManager.Services
{
    // 作用：回答"这个 Mod 的素体是否已经被映射到某个护甲目标"，给模组库 / 配置页的「已映射」筛选用。
    //
    // 来源：Mod 的资产摘要里素体的伪归档 id（custom-model:KEY）↔ 工作区映射表里的 ModelKey。
    // 映射表文件很小，按"文件时间 + 大小"缓存；映射页保存后下一次刷新列表就会读到新的。
    internal static class MappedArmorIndex
    {
        private static readonly object Gate = new();
        private static string? _path;
        private static (DateTime Written, long Length) _stamp;
        private static IReadOnlySet<string> _keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static bool IsMapped(ModAssetSummary? summary)
        {
            if (summary is null) return false;
            var keys = Keys();
            if (keys.Count == 0) return false;
            foreach (var asset in summary.Assets)
            {
                foreach (var archive in asset.SemanticTargetArchiveIds)
                {
                    if (RuntimeArmorRegistryService.TryReadCustomModelKey(archive, out var key) && keys.Contains(key)) return true;
                }
            }
            return false;
        }

        private static IReadOnlySet<string> Keys()
        {
            try
            {
                var service = CoreServices.CreateRuntimeArmorRegistryService(SettingsService.CreateStoragePaths());
                var info = new FileInfo(service.WorkspacePath);
                var stamp = info.Exists ? (info.LastWriteTimeUtc, info.Length) : (DateTime.MinValue, 0L);
                lock (Gate)
                {
                    if (_path == service.WorkspacePath && _stamp == stamp) return _keys;
                    _keys = Task.Run(() => service.ReadMappedModelKeysAsync().AsTask()).GetAwaiter().GetResult();
                    _path = service.WorkspacePath;
                    _stamp = stamp;
                    return _keys;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
            {
                return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }
        }
    }
}
