# GMod 玩家模型接入普通潜兵转换

## 当前进度 · 2026-12-07

Windows dev 快捷方式已指向 `codex/gmod-character-import` 工作树。本轮验证基于 `81e49baa`。

- **Nanachi 舰桥实测通过。** 用户确认导入和转换没有报错，部署后角色在《绝地潜兵 2》舰桥正常显示。用户提供的截图可见头部、上身和贴图。Windows Release 离线转换产出 7 个部位、1 个材质和 3 张贴图，报告无缺失。站姿肩缝和持枪双腕仍待单独检查。
- **经典版初音未来游戏内实测无明显问题。** [Tda Hatsune Miku (v2)（工坊 ID 362803586）](https://steamcommunity.com/sharedfiles/filedetails/?id=362803586) 的原生 GMAD v3 包在桌面 `GMOD Hatsune Miku`。自动选中 `models/captainbigbutt/vocaloid/miku_classic.mdl`，生成 7 个部位、29 个材质和 20 张贴图，12 个必需材质全部解析成功。眼睛等半透明材质使用抖动透明近似。用户反馈未细分站姿肩缝和持枪双腕。本地样本和转换产物保存在桌面。

无骨 GLB 的直接读取、关节定位和自动蒙皮仍是后续工作。本次验收使用已经绑骨的 GMod 玩家模型。

## 实现范围

首批目标是直接导入有完整几何的 GMAD v3 玩家模型。保留求生之路 VPK 的多卷读取和原有选模行为。两种封包提供同一套只读资源操作，复用已有的 SourceModelDocument、SourceGeometry、材质解析、目标骨架、NativeArmFit 和 patch 写出。

1. 用热门初音与 VRChat 移植的 GMA 核查第三人称模型和配套文件，以玩家注册信息区分全身、手模、NPC 和摆拍版本。
2. 隔离 GMA 文件目录与资源读取。GMod 默认选择可识别的第三人称本体，歧义明确报告。沿用现有角色骨架筛选。保留对特定模型的显式选择。
3. 把普通角色的命令行和管理器导入入口接到同一资源读取层，让模型、材质和物理分析都从原包取数据。
4. 对照实包检查模型、骨骼、网格和材质，运行受影响测试和仓库交付检查。游戏内另验自然站立肩缝和持枪双腕。各项分别记录验证状态。

## 实包验证记录

管理器与 CLI 直接接受原生 GMAD v3。首批自动选模读取 autorun Lua 中以字符串字面量注册的单一玩家路径。读取器仅检查文本，按大小写不敏感的路径配对同目录、同名的 MDL、VVD 和 DX90 VTX。动态注册和多个不同的本体注册会给出诊断。Steam CDN 的旧版 LZMA 压缩流在取得样本时已解压为 GMA。

| 来源 | 模型本体 | 骨数 | LOD0 顶点 | 三角形 |
| --- | --- | ---: | ---: | ---: |
| [Tda Hatsune Miku (v2)](https://steamcommunity.com/sharedfiles/filedetails/?id=362803586) | miku_classic.mdl | 126 | 28,140 | 41,133 |
| [Tda Hatsune Miku Append (v2)](https://steamcommunity.com/sharedfiles/filedetails/?id=309754452) | miku_append.mdl | 119 | 33,412 | 45,695 |
| [Nanachi Playermodel](https://steamcommunity.com/sharedfiles/filedetails/?id=1483333500) | nanachi_pm.mdl | 36 | 25,725 | 27,612 |
| [Nanachi Playermodel (V2)](https://steamcommunity.com/sharedfiles/filedetails/?id=1646373594) | nanachi.mdl | 88 | 34,960 | 41,328 |
| 本机求生之路原包 3023521018.vpk | survivor_mechanic.mdl | 91 | 56,348 | 85,993 |

逐包运行 `source inspect` 后，将五个原包一起送入 `vpk2patch --dry-run`。五组均识别为独立角色，各组的 `materialProblem` 为空。dry-run 传入已有空游戏目录以满足 CLI 的目录存在性检查，传入仓库内的 bonehash.txt；此操作只验证规划。原包保存在工作区忽略的 tmp/gmod-playermodels/。

## 工程验证

- Windows 上 `dotnet build -c Debug` 为 0 警告、0 错误，`dotnet test -c Debug` 为 3,239 项通过、1 项跳过、0 项失败。
- 在 Mac 上交叉构建 Windows 目标，使用 `dotnet build -c Debug -p:EnableWindowsTargeting=true -p:OS=Windows_NT -p:DefaultAppHostRuntimeIdentifier=win-x64`。
- HD2SourceModel.Tests 通过 104 项。转换规划、重定向等筛选用例通过 22 项。Core 的入库、分类和重构建等筛选用例通过 36 项，运行时临时排除了引用 Windows 桌面项目的 IasUpdateHttpTests。
- 在 Mac 上全量测试时，迁移测试有 14 项失败，CLI 有 8 项失败，Core 测试因 IasUpdateHttpTests 引用桌面服务而编译失败。干净 HEAD a09c4ec5 在相同环境下复现相同失败项。
- Mac 验证阶段缺少 HD2 游戏数据，已配置的数据远端失效，随附的 Windows texconv 无法在 Mac 执行。后续 Windows 和舰桥验证见「当前进度」。
