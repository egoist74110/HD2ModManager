# 批 2b 报告：IAS 2.0 模式下的拖入转换（含 `ias convert2` / `inspect2`）

## 改动文件与原因
- `HD2ModCore/Ias/IasWorkerProtocol.cs`、`IasProcessWorker.cs`、`HD2IasWorker/Program.cs`：新 worker 动词 `inspect-official-inputs`，经反射调官方客户端 `PatchConversion.InputInspector.Read`（internal 嵌套类），返回每个路径的 kind + detail；与 `convert-official-role` 共用一个「加载客户端 DLL」包装；进程 worker 对它同样只读（只写一次性目录）。`IasProcessWorker.Diagnostics` 回调把转换器日志交给命令行。
- `HD2ModCore/Ias/IasOfficialRoles.cs`（`IasDeploymentService` 新增公开方法）：`InspectOfficialInputsAsync`；`RegisterOfficialLibraryRoleAsync`（共用登记步，主包进库、配套包放主包目录，与 1.x 库角色同形，`ReadOfficialRoles` 直接认得；不碰 1.x、不部署）；`ImportLibraryModAsync`；`ImportOfficialReadyAsync`（笔记标 `[IAS 2.0 角色 <自己的编号>]` 并启用；同包再拖只启用）；`RemoveLibraryModsAsync`（失败清理）；`ReadOfficialArchiveOwners`（已启用 2.0 角色占的底子，给分配避让）；`EnsurePackagingGeneratorAsync`。
- `IasModTransaction.ImportAsync` 加 `labelWithId`；`IasDeploymentService` 保存 `_http`。
- `HD2ModCore/Ias/IasOfficialClient.cs`（新）：从卸载登记找官方客户端，更新服务与命令行共用（`IasInstallerUpdateService` 改为调用它）。
- `HD2ModManager/Services/Ias/IasModuleService.cs`：接缝填成 `AddInOfficialModeAsync`；`AddFromLibraryAsync` 官方分支接上 `AddLibraryModInOfficialModeAsync`；1.x 与 2.0 共用的块抽成 `ReadDropInputsAsync` / `PartitionDirectInputs` / `PlanDropConversions` / `PrepareVpkTargetsAsync` / `PackageAsync`（1.x 行为不变，原测试全绿）；`GetVpkTargetCatalogAsync` 在 2.0 下不再要求装了 1.x。
- CLI：`CliIasOfficial.cs`（新）、`CliArguments.cs`（`--rig`、`--client`）、`CliApplication.cs`（路由与帮助）。
- 测试：`IasDeploymentTests.cs` 新增 12 个 2.0 测试并扩展 FakeWorker；`IasSourceModelDropTests.cs` 换掉接缝测试；`HD2ModCli.Tests/IasOfficialConversionOptionTests.cs`（4 个）。

## 分流表（实现）
| 输入 | 处理 |
| --- | --- |
| 2.0 成品包（检查器 ready） | 导入库（笔记带自己编号）并启用，不转换 |
| 1.x 主包 + 配套包 | 登记为库角色 → 官方转换（带配套）→ 启用 |
| 普通护甲（ordinary / 检查器不可用） | 导入库 → 官方「普通替换」(rig 空)；报「…IAS 骨骼包」类拒绝则退回 `PackageAsync` 出主包+配套包 → 登记 → 转换；成功后清掉试转换时导入的原 Mod |
| 普通补丁（model，需配套） | 直接走打包 → 登记 → 转换 |
| unsupported / rig | 报检查器 detail / 缺主包提示，库不留痕 |
| VPK / GMod / PMX / GLB / FBX / VRM / VRChat | 同一份底子分配与同批预留（`IasVpkAllocation`，另避让已启用 2.0 角色）→ `ConvertSourceAsync` → 登记 → 转换 → 启用 |
| 库里选 | 已有角色只启用；库里的源模型走上一行；库里的普通 Mod 直接以库条目为转换源，回退打包后原 Mod 保留 |

