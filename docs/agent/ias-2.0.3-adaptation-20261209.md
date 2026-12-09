# IAS 2.0.3 适配任务

背景：官方 IAS 于 2026-12-09 发布 2.0.3（<https://github.com/Estecsky/HD2-Integrated-Armor-System/releases>，tag `V2.0.3`）。本次验证使用默认安装目录 `%LOCALAPPDATA%\Programs\HD2 IAS`。本文档只列管理器侧需要核对或改动的事项，官方客户端内部的修复（步态、武器挂点、AQ SDK 2.9.0、Basic+ 材质、骨架匹配）随官方 worker 生效，不在范围内。

## 已查明的事实（Claude 只读核对，未改任何文件）

- 已安装 2.0.3 的 `app\Assets\Patch\Worker.zip` SHA-256：`BB2699CDA4D4A4476C69CFBD4DDD73365F954FC320DD9E767FD7775441659D00`。
- `HD2IasWorker/IasLegacyRoleCompatibility.cs` 的白名单只有 `Worker200Hash`（2.0.0）和 `Worker202Hash`（2.0.2），不含上面的哈希。
- 该文件里 `Adapt` 用 `ReplaceOnce` 替换的 5 处锚点，在 2.0.3 的 `Worker.zip` 中都各出现且仅出现 1 次：
  - `convert.py`：`if __name__=='__main__':`
  - `converter/material_layers.py`：`if slot(previous) >= slot(stem) or not is_material_overlay(units[key], data, materials):`
  - `converter/native_menu_host.py`：`        donor_count=u(d,u(d,52))`、`        base=self.oldnodes+len(self.newnodes)`、`assert not self.used.intersection(names) and len(names)==len(set(names))`
- 按当前代码，2.0.3 下：Wendy 不看哈希，补丁照常生效；Milfy 只认 2.0.0，2.0.2 起已走官方原样转换；Airi 因哈希不匹配被跳过。
- DLSS5 已在 master 适配：画面页「神经渲染」档位即 DLSS5（`IasPageViewModel.cs`），官方启动包经 `official-graphics-pack` 导入（`IasOfficialGraphics.cs`，`DlssLaunchPackGuid`）。安装目录有 `app\Assets\Graphics\NeuralRendering.zip`。
- 2.0.3 官方新增：「不用 MDL」的 IAS 自有前置可以直接启动新版客户端生成的 DLSS5 专用包，无需 MDL3。

## 任务

### 1. 旧角色补丁：从哈希白名单改为锚点探测

问题根源：补丁只认已验证的官方 `Worker.zip` 哈希，每出一个官方版本，哈希必变，补丁被静默跳过，每次都要人工补一行。目标是让 2.0.4、2.0.5 这类小版本不再需要改代码。

- 已知的旧哈希（2.0.0、2.0.2）保持原有行为不变：`Worker200Hash` 仍对应 Airi 旧版档和 Milfy，`Worker202Hash` 仍对应 Airi 配色档。这两档的行为差异已在现有代码里验证过，不要重新推断。
- 遇到**未知哈希**的 worker（2.0.3 即是）时，不再直接放弃适配，而是探测：
  - 该角色补丁所需的全部锚点都能唯一匹配，才应用补丁；任何一处锚点缺失或多次出现，就不改官方转换器，走官方原样转换，并在日志和返回给界面的诊断里写明「哪个文件的哪处锚点没匹配」，方便人工判断。
  - 未知哈希下各角色的归档：Wendy 与现在一致（本来就不看哈希，只靠锚点）；Airi 归 `Adaptation.AiriColorChoice`（以最新已验证版本为基准）；Milfy 保持「只在 2.0.0 应用」，因为 2.0.2 起官方已自行处理，未知新版同样走官方原样转换。
  - 注意 `AiriLegacy` 和 `AiriColorChoice` 的区别不能靠锚点是否存在来判断（2.0.3 里 `native_menu_host.py` 的两处锚点仍在，但 2.0.2 档并不使用它们）。若要让探测判断这一点，必须先找出可靠的区分特征并给出依据；找不到就让未知哈希一律用 `AiriColorChoice`，并让任务 3 的回归来证明这个归档成立。
