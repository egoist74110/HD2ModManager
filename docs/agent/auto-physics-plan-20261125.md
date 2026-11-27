# W37 · 普通 Mod 与求生 VPK 自动补物理规划

> **状态更新（2026-11-27）**：普通 Mod 路线（W39–W47）已因穿模/公共 Lua 复杂度暂停，当前专注「转 IAS 时自动添加物理」（W48–W50）。最新仓库状态、实机待测包与下一步请直接看 [auto-physics-ias-handover-20261127.md](auto-physics-ias-handover-20261127.md)。

基线为 feat/ias-module 的 5869262。证据来自仓库代码、W33/W34 数据、只读 IAS 1.6.4 参考实现和本轮离线原型。

## 1. 开了管理器物理为什么没效果

**管理器开关负责投放 Lua。没有与 rig 匹配的带权节点时，普通护甲不会因此获得物理。**

1. 设置同步到 LuaDeploymentService.PhysicsMode，内置 Lua 总开关影响有效模式。外置模式投放独立 addon，独占模式把物理包接入 boot。这条路径没有读网格、生成骨、拆分权重或改写 SM 的步骤。见 `HD2ModManager/Services/SettingsService.cs:439–475`、`HD2ModCore/Infrastructure/LuaDeploymentService.cs:93–94,444–458,492–508`。
2. 运行时扫描已部署 patch GPU 侧车尾部的容器，按骨名匹配候选 Unit，选出一份 rig，attach 逐链解析节点。Lua 最终写匹配节点的局部旋转。原版骨可作为锚点。没有匹配链时没有「给 hips/spine 自动加摆动」的路径。外置调试 rig 可显式影响选配，查现场还要看它和运行日志。见 `HD2PhysBoneCompat/src/physbone_runtime.lua:546–606,1094–1098,1240–1273,1405–1418,1483–1485`、`physbone_compat.lua:338–410,1894–1932,1963–1994,2750–2768` 和 [嵌入协议第 428–450 行](hd2physbone-embedded-patch-protocol.md)。
3. 引擎原生动画与原生 SM jiggle 继续按资产执行。开关不会改那几根原生动态骨。原生 Unit 可通过 0x20 引用 SM。给玩家 avatar 增骨曾因动画骨数不匹配造成堆损坏。另一次原生 SM 调查做到格式回读，自定义护甲节点能否由原生 SM 驱动仍未证实。见 [原生基线第 150–175、644–674、701–771 行](hd2-native-bone-baseline-20261030.md) 和 [原生 jiggle 调查第 18–45、52–79 行](physbone-native-jiggle-investigation-20261112.md)。

**实测对照。** W37 裙装 Unit 的 BonesRef 和 0x20 都为零，W33 也未检出该 Mod 自带的 rig 或带权额外骨。W33 列出的 7 个非 avatar 节点均不参与蒙皮，其中 1 个未解析名称。本轮按「无自定义变形骨」选择样本。W33 的 249 个 C 桶库节点实际没有可分析的 Unit，不能把它们当作可自动加骨的护甲样本。451 节点中，当前识别口径下「普通护甲/头盔、有带权可动骨、无管理器物理」交集为 0。见 [W33 第 5、26–27、60–67 行](ias-physics-bone-survey-20261125.md) 和 [样本回读](../../tmp/w37/patch-readback.json)。

CLI 的 `source physbone` 提取已有 Source jiggle 事实，`physbone embed-mod` 接已有 VPK 或 rig，`physbone repair-library` 修既有载体。VPK 重建结束会调用嵌入器。见 `HD2ModCli/CliApplication.cs:2225–2269,2319,2387,4326`、`HD2ModCore/Infrastructure/VpkRebuildService.cs:492`、`HD2SourceMigration/VpkConversion/PhysBoneRigSidecar.cs:35–72`。

## 2. 方案 A · 从普通 Mod 的网格增骨

### 2.1 部位识别