所有分支的「登记 + 转换 + 启用」只有 `RegisterAndEnableOfficialAsync` 一处；转换失败会清掉刚登记的库条目；错误文字带转换器原文（`添加「x」失败：IAS worker … ：<原文>`；回退也失败时附「官方转换器原文」）。不弹确认框。

## 打包依赖的决定
Generator：已装 1.x 就用；没有则 `EnsurePackagingGeneratorAsync` 把官方整包下载到 `ias/packaging-tools`（独立的 `IasComponentStore`，只 `ExportCoreAsync` 取 `Generator.zip`，不激活、不部署、不改配置），进度走队列项。AQ SDK 本来就自动下载到 `ias/dependencies`。2.0 打包不做 1.x 的占用预检。
**这条下载路径只做了编译和单元接缝测试，没有真下载过**（整包体积大，未在本批实跑）。

## 测试
- `dotnet build WpfApp1.sln -c Debug`：0 警告 0 错误（未需要结束管理器进程）。
- 全量 `dotnet test`（`HD2_TEST_MANAGER_ROOT` 已设）：Decryptor 5；SourceModel 193；ModAdaptation 260；SourceMigration 774（1 跳过）；ModCli 241（1 跳过）；ModCore 1998；全部通过，0 失败。
- 2.0 测试覆盖：每种 kind 的分流、普通→回退、`model` 跳过试转换、unsupported、ready 与重复拖入、两种源格式、失败清理、库内选择、前置检查、共用登记步、检查器动词、接缝文案已删；1.x 路由测试未改且通过。

## 真实转换（已装官方 2.0 客户端，`ias inspect2` + `ias convert2 --rig`，输出 `tmp/ias-2b/<id>.zip`）
检查器对所有样本：主包 = model，配套包 = rig。

| 样本 | 结果 | 耗时 | 输出 | 说明 |
| --- | --- | --- | --- | --- |
| vpk-urara-zoey | 失败 | 5 s | – | 转换失败：（model_profile.py 第 166 行） |
| pmx-luotianyi-school | 成功 | 6 s | 7.26 MB | 转换完成 |
| gmod-miku-classic | 失败 | 5 s | – | 同上 |
| glb-gemini-static | 成功 | 12 s | 93.1 MB | 转换完成 |
| vrchat-chiyu | 成功 | 9 s | 43.0 MB | 转换完成 |
| vrchat-noachis-l | 成功 | 6 s | 11.2 MB | 转换完成 |
| gmod-novabeast | 失败 | 4 s | – | 同上 |
| gmod-nanachi | 成功 | 6 s | 8.05 MB | 转换完成 |

失败三个都是官方 `model_profile.py:166`（链内关节骨不在骨骼名集合里的断言）。线索：三个失败包的配套包都含 `shared_*.canonical.hd2phys`，成功的没有（luotianyi 只有逐部件 `.hd2phys`）。这是打包产物的物理链问题，不是本批的拖入逻辑；需要另派任务核对共用物理文件。日志与输出在 `tmp/ias-2b/*.log`。
未改动游戏与配置：命令行只读管理器设置、只写输出 zip；游戏 data 的最新修改时间是 20:44（早于本次运行），参考管理器目录无新文件。

## 假设
- 拖入后自动启用；转换成功后库里同时有「登记的 1.x 形角色」和「2.0 包」两条，前者是转换源。
- 「需要配套骨骼包」按转换器三条原文共有的「IAS 骨骼包」识别（另容英文 companion / rig pack）。
- 2.0 底子占用 = 已启用 2.0 角色的配套包里的归档。

## 风险
- Generator 下载路径未真跑；下载后 1.x 打包在 2.0-only 机器上的完整链路未实机验证。
- 未跑 WPF；队列项里的进度文案与界面未截图。
- 2.0 下源模型与 VPK 的底子分配只有接缝测试（跳过了 AQ SDK）；真实分配沿用 1.x 已有测试。
- 回退时官方转换器的英文提示若变，`NeedsCompanion` 可能漏判（漏判时会直接报转换器原文）。
- 共用物理文件导致的 3 个官方转换失败待跟进。
