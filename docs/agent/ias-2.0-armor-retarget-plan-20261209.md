# IAS 2.0 角色「换护甲」方案（含「转为普通 Mod」缺口）

日期：2026-12-09。状态：方案，未实现。

## 1. 现象与已确认的事实

IAS 页的角色列表在 2.0 模式下，角色 ID 是 `official:<源模型GUID>`。「换护甲」「转为普通 Mod」原本只处理 1.x 登记角色（`library/roles.json`、`library/sources/<id>`），所以报「仅支持给已登记的 IAS Mod 换护甲」「找不到要转换的 IAS 角色」。这两个功能在 2.0 接入（3b1f3c1，12 月 8 日）后一直没接到 2.0 角色上，与 IAS 2.0.3 更新无关。

已做：「转为普通 Mod」的角色查找（`StageOfficialSourceAsync`、`ToStandardOfficialAsync`）。

本机实查（`E:\SteamLibrary\steamapps\common\HD2ModManager\mods` 与 `HD2ModManager\bin\Release\net10.0-windows\ias`）：

- 库里的 2.0 角色分三类：
  - 带配套包的原包源模型，例如 `Third_Divine_Rochelle`，节点目录里有 `IAS_Companion.hd2irpack.zip`；
  - 官方转换器产出的成品，备注 `[IAS 2.0 角色 <源GUID>]`，源 GUID 指向上一类；
  - 直接导入的 2.0 成品，备注里的源 GUID 就是自己，例如「褶皱比基尼」，只有补丁，没有配套包。用户已说明这类以后会正常，不在本方案范围内。
- `ias/` 下没有 1.x 的 `components` 目录，`GetInstalled()` 返回 null。只有 `packaging-tools/generator-1.6.5`（只含 Generator）和 `dependencies/aqsdk-86b7252`。
- 官方 2.0 客户端目录 `C:\Users\q1243\AppData\Local\Programs\HD2 IAS` 里没有 `ArmorAssets`、`assets.json`。

## 2. 缺口一：「转为普通 Mod」在本机仍会失败

`ConvertStandardAsync`（`IasModuleService.cs`）一开始要求 `installed`，并调用 `IasMaterialTemplates.ReadAsync(installed)` 读 `ArmorAssets/assets.json` 的 `material_defaults`。本机没有 1.x 组件，所以上一步修好角色查找后，会在这里报「找不到已安装的官方 IAS 组件，无法读取材质默认模板」。

方案（待用户确认来源）：

1. 材质默认模板与 `Generator` 一样改为可从 `packaging-tools` 单独取得：扩展 `EnsurePackagingGeneratorAsync`，在同一次官方整包导出时，把 `ArmorAssets` 一并展开到 `packaging-tools/armor-assets-<版本>`，写 `.complete` 标记。不激活、不部署、不改配置，沿用该方法现有的约束。
2. `IasMaterialTemplates.ReadAsync` 增加按目录读取的重载，现有按 `IasInstalled` 读取的重载保持不变。
3. `ConvertStandardAsync` 在 `installed` 为 null 时用 `packaging-tools` 里的目录。

待确认问题：官方整包导出里是否带 `ArmorAssets`，版本是否与 `material_defaults` 协议一致。实现前先用 `IasComponentStore.ExportCoreAsync` 展开一次验证，不凭猜测写。

验收：用 `Third_Divine_Rochelle` 在无 1.x 组件的环境走完转换，并读回生成补丁。

## 3. 缺口二：「换护甲」

### 3.1 现有 1.x 流程依赖什么

`GetRetargetChoicesAsync` / `RetargetAsync`（`IasDeploymentRetarget.cs`）：

- `RequireRetargetRole` 要求 `_retargeter` 非空且角色在 `roles.json` 里。
- `GetInstalled()` 必须非空，传给 `IasBodyRetargeter`（`HD2ModManager/Services/Ias/IasBodyRetargeter.cs`）。后者用 `installed.Version`（仅支持 1.6.4、1.6.5）、`ComponentsDirectory/expanded/Generator`、`expanded/ArmorAssets/metadata/equipment.json`、`IasMaterialTemplates`。
- 占用判断 `GetArchiveOccupancyAsync` 读 1.x 官方角色库。
- 结果经 `CommitAddAsync` 写回 `roles.json`，护甲记录在 `IasRole.Armor`。

