[English](README.md) | **简体中文**

# HD2 Mod Manager

Windows 上的**《绝地潜兵 2》Mod 管理器**。把 Mod 拖进来，启用，进游戏就能用。它还能把 Mod 穿到你指定的护甲上，也能转换其他游戏的人物模型。

这里是泡沫居二开版，在 [AssestinaR/HD2ModManager](https://github.com/AssestinaR/HD2ModManager) 的基础上开发，单独发布，版本号也单独计算。界面支持中文和英文，可以在「设置 → 通用」里切换。

**[下载最新版](https://github.com/egoist74110/HD2ModManager/releases/latest)**

![左边是配置页，右边是模组库](docs/guide/img/t1-02.png)

## 能做什么

- **管理 Mod**：拖入 `.zip`、`.rar`、`.7z` 或文件夹即可导入。可以建多套配置，用上下顺序处理冲突，改动活动配置后自动部署。
- **指定替换哪件护甲**：用「护甲映射」把 Mod 的模型穿到你选的护甲上。「低污染模式」会减少对共用部件的其他护甲的影响。
- **导入求生之路 2 人物**：直接拖入 `.vpk`。配套的材质包和部件开关包会变成同一个 Mod 的选项。
- **使用 IAS 角色**：安装和更新 [IAS（综合护甲系统）](https://github.com/Estecsky/HD2-Integrated-Armor-System)。这是第三方的角色外观系统，进游戏按 F4 切换。管理器可以把普通护甲 Mod、求生 VPK、GMod、PMX、GLB、FBX、VRM、Unity 包和 VRChat 模型转成它能用的格式。
- **修复过时 Mod**：游戏更新后，在首页点「检测并修复过时 Mod」。
- **应用内更新**：从 GitHub Release 下载并校验新版本，可以选用镜像。
- **命令行**：随包附带 `hd2mod`，可以用脚本操作模组库、配置、部署和 Patch。见[命令行说明](HD2ModCli/README.md)。

## 使用前请注意

- **使用 Mod 的风险由你自己承担。**《绝地潜兵 2》是带反作弊的联网游戏，没有哪个 Mod 能保证绝对安全。ReShade、DLSS、老 Mod 免转换幻化等可选功能会注入组件，有封号风险，启用的地方会有提示。
- **潜兵身上的 IAS 和护甲映射只能选一个**，两者改的是同一套护甲。只给舰船 NPC 做的映射可以保留。
- 转换别人的 Mod 或模型时，请遵守原作者的使用规定。

## 下载哪个文件

| 文件名结尾 | 什么时候选 |
|---|---|
| `complete.zip` | 不确定就选这个，自带 .NET 运行时。 |
| `requires-dotnet.zip` | 已经装了 [.NET 10 桌面运行时（x64）](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0)，想下载小一点的包。 |
| `compat-complete.zip`<br>`compat-requires-dotnet.zip` | 较旧的 Windows 10 或老硬件上，普通版打不开。 |

所有版本都只支持 64 位 Windows。校验值见 `SHA256SUMS`。

## 快速上手

1. 关掉游戏。把压缩包解压到单独的文件夹，运行 `HD2ModManager.exe`。
2. 打开「设置」，在「目录」里确认「游戏目录」指向 `Helldivers 2\data`，不对就点「重置」重新查找。「Mod 库目录」尽量和游戏放在同一个盘。
3. 如果「资产索引」不可用，点「建立 / 重建资产索引」。
4. 在 IAS 以外的任意页面，把 Mod 压缩包拖进窗口。拖到 IAS 页的文件会按 IAS 角色处理。
5. 确认 Mod 已经在左边的活动配置里。两个 Mod 改了同一件东西时，靠下的生效。
6. 点「启动游戏」。还没部署的改动会先自动部署。

[带截图的分步教程](https://egoist74110.github.io/HD2ModManager/docs/guide/index.html)可以在线看。需要离线看时，打开[单文件版教程](https://egoist74110.github.io/HD2ModManager/docs/guide/HD2ModManager-%E4%BD%BF%E7%94%A8%E6%95%99%E7%A8%8B.html)，把网页保存下来。

## 常见问题

| 问题 | 怎么办 |
|---|---|
| 导入失败 | 普通 Mod 里必须有 `.patch_*` 文件。 |
| 模组库里有，进游戏没变化 | 先把它加入活动配置，再看是不是被下面的 Mod 盖住了。 |
| 首页显示「软链接（权限不足）」 | 把 Mod 库移到游戏所在的盘，或打开 Windows 开发者模式，或以管理员身份启动。 |
| 游戏更新后闪退或护甲隐身 | 在首页点「检测并修复过时 Mod」。 |
| 下载失败 | 在「设置」的程序更新卡片里打开「下载设置」，换一个来源。 |

反馈问题时，请在「设置」最下面点「导出诊断包」。文件只保存在你的电脑上，发给别人之前请先看一遍内容。

## 从源码构建

需要 Windows，以及 .NET 10 和 .NET 8 SDK。

```powershell
git clone https://github.com/egoist74110/HD2ModManager.git
cd HD2ModManager
dotnet build WpfApp1.sln -c Debug
dotnet test WpfApp1.sln -c Debug
```

警告会当作错误处理。`publish.ps1` 生成普通版，`publish-compat.ps1` 生成兼容版。

| 目录 | 内容 |
|---|---|
| `HD2ModManager` | WPF 桌面程序 |
| `HD2ModCli` | `hd2mod` 命令行 |
| `HD2ModCore` | 模组库、配置、部署、游戏数据和 IAS |
| `HD2ModAdaptation` | Patch 分析与重建 |
| `HD2SourceModel`、`HD2SourceMigration` | 模型读取与转换 |

## 致谢

- [AssestinaR/HD2ModManager](https://github.com/AssestinaR/HD2ModManager)：原项目
- [HD2 Integrated Armor System](https://github.com/Estecsky/HD2-Integrated-Armor-System)：作者 Estecsky
- [Helldivers 2 SDK: Community Edition](https://github.com/Boxofbiscuits97/HD2SDK-CommunityEdition)：随包资产元数据的来源
- [7-Zip](https://www.7-zip.org/)：作者 Igor Pavlov，用于解压

## 许可证

[GNU GPL v3](LICENSE.txt)。随包的第三方组件沿用各自的许可证。

内置的 lilToon 着色器由 [LHD2 材质工坊](https://github.com/MCBlackWhite/hd2-material-workshop)（AGPL-3.0）编译，算法来自 [lilToon](https://github.com/lilxyzw/lilToon)（MIT）。见[来源和许可](HD2SourceMigration/IasConversion/LilToon/README.md)。

本项目是爱好者作品，与 Arrowhead Game Studios 和 Sony Interactive Entertainment 无关，也未获其认可。
