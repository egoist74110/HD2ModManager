# hd2mod ias review 实现报告（2026-12-08）

工作树 `D:\gitCode\HD2ModManager-ias-review`（feat/ias-review），未提交。

## 命令

```
hd2mod ias review <IAS_MainMod.zip> [--companion <*.hd2irpack.zip>] --manager-root <dir> --out <dir> [--id <名称>] [--blender]
```

读回主包最终补丁（`Files/*.patch_N`），骨架用 Unit 自带的 IAS 比例；伴生包给了就用其中 rigbin 的节点表，否则按 Unit 变换表推出。在该骨架上套原版站立首帧、持枪首帧、46 帧步行（60 fps）的旋转（`IasFitRig` 独立模式：关节位置由 IAS 父骨带到，只取原版世界旋转，非 avatar 骨跟随父骨）。输出 `regress-report.md` + `regress-result.json`（同 `RegressionReport` 结构），`--blender` 另出 `<out>/<id>/` 下四张 PNG + `poses.blend`。退出码：有失败项为 2。

## 改动文件与原因

- 新增 `HD2ModCli/CliIasReview.cs`：参数解析、安全解包（拒绝越界条目）、流程与报告头（含手部 IK 限制说明）。
- 新增 `HD2ModCli/Regression/RegressionIas.cs`：骨架资料挂载；按膝踝连线分左右腿的“双腿独立”（无源模型）；脚面顶点选取；手指到骨距离；`HandOffsets` 在 `RegressionMotion`。
- `Regression/RegressionPatch.cs`：`ReadAsync(..., requireLayout = true)`，IAS 主包没有 `low-pollution-layout.json` 时预览单元为空（即全部表面）；`RegressionRig` 增加 `Independent`/`CreateSkin()`，默认 null，普通 Mod 行为不变。
- `Regression/RegressionMotion.cs`：`Measure(..., stockProportions = true)`，IAS 下肩缝站姿、持枪手腕标为不适用（它们与原版站姿比对）；新增 `RiflePalettes`、`HandOffsets`；骨架一律走 `CreateSkin()`。
- `Regression/RegressionBlender.cs`：同样走 `CreateSkin()`。
- `Regression/RegressionLegs.cs`：新增 `TargetLegSide`（仅复用既有逻辑）。
- `CliArguments.cs` / `CliIasPackaging.cs` / `CliApplication.cs`：`--companion`（仅 `ias review`）、`--id` 在 review 下可用、分发与帮助文本。
- 新增 `HD2ModCli.Tests/IasReviewTests.cs`（9 例）：参数解析、选项隔离、解包安全、独立骨架保骨长并套旋转、腿独立几何判定、回读缺目录。

## 命令行（实跑）

```
hd2mod.exe ias review "D:/gitCode/HD2ModManager/tmp/ias-exports/布莱默顿-IAS-模型主包.zip" --companion "D:/gitCode/HD2ModManager/tmp/ias-exports/布莱默顿-IAS.hd2irpack.zip" --manager-root "C:/Users/q1243/.codex/worktrees/aplaybox-pmx/HD2ModManager/HD2ModManager/bin/Release/net10.0-windows" --out D:/gitCode/HD2ModManager-ias-review/tmp/review/bremerton --id bremerton [--blender]
```

Blender 那次另设 `HD2_TEXCONV=D:/gitCode/HD2ModManager/HD2ModManager/bin/Release/net10.0-windows/ias/dependencies/aqsdk-86b7252/deps/texconv.exe`，Blender 为默认路径。不带 Blender 约 3 秒，带 Blender 约 16 秒。

## 布莱默顿结果（23 Unit，11 套骨架，全部用伴生 rigbin）

| 指标 | 结果 |
| --- | --- |
| 权重合法 | 失败：1020/397724 异常，最多 3 影响，maxError 9.8e-4（超 1e-4 门限，疑似权重量化，见下） |
| 双腿独立 | 通过：L 100.00% / 骨盆 0.00%（膝下 4065 顶点）；R 100.00% / 骨盆 0.00%（4066） |
| 步行跟随 | 通过：46 帧，L P95 0.00 mm、最大 6.27 mm；R P95 0.00 mm、最大 7.47 mm |
| 足底定位 | 通过：l/r 足底 -0.16 倍小腿长 |
| 手部拉伸 | 通过：站 0/19760 最大 1.73×；枪 0/19760 最大 1.96× |
| 手臂拉伸 | 失败：L 站 拉长 4/10008 最大 4.64× 压扁 8；枪 拉长 46 最大 9.05× 压扁 18；R 站 拉长 6 最大 3.89× 压扁 0；枪 拉长 74 最大 10.53× 压扁 4 |
| 物理链 | 通过：0 骨 / 0 链（主包不含物理，物理在伴生包） |
| 手指到骨距离（参考） | 7204 顶点；绑定 P95 11.4 mm、最大 22.9 mm；持枪 P95 11.2、最大 23.0；最大偏离 l_thumb_finger1 22.9、r_thumb_finger1 22.8 |
| 持枪手腕偏移（参考，不计失败） | L 288.1 mm / R 301.7 mm |
| 肩缝站姿 / 持枪手腕 | 不适用（IAS 自带比例） |

PNG 与 blend：`D:\gitCode\HD2ModManager-ias-review\tmp\review\bremerton\bremerton\` 下 `stand-front.png`、`rifle-side.png`、`rifle-left-hand.png`、`rifle-right-hand.png`、`poses.blend`。我只看了 rifle-side.png，姿势和腿部正常、网格完整。手臂拉伸的失败点集中在持枪姿势，需要看两张手部 PNG 才能判断是否可见。

## 验证

- `dotnet build -c Debug -nodeReuse:false -p:NuGetAudit=false`：0 警告 0 错误。
- `dotnet test HD2ModCli.Tests`（HD2_TEST_MANAGER_ROOT 如要求）：通过 246，跳过 1（本机样本清单测试，原本即跳过），失败 0。

## 限制与未验证

- IAS 运行时有手部 IK，离线回放没有；手腕偏移 ~290–300 mm 只作参考。报告头已写明。
- 双腿独立没有源模型对应：膝下顶点按骨架膝踝连线（水平距离 ≤ 0.6 倍小腿长）分侧，裙摆、披风等离腿轴远的顶点不计入；与 `source regress` 同口径是“同侧占比/骨盆占比、阈值 90%”，但分母不同，数字不能当逐点对应。
- 步行跟随的“脚面顶点”按高度不超过踝选取（无源脚面对应），因此 P95 0.00 mm 说明脚面顶点基本全在踝骨上，尾部（最大 6–7 mm）来自趾部混权。
- 权重合法沿用 regress 的 1e-4 门限；IAS 主包权重误差 ≤ 9.8e-4，看起来是打包时的权重量化而非坏权重，我没有进一步查证，请调度方判断是否需要对 IAS 放宽。
- 识别、可露凯膝面、透明、贴图、部件开关依赖源模型，对 IAS 包标为无法计算；材质贴图只用于 Blender 渲染。
- 只跑了一个样本（布莱默顿）；其他 IAS 包、不带伴生包的路径（按 Unit 变换表推出）只在单元测试中验证，没有实包验证。Blender 仅做一次冒烟，未跑全量。
- “真实 IAS 运行时”的局部旋转叠加与这里的世界旋转独立模式在含自定义中间节点时可能有细微差异；这里沿用管理器现有的 `IasFitRig` 行为。
