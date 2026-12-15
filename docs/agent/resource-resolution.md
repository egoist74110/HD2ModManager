# 资源解析与审核规范

## 强制规则

**各入口必须走公共实现。审核发现独立查找、回退、替换或缺失判定，必须拒绝合入。** 该规则同样约束测试中的成品校验、脚本和以后新增的格式。缺少能力时先改公共实现，禁止在调用方临时补一个分支。

## 实施计划与边界

1. 在 HD2ModAdaptation 的 GameAssetLookup 集中按 AssetKey（类型和文件 ID）查原版资源，覆盖 Unit、骨骼、Package、材质和贴图。使用 GameDataPackageResolver 枚举真实归档与 bundle，索引只作定位提示。每个任务独立缓存，不把上一次游戏版本的未命中带到下一次。
2. 在 HD2SourceMigration 的 IasMaterialResolver 集中处理材质引用，复用 IasMaterialDefaults 的槽位规则。分包、普通补丁、IAS 转普通 Mod、换甲使用相同判定。PMX、VPK 生成的游戏资源依赖同样受约束。
3. 验收沿用公共查询，检查成品本身。成品校验禁止修补被测对象。原包提供的资源丢失仍须失败。允许外部原版材质时，须确认源 Unit 同槽引用未变且当前游戏确有该材质。
4. 对比同一输入在各入口的结果，覆盖真实分包及构造数据，检查失败信息、原件不变、重复执行和取消行为。

## 查找顺序与安全条件

- 调用方负责解包、确定生效版本和互斥选项、提供本补丁与同批生效分包的资源。不得合并互斥选项。精确引用先查本包和同批包，再查首选归档及全部原版归档。不同类型的同一 ID 不可互用。不得把已装 Mod 当原版。
- 只有确认原引用不可用才尝试恢复。优先查当前父材质同槽，再用官方模板匹配旧值，最后检查可证明唯一的同槽默认值。候选必须实际存在。保护作者槽，拒绝冲突候选、未知来源和按角色、文件、版本或固定 ID 特判。保留 MaterialLut 同模板导出证据要求。
- 明确区分原引用可用、已恢复、候选冲突、归档读取不完整和确实缺失。错误包含相关类型、ID 或槽位。不能把索引未命中、读取失败、取消或有限范围未找到报告为全局缺失。
- 解码单个文件、枚举索引、读取明确指定的归档、按明确范围校验及解析源格式内部路径可以留在适配层。任何扩大查找范围、决定替代项或作全局缺失结论的代码都属于公共实现。

## 审核清单

审核人沿调用链检查新增和修改的入口，搜索 GetPackageNamesAsync、GetPackageTocAsync、ReadTextureIds、MigrateMissing 以及缺失提示。逐处确认谁决定资源是否存在，谁决定能否替换。只调用底层文件读取器仍自行遍历或自行替换，视为旁路。

拒绝时给出文件和行号、被绕过的公共入口、能触发差异的输入及补测要求。修复后复核同批分包、跨归档、直接命中、旧默认值、无父材质、冲突、作者槽、读取失败和真缺失。禁止通过放宽成品断言、忽略异常或写死样本让测试变绿。

## 调用与验证

| 需求 | 必须调用 |
| --- | --- |
| 查询原版资源所在归档 | `GameAssetLookup.FindAsync`，需要全部来源时用 `FindAllArchivesAsync` |
| 读取实际数据并记录来源 | `GameAssetLookup.ReadLocatedAsync`，不需要来源时用 `ReadAsync`。需要 GPU 或 stream 时由 `LocateAsync` 校验候选 |
| 解析生效材质组 | `IasMaterialResolver.ResolveAsync`，传入材质、当前生效的贴图集合、游戏查询上下文和可用模板。按返回值写出，禁止改原始输入 |
| PMX、VPK 生成材质 | `VpkPatchAssembler` 传入游戏读取器。单独离线生成且没有游戏数据时不做全局存在性判断，不得声明通过原版校验 |
| 成品验收 | `IasPublishedPackage`、`IasSectionalMaterialTests` 调用公共原版查询。验证导出时不能重新迁移或补齐被测结果 |

运行 `dotnet test HD2SourceMigration.Tests -c Debug -m:2 --disable-build-servers --filter FullyQualifiedName~ResourceResolutionArchitectureTests`。该检查能发现受检入口重新枚举归档、另建默认映射、移除公共调用等常见回退。它只检查源码中的已知模式，人工审核仍须检查新目录、改名、间接调用及脚本。不得给新增业务入口加豁免来绕过测试。

## 2026-12-16 回归样本

使用官方最新稳定版 [IAS 2.1.0](https://github.com/Estecsky/HD2-Integrated-Armor-System/releases/tag/V2.1.0)，本机客户端 2.1.0+0d513ecce41a04474b6e7301e7e603539d5bdbab，随附 Worker.zip SHA-256 为 `CFE37718718777C651F3B82860B73FE531F0420B1F29AAFE9C00B11FAB51558F`。版本和哈希仅供追溯。

- 恶堕模型、半透明材质、两份 hd2irpack 共四包。父材质为空时可恢复旧默认贴图。原版和管理器 Worker 都通过成品检查。
- Ramune 模型、两份物理包和 CM21 材质共四包。完整组通过。首轮漏选材质包时，成品检查拒绝了 14 个缺失的材质，逐项确认都由 CM21 材质包提供。
- 两组完整输入均在隔离角色库完成添加与启用。对照结果均为 `verified_parent_mapping`，仅有既有腿部父骨映射适配差异。此处只验收资源与导入，未验收游戏画面、动作或物理。
