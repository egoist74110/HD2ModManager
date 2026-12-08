# VRChat 角色导入与可露凯膝部验收

工作树在 `codex/import-robustness`。接入前核对过本地分支、reflog、origin 与 upstream 分支头，找到的 `1cc16c36` 只登记了暂不支持的样本。本轮改动在该工作树，验收范围为源包、最终补丁回读及 Blender。

## Mio 的肩、鞋和裙摆

Mio 原包同时包含身体和服装用的骨架分支。同一个肩部顶点约 80% 的源权重在上臂扭转辅助骨上，旧版把它分到肘部，持枪时拉出长尖片。FBX 适配现在只在确有带权平行扭转链时，将对应辅助骨按作者的层级归回同侧上臂或前臂。计算源网格位置及法线仍使用各自的逆绑定矩阵，合并同驱动权重后才截取影响数。持枪时双臂超过三倍伸长的边从左 120 条、右 132 条降到两侧均为 0，最大伸长从 23.42／19.95 倍降至 1.71／1.74 倍。仍有左 42、右 4 条边触发压扁检查。[肩部同点追踪](../../tmp/regress/mio-fix/shoulder-uvtrace.json)

源 FBX 原始鞋头包住脚趾。鞋和身体使用不同绑定姿势，个别同名骨在源网格里有多套逆绑定矩阵。对拥有这类重复足骨的鞋网格，导入器先检查源脚趾采样是否已经在鞋内，再从源文件查找能完整包含采样点的一组绑定矩阵。站姿 F10 的同一条观察射线，修前皮肤在鞋前约 44 mm，修后鞋面在皮肤前约 27 mm。[鞋尖近照](../../tmp/regress/mio-fix/shoe-comparison.jpg)

裙摆的侧辅助链原本挂在左右大腿、小腿上，中央前后链挂在骨盆上。转潜兵时，中央裙片用同一顶点已有的侧链权重确定左右比例，通过源关节与辅助骨高度对应到大腿或小腿。缺少侧链影响的中央顶点才按两侧关节位置插值。F 版在原材质潜兵步行 F31–76 正面检查中消除了原先大面积穿裙和 F45／F52 的竖白条。F65–76 侧面仍有尖褶。F74 其中一处褶皱的相邻顶点分属不同腿，三角形的一条边拉到原长的 3.15 倍。曾试过按邻点平均和按髋宽平滑，前者在站姿增加黑折线，后者让 F45 再露出两小段皮肤，最终保留 F。[修前／后同帧](../../tmp/regress/mio-fix/original-vs-selected.jpg) · [正面全步行](../../tmp/regress/mio-fix/f-cycle-front-sheet.jpg) · [侧面全步行](../../tmp/regress/mio-fix/f-cycle-side-sheet.jpg) · [褶皱逐点追踪](../../tmp/regress/mio-fix/raycast-f-fold.json)

用原基线比较，Mio 最终补丁仍回读 4 个 Unit。可露凯双膝模板的实际命中从左／右 202／201 变为 199／198。46 帧足部跟随的 P95 从 11.77／18.19 mm 变为 12.21／17.36 mm，两侧均通过 30 mm 门限。单帧最大偏差从 15.01／29.82 mm 增至 21.60／32.27 mm。比较器登记了膝面点数与步行跟随这两项退化；原基线保留。视觉验收由 Terra 使用 Blender 完成，游戏内待验。[Mio 完整回归](../../tmp/regress/mio-fix/final-vrchat-mio/regress-report.md)

Chiyu、Kogomi、Noachis-L、OneCoinRobot 也从原包重新转换并回读，每个样本 4 个 Unit。与五包旧基线逐项比较，四者的数值、状态和摘要一致，各自既有的失败项仍在。这四包本次检查的是最终补丁指标。正式 Debug 构建 0 警告、0 错误，全量测试 3377 项通过、2 项跳过。[Chiyu](../../tmp/regress/mio-fix/final-vrchat-chiyu/regress-report.md) · [Kogomi](../../tmp/regress/mio-fix/final-vrchat-kogomi/regress-report.md) · [Noachis-L](../../tmp/regress/mio-fix/final-vrchat-noachis-l/regress-report.md) · [OneCoinRobot](../../tmp/regress/mio-fix/final-vrchat-onecoinrobot/regress-report.md)

Terra 用正式 Debug 的最终补丁重渲染了 F10、F20、F45、F52、F74，五张图与选用版本逐像素一致。[站姿和三张动作图](../../tmp/regress/mio-fix/selected/vrchat-mio/four-poses.jpg) · [步行正侧并排动图](../../tmp/regress/mio-fix/selected/walk-front-side.gif) · [逐像素核对](../../tmp/regress/mio-fix/selected/pixel-comparison.json)

## 来源与公共模板