统一输入为带原始引用的蒙皮三角面、各 LOD、实际带权骨及 bind。先建立骨架局部坐标与尺度，再按三角形构成连通块。遇 UV 或材质缝，结合法向、空间接近度和权重连续性识别同一表面，保留原顶点和材质 remap 身份。名称可加权。普通 Unit 可能只保留 hash，一材质可跨多个部位，一个部位也可能跨材质。原型的四个 LOD 对应裙装的材质槽 ID 各不相同。见 `UnitMeshModel.cs:87–167`、`UnitMeshReader.cs:238–309,858–908` 及原型回读。

| 部位 | 识别信号 | 主要误判 |
| --- | --- | --- |
| 长发 | head/neck 权重，头皮附近连续根线，离开头颈包络后的窄长自由段，多在头后 | 发帽、头盔或刚性头饰也可能全挂 head |
| 裙摆 | 固定边过腰线，骨盆带权，腰下布片离腿部包络有间隙，腿权重梯度有助区分贴腿与悬垂 | 宽裤、护胫、贴身裙、多层相邻布片 |
| 披风、飘带 | 背、肩、腰或袖口的窄固定边，离体延伸的薄片或长条 | 硬背包、武器套、已有 cape/native cloth |
| 胸部 | 胸骨主权重、胸廓前方曲面和左右锚区 | 硬胸甲、软组织及衣物的静态几何相似，建议需人工确认 |
| 尾巴 | 骶骨或骨盆的窄根，离体连续曲线和细长中心线 | 刚性装饰、武器、天线 |
| 挂件 | 局部小块、窄挂点、自由端质心与固定点分离 | 护肩、纽扣等应保持刚性的组件 |

输出候选带可读原因、覆盖 LOD、已有链与跳过理由。高置信度可作为建议勾选。根或自由端不确定、狭缝不可区分、LOD 不匹配时跳过，列表轻提示、不弹窗。首期优先独立裙摆和长发，其他类别待单独验证。默认勾选等交互决策见「待决」。

### 2.2 骨链来自几何，参数来自谁

用骨架位置和权重梯度圈定固定边，以从固定边出发的网格测地距离找到自由区。窄件沿中心线提取根、转折、末端，宽裙或披风按固定边和自由区的方向分成多个独立候选，避免全裙围绕一个点。按曲率、跨度、网格分辨率和剩余骨槽采样，达到拟合误差门即停。由实际坐标系确定旋转、重力方向与限位轴，确保静止段非零、父闭包完整。末端提供长度和 IAS 关节约束，保持零权重。无法稳健求出位置、方向、节数或对应 LOD 就跳过该部位。

几何可给长度、间隙和限位上界。刚度、阻尼与反弹无法从单张静态网格唯一反推。优先使用作者参数或已有认证数据。可版本化的部位参数策略需用户拍板，缺策略时跳过。参数来源需可回读，禁止把 W37 测试常量推广到未知材质。现有 `build_domain_chains` 的 BODY 路径使用通用夹取，HELMET 角向阻尼使用 `-expm1(-c*dt)`，另有长链策略。建议复用域内加权筛选和链分解，从共同结果传显式物理参数。W34 仅改阻尼 0.56→0.110118，末端最大位移 14.97→36.25 mm。见 `package_model.py:133–240`、`IasPhysicsMigration.cs:169–175` 和 [W34 第 5、43–53 行](ias-vpk-hair-physics-diagnosis-20261125.md)。

### 2.3 权重与写回

