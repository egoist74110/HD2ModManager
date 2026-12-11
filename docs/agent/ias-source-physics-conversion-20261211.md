# 源模型转 IAS 的物理识别与转换

2026-12-11 · 调研与技术设计 · 初始仓库基线 `4d60452`

PMX 已接入作者的刚体碰撞和关节限位，并用 IAS 2.0.6 验证了裙摆阻尼。源模型首次打包保留完整骨架，只有官方编译确认超出骨骼预算才触发共享规则。 [PMX 作者物理](ias-author-physics-pmx-plan-20261211.md) · [裙摆阻尼回归](ias-pmx-skirt-damping-20261211.md) · [骨骼超限处理](ias-shared-bone-budget-20261211.md)

## 结论与范围

先完整读取作者的物理，再按最终 Unit 的骨架与蒙皮映射到 IAS，最后回读成品并验证运动。Source JiggleBone、VRM SpringBone 与 VRChat PhysBone 需要分别保留自己的参数语义。PMX 还要保留刚体和关节图，才能分清沿发辫或裙摆往下的链，以及连接相邻链的约束。源数据越早压成通用弹簧参数，越难恢复这些关系。

覆盖当前入口遇到的求生 VPK、GMod GMA／VPK／散装插件、模之屋 PMX、VRM 0.x／1.0、VRChat Unity 包和 ZIP、独立 FBX、静态 GLB 与 Unity 包里的蒙皮 GLB。已有 IAS 包和普通补丁另列。以下将文件中直接读到的**实测数据**、公开源码中的**参考实现**、待验证的**转换规则**分别说明。[源格式分流](../../HD2SourceModel/SourceAssetArchive.cs) · [IAS 打包入口](../../HD2SourceMigration/IasPackaging/IasPackagingService.cs) · [CLI 输入及归档选择](../../HD2ModCli/CliIasPackaging.cs)

## 1. IAS 的物理实现

| 能力 | 已核实的行为与目标约束 |
| --- | --- |
| 绑定 | `HD2PHY1 v1` 将有序链绑定到 Unit、骨架指纹和骨槽位。链首可固定在动画驱动骨上，也可以开启根摆动。无网格权重的末端可用来定义最后一段方向。 |
| 运动 | 对 IAS 1.6.4 原生求解的离线验证显示，求解器采样动画姿态，按 `fixed_dt` 推进惯性、回拉、重力和长度约束，再插值得到当帧姿态。阻尼是每固定步的衰减。游戏侧的 Lua 负责读取动画姿态、调用原生求解和写回。 |
| 限位 | 能表达无约束、圆锥、铰链、球面限位及其参考方向或参考系。转换时要把局部轴和挂点一起变换。 |
| 接触和布料 | 支持球、胶囊、平面、碰撞过滤和链间耦合。布条约束 `STRIP` 要求两条链的模拟节点数相等。动态碰撞体和双端胶囊各有绑定限制。 |
| 分件 | 头盔按 Unit 绑定，身体通过 canonical 物理和 consumer 映射共享。使用某条链的 Unit 需要保留整条链的依赖。Unit 的 256 骨槽预算包含模拟骨、驱动骨与必要的末端。 |
| 2.0 成品 | 当前先打 IAS 主包和配套包，再交给官方 2.0 转换器。本仓库曾在 2.0.3 的 Milfy 成品中回读到私有 Unit 骨架和对应的物理 Lua 资源。复杂约束在 2.0.3 的游戏轨迹需用最终成品另测。 |