`AvatarAssetArchive` 使用 AssimpNetter 读 FBX、VRM 和 Unity 包中的绑定模型。源适配保留每个网格的绑定矩阵、顶点权重、UV、基础色图。VRM 使用作者的人形映射；Unity 包可读 FBX 配套的人形映射。裸 FBX 可读内嵌图，外部贴图随 ZIP 导入。Unity 预制体开关、专用着色器、表情和 PhysBone 仍待适配；VRM 弹簧骨有诊断记录。

所有支持的第三方人形来源转普通潜兵时都进入共享的肩臂、掌指和腿部流程。旧版遇到同侧袜子、裤腿或过膝衣片时，可能把两个相交网格都当成主腿候选，跳过膝面拟合。骨名和步行跟随仍能通过。本轮在 `NativeLegBody` 通过连续性、截面及实际大腿／小腿权重确定主腿；贴身外层随主腿三角面移动，保留层间距离。独立衣片保留原驱动。可露凯提供原始同侧腿面和权重。转换报告的 `legFit` 按侧记录实际膝面命中点、权重采样点及跳过原因。回归表另列“可露凯膝面”，任何一侧实际命中为零即失败。

## 五个原包与实际动作

五个原包各自回读到 4 个最终 Unit，识别检查均为 17/17。Terra 子代理操作 Blender，使用可露凯原 Mod 及修前、修后的最终补丁，统一执行潜兵步行 F31–F76。下表误差是选定同一腿部材质的侧面膝区轮廓相对可露凯的平均绝对偏差，单位 mm。[五包最终回归](../../tmp/regress/vrchat-import/accepted-build/regress-report.md)

| 样本 | 来源 | 左／右膝面命中 | 左膝修前 → 修后 | 右膝修前 → 修后 |
| --- | --- | --- | --- | --- |
| Chiyu | FBX ZIP | 353／352 | 38.13 → 0.95 | 38.56 → 1.09 |
| Kogomi | FBX ZIP | 212／211 | 79.22 → 1.37 | 80.21 → 1.61 |
| Mio | FBX ZIP | 202／201 | 26.44 → 1.17 | 26.89 → 1.33 |
| Noachis-L | VRM（6 个 skin） | 0／0 | 缺少跨膝连续腿面 | 同左 |
| OneCoinRobot | Unity 包内 FBX | 0／0 | 膝区 7 个重叠网格 | 同左 |

Kogomi 修后膝前转折更圆，局部膝上仍鼓起，衣摆遮住该处，前方蓝色配件仍悬空。Chiyu 的持枪手袖仍拉伸，此阶段的 Mio 仍有肩部尖片与裙摆穿腿，后续修复见上文。两款机甲都执行模板；Noachis-L 足部步行跟随通过，OneCoinRobot 左／右足跟随 P95 达 56.71／84.00 mm，超过 30 mm 门限。[可露凯与 Kogomi 全身三列](../../tmp/regress/vrchat-import/knee-after-final/kogomi-full-three-F74.jpg) · [三个角色原材质全身修前／后](../../tmp/regress/vrchat-import/knee-after-final/full-walk-comparison.jpg) · [Chiyu 膝部](../../tmp/regress/vrchat-import/knee-after-final/vrchat-chiyu-comparison.jpg) · [Kogomi 膝部](../../tmp/regress/vrchat-import/knee-after-final/vrchat-kogomi-comparison.jpg) · [Mio 膝部](../../tmp/regress/vrchat-import/knee-after-final/vrchat-mio-comparison.jpg)

## 既有来源与复跑

14 个已有第三方样本按四组和原基线比较，11 个双侧命中。大潘缺少连续腿面，`pmx-ying` 和 GMod Nanachi 有独立网格进入膝部过渡区，三者都记录为双侧零命中。后两者也用最终 Debug 版单独复跑。四组原有可比较指标均未触发基线退化。[第一组](../../tmp/regress/vrchat-import/adjacent-0/regress-report.md) · [第二组](../../tmp/regress/vrchat-import/adjacent-1/regress-report.md) · [第三组](../../tmp/regress/vrchat-import/adjacent-2/regress-report.md) · [第四组](../../tmp/regress/vrchat-import/adjacent-3/regress-report.md)

本机的五包清单为 `tmp/regress/vrchat-import/manifest.json`。在本工作树运行以下命令，将输出写入新的目录。

```powershell
HD2ModCli/bin/Debug/net10.0/hd2mod.exe source regress --manager-root 'C:/Users/q1243/.codex/worktrees/aplaybox-pmx/HD2ModManager/HD2ModManager/bin/Release/net10.0-windows' --manifest tmp/regress/vrchat-import/manifest.json --out tmp/regress/vrchat-repeat
```

已验证 Debug 构建 0 警告、0 错误，全量测试 3376 项通过、2 项跳过。游戏内表现待验。继续处理机甲分件前，先用带分件的源模型、最终补丁和相同动作复现。保留现有基线，Blender 继续由子代理操作。