- 只从经确认的锚骨权重 w 拨出 a·w，锚保留 (1−a)·w。新骨按邻节的平滑基函数拆分，系数之和为 1。固定边 a=0，自由区缓升，跨材质同一缝统一验证。四槽已满时只在能证明动画误差受控的条件下重排，无法证明则保留顶点。若因此出现硬缝则跳过该部位。按实际编码器归一化，并保留未改顶点原字节。可复用 `ForearmWeightReweight.cs:131–203` 的预算拆分和平滑数学，借 `Retargeter.LegRefit.cs:42–60,118–157` 的按权重和相对高度取样思路。前臂与腿的专用阈值和拟合量不沿用。 `RetargetedMeshBuilder.cs:131–154` 的整理和归一化可借鉴，其中前四权重截断要受原动画误差约束。
- 新骨挂捐赠骨，将其逆 bind 设置为在静止和无物理随锚时等效于捐赠骨的蒙皮变换。生产验收需比较停止模拟时的多种原动画、接缝、LOD 切换和阴影。W37 检查了 FK、顶点和拓扑回读，动画残差和实际引擎姿态未测。
- 在护甲 Unit 的 TransformInfo 末尾增节点，保留原索引、父链、原版骨和 SM。复用 `UnitTransformInfoAppender.cs:38–107`、`VpkPatchAssembler.cs:651–720` 的 append/FK 模式，以及 `ExtraBoneSubset.cs:91–161` 带权骨与祖先闭包。每个 LOD 追加真实索引、逆 bind、材质 fake-index remap 与顶点 Type=6/7。参考 `CanonicalLodBonePaletteCompiler.cs:42–89,146–164` 的共享 BoneInfo 校验与 `CanonicalBoneRebuilder.cs:182–229` 的矩阵约定。
- 每网格骨容量按实际 ABI、每材质 remap、LOD 共享 palette 与目标 Unit 上限共同决定。原型 `vec4_uint8` 可索引 256 个 fake slots，每顶点只有 4 influence。现有 IAS 导入/转出各有全 Unit 256 节点约束，不能把整数范围直接当引擎上限。超限先裁新增骨，仍超限就跳过。 `UnitMeshWriter.cs:18–43,495–570` 支持内联 TransformInfo/BoneInfo 迁移，Composite-backed 的 BoneInfo 扩容路径会抛错。首期明确跳过这类资产；后续需验证依赖归属、共享编辑及分叉包。见 `VpkExtractor.cs:501–526`、`IasStandardConverter.cs:242–247`。
- 原版 patch 作为只读源，派生件按选项、归档和内容哈希发布。同资源 ID 只启用一个版本。重写会遇到隐藏件、材质共享、区块偏移、SM/外部 Composite、 多套体型等依赖。用 `PatchArchiveWriter.cs:24–133,157–202` 更新类型表和 64 B 对齐，检查所有非目标条目的内容，保留 UV、材质和拓扑；成品阶段写容器。派生产物失败时保留原方案，缓存用源哈希与策略版本取键，回滚撤下派生件。见 [尾部容器协议第 452–505 行](hd2physbone-embedded-patch-protocol.md)。

### 2.4 同一部位结果输出两套物理

共同结果应包含稳定部位 ID、消费 Unit/变体/LOD、顶点归属、锚、骨父链、rest、几何末端、碰撞及参数来源。两个输出器各自重新解析实际消费节点。

- **管理器**：将结果映成 `SourceJiggleBoneFact`，按 rig 索引域重编号并同步父索引，链根以真实锚名绑定。经 `PhysBoneSpringRig.Serialize` 写 HD2SRG01 v2，材质和 patch 成品后写单个 HD2PBX01，保留非 rig 记录。按协议核对位置、长度、单位和 flags。见 `PhysBoneContainer.cs:20–112,126–211`、`PhysBoneRigSidecar.cs:35–72` 和 [编写协议第 28–79、112–149 行](physbone-authoring-protocol.md)。
- **IAS**：将同一结果映成 authored skeleton 和 `jiggle_facts.json`，带末端节点，复用域内加权链分解与 `--with-physics`。HELMET 编译实际 Unit 的 profile，BODY 经 `compile_shared_physics_pack` 生成 canonical .hd2phys 和消费映射 .hd2shared。用发布后的 Unit ID、profile 槽与骨架 fingerprint。检查骨、profile、预览和隔离声明一致。普通 Patch 路径目前没有生成 `jiggle_facts.json`，`BuildAuthoringProject` 把 chains 留空，因此只带骨转换也不会生成物理。见 `VpkExtractor.cs:82–111,800–839`、`PatchExtractor.cs:217–241,537–596`、`IasPackagingService.cs:212`、`package_model.py:377–458,475–476`。

