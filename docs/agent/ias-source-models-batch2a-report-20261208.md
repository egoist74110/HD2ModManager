# 批 2a 报告：源模型作为 IAS 拖入 / 库选输入（管理器侧）

## 改动文件与原因
- `HD2ModCore/Ias/IasPackageDetector.cs`：新增 `IasInputKind.SourceModel`、`IsSourceModel`（`SourceAssetArchive.IsSupportedPath` 且非 .vpk）、`DescribeSourceFormat`（求生 VPK / GMod / PMX / GLB / FBX / VRM / Unity 包 / VRChat）、`SourceDisplayName`（.pmx.zip 去 .pmx）。`Classify` 先判源模型再判压缩包；`MayAccept` 接受源模型；目录/压缩包按文件名也能归为 SourceModel（优先级低于 PatchMod、L4d2Vpk）。
- `HD2ModCore/Ias/IasDropWorkspace.cs`：`IasInputContents.Sources`（init 属性，不改位置参数）。`ScanAsync` 在解压前先收源模型文件，PMX/VRChat zip 不会被解开；一个文件一项，不做 VPK 分组。
- `HD2ModCore/Infrastructure/VpkRebuildService.cs`：公开 `FindSourcePackagePaths`（原私有 `FindSourcePackages` 的包装）。
- `HD2ModManager/Services/Ias/IIasModuleService.cs`：`IasLibrarySource.SourceModel`、`IasLibraryCandidate.SourceFormat`、`SourceText` 对 SourceModel 显示具体格式（空则「源模型」）、`IasDropItemKind.SourceModel`。
- `HD2ModManager/Services/Ias/IasLibraryCandidateReader.cs`：根上有非 VPK 源文件 -> `SourceModel` + 格式标签（多种用「/」连）；纯 VPK 仍 `L4d2Vpk`；facts 新增可选 `SourceFormat`、`SourcePackages`。
- `HD2ModManager/Services/Ias/IasModuleService.cs`：
  - 1.x：SourceModel 项与 VPK 同走 `IasVpkAllocation`、同批预留、同预检、同错误/警告出口，但无材质 VPK；底子分配判断集中到 `UsesVpkTargets(kind)`；打包改调 `ConvertSourceAsync`。库里选 SourceModel Mod 用 `facts.SourcePackages` 走 `AddDroppedAsync`。
  - 候选列表带出 `SourceFormat`；删除 `official && L4d2Vpk -> "IAS 2.0 转换需要潜兵护甲的 Patch 模型"`。
  - **2b 接缝**：`IasModuleService.AddInOfficialModeAsync(inputs, progress, ct)`（internal static，现返回失败「IAS 2.0 下的拖入转换将在下一步接入」，常量 `OfficialModeNotReadyMessage`）。调用点 2 处：`AddAsync`（FindOfficialBootstrap 非空时）与 `AddFromLibraryAsync`（官方模式且该 Mod 不是已有角色时，传入 modId）。
- `HD2ModManager/ViewModels/IasPageViewModel.cs`、`Views/IasPageView.xaml`：撤销 2.0 批的拖入封锁：`CanAcceptDrop`、`ShowLegacyDropHelp`/`ShowLegacyVpkTargets`（属性删除，XAML 绑回 `IsReady` / 无条件）、`RefreshVpkTargetsAsync` 提前返回、`CanQueueConversion`、`IasCharacterGroup.Create` 说明、2.0 的 DropStatusText；DropPrompt 改为「把 IAS Mod、普通护甲 Mod、求生 VPK 或 GMod/PMX/GLB/VRChat 模型拖到窗口任意位置」。
- `IasLibraryPickerViewModel.cs`：「源模型」页签包含 L4d2Vpk 与 SourceModel（枚举名 `IasLibraryFilter.Vpk` 未改，减少改动）。`IasLibraryPickerDialog.xaml`：页签文字「求生 VPK」->「源模型」，布局未动。
- 测试：新增 `HD2ModCore.Tests/IasSourceModelDropTests.cs`（检测器各格式、PMX zip vs 通用 zip vs 嵌套 zip、目录、标签与显示名、工作区不解开 PMX zip / 解压后收集源文件并与 VPK 分开、库候选读取与卡片标签、页签、2.0 接缝）；`IasDeploymentTests` 新增 .gma / .pmx.zip 1.x 路由测试；`IasPageViewModelTests` 新增 2.0 模式可拖入与提示测试，并更新旧提示断言。

## 2.0 批行为被动到的地方（超出清单）
- `AddFromLibraryAsync` 官方分支：原来「任何可解析的 modId 都当角色启用」，现改为只有 `ReadOfficialRoles` 里已有的角色才走 `SetOfficialRoleEnabledAsync`，其余走接缝。否则新库 Mod 会被当角色误转换。「official:」前缀的 id 路径（`SetCharacterEnabledAsync`）未动。
- `IasCharacterGroup.Create` 删掉了第二参数（与撤销要求一致）。

## 验证
- `dotnet build -c Debug -nodeReuse:false -p:NuGetAudit=false`：0 警告 0 错误（未 kill 管理器进程）。
- 全量 `dotnet test`（HD2_TEST_MANAGER_ROOT 已设）：Decryptor 5；ModAdaptation 260；SourceModel 193；SourceMigration 774（1 跳过）；ModCli 237（1 跳过）；ModCore.Tests 1980，全部通过，0 失败。首轮有 4 个失败均为我的新测试顺序断言与旧提示文案断言，已修。

## 假设
- 库 Mod 根上只要有任一受支持源文件即视为源候选（如文件夹里夹带 .glb 预览模型会被当源模型，按需求原样实现）。
- 源模型的 `IasRoleSource` 仍记为 `L4d2Vpk`（枚举不扩）。
- 同名/同批预留沿用 VPK 的规则。

## 风险 / 未覆盖
- 「2.0 picker 不再拒 VPK」没有独立测试（候选列表需要完整库 + 官方引导包夹具）；只靠删除该行 + 全量绿。
- 1.x 源模型路由测试用空 SDK 目录让底子查询失败，证明进入 VPK 式流程；`ConvertSourceAsync` 的实际调用没有隔离注入测试（该类不可替换），真实转换由批 1 样本覆盖。
- 未运行 WPF 应用，界面（页签文字、卡片格式标签）未截图。
- 2.0 模式拖入现在在服务层明确失败，待 2b 填充；`IasStandardDrop` 对源模型无专门处理（检查入口先被 `HasExplicitMainName`/配套包线索拦下，无影响）。
