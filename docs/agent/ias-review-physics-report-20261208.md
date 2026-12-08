# ias review：伴生包物理与 Blender 取景（2026-12-08）

工作树 `D:\gitCode\HD2ModManager-ias-review`（feat/ias-review），未提交。

## 改动文件

- 新增 `HD2ModCli/Regression/RegressionIasPhysics.cs`：用已有 `IasPhysicsReader`（HD2PHY1 v1）解析伴生包 `HD2IndependentRig/*.hd2phys`，按域（文件名里的 Head 等，`*.canonical.hd2phys` 记为 canonical）统计链数、骨数（链的第 0 关节是驱动骨，不计；RootSwing 链才计）、链根骨名，以及这些骨名中能对上 Unit/IAS 骨架节点名的个数；与源 jiggle/物理骨对照；生成“物理链”指标与报告小节。
- `CliIasReview.cs`：新增 `--source <源模型>`（gma/vpk/pmx zip/glb 等，走 `SourceAssetArchive.Open + ReadCharacter + SourceModelInspector.JiggleFacts`，PMX 刚体链也按 jiggle 骨读出）；“物理链”指标改由伴生包计算；报告增加“IAS 物理（伴生包）”小节；`requires-shared-v2.rigbin` 是 22 字节占位标记，不再当 rig 读（不再报“Expected an HD2IRG1 v1 rig”），在详情里说明骨架读 canonical/consumers rigbin；单个文件读失败只标“部分读取”，不崩。
- `CliArguments.cs`：`IasSource`/`--source`，仅 `ias review` 可用。
- `RegressionBlender.cs`：新增可选参数 `frameBody`，写入 pose-input.json。
- `tools/regress/blender_pose_review.py`：`frameBody` 时，stand-front/rifle-side 两张全身图改为按身体取景：以姿势后的头、脊柱、锁骨/肩/肘/手、大腿/膝/脚/脚掌/脚趾骨为准，外扩“绑定姿势下身体蒙皮相对骨骼的各侧差距”（只用主权重骨属于这些身体骨的顶点）。四张图和文件名不变，手部两张不变。
- `HD2ModCli.Tests/IasReviewTests.cs`：新增 2 例（`--source` 解析与隔离、域名/源对照/指标通过失败）。

源 regress 行为未变：取景改动只在 IAS review 传 `frameBody: true` 时生效（未评估对源 regress 是否更优，故没改它）。

## 物理对照（实跑，Debug 构建）

通过条件：源有物理骨 ⇒ 伴生包链数 > 0 且缺失 = 0。三个样本均通过。链/骨数为各物理文件相加（Head 与 canonical 的链有重叠，如 Novabeast 的 maneChest、cheek1_l 两边都有），骨数括号内为去重数。

| 样本 | 源物理骨 | 普通 Mod（参考） | Head 域 链/骨 | canonical 域 链/骨 | 合计 链/骨 | 缺失 |
| --- | --- | --- | --- | --- | --- | --- |
| gmod-novabeast | 55 | 29 链 / 55 骨 | 16 / 45 | 23 / 66 | 39 / 84（去重 84 名） | 0 |
| gmod-miku-classic | 54 | 20 链 / 54 骨 | 7 / 29 | 13 / 45 | 20 / 74 | 0 |
| pmx-luotianyi-school | 18 | 8 链 / 18 骨 | 8 / 26 | 无 | 8 / 26 | 0 |

- 所有物理骨名都能在 IAS 骨架节点名中对上（Head 45/45、canonical 66/66 等）。
- 链根：Novabeast 为 cheek1、ear1、mane*、breast1、chestpoof*、collar1、tail1 等；Miku 为 Bang01-05、TTL/TTR、Skirt*、TIE01、Pectoral；洛天依为 8 个 hair_* 链根（前髪、もみあげ、三編、輪髪）。
- 骨数比源多（84 对 55 等）：伴生包把链驱动骨/中间骨也写入并在 Head 与 canonical 间重复，未逐一核对多出来的骨是什么。

## Blender（Novabeast，仅此样本）

- `D:\gitCode\HD2ModManager-ias-review\tmp\review\phys\novabeast\novabeast\stand-front.png`
- `...\rifle-side.png`、`rifle-left-hand.png`、`rifle-right-hand.png`、`poses.blend`
- 修复前：rifle-side 身体被右边缘切掉；修复后站姿与持枪侧面身体、头顶耳朵、双脚完整在画内，尾巴末端在左边缘被截断（按身体取景的预期代价）。我看过 stand-front 与 rifle-side；两张手部图未重看（取景逻辑未改）。

## 输出

`tmp\review\phys\{novabeast,miku-classic,luotianyi}\regress-report.md / regress-result.json`。三个样本整体仍为“失败”，原因是既有的手部拉伸/手臂拉伸指标（持枪姿势），不是物理。

## 验证

- `dotnet build -c Debug -nodeReuse:false -p:NuGetAudit=false`：0 警告 0 错误。
- `dotnet test HD2ModCli.Tests`（HD2_TEST_MANAGER_ROOT 如要求）：通过 248，跳过 1（原本即跳过），失败 0。

## 未验证

- miku/洛天依只跑了无 Blender 的指标；`frameBody` 只在 Novabeast 实跑，Miku、洛天依、布莱默顿的取景没看。
- 身体骨名集合（hips、spine1/2、chest、neck、head、l/r_ 的 clavicle/shoulder/elbow/hand/thigh/knee/foot/ball/toe）取自 Novabeast 的 avatar 骨名；骨名不同的包会退回整网格取景。
- 未读 consumers.rigbin 里的消费者骨架（沿用既有行为，只是不再对占位标记报错）。
- 源物理骨按“规范化骨名”（去非字母数字、不分大小写）比对，未核对 IAS 链是否保留了源的父子/参数，只核对骨是否出现。