## 3. 方案 B · 求生 VPK 在源模型侧补骨

建议在 SourceRetargetPipeline.LoadSource 得到 SourceModelDocument 和 SourceGeometry 后、普通 VPK 与 IAS 分流前做。两方案共用候选分析。源几何还有模型、材质、bodygroup、ValveBiped 锚和完整骨名。先检查是否已有带权但无 jiggle 属性的专用链，经证明属于该部位方可复用。否则在内存追加骨，对装配后几何重新分权，再交现有 retarget、ExtraBoneSubset、VPK rig 或 IAS 导出器处理。Source 文档与几何同时更新，父索引、坐标单位、LOD 和变体相符。无需重编 MDL 或改原 VPK。见 SourceRetargetPipeline.cs:27–47、SourceModel.cs:92–105,132–212,229–238、SourceModelInspector.cs:200–224、Retargeter.JiggleBones.cs:25–38。

| 方案 | 推荐范围 | 好处 | 风险 |
| --- | --- | --- | --- |
| A · HD2 网格侧 | 普通 Mod，或只有已转换 patch 的输入 | 不依赖源格式，可增骨并派生 patch，同一结果生成 Lua 或 IAS 配套 | 丢失源语义，需核对动画、变体和 patch 依赖 |
| B · VPK 源侧 | 有源 VPK 的新导入、重建或转 IAS | 部位语义丰富，复用两条 jiggle 流水线 | 按变体检查重定向、LOD 和权重预算，确认新骨仍带权 |

**实测库存。** W33 的 14 个角色 VPK 均有 physbone。W37 枚举库中全部 23 个 VPK 的 MDL，再指定 model stem 读 MDL/VVD/VTX。9 个包无 MDL，33 个模型可读，0 个读失败。22 个模型有 jigglebone。其余 11 个全是 models/weapons/arms/ 第一人称手臂。例如 2827787187.vpk 的 v_arms_mechanic_new.mdl 有 3,322 顶点、0 jiggle，同包角色主体有 jiggle。库中没有找到零 jiggle 的角色主体 VPK。需补一个真实样本。可以在已有包的内存副本删除指定部位的 jiggle 定义并将其权重收回锚骨，作为合成对照。 [逐模型清单](../../tmp/w37/vpk-survey.json)

## 4. 部位级不重复

**结论：部位级在格式与选择机制上可行。** 同一 Unit 的旧链与新链可合进同一输出，条件是写入节点、带权顶点和动态祖先的影响范围独立。离线已验证 Lua 选择与 IAS 文件约束。还需实机验证碰撞、接缝和调度预算。某件无法判定原有覆盖或无法合并载体时跳过该件。若实机证实独立链仍互相干扰，则按该组合退回整 Mod 级。当前没有证据支持全局退回。

### 4.1 判断已有覆盖