### 3.2 2.0 下的对应做法

1. **源**：沿用 `StageOfficialSourceAsync` 把原包源模型还原成 `main/` + `companion/`。换绑一律从原包出发，不从成品出发。
2. **换绑引擎去掉对 `IasInstalled` 的依赖**：`IasBodyRetargeter` 改为接收「Generator 目录、版本、ArmorAssets 目录」。版本取 `packaging-tools` 里 Generator 的版本，`IasBodyRetargetService.IsSupportedVersion` 目前只认 1.6.4、1.6.5，本机是 1.6.5，符合。更高版本沿用现有行为：不支持就给出明确原因，不放行。
3. **可选护甲列表**：`equipment.json` 来自 `ArmorAssets/metadata`，随缺口一的 `armor-assets` 目录取得。`IasEquipmentCatalog.ReadAsync(storage)` 已不依赖 `installed`（「转普通」目标列表已在用），优先用它，缺口一的目录只作为兜底。
4. **占用**：用 `ReadOfficialArchiveOwners(snapshot)`（已启用的 2.0 角色所占原版护甲，来自各角色配套包）替代 1.x 占用表。`DescribeChoices` / `ConflictsFor` 的逻辑复用，只换数据来源。
5. **提交**：换绑得到新的主包和配套包后，不写 `roles.json`，而走现有的 2.0 启用事务（`SetOfficialRoleEnabledWithDiagnosticAsync` 的「重新转换并替换成品」分支）：
   - 用换绑后的主包和配套包替换库里的源模型内容；
   - 清掉旧成品及其选项节点，重新调官方转换器，导入新成品；
   - 在当前配置里按原启用状态加回；
   - 失败沿用 `ChangeAsync` 的回滚。
6. **护甲记录**：原护甲、当前护甲、原作者记在新文件 `library/role-armor.json`（键为源 GUID），沿用 `role-origins.json` 的原子写法。列表副标题继续显示「原作者 / 当前护甲」。
7. **UI**：面板与现有 `IasArmorPanelViewModel` 不变。`CanRetarget`（`IasPageViewModel.cs` 的 `IasCharacterRow`）对 2.0 角色改为：该角色有原包源模型和配套包才为 true。直接导入的 2.0 成品没有配套包，不显示「换护甲」。

### 3.3 不做

- 不改 1.x 路径的行为，现有测试保持原样通过。
- 不对没有配套包的成品换护甲。
- 不在没有验证的版本上放行换绑。

## 4. 实施顺序

1. 缺口一：取得 `ArmorAssets`，让「转为普通 Mod」在无 1.x 组件时可用，并用 `Third_Divine_Rochelle` 实测。
2. 缺口二的换绑引擎解耦（3.2 第 2、3 点），仍用 1.x 路径的现有测试回归。
3. 2.0 占用与提交事务（3.2 第 4、5、6 点）。
4. UI 开关与列表显示（3.2 第 7 点）。

每步 `dotnet build -c Debug` 0 警告 0 错误，`dotnet test -c Debug` 全绿。第 1、3 步需要真实角色实测，不能只靠单元测试。

## 5. 风险

- 官方整包不含 `ArmorAssets` 时，缺口一要换来源，方案要重议。
- 换绑引擎对官方 Generator 版本敏感，换版本后可能整体不可用，需要在界面上给出原因而不是静默失败。
- 重新转换会替换成品，需确认「启用」等选项节点与用户的选项选择（`role-selection.json`）在替换后保留。
- 每次换护甲都要跑一次官方转换器，耗时与启用角色时相当，需要走队列并支持取消。

## 6. 需要用户确认

1. 缺口一的材质模板来源：同意从官方整包里取 `ArmorAssets` 到 `packaging-tools`（会多下载或多占磁盘一份）。
2. 没有配套包的成品不提供「换护甲」，是否接受。
3. 换护甲时「当前护甲」记录放在 `role-armor.json`，不写回任何官方文件，是否接受。
