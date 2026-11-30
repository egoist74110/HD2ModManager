# 转 IAS 自动物理 · 交接与下一步（2026-11-27）

> 唯一现行交接入口。旧规划 [auto-physics-plan-20261125.md](auto-physics-plan-20261125.md)（W37）及 W39–W50 过程报告作历史参考。

## 1. 仓库与工作树状态（2026-11-27 已整理）

今天已把 `master`（`96e25ae` / `v1.0.4`）快进合入 `feat/ias-module`，并清理了其余已失效/死胡同分支与工作树（释放约 24.4 GB）。当前只保留 3 个工作树：

| 工作树路径 | 分支 | 当前基线 | 用途 |
| --- | --- | --- | --- |
| `D:\gitCode\HD2ModManager` | `master` | `96e25ae`（v1.0.4） | 主线发布分支，**不含** AutoPhysics 未提交改动 |
| `D:\gitCode\HD2ModManager-ias-module` | `feat/ias-module` | 基于 `96e25ae` 已做干净检查点提交 | **下一步主战场**：已剥离普通 Mod 的公共 Lua 改动（`HD2PhysBoneCompat/` 恢复 `master` 2.1.45），保留转 IAS 自动物理代码与报告，`Debug` 构建 0 警告 0 错误、`.NET` 全量 3,065 测试通过（1 既有用例跳过） |
| `D:\gitCode\HD2ModManager-pr-kit` | `pr/kit-instance-low-pollution` | `024705f` | 上游 PR 线（低污染护甲映射 / Hider 0.4.3 / 孪生换色） |

## 2. 方向拍板（2026-11-27 用户确认）

- **暂停/放弃「普通 Mod 自动加物理」**：W39–W47 已实现 CLI 完整链路（`hd2mod physics analyze|apply`），但 W47 离线验收未通过（穿入 40/56 超线、边长拉伸 47/56 超线），只靠链节点对身体胶囊碰撞无法解决粗发束/宽布面穿模与 4 槽权重跳变，且需要大改公共 Lua（`HD2PhysBoneCompat/src/physbone_compat.lua`）。
- **专注「转 IAS 时自动添加物理」**：普通 Mod 与求生 VPK 转 IAS 时走 `--auto-ias-physics`，输出 IAS 原生 `HD2PHY1`（含双端身体胶囊 `colliders` 与宽片横向连接 `chain_links` STRIP），不改动公共 Lua。

## 3. 转 IAS 自动物理当前进度（W48–W50）

- **已跑通部分**：
  - 已有源 `$jigglebone` 的求生 VPK → IAS 已在 `master` 落地（`VpkExtractor.cs` / `package_model.py`）。
  - 无物理模型转 IAS 自动补链已在 `feat/ias-module` 接入 CLI：`hd2mod ias pack hd2|l4d2 ... --auto-ias-physics`（默认关闭）。核心文件：`HD2SourceMigration/IasPackaging/IasAutoPhysics.cs`、`IasAutoPhysicsPresets.cs`、`HD2SourceMigration/AutoPhysics/IasAutoSkin.cs`、`IasPackagingService.cs`。
  - 管理器 UI 入口（`HD2ModManager/Services/Ias/IasModuleService.cs`）**尚未接入** `AutoIasPhysics`。
- **实机与离线结论（详见 W48 / W49 / W50 报告）**：
  - **可露凯婚纱**：W49 七姿势离线穿入与边长均过线，但 W50 实机换头盔卡在 `COPY_RESOURCE_PENDING` 后 `Lua heartbeat expired`。已生成 4 组对照包排查真凶。
  - **芙洛伦翠雀媚**：W49 七姿势离线全部过线（最大穿入 3.86 mm，边长 P05–P95 为 `0.9773–1.0278`），已产出测试 ZIP。
  - **金狮（FS-37 / SC-15）**：静态垂坠通过，但 W49 摆动测试辫尾翻折上背揉团，暂缓交付。
  - **Manuka 本体 / Airi Body**：局部穿入仍超线，暂缓交付。
  - **Manuka 裙子**：原转 IAS 缺少 `armor_part_unit_ids.json` 部位映射，加链前即失败。
  - **零物理求生 VPK 正例**：尚未用“完全不带 `$jigglebone` 的求生角色 VPK”做过正向自动补链实测。

## 4. 下次开始直接按这 4 步推进

### 第 1 步：实机测掉 W50 婚纱卡死包（最优先）
在 IAS 页卸载旧包后，按顺序用 O-3 护甲 + 头盔逐组拖入以下 4 个目录里的 `IAS_MainMod.zip` + `IAS_Companion.hd2irpack.zip`，记录哪组卡死及 `panel.log` / `host.log` 最后一行：

| 组 | 目录（相对 `D:\gitCode\HD2ModManager-ias-module`） | 测试变量 |
| --- | --- | --- |
| A | `tmp/w50/test/A-auto-physics-off` | 关闭 `--auto-ias-physics`（确认原转换本身是否卡） |
| B | `tmp/w50/test/B-no-chain-links` | 保留胶囊，仅去掉 4 条 `chain_links`（STRIP） |
| C | `tmp/w50/test/C-no-links-no-leg-capsules` | 在 B 上再去掉头盔的腿部胶囊 |
| D | `tmp/w50/test/D-no-colliders` | 保留 `chain_links`，去掉全部 4 个胶囊 |

可顺带实测 W49 芙洛伦包：`tmp/w49/test/芙洛伦翠雀媚`。判定表见 [ias-wedding-helmet-freeze-report-20261126.md](ias-wedding-helmet-freeze-report-20261126.md#实机对照包与判定表)。

### 第 2 步：工作区收拢（已完成）
2026-11-27 已剥离普通 Mod 的公共 Lua 改动（`HD2PhysBoneCompat/src/physbone_compat.lua`、`physbone_runtime.lua` 恢复到 `master` 2.1.45，删除 `HD2PhysBoneCompat/test/body-collision-test.lua`），并把剩余的素体修复与转 IAS 自动物理（W39–W50）整理提交到 `feat/ias-module`。

### 第 3 步：解掉算法与样本缺口
1. 根据第 1 步 W50 实机结果修正 [IasAutoPhysicsPresets.cs](../../HD2SourceMigration/IasPackaging/IasAutoPhysicsPresets.cs)（`chain_links` / 胶囊 / capability 生成逻辑）。
2. 解决单列粗辫（金狮）在摆动序列中向肩背翻折揉团的问题（兼顾静止自然下垂）。
3. 找一个**无自带 `$jigglebone`** 的求生角色 VPK，实测 `hd2mod ias pack l4d2 ... --auto-ias-physics`。
4. 按需决定是否补「已有管理器 Lua 物理的普通 Mod → IAS」参数迁移（目前仅防冲突跳过，不迁移原参数）。

### 第 4 步：接入管理器 UI
确认第 1、3 步实机稳定后，在 [IasModuleService.cs](../../HD2ModManager/Services/Ias/IasModuleService.cs) 与 IAS 页接入 `AutoIasPhysics` 开关，跑 `dotnet build -c Debug`（0 警告 0 错误）与全量 `dotnet test -c Debug` 后交付。