1. **普通 Mod**。按最终生效的 patch 和选项查 GPU footer 与 rig 旁车，对记录名和哈希按 Lua 语义解析到 Unit 节点。保护已驱动节点和所有受其变换影响的后代。按材质和 LOD 解析「顶点正权重 → fake remap → palette 真索引 → TransformInfo」，再求各部位覆盖。原生 SM jiggle、cloth、带动画独立网格列为已覆盖或未知。额外骨与「抖动」标签只作线索。现有 SectionalPhysBoneRig.cs:20–87 可读 rig 骨哈希和检查丢骨。
2. **VPK**。用 JiggleFacts 的源节点、父关系及各变体、LOD 的几何正权重求交。无权重的中间骨仍可能经后代驱动网格。保留作者链的节点、参数和权重。见 SourceModelInspector.cs:144–153,200–224、ExtraBoneSubset.cs:118–161。
3. **IAS**。从最终发布 profile 读 .hd2phys，区分 root_swing、固定 driver 和模拟关节。BODY 通过 .hd2shared 将 canonical 槽映射到实际消费 Unit，并交验可写节点，再定位顶点。见官方 Generator/runtime/companion/library_catalog.py:26–86 和 [W34 第 43–53 行](ias-vpk-hair-physics-diagnosis-20261125.md)。
4. 同一顶点带不同链的正权重，会混合两个姿态结果。保护其缝上副本、LOD 对应、动态祖先、碰撞或链接边界。允许共享纯跟随的原版静态锚。覆盖缺证、同名多解、父关系或跨材质作用域不清时跳过受影响部位。无法界定范围则跳过该 Mod。

### 4.2 合并策略与离线证据

- **Lua 一份 rig 可含多链，同一 Unit 只选一份。** M.build_chains 按父索引建森林，M.select_rig 排序只返回首选，runtime 给其 attach。两份载体并列会丢掉其中一份的链。按节点身份合并，重排记录索引并同步父索引，保留旧参数、覆盖、顺序和非 rig 记录。验证名称/哈希冲突、动态祖先与其他 Unit 部分命中不会导致写错。PhysBoneCarrier.CarryFromAnyAsync 负责携带既有容器，结构化并集需单独实现。见 physbone_compat.lua:444–518,1894–1932、physbone_runtime.lua:1240–1265,1483、PhysBoneCarrier.cs:283–307。实测 LuaJIT 用真实原型 rig 和模拟旧链，在同一假 Unit 上分存时只选中 1 骨，合并后选中 2 骨并解析为 2 条独立链。 [Lua 回读](../../tmp/w37/lua-readback.json)
- **IAS 合成一个目标配置。** HELMET 按 Unit profile，BODY 按 canonical 域与消费者映射。一个配置容纳多链。编译器约束模拟关节独占，固定 driver 与模拟骨集合互斥。合并链、碰撞、mask 和链接后重编，不在同一 Unit 堆叠多个配置。见 format_v1.py:478–570,840–903、package_model.py:377–458。实测两个独立链同文件编译并回读；同模拟骨被拒绝，错误为「模拟骨骼属于另一条骨链」。 [IAS 回读](../../tmp/w37/ias-readback.json)

## 5. IAS 与普通 Mod 的物理归属

| 路径 | 现状证据 | 实施目标 |
| --- | --- | --- |
| 已有管理器物理的普通 Mod → IAS | PatchEntryPayloadReader.cs:8–14 读 entry GPU 范围，尾部 HD2PBX01 超出该范围。PatchExtractor.cs:217–241,596 写几何与骨架，目前缺链转换。package_model.py:119–129,377–458 重编码后从 IAS 数据生成配套。 | 读原 rig 作为作者事实，与新增部位并集后只输出 IAS 原生配置。发行扫描无 Lua、HD2PBX01 或管理器 rig。旧链若无法安全迁移，报告并跳过该增强。 |
| IAS → 普通 Mod | IasStandardConverter.cs:54–73,203–249,436–447 读 .hd2phys 与 shared consumer，保留带权链，追加骨，把转换后的参数嵌到普通 patch 的 HD2PBX01。 | 仅由管理器 Lua 驱动，成品无 .hd2phys、.hd2shared 或 IAS 注册。用转换时保留的链证明该部位已覆盖。 |

上述归属按产物隔离。运行时混装另验。同一资源若被双方投放，或普通 rig 与 IAS 场景节点同名，Lua 的名称匹配和部分命中可能选错。当前没有全局互斥证据。新增名用稳定源身份、部位与序号生成，落实已有归档冲突检查。用混装配置验证同一物理目标每帧只有一个 writer，覆盖部分命中、换甲、重生、卸载和另一个普通 Mod 的物理仍可用。若需要修改公共 Lua 的 ownership 规则，先列待决。官方 IAS 运行链路见 [W34 第 43–53 行](ias-vpk-hair-physics-diagnosis-20261125.md)。

