# 人形 PMX 碰撞与裙片连接试验

2026-12-11 · IAS V2.0.6

## 转换规则

- 从 PMX 读取固定刚体的形状、尺寸、旋转、碰撞组和掩码。跟随身体骨的刚体按角色重定向后的坐标换算成 IAS 局部坐标。球和胶囊直接映射，盒体取内接胶囊。只给源文件中彼此允许碰撞的刚体配对。粒子若已明显陷入近似碰撞体的静止轮廓，豁免这一对接触，避免静止第一帧被弹开。
- 纵向沿用 PMX 父子关节。平铺在同一父骨上的节点，只在有源刚体关节、方向沿纵向且能接到已识别骨链时补父子连接，保留世界绑定。横向要求两条链等长，而且原文件在至少两个相同深度各有一道连接，再生成 IAS strip link。IAS strip 会额外约束斜向距离，无法逐个照搬 Bullet 的关节平移限位。 [PMX 读取](../../HD2SourceModel/PmxReader.Physics.cs) · [重定向与拓扑识别](../../HD2SourceMigration/IasPackaging/PmxPhysicsAuthoring.cs) · [碰撞及横向编译](../../HD2SourceMigration/IasPackaging/Scripts/pmx_contacts.py) · [VRMify 参考实现](https://github.com/JiGuang283/VRMify/tree/aacd87b96c48be880193608fbd031b5abf7d6c62) · [Three.js 的 PMX 碰撞掩码](https://github.com/mrdoob/three.js/blob/r160/examples/jsm/animation/MMDPhysics.js)

## 样本和结果

同一段 55° 转身并平移 0.40 米后急停，输出采样 60 帧/秒，停后观察 3 秒。原 PMX 用 Three.js r160 的 Ammo/Bullet，120 Hz 和 65 Hz 两组固定步。IAS 使用本机 V2.0.6 官方 Worker 生成最终补丁，并离线回放补丁中的物理配置。以下结果来自人形角色。

| 样本 | 原始数据 | IAS 实测 |
| --- | --- | --- |
| SP 面灵气，白衣长发 | 340 刚体、499 关节。原裙摆急停后骨节点峰值约 174–216 mm，静止时从水平向下约 82°。 | 成品裙摆 20 条纵链、19 个身体碰撞体。只接碰撞体时，峰值约 169 mm，静止约 86°。再加 20 道横向约束后，峰值约 112 mm，但静止约 50°，裙身撑开并折卷。停后 3 秒内仍未按 1 mm 阈值连续 10 帧收稳。 |
| 春田泳衣 | 341 刚体、536 关节。裙摆网格 21 列、11 层，231 个动态裙摆刚体，210 道纵向关节、222 道同层关节。原 PMX 回放完成。 | 默认和完整版都在编译基础 Unit Rig Profile 时超过 256 骨。 |
| 米什缇 01 | 301 刚体、453 关节。裙摆网格 21 列、9 层，189 个动态裙摆刚体，168 道纵向关节、189 道同层关节，另有两侧衣件。原 PMX 回放完成。 | 默认和完整版在同一处超过 256 骨。 |
| 赤溟，观海子原 PMX | 112 刚体、84 关节。主要被测部件为长发。 | 相关长发 Unit 回读 34 个碰撞体、0 道横向连接。匹配 42 根发骨时，峰值由约 1.05 m 降至 0.94 m，原 PMX 约 0.38 m。急停仍甩得过大。 |

面灵气裙摆在同一个实测 IAS Unit 内抽样 1,899 条蒙皮边。急停后第 6 帧，和邻近可见表面相交的边为默认 128 条、只接碰撞体 54 条、接上横向连接 129 条。原 PMX 在单独圈选的裙摆范围内同帧为 102 条，静止时为 145 条。相交计数包含邻近衣料。IAS Unit 与完整 PMX 的周边表面范围和站姿有区别。

面灵气的部分宽袖在完整版里改善有限。原版摆幅 188–195 mm 的一侧，IAS 成品多个 Unit 回放仍为约 353–382 mm。另一侧回弹残留有增大的情况。逐项关闭横向连接、单独接横向连接以及把耦合降到 0.25 的离线试验，均指向 strip link 的距离约束造成裙摆形状偏离。保留 `--pmx-physics-trial contacts` 和 `--pmx-physics-trial strips` 两个试验入口，供下一轮针对同一角色复测。 [裙摆四组对照图](../../tmp/pmx-ias-contact-20261211/sp-mianlingqi-turn-stop.png)

## 256 骨上限

256 是 IAS 每个 Unit 的骨表预算。表内包括原生动画输入骨、蒙皮使用的骨和编译所需的骨链依赖。春田和米什缇在 `package_model.py` 第一次调用 AQ SDK `build_rig_document` 时就命中 `_ordered_selected_nodes` 的 256 骨校验。此时还没有把碰撞体或横向连接加入物理配置。源刚体数只能说明结构规模，实际预算要逐个 Unit 算上有权重的骨和必要依赖。 [打包顺序](../../HD2SourceMigration/IasPackaging/Scripts/package_model.py)

## 复核

实际使用 Windows 下载目录中的两份少女前线 RAR、观海子赤溟 ZIP 和本地白衣长发 PMX 样本。游戏配置未改动。代码通过 Debug 构建（0 警告、0 错误）、3,543 项 .NET 测试（另有 4 项跳过）及 5 项 Python 定向测试。 [人形成品网格相交数据](../../tmp/pmx-ias-contact-20261211/human-ias-crossings.json) · [原版裙摆网格数据](../../tmp/pmx-ias-contact-20261211/native-skirt-crossings.json)
