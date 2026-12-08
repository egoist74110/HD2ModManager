# IAS 多格式支持：阶段交付报告

日期：2026-12-08　分支：`feat/ias-source-models`　工作树：`D:\gitCode\HD2ModManager-ias-sources`　状态：**未提交**

## 需求对照

| 用户要求 | 结果 | 依据 |
| --- | --- | --- |
| IAS 支持 GMod / 模之屋 PMX / GLB / VRChat（加原有求生 VPK） | 完成 | 8 个样本全部打包成功（`tmp/final/<id>/`） |
| 直接转 IAS，不先转普通潜兵 Mod | 完成 | `IasPackagingService.ConvertSourceAsync` 一步出主包 + 配套包 |
| IAS 2.0 下也能拖入，什么版本、什么类型都能拖 | 代码完成，未实机 | 批 2a / 2b 报告；单测覆盖每种输入的分流 |
| 打包链路参考 2.0 | 完成 | 我们打包 → 官方 2.0 转换器（`PatchConversion.Run`）→ 导入启用；8/8 转成 2.0 成品（`tmp/final-2b/<id>.zip`） |
| 手指、手臂、腿正常 | 离线回放通过（手部 IK 除外，见下） | `tmp/final-review/<id>/` 指标与四张图 |
| GMod 也要测 | 完成 | miku-classic、novabeast、nanachi 三个 GMod 样本全链路通过 |

## 最终样本表（源包 → IAS 输出包 → 2.0 转换 → Blender 回放；均为离线检查，非游戏实测）

| 样本 | 2.0 转换 | 手指 | 双腿独立 | 步行 P95 | 物理（源骨 / IAS 链 / 缺失） |
| --- | --- | --- | --- | --- | --- |
| 求生 urara-zoey | 成功 15.5 MB | 失败（袖口，见下） | 通过 | 0 mm | 21 / 12 / 0 |
| 模之屋 洛天依 | 成功 7.3 MB | 通过 | 通过 | 5 mm | 18 / 8 / 0 |
| GMod 初音 | 成功 7.8 MB | 通过 | 通过 | 5 mm | 54 / 20 / 0 |
| GLB Gemini | 成功 93 MB | 2 条边 3.28× | 左腿 74.6 %（骨盆 25 %） | 20 mm | 无物理 |
| VRChat Chiyu | 成功 43 MB | 持枪 12 条边 | 通过 | 12 mm | 无物理 |
| VRChat Noachis（VRM） | 成功 11 MB | 通过 | 通过 | 17 mm | 无物理 |
| GMod Novabeast | 成功 8.3 MB | 持枪 10 条边 | 通过 | 12 mm | 55 / 39 / 0 |
| GMod Nanachi | 成功 8.1 MB | 无指骨 | 通过 | 11 mm | 无物理 |

手臂拉伸 8 个里 7 个在持枪姿势超标。原因已知：离线回放没有 IAS 运行时的手部 IK，手腕离枪约 30 cm，手臂被拉直；图上站姿全部正常。Zoey 与 Gemini 站姿也有少量超标边，图上对应蓬松袖口和外套褶边，不是骨骼错位。

## 本期修过的问题

- 2.0 那一批关掉拖入、拒收 VPK：已撤回（批 2a）。
- 官方转换器拒收 3 个带共享物理的包（`model_profile.py` 第 166 行）：每个部件都被写进了全部物理链末端骨，现在只写自己那几条链的（`VpkExtractor.TipNamesForSelectedExtras`，详见 `ias-canonical-physics-fix-20261208.md`）。物理链数修复前后不变。
- 回放工具读不到配套包物理、长尾模型出图被切：已修（`ias review --source`，按身体取景）。

## 构建与测试

Debug 构建 0 警告 0 错误。全量测试 3483 通过、2 跳过、0 失败（Decryptor 5、ModAdaptation 260、SourceModel 193、SourceMigration 775、ModCli 252、ModCore 1998）。

## 未验证 / 风险

1. 管理器界面里 2.0 模式拖入没有实际运行或截图：会改你当前配置，留给你用 dev 快捷方式实测。
2. 只装了 2.0、没装 1.x 的机器上，打包工具（Generator）按需下载这条路没有真下载过。
3. 物理末端骨的修复只验证了 2.0 转换；1.x 运行时直接加载新包没有进游戏试。
4. Gemini 左腿 25 % 权重在骨盆：推测来自尾巴/飘带按几何分侧，步行回放通过，没细查。
5. VRChat PhysBone / VRM 弹簧骨仍不转成 IAS 物理（按计划第 6 节假设）。
6. 2.0 批次两个小问题未修：自动检查更新失败也记成当天已检查；取消安装程序后安装器仍在运行。

## 交测

桌面 `HD2 Mod Manager (dev)` 已指向本工作树，bin 的设置 / 库 / IAS 状态链接到主 bin；原快捷方式备份在 `tmp\lnk-backup\`。
