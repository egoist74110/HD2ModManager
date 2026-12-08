# 交接：角色模型转普通潜兵稳定性改造（2026-12-08）

## 会话压缩前的接手摘要（2026-12-08）

继续使用本机工作树 `C:\Users\q1243\.codex\worktrees\import-robustness\HD2ModManager`，分支为 `codex/import-robustness`。主仓库 `master` 尚未合入这些改动。文中 `tmp/` 路径是本机回归资料，不入库。

- **公共方法已经有了。** 肩肘腕复用 `NativeArmFit`，掌指复用 `NativeHandFit` 和可露凯手部表面，双腿从髋到裸足前掌用可露凯双侧真实表面及权重，躯干已有六组关节的混权参考。用户决定维持手臂和躯干现状。[公共蒙皮提取记录](ar186220-shared-skin-20261208.md)
- **暂缓动作中的局部问题。** 德克萨斯、Gemini 的修复与同帧对照已留档。Gemini 左膝 46 帧的平均侧面轮廓差由 24.83 mm 降至 0.85 mm，右腿 47,580 个受其骨链影响的顶点位置、权重逐项相同。艾尔妲右踝、未响酒意袜环、Claude 裙摆仍有动作问题，已经记录，当前按用户决定搁置。[逐模型记录](native-leg-contour-20261208.md)
- **VRChat 五个原包已接入。** FBX、VRM、Unity 包均已进入正式转换并回读最终补丁。三个 FBX 角色的双膝命中可露凯参考面，Terra 已完成 46 帧 Blender 对照；两款机甲膝面仍为零，OneCoinRobot 的步行跟随也失败。14 个既有样本回归中，11 个双侧膝面命中。下文“本轮第三方源模型抽查”为接入前记录。[当前结果、对比图与复跑命令](vrchat-import-20261208.md)
- **Mio 动作复修。** 从源 FBX 权重和最终补丁定位并修正了持枪肩部尖片、鞋尖露趾和步行裙片的腿部驱动。回放仍能看到侧面局部裙褶，持枪手臂仍有少量边压扁。[同帧图、量测与剩余问题](vrchat-import-20261208.md#mio-的肩鞋和裙摆)
- Blender 操作继续按 `AGENTS.md` 分工，GPT 委派 Terra，Claude 委派低成本 Claude 子模型。样本和渲染只留本机。比较已有基线时省略 `--accept`，保留原基线；不推送。

### 接入 VRChat 前的第三方源模型抽查

保留现有公共拟合。艾尔妲右踝、未响酒意袜环等问题主要在动作中出现，按用户决定暂缓修正。[腿部动作记录](native-leg-contour-20261208.md)列有复现相位和已做过的隔离实验。下文是交接时的基线。

第三方源模型抽查覆盖求生之路 VPK、GMod GMA、GLB、模之屋 PMX 和模之屋 VRChat。可露凯原补丁只作姿势参照。此次本机报告放在工作树的 `tmp/regress/library-spot-20261208/`，包含各格式读取状态、最终补丁回读和同帧 Blender 对照。

本轮正式入口回读 18 个源模型的最终补丁，其中 10 个做了原材质 Blender 四帧对照。此前 14 个可转换样本的指标与上一轮相同。新增可回读的是奇塔（求生 VPK）、Novabeast（GMod GMA）、Claude（静态 GLB）和玉露（模之屋 PMX）。玉露原 RAR 仍不支持，另行把同一组 35 份文件换为 ZIP 后完成转换。

18 个样本的识别完整、双腿独立、权重合法、步行跟随与足底定位检查均通过，手臂拉伸指标均有失败。Claude 的站姿可用，持枪和迈步会大幅掀起裙摆。艾尔妲在步行 F74 仍有右踝折弯。Zoey 本次原材质回读四帧可见，透明指标仍有不可测项。图册入口为 `tmp/regress/library-spot-20261208/index.html`，三角色半速步行动图为 `visual/walk-cycle-3models.gif`。

模之屋 VRChat 的 Chiyu、Kogomi、Mio 为 FBX，Noachis-L 是含 6 个 skin 的 VRM，OneCoinRobot 的 Unity 包内有绑定 FBX。五个源 ZIP 和各自的内层模型或 Unity 包均已实际送入 CLI 读取，均无原生转换产物。另一个普通 GLB 样本六花含骨架，也在读取阶段被静态 GLB 入口拒绝。这些样本都未进入蒙皮或动作检查。

接手的人先读两份文件：
- 仓库根目录的 `AGENTS.md`：重点是“新增角色模型格式时复用潜兵转换规则”、“模之屋 PMX 转普通潜兵的回归样本”和“V 方向”三节。
- `docs/agent/model-import-robustness-plan-20261208.md`：完整规划、每阶段的进度和验收口径。

## 1. 目标

把 GMod（GMA/VPK）、模之屋 PMX、GLB 角色模型转成《绝地潜兵 2》普通潜兵 Mod 时，不再“这个模型修好了，下个模型又坏”。做法是先建回归样本库和自动打分，再按问题类别做通用修复，每次改动都跑全量回归对比基线。

问题分三类：
- **A 骨骼识别**：例如洛天依手臂乱，艾尔妲腿部骨骼没认到、只有裤子在动。
- **B 物理识别**：只有洛天依单独加过物理。
- **C 其它异常**：贴图太大直接报错、皮肤冒点阵、贴图路径对不上等。

## 2. 代码位置

- 工作树：`C:\Users\q1243\.codex\worktrees\import-robustness\HD2ModManager`
- 分支：`codex/import-robustness`，没有推送。
- 主仓库 `D:\gitCode\HD2ModManager` 的 `master` 没有这些改动，还要合并。

提交和本次工作树记录，从旧到新：

| 提交 | 内容 |
| --- | --- |
| 073aa8a | P0 第一批：新增回归命令 `source regress`，结构类指标 |
| 5212f3b | P0 第二批：动作类指标、Blender 姿势回放 |
| c52ae00 | P0 第三批：手臂拉伸/压扁、步行 P95 阈值、回退验证 |
| 1cc16c3 | 样本清单支持 `unsupported`（VRChat、RAR 包），报告写原因并跳过 |
| a99380c | P1：公共骨骼识别验证模块 `HD2SourceModel/SourceRigRecognition.cs`。17 个必需部位逐项查蒙皮、结构、几何；PMX 的 D 骨专门代码换成通用的“选蒙皮链”规则；把握低时转换前拒绝 |
| 6ca2ed8 | P3：PMX 贴图路径回退（`PMX_TEXTURE_RELOCATED`）、ZIP 文件名编码判断、一包多 PMX 用 `entry` 选择、透明改为按 UV 覆盖区域的 alpha 统计判定（`HD2SourceModel/MaterialAlpha.cs`，PMX 与 Source 共用）、超大贴图改为缩图 |
| 7d35885 | 合并 P1 分支 |
| 2374eb5 | 规划文档记录合并后的回归结果 |
| d4cff1a | 第三方共用可露凯关节和腿部拟合，接入 VRChat、足底定位和 PMX 部件回归 |
| 本次审核修复（工作树） | 保留靴子的绑定位置，修复袖口权重跳变与髋部主驱动，补齐 VRChat 导入异常处理和合成测试。Git 索引位于工作树外，权限拒绝了暂存 |

`d4cff1a` 的其他行为变化

- `SourceMaterialConverter` 将单独的 `$alphatocoverage` 视作修饰项。显式半透明需要 `$translucent` 或 alpha test 与 alpha-to-coverage 同时启用，其他情况仍走像素判定。
- `IasNativeMesh` 在 IAS 转普通潜兵时也使用 `NativeJointSkin` 和 `NativeLegFit`，逐 LOD 应用。
- `VpkModWardrobeService` 将已初始化的 Unit 写入 `wardrobe.json` 的 `seededDefaultUnits`。用户打开全部部件导致禁用表清空后，重建也会保留其选择。

最终 Debug 构建 0 警告、0 错误。全量测试用 `HD2_TEST_MANAGER_ROOT` 指向第 3 节的参考管理器，3,393 项通过、2 项跳过、0 项失败。工作树默认 Release 索引更新后，护甲目录数量测试实得 122 套，参考索引符合测试预期的 120 套。中途一轮有五个部署测试返回退出码 2，最终全量全部通过。游戏内实测待做。

## 3. 回归命令

样本只放在本机，**不要提交**，部分作者禁止二次分发。
- 样本目录：`D:\HD2Samples`
- 清单：`D:\HD2Samples\samples.local.json`，共 20 条，其中玉露 RAR 标了 `unsupported`
- 加黑衣版之前的旧清单备份为 `samples.local.before-p3.json`

先构建：

```
dotnet build -c Debug -nodeReuse:false -p:NuGetAudit=false
```

再跑全量回归：

```
HD2ModCli\bin\Debug\net10.0\hd2mod.exe source regress --manager-root "C:/Users/q1243/.codex/worktrees/aplaybox-pmx/HD2ModManager/HD2ModManager/bin/Release/net10.0-windows" --out tmp\regress\<名字> --baseline tmp\regress\review-baseline.json
```

参数说明：
- `--manager-root`：只用来取游戏数据目录等设置，必填，不然读不到游戏数据。
- `--only <样本id>`：可用逗号分隔多个样本 ID。
- `--accept`：把本次结果写成新基线。注意它会**覆盖 `--baseline` 指向的文件**；当前基线在 `tmp\regress\merged\regress-baseline.json`，`tmp\regress\batch3\regress-baseline.json` 是同一份。
- `--blender`：对失败样本在 Blender 里渲染站立、持枪、手部截图。Blender 在 `D:\桌面备份\blender-4.3.2-windows-x64\blender.exe`，脚本是 `tools/regress/blender_pose_review.py`。

全量回归约 20 分钟。只要有失败项，退出码就是 2，这本身不代表出错。报告在 `<out>\regress-report.md`。

看结果的口径：
- **手臂拉伸**的绝对阈值目前所有样本都会失败，只看和基线比有没有变差。
- **肩缝站姿 / 持枪手腕**只检查骨架，普通潜兵用原版骨架，基本恒为 0，不能用来判断网格问题。
- 判断有没有退化：拿新旧两份报告的总表逐列对比。之前用的对比脚本见附录。

## 4. 审核修复的回归结果

提交前后的对照分别为 `tmp/regress/merged/regress-report.md` 和 `tmp/regress/review/regress-report.md`。修复回归使用 `tmp/regress/review-baseline.json`，全量原始报告为 `tmp/regress/fix1/regress-report.md`。Zoey 在全量运行中遇到一次生效层临时目录访问拒绝，同一构建用 `--only vpk-urara-zoey` 单独复跑，回读 4 个 Unit。汇总报告 `tmp/regress/fix1/regress-report-with-retry.md` 仅用该复跑记录补齐 Zoey，原始报告保留。逐格对比分别为 `tmp/regress/fix1/changes-vs-merged.txt` 和 `tmp/regress/fix1/changes-vs-review.txt`。

### 最终结果

20 个清单样本中，19 个识别完整 17/17，各回读 4 个生效 Unit，玉露 RAR 跳过。19 个样本的双腿独立、权重合法和足底定位通过，14 个双侧膝面命中。步行通过 18 个，OneCoinRobot 保留原有 56.71／84.00 mm 的 P95 失败。按报告显示精度，接入前已有数据的 14 个样本的步行 P95 和最大值均维持或改善。Zoey 左侧最大值的原始浮点差约为 +0.00005 mm。

| 样本 | 步行统计 | 接入前 | `d4cff1a` | 修复后 |
| --- | --- | ---: | ---: | ---: |
| 初音 | P95 | 2.96／3.93 | 7.39／11.62 | 1.83／2.37 |
| 艾尔妲 | P95 | 2.39／3.24 | 5.67／8.24 | 2.23／3.00 |
| 未响酒意 | P95 | 5.54／7.70 | 7.79／10.48 | 3.56／4.56 |
| 吟霖 | P95 | 6.76／7.78 | 8.11／11.17 | 5.60／6.74 |
| Zoey | 最大 | 18.61／21.76 | 23.91／31.38 | 18.61／21.76 |
| 德克萨斯 | P95 | 122.95／7.94 | 8.35／11.33 | 5.06／6.54 |
| 面灵气白衣 | P95 | 31.10／36.56 | 0.64／1.21 | 0.46／0.52 |

步行表为左／右 mm。白衣面灵气左臂站姿拉长 251 → 430 → 26 条，持枪拉长 464 → 819 → 96 条。持枪左臂最大伸长 220.92 → 294.56 → 15.08 倍，站姿两侧最大伸长 43.01／54.45 → 57.29／72.66 → 10.71／9.48 倍。双腿骨盆主权重从两侧 0.48% 回到 0.00%。持枪手指的独立量测最大仍为 2.06958 倍，接入前为 2.06272 倍。

原有的手臂绝对门限仍使 18 个样本失败。相对接入前基线，9 个样本有手臂细项增加，4 个有手部细项增加，2 个缺少原有的透明测量。前臂渐变减轻了多处极端伸长，但 Zoey 和大潘持枪时仍有更多压扁边。卡提希娅和吟霖缺少的透明测量来自默认关闭材质。德克萨斯仍有镂空为 0.00% 的失败项。各项变化见逐格对照。

### 隔离实验

每次只关闭一处并重新转换所选样本。步行仍按原有 46 帧和原有源足部对应规则计算。下表为左／右 P95，单位 mm，Zoey 一行用左／右最大值。

| 样本 | `d4cff1a` | 关闭足底改选 | 关闭靴筒位移 | 关闭腿部模板权重 | 关闭关节模板 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 初音 | 7.39／11.62 | 7.39／11.62 | 1.83／2.37 | 9.24／13.15 | 7.65／11.85 |
| 艾尔妲 | 5.67／8.24 | 5.67／8.24 | 2.23／3.00 | 5.88／8.53 | 5.67／8.23 |
| 未响酒意 | 7.79／10.48 | 7.79／10.48 | 3.56／4.56 | 10.40／14.32 | 7.94／10.50 |
| 吟霖 | 8.11／11.17 | 8.11／11.17 | 5.60／6.74 | 8.26／11.59 | 8.11／11.27 |
| Zoey（最大） | 23.91／31.38 | 23.91／31.38 | 18.61／21.76 | 23.91／31.38 | 23.91／31.38 |
| 德克萨斯 | 8.35／11.33 | 8.35／11.33 | 5.06／6.54 | 9.62／13.16 | 8.35／11.33 |
| 面灵气白衣 | 0.64／1.21 | 31.10／36.56 | 0.41／0.46 | 4.66／5.30 | 0.64／1.30 |

靴筒平移改变了最终补丁鞋面相对踝和前掌的绑定位置。同一回归程序只关闭该平移即可恢复大部分原值，包含 Zoey 两侧最大值。膝部形面拟合仍在靴口渐变到零，原有踝下位置得以保留。白衣面灵气关闭足底改选即恢复到旧步行误差，因此保留足底选择。

白衣面灵气最差左袖边为 Unit `3e77bdffc56c0006`、材质 `ac493b73fa8a68de` 的顶点 1541／1537，对应源 PMX 顶点 29787／29784，作者左肘权重均约 99.97%。修前写出的一端有 96.19% `l_hand_twist`，另一端有 99.95% `l_elbow`。右袖对应源顶点 26589／26593，同样由肘骨权重分叉成扭转与肘。足底改选改变全身缩放，袖口顶点跨过前臂重分权边界。手掌例外原先只检查手骨权重是否存在，极小的袖口手骨权重也会触发完整转移。关闭 PMX 刚性附件改挂时，五个抽查 PMX 的动作值未变，白衣面灵气的源顶点权重追踪文件 SHA-256 完全相同。单关关节模板也无效于这些极端袖口边。详见 `tmp/regress/arm-trace-source-points.txt`。

前臂改为在圆柱边缘平滑回到作者权重，已拟合手掌按原手骨权重参与延伸。只做此项时，白衣面灵气左臂站姿仍有 272 条边超过三倍。残余最差左肩边在材质 `ad861a46aa7cc085`，UV 为 `(0.05887, 0.59469)` 和 `(0.05918, 0.59022)`，绑定长度约 3.18 mm，主导的左肩与胸骨权重沿短边变化。局部肩权重平滑后仍有 262 条，最终未采用。隔离足底改选能恢复这一区域，但会破坏步行。最终在可靠足底高于全网格最低接触带时，将校正留在腿部，原有上身缩放在源髋和膝之间平滑接到新的下腿缩放。该变换同时用于顶点与关节。逐边追踪为 `tmp/regress/arm-edge-lap.log` 和 `tmp/regress/arm-edge-old-sole.log`。

白衣面灵气的骨盆主权重来自上腿表面与髋关节的权重迁移。关闭关节模板时从两侧 0.48% 降至 0.36%，关闭腿部模板权重时为 0.00%／0.08%。两处均保留原本由大腿主导的点，避免模板使该点改为由骨盆主导。关节模板还会带来其他样本的小幅变化，例如初音右臂站姿最大值在有／无关节模板时为 1.41／1.53 倍。独立报告在 `tmp/regress/isolate-sole/`、`tmp/regress/isolate-boot/`、`tmp/regress/isolate-leg-skin/`、`tmp/regress/isolate-joint/` 和 `tmp/regress/isolate-pmx/`。

视觉复核使用生效补丁。白衣面灵气检查站姿 F10 左肩胸交界和持枪 F20 双袖、双腕。德克萨斯和初音检查步行 F31–F76 双膝与靴口，艾尔妲重点看 F74 右踝。本轮量测来自最终补丁的求解器回放。

## 5. 还没做的阶段（细节见规划文档第 4 节）

- **P2 物理统一读取**：定义公共“弹簧骨链”描述。PMX 刚体和关节扩大到裙子、尾巴、披帛；GMod jigglebone 接上；读不到作者物理时退回 `GeometryChainBuilder` 自动推测，并在列表里轻提示。
  - 验收：洛天依发辫、卡提希娅披帛的指标不变差，至少一个带裙子刚体的 PMX 转出裙子物理链并通过下垂检查。
- **P4 扩大样本到 30 个**：当前清单有 19 个可转换样本。
  - 模之屋下载会碰到验证码和下载规则（作品数、用户等级要求），用户对下载量有顾虑，**再下载前先问用户**。
  - 模之屋的读取和下载都用 ego-lite 浏览器，点赞、收藏、关注可以做，投币、付费不做，验证码由用户自己过。
- **P5 带骨架 GLB / VRM**：VRM 和 Unity 包内的带骨架 GLB 可经 VRChat 入口读取。独立 `.glb` 仍使用静态 GLB 入口。
- **P6 VRChat**：五个样本已走正式入口。Unity 预制体开关、专用着色器、表情和 PhysBone 仍待适配。

## 6. 规矩（违反过会出事）

- **不写死任何模型的参数**，一律从包内或游戏数据读，读不出来才提示。
- 识别把握不够时，在转换前拒绝并写清部位和原因。**不弹窗**，用现有导入失败的提示通道和列表轻提示。
- 手动选骨界面以后再做，**先出设计稿给用户确认**。
- 转普通潜兵统一走公共的 `NativeArmFit`、手掌五指拟合和 `NativeHandFit`，不要按格式各写一套。
- 交付门：`dotnet build -c Debug` 0 警告 0 错误；提交前跑 `dotnet test -c Debug` 全绿；构建加 `-nodeReuse:false`，避免残留 MSBuild 进程。
- agent 写的文档放 `docs/agent/`；`docs/` 下未跟踪的文件属于用户，不动、不提交。
- 不 push，除非用户说。
- 交给用户实测前，确认桌面快捷方式 `HD2 Mod Manager (dev).lnk` 的 `TargetPath` 和 `WorkingDirectory` 指向本次改的工作树。现在已指向 `import-robustness`。
- 游戏内实测只在阶段末做，平时用回归命令和 Blender 回放。

## 附录：两份报告总表逐列对比

```python
import sys
def load(p):
    rows = {}; hdr = None
    for l in open(p, encoding='utf-8'):
        if not l.startswith('| '):
            if hdr and rows: break
            continue
        c = [x.strip() for x in l.strip().strip('|').split('|')]
        if c[0] == '样本': hdr = c; continue
        if c[0].startswith('---'): continue
        rows[c[0]] = dict(zip(hdr, c))
    return rows
a = load(sys.argv[1]); b = load(sys.argv[2])
for s in b:
    for k, v in b[s].items():
        if s in a and k in a[s] and a[s][k] != v:
            print(s, k, '\n  OLD', a[s][k], '\n  NEW', v)
```

用法：`python cmp.py 旧报告.md 新报告.md`，Windows 下先设 `PYTHONIOENCODING=utf-8`。