- 任务 3 的实测结果优先于上面的默认归档：若 2.0.3 官方转换器自己已能正确处理某角色，则对应补丁不对该版本启用，并写明依据。
- 官方 `Worker.zip` 的旧版本（2.0.0、2.0.2）本机没有。需要拿来对比时，向用户要，**不要自己下载**。
- 更新 `IasLegacyRoleCompatibility.cs` 顶部注释，说明现在的规则是「已知哈希按已验证档位，未知哈希按锚点探测」，不要继续写「2.0.2 worker」。
- 加单元测试：已知两个哈希的行为不变；未知哈希且锚点齐全时应用补丁；未知哈希且任一锚点缺失、或重复出现时不改转换器并给出诊断；输入的 `Worker.zip` 缺失时不抛出未处理异常。测试用最小的合成 zip 即可，不需要真实 worker。

### 2. DLSS5 启动包与前置冲突检测

- 用已安装的 2.0.3 官方客户端接口导出一次 DLSS 启动包（走 `IasDeploymentService` 现有的 `official-graphics-pack` 路径，导出到临时目录，不要部署到真实游戏目录）。
- 读出包内 `manifest.json` 的 `Guid`，与 `DlssLaunchPackGuid`（`9be7ef8e-e166-46de-94ef-b1b54c4c53cb`）比较。不同则按实测值修改，并保证旧版导出的包仍被识别（两个 Guid 都认）。
- 读出包内 boot Lua 内容，对照 `HD2ModManager/Services/Ias/IasModuleService.cs` 约 295-320 行的「MDL3 前置」检测逻辑（名称含 `MDL3`、内容含 `MDL3` 或 `-- HD2-Addon: mods/codex/hd2_data_hub`）：
  - 新版「不用 MDL」下的 DLSS5 专用包不应被判成需要 MDL3 的冲突；
  - 真正依赖 MDL3 的旧 DLSS5 启动包仍应被判出。
  两种情况各自给出实测证据，再决定是否改检测逻辑；不需要改就不改。

### 3. 旧角色真实回归

用已安装的 2.0.3，在隔离模组库中对 Airi、Wendy、Milfy、布莱默顿四个旧 IAS 原包，走 `RegisterOfficialLibraryRoleAsync` 和 `SetOfficialRoleEnabledAsync` 做启用、停用、再次启用，方法同 `docs/agent/ias-legacy-role-compatibility-20261208.md` 的「验证」一节：

- 每个角色只执行一次转换，核对活动配置展开后的补丁分组。
- Airi：八个颜色选择，默认巫女红唯一启用，切到晴空蓝时蓝色贴图层出现在有效配置中；成品回读将七份替换贴图及主补丁与作者原件逐字节比对。
- Wendy：差分补丁按原版编号顺序取生效 Unit。
- Milfy：私有头盔骨架与物理，军械库头盔 256 节点以内。
- 对每个角色记录：官方原样转换（不加任何适配）是否成功、加适配后是否成功，以此判断 2.0.3 的「按部件匹配骨架」是否已使某个补丁不再需要。不再需要的补丁不要保留成死代码，写明并移除。
- 游戏资源只用于读取原版装备，部署回调在内存检查配置，不要部署到真实游戏目录。

### 4. 旧成品识别（核对，需要时才改）

- 2.0.3 的步态、武器挂点、Basic+ 材质修复要求用原包重新转换。核对 `b20b8ac`「旧版转换器生成的 2.0 成品启用时自动重转」的判定依据（转换器版本或哈希）：2.0.2 转出的成品在 2.0.3 下是否会被判为过期并重转。
- 若判定依据不会随 2.0.3 变化，给出最小修改并回归；若会，写明依据即可，不改代码。
- 另外确认管理器是否能提示「已导入的 IAS 引导包比已装 IAS 版本旧，需要重新生成并替换」。没有则只在回复里列为建议，**不要擅自加 UI**。