## 6. 原型与读回

样本取自 W33 普通 B 桶。库目录为「VRC Manuka 【TwinkleSpica】替换RS-89-裙子」，选项为「裙子」。输入 patch 为 9ba626afa44a3aa3.patch_0，Unit 为 70e7fbb31e1d0b37。含 114 个节点、4 个蒙皮 LOD 和一份索引为 −1 的网格。原 Unit 无 Composite 引用。本轮基于实际三角面与相同空间点建连通块，按骨盆到两膝的轴，由穿过骨盆高度且膝以上的连通块排序。LOD0 选出 6,061 顶点的部位，其中 3,896 个在骨盆以下且骨盆有正权重。由投影高低分位均值得到约 0.211 m 的中心线，分成一节带权根与一个无权重末端。向自由端通过 smoothstep 取骨盆权重的一部分。共享材质边界和四槽已满的顶点保留。改写顶点量化到 1/2048 的刻度，再以原格式 half 编码。

| LOD | 裙摆材质槽 ID | 改写顶点数 | Palette 前→后 | 改写顶点权重和最大误差 |
| --- | --- | ---: | ---: | ---: |
| 0 | 9f45705b | 3,654 | 52→53 | 0 |
| 1 | 7eba71d9 | 2,392 | 52→53 | 0 |
| 2 | 05cc9909 | 584 | 52→53 | 0 |
| 3 | 13d28035 | 584 | 52→53 | 0 |

PatchTocScanner、PatchEntryPayloadReader 与 UnitMeshReader 回读 114→116 节点，7,214 个改写顶点，全部拓扑相同且顶点字节与预期一致。未改顶点保留原误差，最大 0.001220703125。新增 FK 校验通过。72 B 版式、1 类型、1 条 Unit 和 1 个非空 GPU 段的 64 B 对齐通过，GPU 偏移为 0。单条目样本无法覆盖多个载荷之间的非零对齐，生产验收加多条目用例。

| 产物 | 读回结果 |
| --- | --- |
| [带新骨 patch 与 GPU 侧车](../../tmp/w37/patch/) | 主包 35,800 B，GPU 侧车 4,226,216 B。 [明细](../../tmp/w37/patch-readback.json) |
| [physbone-rig.bin](../../tmp/w37/physbone-rig.bin) | HD2SRG01 v2，214 B，1 根物理骨、父名 hips。C# 载体回读与实际 Lua footer、容器及 rig 解析均通过。 [Lua 实测](../../tmp/w37/lua-readback.json) |
| [skirt.hd2phys](../../tmp/w37/skirt.hd2phys) | 528 B，1 链、2 关节。直接调用 build_domain_chains 和仓库 format_v1.build/parse。 [IAS 明细](../../tmp/w37/ias-readback.json) |
| [VPK 逐模型扫描](../../tmp/w37/vpk-survey.json) | 23 包、33 个可读 MDL，0 个读失败。保留无模型包记录 |
| [入口](../../tmp/w37/Program.cs)、[增骨与读回](../../tmp/w37/PhysicsPrototype.cs)、[项目](../../tmp/w37/Prototype.csproj)、[IAS 探针](../../tmp/w37/ias_probe.py)、[Lua 探针](../../tmp/w37/lua_probe.py) | 一次性工具。C# 引用已有 CLI Debug DLL，Python 使用已有解释器、Lupa 2.8 和只读 IAS SDK。 [构建日志](../../tmp/w37/build.log) |

