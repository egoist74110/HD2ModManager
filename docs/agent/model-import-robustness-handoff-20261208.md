# 交接：角色模型转普通潜兵稳定性改造（2026-12-08）

## 会话压缩前的接手摘要（2026-12-08）

继续使用本机工作树 `C:\Users\q1243\.codex\worktrees\import-robustness\HD2ModManager`，分支为 `codex/import-robustness`。实现和回归资料有未提交改动，接手时保留当前工作树。主仓库 `master` 尚未合入这些改动。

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

已完成的提交，从旧到新：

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

当前状态：`dotnet build -c Debug` 0 警告 0 错误，`dotnet test -c Debug` 3,341 项全部通过。还没进游戏实测。

## 3. 回归命令

样本只放在本机，**不要提交**，部分作者禁止二次分发。
- 样本目录：`D:\HD2Samples`
- 清单：`D:\HD2Samples\samples.local.json`，共 20 条，其中 6 条标了 `unsupported`
- 加黑衣版之前的旧清单备份为 `samples.local.before-p3.json`

先构建：

```
dotnet build -c Debug -nodeReuse:false -p:NuGetAudit=false
```

再跑全量回归：

```
HD2ModCli\bin\Debug\net10.0\hd2mod.exe source regress --manager-root "C:/Users/q1243/.codex/worktrees/aplaybox-pmx/HD2ModManager/HD2ModManager/bin/Release/net10.0-windows" --out tmp\regress\<名字> --baseline tmp\regress\merged\regress-baseline.json
```

参数说明：
- `--manager-root`：只用来取游戏数据目录等设置，必填，不然读不到游戏数据。
- `--only <样本id>`：只跑一个样本。
- `--accept`：把本次结果写成新基线。注意它会**覆盖 `--baseline` 指向的文件**；当前基线在 `tmp\regress\merged\regress-baseline.json`，`tmp\regress\batch3\regress-baseline.json` 是同一份。
- `--blender`：对失败样本在 Blender 里渲染站立、持枪、手部截图。Blender 在 `D:\桌面备份\blender-4.3.2-windows-x64\blender.exe`，脚本是 `tools/regress/blender_pose_review.py`。

全量回归约 20 分钟。只要有失败项，退出码就是 2，这本身不代表出错。报告在 `<out>\regress-report.md`。

看结果的口径：
- **手臂拉伸**的绝对阈值目前所有样本都会失败，只看和基线比有没有变差。
- **肩缝站姿 / 持枪手腕**只检查骨架，普通潜兵用原版骨架，基本恒为 0，不能用来判断网格问题。
- 判断有没有退化：拿新旧两份报告的总表逐列对比。之前用的对比脚本见附录。

## 4. 当前回归结果（`tmp\regress\merged\regress-report.md`）

14 个能读入的样本：识别全部 17/17，把握为高，最终补丁都回读到 4 个 Unit。

**仍失败、需要修的（都不是这次合并引入的）：**

1. **德克萨斯（`pmx-texas-silent`）左腿步行**：左腿 P95 122.95 mm、最大 160.77 mm，标准 ≤ 30 mm；右腿只有 7.94 mm。
   - “双腿独立”显示左腿源对应 3138/3224，右腿 7185/7209，左腿有 86 个顶点没对上。
   - 先查左腿权重是否落到了别的骨，或骨链有没有认错。
   - 建议作为下一步优先做。
2. **面灵气白衣版（`pmx-kongxiang`）步行**：L P95 31.10 mm、R P95 36.56 mm，略超标准；黑衣版通过。
   - 白衣版手臂拉伸也很极端（持枪最大 220×），可能是长发或长袖的权重混进了腿或手臂。
3. **手部拉伸**：Zoey 持枪 8.44×，德克萨斯 4.61×，大潘 4.31×，荧 3.42×，卡提希娅 3.16×，洛天依站姿 3.90×。
4. **透明无法计算**：Zoey 有 8 项生效贴图和源图对不上；面灵气、大潘、荧各有 1～2 项。
5. **德克萨斯透明**：脸、裤子的镂空端点被实心模板盖住（镂空 0.00%）。
6. **尚未目测核对的透明推断**：初音 `hair.vtf` 推断为半透明，Nanachi `Bakematerial` 推断为硬边镂空。要在 Blender 或游戏里核对。
7. **荧**：文件名是“小修女荧荧”，页面标题是“净渊安涛·荧”，可能不是同一个模型，不影响回归。

## 5. 还没做的阶段（细节见规划文档第 4 节）

- **P2 物理统一读取**：定义公共“弹簧骨链”描述。PMX 刚体和关节扩大到裙子、尾巴、披帛；GMod jigglebone 接上；读不到作者物理时退回 `GeometryChainBuilder` 自动推测，并在列表里轻提示。
  - 验收：洛天依发辫、卡提希娅披帛的指标不变差，至少一个带裙子刚体的 PMX 转出裙子物理链并通过下垂检查。
- **P4 扩大样本到 30 个**：现在只有 14 个能跑的样本。
  - 模之屋下载会碰到验证码和下载规则（作品数、用户等级要求），用户对下载量有顾虑，**再下载前先问用户**。
  - 模之屋的读取和下载都用 ego-lite 浏览器，点赞、收藏、关注可以做，投币、付费不做，验证码由用户自己过。
- **P5 带骨架 GLB / VRM**：读 glTF skin。VRM 用自带的 humanoid 映射，其它走 P1 的候选骨名加验证。
- **P6 VRChat**：Unity 包（`.unitypackage` 内含 FBX），要新写 FBX 读取。骨骼映射读 FBX 的 `.meta`，材质只取底色和透明模式。
  - 清单里已有 5 个 VRChat 样本，都标了 `unsupported`。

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
