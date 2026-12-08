# 批 1 报告：`ias pack` 接受全部角色源格式（计划 3.1 + 3.4 pack 部分）

## 改动文件
- `HD2SourceMigration/IasPackaging/IasPackagingService.cs`：新增 `ConvertSourceAsync`；`ConvertL4d2VpkAsync` 变薄包装；输入校验改为 `SourceAssetArchive.IsSupportedPath`，中文报错列出受支持类型；自包含格式忽略 L4D2 目录/材质 VPK 并给警告；默认名对 `x.pmx.zip` 去 `.pmx`；定位器报错时保留已有警告。
- `HD2SourceMigration/IasPackaging/VpkExtractor.cs`：自包含格式只开一次档案（`OpenEmbeddedCharacter`），模型走 `LoadSource(archive,...)`，材质走 `ScopeEmbedded`；PMX 抖动密度 1.0；自包含不设模型 alpha 几何；写 Unit 时 `flipVForUnit = IsEmbeddedCharacterPath`（`FlipsV`）。
- `HD2ModCli/CliIasPackaging.cs`、`CliApplication.cs`：`ias pack hd2|l4d2|source`，`source` 与 `l4d2` 等价，帮助文字更新。
- `HD2SourceMigration.Tests/IasPackagingServiceTests.cs`：新增测试。

## stash 取舍
全部 hunk 逐个核对后保留（与普通 Mod 路径 CliApplication 3175/3183/3240/4003-4025/4384 一致）。未丢弃内容。`IasAutoPhysics` 的 `isVpk` 参数本来就表示「源模型输入」（true=全部源格式），无需改。

## V 规则
普通 Mod 路径的 `flipVForUnit` 只作用于 `RetargetedMeshBuilder.Build` 的顶点 `v' = 1 - v`（不翻图片）。IAS 链写 UV 的唯一处是 `BuildDomainUnitsAsync` 里同一个 `Build` 调用，已按同规则传入。材质侧按 UV 采样沿用源 UV，与普通路径相同。

## 构建与测试
- `dotnet build -c Debug -nodeReuse:false -p:NuGetAudit=false`：0 警告 0 错误。
- HD2SourceMigration.Tests：774 通过 / 1 跳过 / 0 失败。HD2ModCli.Tests：237 通过 / 1 跳过 / 0 失败（HD2_TEST_MANAGER_ROOT 已设）。
- 新测试：各新格式过校验、不支持扩展名被拒（含类型列表）、自包含忽略材质 VPK 并警告、.gma/.vpk 仍校验材质 VPK、`FlipsV` 规则表。

## 真样本冒烟（Debug 构建 hd2mod.exe，输出 `tmp/ias-b1/<id>/`）
| 样本 | 结果 | 耗时 | 警告数 | hd2phys | 主包 / 配套包 |
|---|---|---|---|---|---|
| glb-gemini-static | 成功 | 60s | 1 | 0 | 76.7MB / 18.7KB |
| gmod-miku-classic | 成功 | 11s | 19 | 2 | 5.58MB / 74.6KB |
| pmx-luotianyi-school | 成功 | 9s | 25 | 1 | 5.11MB / 24.1KB |
| vrchat-chiyu | 成功 | 41s | 3 | 0 | 40.5MB / 18.7KB |
| vrchat-noachis-l（VRM） | 成功 | 13s | 3 | 0 | 8.37MB / 18.8KB |
| vpk-urara-zoey（回归） | 成功 | 16s | 21 | 2 | 11.9MB / 53.0KB |

hd2phys 数为配套包内 `.hd2phys` 文件数（含 shared canonical），不是链条数；CLI 不报链数。`autoPhysics.added` 全为 0（自动补物理都跳过，原因多为「没有识别到可补的部位」）。警告主要是 VMT 参数降级与半透明处理，两个 VRChat 样本另有「没有可保护的 IAS 兼容护甲」。glb 的 stdout 因误删重跑，输出在 `tmp/ias-b1-glb/`，主包已移入 `tmp/ias-b1/glb-gemini-static/`。

## 命令行（统一参数，路径为本机）
`hd2mod.exe ias pack source <文件> --game-data "E:\SteamLibrary\steamapps\common\Helldivers 2\data" --output tmp\ias-b1\<id> --ias <components\1.6.5\expanded\Generator> --aqsdk <ias\dependencies\aqsdk-86b7252> --texconv <aqsdk\deps\texconv.exe> --auto-ias-physics --body-archive 00cf0ef7df912a6e --helmet-archive 0121fd0e8370a1dc --json`
Zoey 另加 `--material-vpk base-materials.vpk --material-vpk urara-materials.vpk`。脚本：`tmp/run-b1.sh`。

## Zoey 对比（a3d2bf6 干净 worktree 构建 vs 本改动，同 `--id` 重跑）
主包 10 个成员名、大小、MD5 全部一致。配套包 13 个成员名、大小一致；只有两个 `.hd2author` 与 `mod_group.json` 的字节不同，差异仅为 `exported_at` 时间戳及其引起的 sha256。结论：求生 VPK 输出与改动前一致。对比用的 worktree 与临时输出已清理；`tmp/baseline`（上一轮遗留的 worktree）未动，删除被权限拒绝。

## 假设
- 底子护甲/头盔随便选一对兼容归档（00cf0ef7df912a6e / 0121fd0e8370a1dc），只为冒烟，不代表推荐搭配。
- 游戏 data 目录取自参考管理器 settings.json。

## 风险
- V 规则只有「规则表」单元测试和 Zoey 回归，没有对 GLB/PMX/VRChat 输出做 Blender 或游戏内贴图朝向验收，需批 4 视觉确认。
- 自包含格式的 `modelKey` 取模型文件名（非 GUID），之前对 VPK 是文件名，文件名含特殊字符时未单独测。
- 自动物理在六个样本全为 0 新增，PMX 附属刚体/GMod jigglebone 是否进入 jiggle_facts 仅以配套包中有 hd2phys（gmod 2、pmx 1）间接确认。
- 低把握骨骼识别沿用原中文异常，未触发。
