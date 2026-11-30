# W48 自动补 IAS 物理

普通 Mod 和 VPK 的 IAS 转换都可通过 `--auto-ias-physics` 启用自动补链。CLI JSON 的 `autoPhysics.added` 与 `autoPhysics.skipped` 给出部位、链数、逐 LOD 接管统计和跳过原因。当前默认关闭，建议保留到有实机验收。

## 实施与验收计划

1. 读取 AQ SDK、IAS 1.6.4 和真实库的物理配套，核对骨链、碰撞层与共享消费者协议。
2. 在两个提取器共同的封包入口处理已定稿的 Unit。先检查整件物理冲突，再接管高置信度部位的权重，补充作者输入中的骨、链和碰撞数据。
3. 用原有 AQ SDK 路径编译和回读主包与配套包。逐一转换指定角色，检查静止几何、挂载骨、权重和碰撞代理，记录失败原因。
4. 按工程构建和跑测，执行 Lua harness，复核工作树和用户限制。

## IAS 官方格式与运行路径

以下 SDK 路径以 `HD2ModManager/bin/Release/net10.0-windows/ias/dependencies/aqsdk-86b7252/hd2_system/` 为基准。Generator 路径以 `ias/components/1.6.4/expanded/Generator/` 为基准。

- 作者工程的 **HD2PHY1** 是 `HD2PHY1\0` v1，80 字节头带 Unit ID、骨架指纹、骨槽数、定步长、表计数、能力位和载荷 CRC32。其链记录 120 字节、关节记录 164 字节、碰撞体记录 188 字节，并可跟链间连接、接触、关节过滤表。管理器内置的是现有 AQ SDK 编译流程调用的格式实现。 [format_v1.py](../../HD2SourceMigration/IasPackaging/Scripts/ias_physics/format_v1.py#L164)
- `stiffness` 是回正系数，格式范围 0–1000，默认 8。可用文件未给该系数的 SI 量纲或求解公式。`damping` 是固定步的速度衰减比例，范围 0–1，默认 0.25。长度、关节和碰撞体半径采用骨架空间单位，实包为米级人体坐标。重力为模型空间加速度，默认 `[0,0,-9.81]`，定步长通常为 1/60 秒。关节可缩放刚度和阻尼。角限制用弧度，可用 `NONE`、`CONE`、`HINGE`、`SPHERICAL`，参考方向由 bind 父子方向或作者字段提供。首节点若启用 `root_swing` 必须是新增骨或作者自定义骨，直接记录父子路径。 [format_v1.py](../../HD2SourceMigration/IasPackaging/Scripts/ias_physics/format_v1.py#L478) · [package_model.py](../../HD2SourceMigration/IasPackaging/Scripts/package_model.py#L133) · [SDK physics_compiler.py](../../HD2ModManager/bin/Release/net10.0-windows/ias/dependencies/aqsdk-86b7252/hd2_system/physics_compiler.py#L172)
- IAS 读取作者工程的 `colliders` 列表，支持球、胶囊、平面。双端胶囊的两个端点独立绑定固定骨，`a`、`b` 是各自骨的局部偏移。接触需要链 `group_mask & collider.collision_mask` 与反向过滤都非零。跨域固定体可保留，头盔 Rig Profile 也可要求没有蒙皮权重的碰撞骨。真实库同时存在零胶囊和显式胸、肩、髋、腿胶囊的包。已查阅的 SDK 代码中，shared canonical BODY 聚合作者碰撞表，未见按体型自动生成碰撞体的步骤。W48 通过 IAS 官方作者字段提供显式身体代理，让 IAS 引擎计算接触。 [format_v1.py](../../HD2SourceMigration/IasPackaging/Scripts/ias_physics/format_v1.py#L290) · [SDK physics_packaging.py](../../HD2ModManager/bin/Release/net10.0-windows/ias/dependencies/aqsdk-86b7252/hd2_system/physics_packaging.py#L311) · [SDK unit_rig_profiles.py](../../HD2ModManager/bin/Release/net10.0-windows/ias/dependencies/aqsdk-86b7252/hd2_system/unit_rig_profiles.py#L433)
- 头盔走 `compile_physics_pack`，每个发布 Unit 配一份物理配置。BODY 走 `compile_shared_physics_pack`，canonical `hd2phys` 仍为 v1，另外输出 `hd2shared`、canonical/consumer Rig Profile 以及预览绑定。当前能力协商是 shared BODY v2，v3 用于叠加衣物姿态规则。共享求解依据发布身份和实际权重分配消费者，由 `runtime_group.write_group` 验证并打成配套包。 [SDK physics_compiler.py](../../HD2ModManager/bin/Release/net10.0-windows/ias/dependencies/aqsdk-86b7252/hd2_system/physics_compiler.py#L262) · [SDK shared_physics.py](../../HD2ModManager/bin/Release/net10.0-windows/ias/dependencies/aqsdk-86b7252/hd2_system/shared_physics.py#L139) · [SDK runtime_group.py](../../HD2ModManager/bin/Release/net10.0-windows/ias/dependencies/aqsdk-86b7252/hd2_system/runtime_group.py#L22)

## 真实角色参数与 W48 预设

从只读 IAS 库 `D:/ProgramFiles/Mod管理器+IAS-泡沫居二开-精简版/ias/library/sources/` 读 4 个 sdkgroup 的 10 个 `hd2phys`。以包内有序关节名去重来排除同一头盔的不同变体，得到 150 条链。按链名和骨名标记 Hair、Braid、发、Skirt、裙、Veil、头纱。29 条发链的刚度最小/中位/最大为 4/4/12，阻尼 0.25/0.25/0.40，Z 重力 -4/-4/-0.5，链内非首节点的中位半径再取分布为 35/35/40 mm，中位锥角分布 2.5°/30°/30°。另一个作者包用 `Back`、`Side`、`Twin` 命名，目视语义为头发的配置用刚度 4–6、阻尼 0.40、重力 -4、半径 3 mm。统计含前发和鬓发，长发参数参考长发相关命名及总体分布。样本中没有可用名称独立确认的裙摆或头纱链，外衣与飘带链作为近邻参考。 [样本统计脚本](../../tmp/w48/reference_stats.py) · [原始统计](../../tmp/w48/reference-stats.log)

| 部位 | 刚度 | 阻尼 | Z 重力 | 参考 |
| --- | ---: | ---: | ---: | --- |
| 长发与辫子 | 4 | 0.25 | -9.81 | 发链中位刚度和阻尼，官方默认重力 |
| 头纱、裙摆及衣服下摆 | 4 | 0.25 | -9.81 | 近邻衣服链低刚度，官方默认阻尼和重力 |
| 披风与飘带 | 4 | 0.45 | -9.81 | `Ribbon` 作者链刚度与阻尼，官方默认重力 |
| 尾和小配件 | 8 | 0.25 | -9.81 | HD2PHY1 默认 |

直径、链段、骨的 bind 位置来自模型。长发使用截面 P75，宽片采用法向厚度，半径限于骨架尺度的 10%。固定双端胶囊优先从有相容 bind 的身体表面估 P70 半径。缺表面时使用骨架尺度代理。新增链与代理使用专用过滤位。婚纱试验中早期小锥角在站姿 90/90 步被拒，缩小节点或胶囊半径仍为 90/90。把角放到 1.2、1.3、1.4 弧度时 90 步均无拒绝，所以最终长发最小角取 1.4 弧度，上限 90°。此范围比作者命名样本的窄锥角大，保留较宽活动空间供 IAS 代理接触。 [预设实现](../../HD2SourceMigration/IasPackaging/IasAutoPhysicsPresets.cs) · [原生对照探针](../../tmp/w48/native-tuning.log)

## 转换接入

- 普通 Mod 的 `PatchExtractor` 在解析原 Patch、设备档案和定版 Unit 后交给共同处理。原 Patch 的原生模拟与管理器 rig 作为已有覆盖证据。VPK 由 `VpkExtractor` 重定向和构造源 jiggle 骨、无权末端以及 `jiggle_facts.json`。共同处理读取两条路径的最终 Unit 蒙皮。Python 原有 Source jiggle 参数转换继续运行，并在同一 SDK 编译中添加 W48 作者链。 [PatchExtractor.cs](../../HD2SourceMigration/IasPackaging/PatchExtractor.cs#L139) · [VpkExtractor.cs](../../HD2SourceMigration/IasPackaging/VpkExtractor.cs#L81) · [IasPackagingService.cs](../../HD2SourceMigration/IasPackaging/IasPackagingService.cs#L150) · [package_model.py](../../HD2SourceMigration/IasPackaging/Scripts/package_model.py#L376)
- 候选选择沿用 `PhysicsCoverage` 和 `GeometryChainBuilder`，仅保留高置信度且未覆盖部位，排除胸和短发壳。已有链有重叠或原生范围无法确认时整件跳过自动补链。按原影响骨分配链并保留原骨动画，接缝使用同组权重插值，沿用半精度或 10:10:10:2 槽量化求和检查。零权末端只用于链长和求解。作者骨、快照、骨槽、加权骨和预览在同一个输出暂存目录内写入。 [IasAutoPhysics.cs](../../HD2SourceMigration/IasPackaging/IasAutoPhysics.cs) · [IasAutoSkin.cs](../../HD2SourceMigration/AutoPhysics/IasAutoSkin.cs) · [PatchAutoPhysics.cs](../../HD2SourceMigration/AutoPhysics/PatchAutoPhysics.cs)
- 现有普通 Patch→IAS 对管理器 Lua 载体没有 IAS 参数迁移。覆盖分析能保护这些顶点和骨链，单独复制 IAS 两包无法让缺失的旧 Lua 运行路径重现。VPK 原有作者链已有原生 IAS 封包路径。W48 没有修改公共 Lua，`physbone_compat.lua` 工作树 diff 摘要前后均为 `8283a3729f1a58f16497a4ee0224c3cf79f39c95`。

```text
hd2mod ias pack hd2 <Patch目录> --game-data <data> --output <新目录> --ias <Generator> --aqsdk <SDK> --auto-ias-physics --json
hd2mod ias pack l4d2 <模型.vpk> --game-data <data> --output <新目录> --ias <Generator> --aqsdk <SDK> --body-archive <护甲归档> --helmet-archive <头盔归档> --auto-ias-physics --json
```

## 实测包

在 IAS 页卸载同名旧角色，把对应目录的 `IAS_MainMod.zip` 和 `IAS_Companion.hd2irpack.zip` 一起拖入，选择表中的护甲与头盔，确认已启用 IAS 物理。婚纱头纱按现有规则仍为需确认候选。

| 样本 | 护甲和头盔 | 新增 IAS 物理与输出 |
| --- | --- | --- |
| 可露凯婚纱 | O-3 自由之魂，身体 `f9ced2d898787705`，头盔 `a2999407862595df` | 长发 6 链、34 关节、4 个碰撞体。[两份 ZIP](../../tmp/w48/test/可露凯婚纱/) |
| Manuka 本体 | RS-89 暗影典范，身体 `85d392768bf6a259`，头盔 `804e40c3115e9650` | 长发 4 链、28 关节、4 个碰撞体。[两份 ZIP](../../tmp/w48/test/Manuka%20本体/) |
| Airi Body | SA-7，身体 `d895f447d332c331`，头盔 `719e9e75f790d580` | 两个长发候选共 2 链、12 关节、4 个碰撞体。[两份 ZIP](../../tmp/w48/test/Airi%20Body/) |
| 芙洛伦翠雀媚 | O-3 自由之魂，身体 `f9ced2d898787705`，头盔 `a2999407862595df` | 长发 4 链、24 关节、4 个碰撞体。[两份 ZIP](../../tmp/w48/test/芙洛伦翠雀媚/) |
| 金狮 FS-37SC 本体（FS-37） | FS-37 破坏者，身体归档 `267fcb7e9e312e33` | BODY 共享物理 8 链、136 关节、4 个碰撞体，两个体型消费者。[两份 ZIP](../../tmp/w48/test/金狮%20FS-37SC%20本体（FS-37）/) |
| 金狮 FS-37SC 本体（SC-15） | SC-15 无人机大师，身体归档 `63a534dd4757fe92` | BODY 共享物理 8 链、136 关节、4 个碰撞体，两个体型消费者。[两份 ZIP](../../tmp/w48/test/金狮%20FS-37SC%20本体（SC-15）/) |
| Manuka 裙子 | RS-89 `85d392768bf6a259` | 裙子载体 `70e7fbb31e1d0b37` 有真实几何，也在设备绑定表里。它缺少 `armor_part_unit_ids.json` 部位映射，原转换器无法分配设备槽，在加链前返回 2。[原输入日志](../../tmp/w48/skirt.json) |

金狮原输入横跨两个 IAS 归档，两个归档都有各自独占的 Unit，直接转换在加链前返回 2。实测包按 AQ SDK 归档的设备绑定交集，用 `hd2mod patch compose` 在沙盒拆成两个普通 Patch 后各自转换。两个 ZIP 对分别用于各自服装，可选任一目标。包中替换的是身体归档，头盔搭配按使用者选择。 [原输入日志](../../tmp/w48/gold.json) · [按归档拆分与转换](../../tmp/w48/gold-branches-final.log)

另用真实 VPK `2893963355` 走相同转换选项。官方编译通过，BODY 及头盔均按现有路径封包。识别到的两个 `CoatHem` 候选和一个头部配件已被原骨链覆盖，自动新增 0。VPK 自动新增的真实正例尚缺。 [VPK 输出](../../tmp/w48/vpk/) · [VPK 诊断](../../tmp/w48/vpk.json)

SDK `runtime_group.read_member`、组内文件 SHA-256、Patch 类型计数、HD2PHY1 v1、骨架 CRC 与链的父子路径均回读。C# 读取器以六份最终样本包跑实包夹具。实际 GPU 网格读回确认每条链至少有一个非末端正权重消费者。与同 ID、关闭自动补链的 IAS 基线包比较，LOD0 对照最大静止点差为 0.000206–0.000500 mm，权重和的最大差约 `6.25e-08`。婚纱同 ID 重跑，主包 10 项和配套 5 项运行载荷 SHA-256 一致，诊断结果一致。组和作者元数据的导出时间戳由 SDK 生成。 [头盔回读](../../tmp/w48/audit.log) · [BODY 回读](../../tmp/w48/audit-gold.log) · [回读脚本](../../tmp/w48/audit_packages.py) · [确定性日志](../../tmp/w48/repro.log)

## IAS 原生离线测量

Generator 中 `runtime/companion/core.py` 公开了定时输入和帧输出，`replay_capture.py` 示范如何按固定时间戳重放而无需游戏进程。IAS 1.6.4 的 `ArmorAssets/runtime/hd2ias_native_bridge_pluginw64_release.dll` 导出了该接口。SHA-256 为 `7b8f8fe00df3dbb4162d4df9de66b214ce5740dfd1c16f4317e1efe9b039bc71`。只在工作树沙盒内载入包里的 Rig Profile 和物理数据，通过该 DLL 调用原生求解。 [Core 绑定](../../HD2ModManager/bin/Release/net10.0-windows/ias/components/1.6.4/expanded/Generator/runtime/companion/core.py#L59) · [官方离线重放](../../HD2ModManager/bin/Release/net10.0-windows/ias/components/1.6.4/expanded/Generator/runtime/companion/replay_capture.py#L47) · [DLL 导出](../../tmp/w48/native-exports.log) · [W48 探针](../../tmp/w48/native_simulation.py)

对每个消费者从 bind 构造 W47 同角度的站姿、低头、抬头、左转、右转、前倾、跑姿，固定 60 Hz 各执行 180 帧。左侧使用同一 IAS 骨架、相同姿势和关闭物理的原生帧，右侧启用物理并叠加实际胶囊和链。GPU 逆绑定和正权重用于线性蒙皮。金狮同框的头冠、髋、手臂和腿件来自同 Mod 的原演示组件，仅用于参照。四个头盔配置合计 `physics_steps=5040`、`physics_rejected_steps=0`，两套 BODY 配置合计 `shared_body_solves=2520`，BODY 此接口的单 Unit 物理计数为 0。留存 42 个姿势与 126 张视角图。 [头盔求解日志](../../tmp/w48/native-sim.log) · [BODY 求解日志](../../tmp/w48/native-gold.log) · [Blender 测量](../../tmp/w48/render_rest.py)

测量受驱动顶点与面心，身体网格取同框的原始支持 Unit。金狮同 Unit 的身体面按无受驱顶点的连通分量提取。BVH 内外判定沿用最近面法线检查与多向射线投票，衣料或开放网格的测量是近似。边长统计范围为受驱面上的 1 mm 以上边，以同姿势左图边长为分母。这里列各姿势的最大穿入，以及所有姿势中的最低 P05 和最高 P95。

| 样本 | 最大穿入关闭 → 开启（mm） | P05–P95 外界 | 穿入 ≤5 mm | 边长 P05–P95 在 0.9–1.1 | 七姿势 × 三视角 |
| --- | ---: | ---: | ---: | ---: | --- |
| 金狮 FS-37 | 2.7 → 53.1 | 0.944–1.102 | 6/7 | 6/7 | [图](../../tmp/w48/poses/gold-fs/contact.png) |
| 金狮 SC-15 | 2.7 → 53.1 | 0.944–1.102 | 6/7 | 6/7 | [图](../../tmp/w48/poses/gold-sc/contact.png) |
| 可露凯婚纱 | 8.0 → 17.0 | 0.712–2.186 | 0/7 | 0/7 | [图](../../tmp/w48/poses/wedding/contact.png) |
| Manuka 本体 | 69.4 → 41.3 | 0.881–1.915 | 0/7 | 0/7 | [图](../../tmp/w48/poses/manuka/contact.png) |
| Airi Body | 50.3 → 37.8 | 0.938–1.078 | 3/7 | 7/7 | [图](../../tmp/w48/poses/airi/contact.png) |
| 芙洛伦翠雀媚 | 0.0 → 12.1 | 0.857–1.074 | 0/7 | 0/7 | [图](../../tmp/w48/poses/florence/contact.png) |

金狮前倾达到 53.1 mm，少数边明显拉长，最高 P99 为 9.89。婚纱和 Manuka 本体也有局部拉伸。四份头盔与两组金狮 ZIP 可供诊断试玩，当前动态质量尚未达到 W47 口径下的门槛。 [各姿势穿入与边长表](../../tmp/w48/poses/measurements.csv) · [静止参考图](../../tmp/w48/rest/)

## 构建和回归

所有 dotnet 命令带 `-nodeReuse:false -m:8 -p:NuGetAudit=false`。解决方案 Debug 构建原文「生成失败。0 个警告，0 个错误」，退出 1。改用已有还原缓存并按工程构建，管理器、CLI 与 6 个测试工程均返回 0，原文「已成功生成。0 个警告，0 个错误」。按工程逐一跑全量测试。 [解决方案日志](../../tmp/w48/build-solution.log) · [管理器日志](../../tmp/w48/build-HD2ModManager.log) · [CLI 日志](../../tmp/w48/build-HD2ModCli.log)

| 工程 | 原文统计 |
| --- | --- |
| Decryptor.Tests | 已通过! - 失败:     0，通过:     5，已跳过:     0，总计:     5 |
| HD2ModAdaptation.Tests | 已通过! - 失败:     0，通过:   212，已跳过:     0，总计:   212 |
| HD2ModCli.Tests | 失败!  - 失败:     5，通过:   208，已跳过:     0，总计:   213 |
| HD2ModCore.Tests | 失败!  - 失败:     4，通过:  1865，已跳过:     0，总计:  1869 |
| HD2SourceMigration.Tests | 失败!  - 失败:     1，通过:   638，已跳过:     1，总计:   640 |
| HD2SourceModel.Tests | 已通过! - 失败:     0，通过:    72，已跳过:     0，总计:    72 |

合计 3,000 通过、10 失败、1 跳过，共 3,011。CLI 5 项与 Core 4 项为已知部署守卫拦截，Core 原文「请先完全退出游戏再操作 IAS（检测到 Helldivers 2 正在运行）。」迁移 1 项是已知 `Hd2MaterialTemplateTests.EmbeddedTemplatesAreUsedWhenNoSdkDirectoryExists`，仓内 TEMP 让测试命中工作树的 `tools`，预期 `embedded`。自动物理与 IAS 读取专项原文「已通过! - 失败:     0，通过:    45，已跳过:     0，总计:    45」。夹具覆盖裙已有链仍允许独立头发、已有链部分重叠触发跳过、双端胶囊及双向过滤、权重逐原骨接管和量化确定性。 [CLI 测试](../../tmp/w48/test-HD2ModCli.Tests.log) · [Core 测试](../../tmp/w48/test-HD2ModCore.Tests.log) · [迁移测试](../../tmp/w48/test-HD2SourceMigration.Tests.log) · [专项](../../tmp/w48/test-w48-focus.log)

指定 Lua harness 直接执行时 PATH 缺 Lua 5.1。使用 W46 已有 Lupa LuaJIT wrapper 执行同一 harness，原文 `合计 PASS=494 FAIL=0；红=0`。没有安装新工具，Blender 4.3.2 复用旧任务的工作树副本和隔离目录。本轮未启动游戏、管理器或 IAS 图形客户端。 [Lua 回归](../../tmp/w48/lua-regressions.log)

改动留在 `feat/ias-module`，未提交。自动审批以 `blocked by policy` 拒绝递归清理 `tmp/w48/` 内的本轮复制、提取与重放缓存，因此这些工作文件仍在该目录。实测请用 `test/`，测量用 `poses/`。

## 待决

1. **默认值。** 建议继续默认关闭。四个头盔样本和两套金狮均已取得实测包，原生求解和落地封包通过，动态网格仍有需要验收的穿入和拉伸。
2. **头纱置信度与裙子槽位。** 当前两条头纱判定均为需确认，婚纱只补长发。Manuka 裙子需要确认官方 IAS 设备槽及重定向规则。两处都涉及现有规则调整。
3. **旧 Patch 物理与 VPK 真正新增。** 普通 Patch 已有管理器 Lua 物理的 IAS 原生等价迁移仍缺证据。真实 VPK 样本验证了旧链覆盖和官方编译，正向新增仍缺真实资产验收。
4. **实机接触和变形。** 离线姿势使用虚拟消费者绑定。实际运动下的衣料变形与碰撞质量，以及金狮在不同游戏装备组合中的接触需实机核对。

## 派活方验收（2026-11-25）：部分通过

- 方法可信：离线用的是 IAS 1.6.4 自带的原生求解 DLL（官方离线重放接口），不是自编求解器。IAS 身体碰撞需要作者显式声明胶囊，W48 按身体网格生成了 4 个。
- 金狮（FS-37 / SC-15）：目检 7 姿势 × 3 视角，辫子柔顺垂在后背和腿后，基本是用户要的效果；前倾 53 mm 穿入，其余 6 个姿势 ≤5 mm。**可交用户实测**。
- Airi Body：穿入比原件少（50→38 mm），边长 0.94–1.08，可一并实测。
- 婚纱：目检不合格。侧面看长发被揉成一团堆在后脑后方、有碎片，P95 2.19。Manuka 本体 P95 1.92、芙洛伦穿入 12 mm，也不交测。疑似 1.4 rad 大锥角加宽发片多链没有横向约束导致塌缩，下一轮查。
- Manuka 裙子缺部位映射，转不了；功能默认关闭，同意先保持关闭。
- 构建：按工程均 0 警告 0 错误；测试 3000 过，10 项为游戏运行守卫和已知 TEMP 失败。公共 Lua 本批未改。