### 5. 官方版本更新后的自动回归

目的：以后官方更新时，由回归结果而不是人工看哈希来判断补丁是否仍然有效。

- 把任务 3 的「四个旧角色启用、停用、再次启用」流程整理成一个可重复运行的入口（测试或 `tools\` 下的脚本均可，优先沿用现有测试项目的写法）。它读取本机已安装 IAS 的 `Worker.zip` 作为输入，输出每个角色在「官方原样转换」和「加适配」两种情况下的成功或失败原因，并把本次的 `Worker.zip` 哈希写进输出。
- 这个入口依赖本机已装的 IAS 和用户的旧角色原包，所以**不要**把它放进默认的 `dotnet test`（会在没有这些环境的机器上失败）。用环境变量或明确的开关控制，默认跳过。
- 在文档末尾追加一节「官方更新后怎么回归」，写清楚运行命令、需要的前置条件、怎么读输出。

### 6. 能上游的补丁（只整理，不提交）

- 对 Wendy 的同 ID 补丁叠放、Airi 的预览节点分配、Milfy 的末端发束蒙皮调色板这三项适配，整理成一份给官方作者的问题描述：现象、最小复现的原包是哪些、官方转换器里的出问题的位置、我们补丁改了什么。写入 `docs/agent/ias-upstream-candidates-20261209.md`。
- 标出其中官方 2.0.1 到 2.0.3 已经自己吸收的部分（以任务 3 的实测为准），对应我们这边的补丁就是可删除的候选。
- **只写文档，不要向官方仓库提 issue 或 PR，也不要联系作者**；是否发出、以什么名义发出由用户决定。

## 约束

- 工作树里已有未提交改动，其中 `HD2IasWorker/IasLegacyRoleCompatibility.cs`、`Program.cs`、`hd2mm_legacy_roles.py`、`HD2ModCore.Tests/*` 与本任务重叠。先 `git diff` 读懂再改，不要还原或覆盖。
- 不要提交 `docs/` 下用户的未跟踪文件和目录；本文档属于 agent 文档，可以提交。
- 构建必须带 `-nodeReuse:false`，结束后清理残留的 .NET Host 进程。交付前 `dotnet build -c Debug` 0 警告 0 错误，`dotnet test -c Debug` 全绿。已知旧失败：实时装备索引计数检查期望 120 套、当前 122 套，若仍是这一项，单独注明，不要为它改测试期望。
- 管理器开着会锁 `bin\`，构建前可 `Stop-Process -Name HD2ModManager -Force`。
- 交给用户验证前，检查桌面快捷方式 `HD2 Mod Manager (dev).lnk` 的 `TargetPath` 和 `WorkingDirectory` 指向实际修改的目录。
- 不得写死 Mod 参数；任何新增的哈希或 Guid 都要写明来源（哪个版本、从哪里读出）。

## 验收与汇报

- 回复里分项写明：哪些事实经实测确认，哪些只是读代码推断；验收对象是官方 2.0.3 转换器的真实输出、最终补丁回读，还是游戏实测。游戏内军械库、战备预览、F4 头饰切换、任务内物理、DLSS5 实际启动仍需用户实测，不要声称已验证。
- 列出改动文件、新增的哈希与 Guid 及来源、移除的补丁（如有）。

## 本次实测

- 在已装的 2.0.3 上，两种模式均能转换并启停 Airi。官方原样的成品没有八色树。适配后，默认巫女红是唯一启用的颜色，切到晴空蓝后生效配置进入蓝色贴图层。基础材质主补丁与七个替换层均按 SHA-256 对照作者原件，主文件、GPU 侧车和非空 stream 一致。2.0.3 的预览降级仍会撤掉部分头饰，转换日志曾出现 2/4 和 3/4。
- Wendy 官方原样在 `material_layers.py` 第 111 行拒绝 `1de000bcfe445daf.patch_0` 与 `.patch_1` 中重复的 `0e0cdb23eff011e6`。适配后通过启停和再启用，全程一次成功转换，26 个重叠 Unit 的 GPU 数据分别与原包最高编号层一致。
- Milfy 两种路径均能生成和启停角色，2.0.3 两次均走官方原样。成品回读确认 256 节点的私有头盔骨架和物理 Lua。转换日志报告军械库头盔需要 266 个候选预览节点，超过 256，预览回退到实际装备。旧调色板钩子仍只用于 2.0.0。布莱默顿在两种模式下均通过一次转换及启停循环。
- 调用官方导出接口生成的 DLSS5 启动包 `Guid` 仍为 `9be7ef8e-e166-46de-94ef-b1b54c4c53cb`。包内是 `mods/hd2ias/startup` 的 Lua 资源，带 `HD2IAS_EXTERNAL_BOOT: standalone ReShade lifecycle`。在隔离的 `data` 目录放入新版「不用 MDL」引导包和同一目录生成的启动包，官方检查器返回 `Package=Current`、`Loader=IasGraphics`。管理器据此接受新版自带前置，并用官方状态提示更换旧启动包。旧版 MDL3 专用 DLSS5 ZIP 暂缺。另有真实 MDL3 boot 补丁可作为检测阳性对照。
- `b20b8ac` 用官方 EXE 的 `ProductVersion`（`+` 前的部分）记录转换版本。本机 EXE 回读为 `2.0.3+1fbd69cfd08b0eb1849464b497a0d529e0c13482`。保留原始角色的 2.0.2 成品再次启用时会重转，直接导入且没有原包的成品不具备重转输入。版本变更重转已有单元测试覆盖。管理器暂无已导入 IAS 引导包与已装客户端的版本对照提示。

### 舰桥和任务内的头盔紫色轮廓

用户报告 Eku 原皮、Wendy、Eku Lune Fluer、Milfy 的 2.0.2 成品在舰桥与任务内均显示紫色头盔轮廓。该症状与 Milfy 的军械库节点超限属于不同场景。

在同一套游戏归档索引下，对照已入库的 2.0.2 成品与本机 2.0.3 直接转换产物。Eku 原皮、Eku Lune Fluer、Milfy 使用未修改的官方 worker，Wendy 使用差分适配，因为官方原样无法产出。六个有独立头部物理的私有 Unit 均可在两个版本的成品中读出。其直接材质、可递归读取的作者父材质及贴图都可在成品或安装的游戏归档中找到。成品自带的这些依赖均列在头盔装备包的依赖表中。Eku 原皮和 Milfy 另引用了其他游戏归档中的材质或贴图。两版的这组离线检查结果一致。

这次的启停回归以 `RegisterOfficialLibraryRoleAsync` 登记原包，通过 `SetOfficialRoleEnabledAsync` 调官方 worker，导入 ZIP 后展开当前配置，再按补丁分组检查。正式使用时最后一步将有效配置交给管理器部署。2026-12-09 15:26 的游戏 `data/activation-state.json` 显示「迁移」配置完成部署，当时四个受影响角色的旧成品均未部署。对该时点的补丁回读也未发现其他启用补丁用不同的 TOC 覆盖这六个头部的作者材质或贴图。新引导包的 Lua 在生成私有模型实体前检查了 Unit 可用性。游戏内材质此时是否已加载，无法从转换 ZIP 或该时点的停用配置判断。

15:39 的复测部署已启用 Milfy 2.0.3 成品。舰桥截图中脸和部分头发为紫色，衣服和其余头发可显示。回读生效 `9ba626afa44a3aa3.patch_149`、`.patch_150` 和头盔归档，材质和 Unit 在场，头盔装备包缺十个材质加载依赖。头部四个子材质引用的 `ef9b3fc2fc1ba61e` 根材质只在原版归档 `18235e0c9ec0e636` 找到。已制作用于同一份 Milfy 2.0.3 成品的独立测试包，将头部材质依赖补齐至头盔和身体的加载清单，并携带八份从当前游戏归档读取的原版资源。测试包逐条回读、ZIP 校验和导入预检均通过。是否能消除舰桥紫色仍待游戏内确认。

16:05 部署记录确认第一版测试包生效在 `.patch_153`，晚于角色的 `.patch_149`、`.patch_150`。16:06 舰桥实测仍紫。读取私有头盔 Unit `03c894482063b8a5`，按三角面材质离线投影，确认脸部使用 `cbc5a469e50caffc`。该实例与本包的 `3c459294918fdcd0` 只有第 24–31 字节不同，差异是根材质从原版 `ef9b3fc2fc1ba61e` 指到了自定义 `27fb8b616eb7dfe8`。第二版 `Milfy-face-shader-fix.zip` 只覆盖脸部材质实例，将这八个字节换回同包正常材质的绑定。按条目回读、ZIP 校验和导入预检通过。测试这一版时停用第一版，保留 Milfy 2.0.3 成品，按正常流程部署到游戏后进入舰桥对照。该测试用于判断自定义着色器是否是剩余的故障点。

Blender 离线对照读取 Milfy 私有头盔的脸部材质槽，共 19,354 个三角面。Cycles 使用实际底色贴图 `511da11642414912` 渲染时可见正常脸部和蓝色瞳孔。将同一个 Image Texture 节点改为一个不存在的文件，保持网格、UV 和相机，得到粉紫色脸部。另用 SHA-256 核对作者原包与官方 2.0.3 原样转换的 GPU 数据，头盔网格、三张作者贴图以及脸部自定义着色器逐字节一致。Blender 对照验证了头部几何和底色可以离线使用。游戏的材质装载及原 DXBC 着色器执行仍需游戏运行时证据。

16:16 部署记录确认第二版生效在头盔归档 `84fd7aab7cf6f62d.patch_1`，晚于角色头盔归档的 `.patch_0`，用户实测仍紫。当前 `IAS_Patch_Appearance.cfg` 将头部和身体都手选为 Milfy。成品 Lua 的头部路由指向共享归档中的 `03c894482063b8a5`，其脸部材质原先在头盔专属归档中。官方 2.0.3 的 `manual_materials.py` 仅将符合格式的 Basic+ 材质内置到 F4 用的共享归档，Milfy 脸部的 1408 字节材质实例未走这条分支。新测试包 `Milfy-F4-face-material.zip` 将私有头盔的四处绑定改为同包材质，复制作者三张贴图和游戏原版着色器，将依赖写入身体与头盔两个加载清单。回读 8 个条目通过，Unit 的 GPU 网格和贴图内容逐字节保持原样，ZIP CRC 和导入预检通过。该补丁仍需用同样的 F4 幻化状态进行舰桥实测。

### 安装记录与责任边界

- Steam 本机日志记录游戏于 12 月 8 日 19:09:15 更新到构建 `26926980`，之后至本次复测无游戏更新记录。本机 IAS 2.0.3 文件在 12 月 9 日 09:54 写入。引导包节点在 15:08 刷新，当前生效 `.patch_122` 与 2.0.3 `Game.zip` 内 MDL 版引导补丁的 SHA-256 一致。以上时间均为 UTC+9。
- 把官方 2.0.3 直接导出的 Milfy ZIP、管理器库内成品和游戏 `data` 目录对应文件逐份按 SHA-256 比较。四组角色补丁及其侧车共 12 个文件，三处全部逐字节一致。导入和部署调整了 `.patch_` 编号。共享归档的两层顺序与官方 ZIP 相反，两层之间有零个重叠资源键。第二版独立脸部测试补丁在这次游戏目录中另行启用，未计入这 12 个文件。
- 这批证据排除了管理器导入或部署时改坏 Milfy 成品文件。仍需区分官方转换和运行时的加载规则、其他启用补丁或当前配装。最直接的分界测试是用同一个官方原样 ZIP、同一版引导、同一件实际护甲和同一个 F4 选项，做仅含 IAS 与 Milfy 的干净部署，再与管理器部署的游戏结果对照。现有证据停在离线文件比对与 Blender，尚不能给游戏内问题定责。

### 改动文件

- `HD2IasWorker/IasLegacyRoleCompatibility.cs` 和 `HD2IasWorker/Program.cs` 负责工作包探测和回退诊断。历史预览钩子保留给 2.0.0。2.0.3 的 SHA-256 仅作实测记录，生产代码没有新增版本哈希或包 GUID。
- `HD2ModCore/Ias/IasWorkerProtocol.cs`、`IasProcessWorker.cs`、`IasOfficialRoles.cs`、`HD2ModManager/Services/Ias/IasModuleService.cs` 和 `HD2ModManager/ViewModels/IasPageViewModel.cs` 负责原样转换对照、角色操作诊断、画面包导出和加载器提示。
- `HD2ModCore.Tests/HD2ModCore.Tests.csproj`、`IasLegacyRoleCompatibilityTests.cs`、`IasOfficialUpdateRegression.cs`、`IasDeploymentTests.cs` 和 `IasPageViewModelTests.cs` 添加了单元测试和手动启用的实包回归。
- [补丁上游候选](ias-upstream-candidates-20261209.md) 记录哪些行为已由官方接手，哪些仍需要适配或继续验证。

## 官方更新后怎么回归

准备 Windows、可运行仓库测试的 .NET SDK、已安装的 IAS 客户端、Helldivers 2 游戏目录和下列原包。原样和适配各使用一座临时模组库，部署回调只检查有效配置。回归默认跳过，需要显式设置 `HD2_IAS_REGRESSION_CONFIG`。

把下面的 JSON 存为本机 `ias-regression.json`，将路径替换成实际位置。`client` 可省略，默认读 `%LOCALAPPDATA%\Programs\HD2 IAS`。Airi 的第一条路径填带八个原作者选项的主 ZIP，第二条填配套包。Wendy 和 Milfy 可以直接填含一对内层包的作者归档。`mdl3BootPatch` 可选，用于用真实 MDL3 boot patch 作阳性对照。

```json
{
  "gameRoot": "E:/SteamLibrary/steamapps/common/Helldivers 2",
  "roles": {
    "Airi": ["D:/IAS-samples/Airi-main.zip", "D:/IAS-samples/Airi.hd2irpack.zip"],
    "Wendy": ["D:/IAS-samples/SA-12 wendy 煌坂.zip"],
    "Milfy": ["D:/IAS-samples/milfy发光外套等3个文件.rar"],
    "Bremerton": ["D:/IAS-samples/布莱默顿-IAS-模型主包.zip", "D:/IAS-samples/布莱默顿-IAS.hd2irpack.zip"]
  }
}
```

从仓库根目录运行。

```powershell
$env:HD2_IAS_REGRESSION_CONFIG = 'D:\IAS-samples\ias-regression.json'
dotnet test HD2ModCore.Tests -c Debug -nodeReuse:false --filter FullyQualifiedName~IasOfficialUpdateRegression --logger 'console;verbosity=detailed'
Remove-Item Env:HD2_IAS_REGRESSION_CONFIG
```

输出开头记录客户端版本与 Worker.zip 的 SHA-256。每个角色有「官方原样」和「管理器适配」两行结果，并记录转换次数、有效补丁分组、成品回读结果和具体失败原因。官方原样失败作为对照结果保留，适配路径必须通过。2.0.3 的 Milfy 军械库预览检查会使此命令返回失败，角色转换和骨架检查仍会单独报告。若下一版的官方原样也满足回读条件，再检查相应适配是否可以撤下。游戏中的军械库、舰桥、F4、动态物理和 DLSS5 实际启动仍走游戏验收。