**离线边界。** IAS 产物使用独立的示范 profile 槽位和原 patch Unit ID。当前没有生成可安装的配套、实际域 fingerprint 或发布后的槽位。普通 Mod 原型虽可读回，也未做原动画回放、碰撞、实机加载、换装或同一真实 Unit 的旧链加新链演示。原型的 LOD 匹配是对四个 LOD 分别用同一规则挑候选，仅在该样本上成立。满槽顶点未重排。原型采用单节中心线，只验证一种短裙近似，长链与多片裙的平滑过渡属于生产验证。

复跑从仓库根执行。将 DOTNET_CLI_HOME、TEMP 和 TMP 指向本任务目录，设置 DOTNET_GENERATE_ASPNET_CERTIFICATE=false，禁用首次运行证书生成。使用 dotnet build tmp/w37/Prototype.csproj -c Debug -nodeReuse:false -m:8 -p:NuGetAudit=false。调用构建后的 Prototype.exe，vpk 参数为库 mods 路径及输出 JSON，patch 参数为上述输入 patch 和 tmp/w37。随后用 python -B -X utf8 运行 ias_probe.py 与 lua_probe.py。工具将 patch 写入指定输出目录。

## 7. 分阶段计划

规模是单人粗估，包含各阶段的验证。共用路径和行为变更以待决通过为前提。

| 阶段 | 拟改文件 | 验收标准 | 主要风险与预估 |
| --- | --- | --- | --- |
| 1 · 只读分析 | 新增 HD2SourceMigration/AutoPhysics/PartAnalysis.cs、PhysicsCoverage.cs，以及同名测试。按需要封装 SectionalPhysBoneRig 的读取 | 用户可以看到候选、证据和拒绝原因。每个 LOD 的既有链顶点覆盖一致。用有裙/无裙、有头发/盔壳及同 Unit 混合夹具核对正负例 | 身体布片近似、原生覆盖难解。中型，约 3–5 人日 |
| 2 · 普通派生 patch | 新增同目录 GeometryChainBuilder.cs、AutoSkinWeights.cs、PatchAutoPhysics.cs，接 UnitTransformInfoAppender、UnitMeshWriter 和 PatchArchiveWriter。若需迁移公共 palette 再改 CanonicalLodBonePaletteCompiler.cs | 同源且同策略重复生成字节稳定。覆盖多条目、4 LOD、零误差量化或按 ABI 的容差；未改内容严格比较；原动画残差与接缝验收；不支持的 Unit 留原版 | Composite、4 槽耗尽、接缝、层间穿插。中到大型，约 4–7 人日 |
| 3 · 管理器 Lua 产物 | 新增同目录 PhysBoneRigMerge.cs，由 VpkConversion/PhysBoneRigSidecar.cs、PhysBoneContainerEmbedder.cs 的成品接口消费；接现有合成/部署入口，入口选定后确定 ModCompileService 或对应库服务 | 单 Unit 分存不能通过、合并后旧链数和参数保持且新增链可挂；禁物理与撤派生复原。现有 Lua harness、旧 Mod 与多人预算无回归 | rig 部分命中及载体被覆盖。中型，约 2–4 人日 |
| 4 · IAS 与 VPK 源侧 | PatchExtractor.cs、IasPackagingService.cs、Scripts/package_model.py 接共同结果；新增 SourceAutoPhysics.cs，并在 SourceRetargetPipeline.cs / VpkExtractor.cs 入口接入。IasStandardConverter.cs 做反向成品归属校验 | 同部位事实一边成 Lua，一边成 IAS。官方 Generator 与 native reader 验证 BODY、HELMET 的槽位、指纹和所有权。零 jiggle 真样本与已有头发链另补裙摆通过；无法迁移的链被明确报告 | 源变体、共享 BODY 映射、阻尼差异。中到大型，约 5–8 人日 |
| 5 · 入口与混装验收 | 选定库页或 IAS 页后接 HD2ModManager/ViewModels 中相应 VM 与对应 XAML；仅在证实必要时改公共 Lua 归属规则 | 可查看、勾选、重新生成和撤销。跳过原因只在列表。两个方向的发行件只含目标方案，同一目标实机单写入并能在换装、复活时恢复 | 并发、同名和发布覆盖。中型，约 3–5 人日 |

