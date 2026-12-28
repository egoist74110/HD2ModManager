using HD2ModCore.Localization;

namespace HD2ModManager.Controls.Lists;

// 一个行内动作"长什么样"的完整声明：图标几何资源键、默认提示、线宽、是否危险。
// 线宽属于图形本身（齿轮 1.1 和删除 1.4 不能统一），所以留在这里而不是模板里。
// 列表顺序就是按钮在 pill 里的顺序。
internal sealed record ModListRowActionDefinition(
    ModListRowAction Action,
    string IconKey,
    string ToolTip,
    double StrokeThickness = 1.5,
    bool IsDestructive = false);

internal static class ModListRowActionCatalog
{
    public static IReadOnlyList<ModListRowActionDefinition> All { get; } =
    [
        new(ModListRowAction.Rename, "RowIcon.Rename", L.T("重命名"), 1.4),
        new(ModListRowAction.Details, "RowIcon.Details", L.T("查看详情"), 1.5),
        new(ModListRowAction.ArmorAssign, "RowIcon.ArmorAssign", L.T("加入视觉来源或其映射"), 1.6),
        new(ModListRowAction.ArmorRelease, "RowIcon.ArmorRelease", L.T("解除视觉来源或映射"), 1.6),
        new(ModListRowAction.ArmorRenameCustomModel, "RowIcon.ArmorRenameCustomModel", L.T("重命名自定义素体"), 1.4),
        new(ModListRowAction.ArmorOpenDetails, "RowIcon.ArmorOpenDetails", L.T("查看映射目标"), 1.5),
        new(ModListRowAction.AddToProfile, "RowIcon.AddToProfile", L.T("加入正在编辑的配置"), 1.6),
        new(ModListRowAction.ToggleDecoration, "RowIcon.ToggleDecoration", L.T("启用或禁用选项"), 1.5),
        new(ModListRowAction.ToggleEnabled, "RowIcon.ToggleEnabled", L.T("启用或停用"), 1.5),
        new(ModListRowAction.Category, "RowIcon.Category", L.T("设置分类"), 1.4),
        new(ModListRowAction.ExportMod, "RowIcon.ExportMod", L.T("导出为文件夹结构 zip"), 1.5),
        new(ModListRowAction.OpenFolder, "RowIcon.OpenFolder", L.T("打开文件夹"), 1.4),
        new(ModListRowAction.MoveUp, "RowIcon.MoveUp", L.T("上移"), 1.6),
        new(ModListRowAction.MoveDown, "RowIcon.MoveDown", L.T("下移"), 1.6),
        new(ModListRowAction.ToggleHighestPriority, "RowIcon.Priority", L.T("锁定或取消最高优先级（支持多选，组内越靠下越优先）")),
        new(ModListRowAction.RemoveFromProfile, "RowIcon.RemoveFromProfile", L.T("从配置移除"), 1.8, IsDestructive: true),
        new(ModListRowAction.DeleteFromLibrary, "RowIcon.DeleteFromLibrary", L.T("从模组库彻底删除"), 1.4, IsDestructive: true),
    ];
}
