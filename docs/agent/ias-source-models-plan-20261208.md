# IAS 支持多格式角色模型：规划（第 2 版）

日期：2026-12-08　分支：`feat/ias-source-models`（从 `codex/import-robustness` a3d2bf6 开出）　工作树：`D:\gitCode\HD2ModManager-ias-sources`

> 第 1 版按“只扩 1.x 打包入口”写，已作废。用户 2026-12-08 定：
> - IAS 2.0 下也必须能拖入，**什么版本、什么类型都能拖**：IAS 包（1.x、2.0）、普通护甲 Mod、求生 VPK，以及本分支新增的 GMod / PMX / GLB / VRChat。
> - 源模型**直接转 IAS**，不先转普通潜兵 Mod（IAS 是独立骨架，保留模型自己的比例）。
> - 打包链路参考 2.0；2.0 相对 1.x 流程“没什么大变化”，界面和流程尽量保持原样。

## 1. 基线

本工作树 = `codex/import-robustness` a3d2bf6 **加上** 另一批未提交的「IAS 官方 2.0 客户端安装/更新」改动（从 `C:\Users\q1243\.codex\worktrees\import-robustness\HD2ModManager` 原样复制，补丁存档在 scratchpad `ias2-client.patch`）。那一批的作者说已写完；它把 2.0 模式下的拖入关掉了，用户判定为改错，本期修正。

第 1 版的“1.x 打包扩格式”改动已 `git stash`（`batch-A 1.x packaging (abandoned...)`），本版第 3.1 节会恢复并完成它——方向没错，只是终点从“装 1.x”变成“交给 2.0 转换器”。

## 2. 事实（侦测 + 反编译官方 2.0 客户端 2.0.0，本机 `%LOCALAPPDATA%\Programs\HD2 IAS`）

官方转换器 `HD2RuntimeManager.WinUI.PatchConversion.Run(game, model, rig, output, offlineLibrary, log, ct)`：
- `model`：普通 Mod 的 zip/7z/rar 或文件夹（一个 manifest.json + `.patch_N`）。只认护甲。
- `rig`：空 = 「普通替换」路径，要求模型骨骼能和原版装备对上，否则报「请选择配套 IAS 骨骼包」；非空 = 成品 IAS 配套包 zip（根目录 `mod_group.json`、完整 `.rigbin`、`.isolation.ini`）。
- 输出：一个可直接导入管理器的 2.0 模型包 zip（MDL3 patch + `mods/ias_port/...` Lua）。
- `inspect_inputs.py` 把输入分成 rig / ready（已是 2.0 包）/ ordinary（原版骨骼护甲）/ model（需配套包）/ unsupported。
- 客户端本身**不支持拖入 Mod**，只有批量转换页。所以“拖入”是管理器自己的体验，2.0 只提供转换器。

我们现有的「求生 VPK → IAS」打包（`IasPackagingService` → `VpkExtractor` → `package_model.py`）产出 `IAS_MainMod.zip` + `IAS_Companion.hd2irpack.zip`，后者正是带 `mod_group.json`、`.rigbin`、`.isolation.ini` 的成品配套包。2.0 那一批已经用“导出模型 + 配套包 → 官方转换器”把库里的 1.x 角色转成 2.0（10 个里 7 个成功，失败的 Airi、Milfy 发光外套、wendy 都是作者原版包）。**所以：源模型 → 我们的打包 → 官方 2.0 转换器，这条路两端都已存在。**

依赖：我们的打包脚本要用 1.x 的 Generator（Python 运行时和 `hd2_system` 等模块）和 AQSDK；2.0 的 Worker.zip 里没有这些。

## 3. 做法

### 3.1 转换核心：所有源格式直接打 IAS 包（HD2SourceMigration + CLI）
恢复 stash 并完成：`IasPackagingService`、`VpkExtractor`、CLI `ias pack l4d2` 接受 `SourceAssetArchive.IsSupportedPath` 认的全部格式。
- 自包含格式（PMX/GLB/FBX/VRM/Unity 包/VRChat zip）：一次打开档案，模型和材质都从它读（`SourceMaterialSource.ScopeEmbedded`），不读 pak01，UV 的 V 按普通 Mod 同一规则处理（AGENTS.md「V 方向」）。
- `.gma`：材质用 `SourceMaterialSource.Open([gma, ...材质VPK])`。
- 骨骼识别把握不够 → 转换前拒绝并说明部位（沿用 `ThrowIfLowConfidence`）。
- 物理：PMX 附属刚体、GMod jigglebone 走现有 `jiggle_facts.json` → `.hd2phys`。
- 求生 VPK 的输出与改动前一致。

### 3.2 2.0 模式下的拖入（HD2ModCore/Ias + HD2ModManager）
目标：2.0 模式下拖入的体验和 1.x 一样——拖进来、排队、转好、装进 IAS 并启用。按输入种类：