生产开发各阶段须通过 Debug 构建 0 警告 0 错误和相关用例。涉及提交时跑全量测试，涉及 Lua 行为时跑仓库 Lua 回归。阶段 2 到 5 需另批实机验收。

## 8. 写死项清单

**生产目标是零个逐 Mod 的硬编码。** 不内置 Mod 名、Unit ID、材质 hash、世界轴、固定部位范围、固定节数、复制来的物理参数或单款 LOD 序。骨架语义来自目标骨架/bind 和既有映射。格式 ABI 的字段、对齐、编码容量、身份命名契约和既有最多 256 节点边界是可验证格式约束。几何统计或验证阈值应按模型单位与采样误差定义。经批准的物理策略只能由可版本化数据提供，并记录来源。

**原型写死项。** 样本输入由命令指定。代码中有 hips/l_knee/r_knee 和短裙语义、选择 LOD0 作参考、根和末端分位 10%/90%、单段跨度按大腿长、最多三节、最多转移一半权重、仅 vec4_half 与 vec4_uint8、w37 命名前缀、固定封装长度/步长，以及用于格式验证的刚度 100、阻尼 7、tipMass 1、20° 限位和旧 BODY IAS 编译经验系数。现成读取格式与测试常量用途不同。前者可复用，后者不可用于未知材料。多节时原型按区间选单个骨，生产版换连续权重基函数。原型也没有运行旧链覆盖检查，只按已核过的无物理样本执行。

## 9. 待决

- **入口和默认行为。** 建议库页对普通 Mod 提供显式「补物理」并可撤销，VPK 导入和 IAS 转换提供各自选项。是否默认开，需要决定。只打开现有全局物理设置是否触发补骨也需要批准，涉及改变普通 Mod 的既有行为。
- **人工选部位。** 建议初期显示高置信度候选供勾选，胸部始终明确确认，低置信度轻提示并跳过。是否允许高置信度自动运行。
- **参数来源。** 是否批准经样本回放验证、由外部数据提供的部位策略。仍要求完全由模型直接提供的参数，缺失就跳过。
- **共用路径与回退。** 是否允许修改同一 Unit 的 rig 合并和公共 Lua 归属校验。先保证有离线互斥证据，再用真实同 Unit 的两链、碰撞及混装走实机验收。出现已证实干扰时，报受影响的部位和日志，再按整件跳过。
- **样本与实机。** 零 jiggle 角色主体 VPK 尚缺。普通原型的实际动画/LOD 接缝、IAS 官方 Generator 生成安装包、混装写入归属仍待验收。优先取得一件带裙或长发的真实 VPK 和一件确有混合链的真实 Mod。

## 10. 本轮验证范围

问题 1 到 5 均完成源码与离线口径调查。原型完成样本筛选、几何识别、骨链、权重拆分、patch 回读、两套格式回读。游戏内行为和发行 IAS 配套未验证。本轮只构建原型，原文为「0 个警告」「0 个错误」。仓库 Debug 全构建、全量 dotnet test 和全量 Lua 回归未运行。Lua 只跑与原型和双链选择直接相关的探针。未安装开发工具。首次 SDK 初始化打印开发证书提示，随后证书库只读核对可见的 CN=localhost 证书于 2026-07-29 生效，没有发现新增证书。后续显式关闭生成。真实游戏/Mod 库与 IAS Release 组件只读。未启动游戏、管理器或 IAS 客户端，未提交、切分支或推送。进场已有未跟踪 .serena/，保留原状态。

工作树收尾核对中，Git 无已跟踪差异，新增报告以未跟踪文件保留。环境策略拒绝递归清理本轮原型的 .NET 构建目录，相关 bin/、obj/、.dotnet/、NuGetScratch 和 SDK 临时目录仍局限在已忽略的 tmp/w37。