依据见 [HD2PHY1 格式校验器](../../HD2SourceMigration/IasPackaging/Scripts/ias_physics/format_v1.py)、[IAS 1.x 调用链](ias-runtime-study-20261123.md)、[原生求解对照](ias-whole-body-retarget-plan-20261123.md)、[共享骨依赖修复](ias-canonical-physics-fix-20261208.md) 和 [2.0.3 成品回读](../../HD2ModCore.Tests/IasOfficialUpdateRegression.cs#L262-L287)。

### 现有产物与换算对照

- 本机 Third Divine v1.0.1 配套包回读为头盔 **12 条链、41 个关节记录**，身体 **16 条链、44 个关节记录**，两域均为 **0 个碰撞体、0 个链间约束**。关节记录包括驱动和末端，和源物理骨数量口径不同。样本位于 `tmp/third-divine-v101-ias-verify/IAS_Companion.hd2irpack.zip`。
- 把角阻尼为 7 的同一条输入链送入当前 `build_domain_chains`，60 Hz 时头盔每步阻尼为 **0.110118**，身体为 **0.56**，连续衰减等效值分别为 **7/s** 和 **49.259/s**。120 Hz 时身体上升到 **98.518/s**，头盔维持 **7/s**。这是统一头身换算的直接依据。历史布莱默顿实包也做过原生 A/B。[当前换算](../../HD2SourceMigration/IasPackaging/Scripts/package_model.py#L193-L240) · [历史原生 A/B](ias-vpk-hair-physics-diagnosis-20261125.md)

## 2. 批量读取与绑定流程

1. **定位模型。** 索引归档，用选中的角色模型及其实际用到的预制体、网格和材质变体作为审计范围。多个角色分别盘点，转换按已选条目执行。Source 材质分包时仍以实际玩家 `.mdl` 为物理来源。
2. **保留源数据。** 记录格式、版本、稳定索引或对象引用、骨架层级、原始物理参数、约束和碰撞过滤。PMX 保留刚体图与关节图，Unity 保留 prefab 依赖和覆盖。动画曲线、蒙皮和显式物理分开记录。
3. **绑定最终网格。** 按源索引或对象引用映射到最终 Unit、骨槽位和权重。保留带权模拟骨，也保留驱动祖先、末端、碰撞骨和跨链约束需要的依赖。同名骨用引用、层级路径与蒙皮区分。
4. **编译与报告。** 统一尺度、坐标系和参考姿势，记录每个部件保留、近似或省略的源能力。编译前校验完整链、碰撞过滤及骨槽位预算。分别给出源文件未声明、作者依赖缺失、已识别但尚未解析、以及已读取但 IAS 缺对应能力的状态。只有自动生成的物理要显式标注来源。
5. **回读并回放。** 先核对配套包，再核对官方 2.0 最终补丁的骨、权重、物理和装备路由。用相同输入动作对照源与 IAS 求解。当前 `ias review` 主要检查已识别骨名，遗漏整类源数据时可能仍显示通过。[现有评审指标](../../HD2ModCli/Regression/RegressionIasPhysics.cs#L60-L89) · [现有自动补链入口](../../HD2SourceMigration/IasPackaging/IasPackagingService.cs#L160-L174)

## 3. 各格式怎么识别与转换

### 3.1 求生之路 VPK

**读取。** 定位实际使用的 `.mdl`、`.vvd`、`.vtx`。`.mdl` 的骨表及 JiggleBone 过程记录给出父骨、末端长度、柔性标志、轴向弹簧、角度和阻尼。用网格权重定位受影响部件。Urara Zoey 实测 **21 根** JiggleBone，模型与两个材质 VPK 分开存放。[本仓库 MDL 读取](../../HD2SourceModel/SourceModelReader.cs#L633) · [Valve MDL 结构](https://github.com/ValveSoftware/source-sdk-2013/blob/80092f45d567dd680e798f1f9245e719f5fe2155/src/public/studio.h)

**转换。** 利用源父骨、末端与绑定轴建链。圆锥角等能对应的约束保留语义，独立 yaw／pitch 区间用源动作衡量近似误差。连续角阻尼 `c` 的初值用 `1 - exp(-c × fixed_dt)`，头身采用相同时间定义。Valve 将 `tipMass` 用在向下加速度上，需核对单位。底座平移弹簧、摩擦反弹和 `boing` 的缩放行为单列。[Valve 求解实现](https://github.com/ValveSoftware/source-sdk-2013/blob/80092f45d567dd680e798f1f9245e719f5fe2155/src/public/jigglebones.cpp#L148-L170) · [平移与回弹](https://github.com/ValveSoftware/source-sdk-2013/blob/80092f45d567dd680e798f1f9245e719f5fe2155/src/public/jigglebones.cpp#L477-L649)

### 3.2 GMod GMA、VPK 与散装插件

**读取。** 用插件的玩家模型登记和实际蒙皮确认角色，区分 NPC、手模、道具和 bodygroup 变体。GMA、VPK 和散装目录里的 Source MDL 共用同一读取规则。Miku Classic 实测 **54 根** JiggleBone，**40 根有 pitch 限制、3 根有 yaw 限制**，标志可以重叠。Nanachi 实测 **0 根**，可做无声明对照。[玩家模型定位](../../HD2SourceModel/GmodPlayerModel.cs) · [GMod 归档读取](../../HD2SourceModel/GmodAddonArchive.cs) · [现有样本转换记录](ias-source-models-final-report-20261208.md)

**转换。** 沿用求生的链与参数适配。含头发、裙摆和尾巴的角色，根据最终部件权重决定哪条链进入头盔，哪条进入身体共享域。只给实际消费者补整链和末端。源模型没有对应的身体碰撞声明时，额外的 IAS 身体碰撞体标为生成项。[共享物理修复](ias-canonical-physics-fix-20261208.md)

### 3.3 模之屋 PMX 2.0／2.1

**读取。** 按选中的包内条目和 PMX 头部的索引宽度读骨、刚体、关节，另识别 2.1 的软体声明。刚体保留绑定骨、模式、形状、静止变换、质量、线／角阻尼和碰撞组。关节通过两个刚体索引连接，保存参考系、平移与角度范围、各轴弹簧系数。先建刚体图，再关联骨架，保留同骨多刚体、无绑定骨、固定碰撞体和跨骨连接。Saba 的读取和 Bullet 六自由度约束实现可核对源字段语义。[Saba 读取](https://github.com/benikabocha/saba/blob/29b8efa8b31c8e746f9a88020fb0ad9dcdcf3332/src/Saba/Model/MMD/PMXFile.cpp#L583-L654) · [球、盒与胶囊](https://github.com/benikabocha/saba/blob/29b8efa8b31c8e746f9a88020fb0ad9dcdcf3332/src/Saba/Model/MMD/MMDPhysics.cpp#L512-L620) · [六自由度约束](https://github.com/benikabocha/saba/blob/29b8efa8b31c8e746f9a88020fb0ad9dcdcf3332/src/Saba/Model/MMD/MMDPhysics.cpp#L827-L910)

当前项目会将头、臂等附件下满足条件的直接父子关节近似成 JiggleBone。“跨父子记录”取两端关联有效骨、至少一端为动态刚体，且两骨互非直接父子的关节。该计数含同骨多刚体等情况，实际横向边仍需空间和挂点证据。CLI 骨数与原始刚体数量采用不同口径。[当前 PMX 解析](../../HD2SourceModel/PmxReader.Physics.cs)

IAS V2.0.6 已对照人形 PMX 的身体碰撞和裙摆横向连接。试验分别回读 SP 面灵气、赤溟的成品，并定位春田泳衣和米什缇 01 的单部件骨表上限。 [人形 PMX 试验和急停对照](pmx-ias-contact-and-strip-replay-20261211.md)

| 本机样本 | 刚体 | 动态刚体 | 关节 | 跨父子记录 | 盒体 | CLI 已识别物理骨 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 洛天依校服 | 65 | 24 | 26 | 2 | 2 | 18 |
| 艾尔妲 RaceQueen | 49 | 47 | 47 | 2 | 0 | 45 |
| 卡提希娅旗袍 | 625 | 598 | 915 | 314 | 338 | 221 |
| 吟霖 | 233 | 219 | 346 | 128 | 154 | 55 |
| 面灵气白衣 | 340 | 319 | 499 | 180 | 102 | 未取得 |
| 面灵气黑衣 | 388 | 368 | 828 | 365 | 201 | 未取得 |
| 未响酒意 | 364 | 343 | 535 | 192 | 192 | 141 |
| 缄默德克萨斯 | 424 | 400 | 543 | 141 | 166 | 249 |
| 小修女荧荧（文件名） | 620 | 562 | 984 | 424 | 442 | 106 |

样本来自 `D:/HD2Samples/samples.local.json`。白衣、黑衣按两个明确的包内条目回读原始计数。`source inspect` 在应用模型选择参数前就打开 PMX 包，遇到两个候选会退出，因此这两行没有 CLI 骨数。玉露 RAR 未纳入 ZIP 内 PMX 盘点。9 个样本都有动态刚体，7 个至少有 100 条跨父子记录，8 个有盒体。[CLI 检查的打开顺序](../../HD2SourceModel/SourceModelInspector.cs#L129-L141)

**转换。**

1. 有自然父子链时，优先由骨架、关节和权重共同确认纵向路径。平铺或扇形裙摆根据作者关节、相对挂点的方向和空间间距恢复纵向链。先在物理候选结构上做连接，保留源骨架。记录环、冲突、同骨多刚体和模糊分支。
2. 保留由作者关节支撑的候选横向连接。能确认相邻链、同层节点及等长节序时测试 IAS `STRIP`。参差链、分叉、斜连和多层衣物分别验证普通链间耦合或近似。节点超限按最终 Unit 重算，量测缩减后保留了哪些权重、支撑链和碰撞依赖。
3. 身体随动的球和胶囊优先作为碰撞候选。盒体试用球／胶囊代理并量测接触误差。保留作者的排除关系，明确 PMX 排除掩码与 IAS 允许掩码的方向。平移限位、任意刚体扭转、质量与软体各自列出近似或缺失，避免被一个刚度值覆盖。

**VRMify 的参考价值。** `_link_flat_bones` 通过刚体关节和方向恢复同父骨平铺组的纵向链，`_discover_chains` 处理分叉，测试覆盖平铺、混合链与裙边分叉。它还统计 VRM 表达不了的横向关节并报告省略。IAS 能描述符合条件的横向约束，所以直接从 PMX 保留这些边再验证。VRMify 为 GPL-3.0，此处引用其识别、可视化和回归方法，没有引入代码依赖。[平铺链与分叉](https://github.com/JiGuang283/VRMify/blob/aacd87b96c48be880193608fbd031b5abf7d6c62/convert/vrmconv/springbone.py#L466-L593) · [横向关节统计](https://github.com/JiGuang283/VRMify/blob/aacd87b96c48be880193608fbd031b5abf7d6c62/convert/vrmconv/springbone.py#L776-L820) · [回归测试](https://github.com/JiGuang283/VRMify/blob/aacd87b96c48be880193608fbd031b5abf7d6c62/tests/test_springbone.py#L58-L196) · [许可证](https://github.com/JiGuang283/VRMify/blob/aacd87b96c48be880193608fbd031b5abf7d6c62/LICENSE)

### 3.4 VRM 0.x 与 VRM 1.0

**读取。** 解析 GLB JSON。0.x 读 `extensions.VRM.secondaryAnimation` 的弹簧组、根节点数组、中心、组级参数和球碰撞，沿子骨恢复分支。1.0 读 `extensions.VRMC_springBone` 的节点序列、逐关节参数、中心、碰撞组与球／胶囊。1.0 链的末节点只定义上一段的末端。识别限位与扩展碰撞体声明。当前仓库只读 VRM 是否声明弹簧骨，具体数据未交给 IAS。[本仓库 VRM 探测](../../HD2SourceModel/AvatarHumanoid.cs#L49-L58) · [VRM 0.x Schema](https://github.com/vrm-c/vrm-specification/blob/94e82dd346fa6cf0337c4421728640e5252dd38e/specification/0.0/schema/vrm.secondaryanimation.schema.json) · [VRM 1.0 格式与算法](https://github.com/vrm-c/vrm-specification/blob/94e82dd346fa6cf0337c4421728640e5252dd38e/specification/VRMC_springBone-1.0/README.md) · [限位扩展](https://github.com/vrm-c/vrm-specification/tree/94e82dd346fa6cf0337c4421728640e5252dd38e/specification/VRMC_springBone_limit-1.0)

| 样本 | 源文件回读 |
| --- | --- |
| [UniVRM Alicia 0.51](https://github.com/vrm-c/UniVRM/blob/0c9d3359e661af860938ec250eec79a0ac92df46/Tests/Models/Alicia_vrm-0.51/AliciaSolid_vrm-0.51.vrm) | VRM 0.x，3 个弹簧组、18 个根节点引用、6 个碰撞组、14 个球。 |
| [VRM Consortium Seed-san](https://github.com/vrm-c/vrm-specification/blob/94e82dd346fa6cf0337c4421728640e5252dd38e/samples/Seed-san/vrm/Seed-san.vrm) | VRM 1.0，9 条链、28 个关节记录、8 条链声明中心，8 个碰撞体（7 胶囊、1 球）、2 个碰撞组。 |
| [VRM1 Constraint Twist Sample](https://github.com/vrm-c/vrm-specification/blob/94e82dd346fa6cf0337c4421728640e5252dd38e/samples/VRM1_Constraint_Twist_Sample/vrm/VRM1_Constraint_Twist_Sample.vrm) | VRM 1.0，22 条链、79 个关节记录、13 个碰撞体（7 胶囊、6 球）、12 个碰撞组。 |
| 本机 Noachis | `Noachis.vrm` 未读到两版的弹簧链或碰撞组。 |

**转换。** 按节点索引绑定，保留链、重力方向、碰撞体局部坐标、半径与碰撞过滤。中心空间会改变角色平移对链的影响，先做同输入对照。IAS 的重力是链级字段，逐关节重力不一致时需近似或评估分链，阻尼和刚度可先匹配逐关节倍率。以 UniVRM 和 IAS 播放同一段静止、平移、转身和急停，拟合回弹与衰减。[UniVRM 0.x 运行时](https://github.com/vrm-c/UniVRM/blob/0c9d3359e661af860938ec250eec79a0ac92df46/Packages/VRM/Runtime/SpringBone/VRMSpringBone.cs) · [IAS 链与关节字段](../../HD2SourceMigration/IasConversion/IasPhysicsReader.cs#L7-L48)

### 3.5 VRChat Unity 包与包含预制体的 ZIP

**读取。** 用 gzip tar 的 GUID、`pathname`、`asset`、`asset.meta` 索引 Unity 包。选定 avatar，按 `GUID + fileID` 解析 `.prefab`、`.unity`、嵌套 prefab、变体覆盖和 FBX 节点。通过已核实的脚本引用或 SDK 类型识别 `VRCPhysBone` 和 `VRCPhysBoneCollider`。保留启用状态、根、忽略节点、分支策略、虚拟末端、曲线和显式碰撞引用。文本预制体可离线解析，二进制、缺基底 prefab 或依赖构建时插件的包应记录具体缺口。可用已具备项目的 Unity SDK 导出实际组件清单作对照。[本仓库 Unity 包索引](../../HD2SourceModel/AvatarPackage.cs#L84-L121) · [Unity 预制体与覆盖](https://docs.unity.com/en-us/engine/6000.3/manual/working-with-scenes/text-scene-format/yaml-prefab-serialization) · [VRChat PhysBones 文档](https://creators.vrchat.com/common-components/physbones/)

**参考与转换。** PhysBone2SpringBone 用 SDK 类型解析启用组件及初始化后的受控骨，处理 First／Average 分支、虚拟端点、曲线和显式碰撞。IAS 先映射分支与受控节点，再根据运动和接触校准参数。抓取、拉伸、全局碰撞等分别列出。Dynamic Bone 和 Magica Cloth 按组件与版本单独盘点。VRMify 能解开 Unity 包，其 Unity 导入分支选的是 FBX，适合参考归档读取。PhysBone 的行为以 SDK 路径为证据。[PhysBone2SpringBone 拓扑](https://github.com/ccd775/PhysBone2SpringBone/blob/7e92663479e3669e9270e612072a09dd9821fe4e/Editor/PhysBone2SpringBoneConverter.cs#L325-L541) · [逐节点参数与限位](https://github.com/ccd775/PhysBone2SpringBone/blob/7e92663479e3669e9270e612072a09dd9821fe4e/Editor/PhysBone2SpringBoneConverter.cs#L841-L960) · [VRMify Unity 包入口](https://github.com/JiGuang283/VRMify/blob/aacd87b96c48be880193608fbd031b5abf7d6c62/convert/pipeline.py#L613-L622)

**本地样本。** 五个 VRChat 样本中，Chiyu、Kogomi、Mio 只有 FBX 模型载体，Noachis 的 VRM 未声明弹簧链，OneCoinRobot 的 Unity 包索引到一个 prefab／scene 资源，本次字段扫描未确认 PhysBone。该结果只说明现有样本缺少可用于验收的阳性例。需要一个 SDK 可以直接列出受控骨与显式碰撞器的项目，验证离线读取是否一致。

### 3.6 独立 FBX

**读取。** 分别检查骨架、蒙皮、动画和随附的物理数据。Unity 中单独声明的 PhysBone 和 Collider 应从预制体或组件清单取值。裸 FBX 的骨名、权重和动画能提供动态候选或参考动作，不能唯一推出作者用过的阻尼、锚点和碰撞过滤。前述三个 FBX 样本可作为缺作者侧数据的对照。[Autodesk FBX Skin](https://help.autodesk.com/cloudhelp/2020/ENU/FBX-Developer-Help/files/cpp_ref/FBX_Developer_Help_cpp_ref_class_fbx_skin_html.html) · [本仓库 FBX 导入](../../HD2SourceModel/AvatarAssetArchive.cs#L26-L53)

**转换。** 有可解析的作者侧文件时走对应格式。只有 FBX 时保留已有骨架和权重。需要额外物理时，根据受权重驱动的附件、挂点和包围体推断链或碰撞，明确标记为生成，避免被误读为还原作者配置。

### 3.7 静态 GLB 和蒙皮 GLB

**读取。** 检查 GLB JSON 的 `skins`、`animations`、`extensionsUsed`、`extensionsRequired` 和实际扩展块。glTF 核心的蒙皮、节点和动画与物理扩展分开。识别到 VRM 时读相应弹簧扩展，未知物理扩展记录名称。当前独立静态入口会拒绝已蒙皮、带动画或含必需扩展的 GLB。Unity 包入口可将选中的带骨 GLB 交给 Avatar 导入。[glTF 核心规范](https://registry.khronos.org/glTF/specs/2.0/glTF-2.0.html) · [Khronos 扩展表](https://github.com/KhronosGroup/glTF/blob/main/extensions/README.md) · [静态入口限制](../../HD2SourceModel/GlbAssetArchive.cs#L179-L183) · [Unity 包模型选择](../../HD2SourceModel/AvatarPackage.cs#L57-L66)

**转换。** 静态 GLB 先验证几何和人体绑定，按需求为发片、尾巴或飘带建立新权重、物理链和碰撞体。蒙皮 GLB 在接入后沿用可用的骨和权重。对有物理扩展但未支持的资产，输出“已声明／尚未解析”。Gemini 静态 GLB 当前回读为 **0 根**物理骨，可做添加生成物理前后的对照。[Gemini 样本记录](ias-source-models-final-report-20261208.md)

### 普通护甲补丁与现成 IAS 包

普通补丁区分无作者物理、已有管理器弹簧载荷或其他作者物理。新增生成链与迁移已有物理需要分别验证，避免同骨重复驱动。IAS 1.x 直接读原主包、配套包、物理、骨架和共享映射。IAS 2.0 复核最终私有 Unit、物理资源与装备路由。成品可用来验证 IAS 的接受能力，源到目标的轨迹比较还需要原始数据。[补丁物理分析](../../HD2SourceMigration/IasPackaging/IasAutoPhysics.cs#L17-L43) · [IAS 2.0.3 回归记录](ias-2.0.3-adaptation-20261209.md)

## 4. 复查数据与后续验收

### 数据复查方法

- **Source 与现有近似结果。** 用 `hd2mod source inspect <模型包> [<模型名片段>] --json` 读 `inspection.jiggleBoneCount` 和 `jiggleBones[].flagNames`，PMX 的 CLI 骨数仅适用于单模型包。PMX 另读源骨、刚体、关节表，动态计模式 1 或 2，盒体计形状 1，跨父子按上表口径。多 PMX 打包使用 `ias pack source ... --model-stem <完整包内路径>` 指定。[检查入口](../../HD2ModCli/CliApplication.cs#L2440-L2459) · [打包参数](../../HD2ModCli/CliIasPackaging.cs#L48-L50)
- **VRM 与 Unity。** VRM 计数取首个 GLB JSON 块。公开样本以文中提交为准，使用 HTTP 范围请求读 JSON，无需解析网格部分。Unity 用只读归档索引和序列化候选字段扫描，未启动 SDK。第三方代码和测试均以阅读源码核对，本次未运行第三方转换器。
- **IAS。** 用仓库 `ias_physics.format_v1.parse` 解码配套 ZIP 内 `HD2IndependentRig/*.hd2phys`，记录 `chains`、`joints`、`colliders`、`chain_links`。现有 `ias review` 可对照主包、配套包和源。后续用 `ias convert2` 生成官方成品并回读最终补丁。[伴生包评审](../../HD2ModCli/CliIasReview.cs) · [官方转换入口](../../HD2ModCli/CliIasOfficial.cs)

### 建议的验证顺序

| 阶段 | 样本 | 验收证据 |
| --- | --- | --- |
| 只读盘点 | 本文 PMX、VPK、GMod、本机 VRChat、公开两版 VRM、Gemini | 原始声明、位置与身份、有效引用、碰撞与横向连接、未读取原因，均能从源包独立核查。 |
| 简单链和阻尼 | 洛天依发辫、Urara Zoey、Alicia、Seed-san | 编译后骨链和碰撞结构正确。复用同一动画输入比较静止下垂、末端轨迹、回弹峰值和停稳时间。头身都验证实际步长，先定样本基线再定误差阈值。 |
| 复杂衣物 | 卡提希娅旗袍，面灵气两个变体复核 | 对照有／无横向约束、碰撞的变体。比较裙摆宽度、接缝、网格边长变化和穿入深度。逐条记录保留与省略边，检查每个最终 Unit 预算。 |
| Unity 阳性 | 有显式身体碰撞器、PhysBone 分支和 prefab 覆盖的授权样本 | 与 Unity SDK 的实际受控骨、忽略子树、末端、曲线及碰撞引用对照。三个 FBX-only 样本同步验证缺组件数据的判定。 |
| IAS 2.0 生效 | 前面通过的样本和已有作者 IAS 成品 | 回读官方最终补丁的私有 Unit、物理资源、骨槽位和装备路由。实机记录客户端版本、物理开关、静止、转头、走跑、急停与装备切换。 |

本篇覆盖资料收集、源码核实与样本回读。完整源物理读取器、PMX 到 IAS 的新映射、Unity 阳性样本及 IAS 2.0.3 游戏轨迹仍待验证。