| 拖入的东西 | 1.x 模式（现状，不改） | 2.0 模式（本期） |
| --- | --- | --- |
| 2.0 成品包（ready） | — | 导入库并启用 |
| 1.x IAS 包（主包 + 配套包） | 直接装 | 导入库成为角色 → 官方转换（带配套包）→ 启用 |
| 普通护甲 Mod | PatchExtractor 打 1.x 包 | 导入库 → 官方转换「普通替换」（rig 为空）；被拒（骨骼对不上）时退回我们的打包产出配套包再转 |
| 求生 VPK / GMod / PMX / GLB / VRChat | VPK：打 1.x 包装入；其它格式：本期一并支持 | 我们的打包（3.1）→ 主包 + 配套包导入库成为角色 → 官方转换 → 启用 |

要点：
- 复用 2.0 那一批的 `SetOfficialRoleEnabledAsync`（导出 + 官方转换 + 导入 + 启用）作为最后一步，不另写一套。
- 撤掉 2.0 那一批里关拖入、拒 VPK 的条件（`CanAcceptDrop`、`ShowLegacyVpkTargets`、`ShowLegacyDropHelp`、`RefreshVpkTargetsAsync` 提前返回、`CanQueueConversion` 的 2.0 条件、`GetConvertibleLibraryModsAsync` 里「IAS 2.0 转换需要潜兵护甲的 Patch 模型」、角色分组说明）。服务层 `AddDroppedAsync` 在 2.0 模式下不能再走 1.x 的 `AddPreparedAsync`/托管 Mod 逻辑（2.0 的托管 Mod 是官方引导包），改接上表。
- 「从库里选」：VPK 导入和本分支各格式导入的 Mod 都可选，同样走上表。页签「求生 VPK」改名「源模型」，卡片标具体格式（唯一的界面文字改动，交付时截图）。
- 底子（身体/头盔归档）分配、同批预留、冲突预检照旧。
- 不弹确认框；失败走队列项和消息中心，中文写明原因（转换器原文附在后面）。
- 1.x 模式下的现有行为不变。

### 3.3 打包依赖
2.0 用户可能没装 1.x 组件。我们的打包需要 Generator + AQSDK 时：已有就用；没有就按需从现有 1.x 组件下载源下载到管理器目录（复用现有下载与校验代码，不再作为“安装 IAS 1.x”展示），进度写进队列项。普通护甲 Mod 走「普通替换」时不需要它们。

### 3.4 CLI
`hd2mod ias pack l4d2 <源文件>` 接受全部格式（回归和 Blender 验收用）。另加 `hd2mod ias convert2 <model> [--rig <companion>] --out <zip>` 调官方 2.0 转换器（经 worker），供回归脚本把同一样本一路转到 2.0。

## 4. 验收

记录时写清检查的是源包、IAS 输出包、2.0 转换结果、Blender 回放还是游戏实测。

1. `dotnet build -c Debug -nodeReuse:false` 0 警告 0 错误；全量 `dotnet test -c Debug` 全绿（`HD2_TEST_MANAGER_ROOT` 指向参考管理器）。
2. 单元测试覆盖：检测器分类各格式；2.0 模式拖入按上表分流（含 ready、1.x 包、普通 Mod、VPK、各源格式）；1.x 模式分流不变；VPK 不再被拒。
3. 真样本 `D:\HD2Samples\samples.local.json`（19 个可转换）：每个跑 `ias pack` → `ias convert2`，记录成功/失败、耗时、警告、物理链数。每种格式至少一个成功走到 2.0 成品。
4. Blender 回放（Haiku 执行，主代理判读）：从 IAS 主包读回网格和 IAS 比例骨架，复用 `IasFitMotion` 的原版站姿/持枪/步行，交 `RegressionBlender` + `tools/regress/blender_pose_review.py` 出四张图和 `poses.blend`。手部偏移单列（IAS 运行时有 IK，离线没有）。
5. 管理器界面：2.0 模式拖入一个求生 VPK 和一个 PMX，截图队列与角色列表。
6. 游戏实测由用户用桌面 dev 快捷方式在阶段末做；交测前把快捷方式和 bin 链接指向本工作树。

## 5. 分工与批次

- 写代码：Sonnet，每批新开、自足 brief；同一工作树一次一批。
  - 批 1：3.1 + 3.4 的 `ias pack` 部分（恢复 stash 完成）。
  - 批 2：3.2 + 3.3 + `ias convert2`。
  - 批 3：Blender 回放命令（4.4 用）。
- 侦测、跑样本、跑 Blender：Haiku，只执行、出数出图，不下结论。
- 审代码、构建测试、判读：主代理。
- 不提交、不推送，等用户。

## 6. 假设（用户可推翻）

- 普通护甲 Mod 在 2.0 下优先走官方「普通替换」，失败才走我们的打包。
- 2.0 模式拖入后自动启用（与 1.x 拖入一致）。
- 1.x 组件（Generator/AQSDK）在 2.0 下作为打包工具按需下载。
- VRChat PhysBone / VRM springBone 本期不转成 IAS 物理。
- 另一工作树的 2.0 批次作者如果之后还改，合并时由主代理处理冲突。
