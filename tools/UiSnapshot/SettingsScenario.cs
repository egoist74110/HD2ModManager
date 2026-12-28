using System.Windows;
using System.Windows.Controls;
using HD2ModManager.ViewModels;
using HD2ModManager.Views;
using HD2ModCore.Localization;

namespace UiSnapshot;

// 作用：用假数据渲染设置页，检查分组和排版；不读写任何真实设置。
internal static class SettingsScenario
{
    private sealed record Option(string DisplayName, string Value);

    private sealed class FakeSettings
    {
        private static readonly Option Mode = new(L.T("独占 boot"), "x");
        public bool IsLanguageSelectable => true;
        public string Language { get; set; } = "zh-CN";
        public bool IsLanguageRestartPending { get; set; }
        public string LanguageRestartText => HD2ModCore.Localization.L.In(Language, "语言已更改，重启后生效。装备名称会在下次重建资产索引后更新。");
        public string LanguageRestartButtonText => HD2ModCore.Localization.L.In(Language, "立即重启");
        public string LanguagePostponeButtonText => HD2ModCore.Localization.L.In(Language, "稍后");
        public string GameDataFolder { get; set; } = @"D:\Steam\steamapps\common\Helldivers 2\data";
        public string ModLibraryFolder { get; set; } = "Mods";
        public string DefaultExportPath { get; set; } = "Output";
        public bool AutoImportToActiveProfile { get; set; } = true;
        public string HeadScaleText { get; set; } = "1.1429";
        public string HeadScaleHint { get; set; } = L.F($"范围 {0.5:0.##}–{2d:0.##}，默认 {8d / 7:0.####}（8/7，现行比例）。只影响 VPK 构建出的角色网格：头围绕颈/头接缝等比缩放，不碰材质与 id。");
        public bool BuiltInLuaEnabled { get; set; } = true;
        public bool LowPollutionMode { get; set; } = true;
        public Option[] TextureEncodingOptions { get; set; } = new[] { new Option(L.T("自动"), "auto") };
        private Option? _device;
        public Option SelectedTextureEncodingOption { get => _device ?? TextureEncodingOptions[0]; set => _device = value; }
        public bool IsLuaSectionOpen { get; set; } = true;
        public string LuaSectionToggleText { get; set; } = L.T("功能设置 ▴");
        public string BuiltInLuaNote { get; set; } = L.T("管理器会占用游戏启动入口（boot）来投放内置 Lua 功能。这是所有内置功能的唯一入口。");
        public string LowPollutionPrerequisiteNote { get; set; } = L.T("Hider 会并进管理器自己的启动补丁（独占 boot），不需要外置 Lua 加载器。");
        public Option[] ArmorMappingModeOptions { get; set; } = new[] { Mode };
        public string ArmorMappingMode { get; set; } = "x";
        public string ArmorMappingModeDescription { get; set; } = L.T("外观映射的运行时合并进管理器自己的启动补丁，由游戏自身的 Lua VM 加载，不需要第三方加载器。改动在游戏运行中即可生效。");
        public string ArmorMappingModeHotSwitchNote { get; set; } = L.T("该模式支持游戏运行中切换映射，不需要重启。");
        public Option[] PhysicsModeOptions { get; set; } = new[] { Mode };
        public string PhysicsMode { get; set; } = "x";
        public string PhysicsModeDescription { get; set; } = L.T("物理运行时合并进管理器自己的启动补丁，由游戏自身的 Lua VM 加载，不需要第三方加载器。");
        public string AssetIndexState { get; set; } = L.T("可用");
        public string AssetIndexSummary { get; set; } = L.T("索引与当前 Game Data 匹配。");
        public string AssetIndexBuiltUtc { get; set; } = "2026-12-20 10:00:00";
        public string AssetIndexCounts { get; set; } = L.T("Archive 100/100，AssetKey 2000");
        public string AssetIndexHint { get; set; } = L.T("资产标签使用真实 archive 语义；在线资料仅补充显示名称。");
        public string AssetMetadataRepository { get; set; } = "owner/repository";
        public int AssetMetadataCheckIntervalHours { get; set; } = 24;
        public int GameDataIndexCheckIntervalHours { get; set; } = 24;
        public string AssetMetadataStatus { get; set; } = L.T("已是最新");
        public string GameDataIndexLastCheckText { get; set; } = L.T("上次检查 今天 10:00");
        public AppUpdateSectionViewModel AppUpdate { get; set; } = (AppUpdateSectionViewModel)((FrameworkElement)AppUpdateScenario
                        .Build("card", AppUpdateScenario.Mode.Latest).Build()).DataContext;
    }

    public static Scenario Build(string name, bool assetsOpen, bool english = false) => new()
    {
        Name = name,
        Width = 900,
        Height = assetsOpen ? 1900 : 1600,
        Build = () =>
        {
            if (english) HD2ModCore.Localization.L.Use(HD2ModCore.Localization.L.English);
            var view = new SettingsPageView
            {
                Margin = new Thickness(16),
                DataContext = new FakeSettings { IsLanguageRestartPending = !assetsOpen, Language = english ? "zh-CN" : "en-US" },
            };
            if (assetsOpen && view.FindName("AssetMoreExpander") is Expander more) 
            {
                more.IsExpanded = true;
                // 截图高度受屏幕限制：这个场景滚到底，看下半页。
                ((ScrollViewer)view.Content).ScrollToEnd();
            }
            return view;
        },
    };
}
