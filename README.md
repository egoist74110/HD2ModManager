**English** | [简体中文](README.zh-CN.md)

# HD2 Mod Manager

A mod manager for **Helldivers 2** on Windows. Drop a mod in, enable it, launch the game. It can also move a mod onto the armor you choose and convert character models from other games.

This is the 泡沫居 (Paomoju) edition, a fork of [AssestinaR/HD2ModManager](https://github.com/AssestinaR/HD2ModManager) with its own releases and version numbers.

**[Download the latest release](https://github.com/egoist74110/HD2ModManager/releases/latest)**

The interface is available in English and Chinese. On first launch it follows your Windows language. If you are updating from 1.1.17 or earlier, the app stays in Chinese: open 设置 (Settings, top right), find 语言 / Language under 通用 (General), choose English and restart the manager.

![Profile and mod library side by side](docs/guide/en/img/t1-02.png)

## What it does

- **Manage mods.** Import `.zip`, `.rar`, `.7z` or folders by drag and drop. Keep several profiles, reorder mods to settle conflicts, and deploy automatically when the active profile changes.
- **Choose which armor a mod replaces.** Armor mapping puts a mod's model on the armor you pick. Low-impact mode reduces side effects on other armors that share the same parts.
- **Import Left 4 Dead 2 characters.** Drop in the `.vpk` files. Matching material and part-toggle packs become options on the same mod.
- **Use IAS characters.** Install and update [IAS (Integrated Armor System)](https://github.com/Estecsky/HD2-Integrated-Armor-System), a third-party system for switching character appearance in game with F4. The manager converts regular armor mods, L4D2 VPK, GMod, PMX, GLB, FBX, VRM, Unity packages and VRChat models for it.
- **Repair outdated mods** after a game update ("Check and repair outdated mods" on the home page).
- **Update itself** from GitHub Releases, with checksum verification and optional download mirrors.
- **Script it.** The bundled `hd2mod` command line covers library, profile, deployment and patch operations. See the [CLI guide](HD2ModCli/README.md) (Chinese).

## Before you use it

- **Mods are used at your own risk.** Helldivers 2 is an online game with anti-cheat, and no mod can be guaranteed safe. Optional features that inject components, such as ReShade, DLSS and conversion-free transmog for old mods, carry a ban risk. The app warns you where they are enabled.
- **Do not use IAS and armor mapping on your Helldiver at the same time.** They change the same armor. Mappings for ship NPCs are fine.
- Respect the terms set by the authors of the mods and models you convert.

## Which file to download

| File ending | Choose it when |
|---|---|
| `complete.zip` | You are not sure. The .NET runtime is included. |
| `requires-dotnet.zip` | You already have the [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0) and want a smaller download. |
| `compat-complete.zip`<br>`compat-requires-dotnet.zip` | The regular build does not start on an older Windows 10 system or older hardware. |

All builds are for 64-bit Windows. `SHA256SUMS` lists the checksums.

## Quick start

1. Close the game. Extract the zip to its own folder and run `HD2ModManager.exe`.
2. Open Settings. Under Folders, check that the game folder points to `Helldivers 2\data`. Click "Reset" to detect it again. Keep the mod library folder on the same drive as the game.
3. If the asset index is not available, click "Build / rebuild asset index".
4. Drag a mod archive onto the window from any page except IAS. Files dropped on the IAS page are treated as IAS characters.
5. Check that the mod is in the active profile on the left. When two mods change the same item, the lower one wins.
6. Click "Launch game". Pending changes are deployed first.

Read the [step-by-step tutorials with screenshots](https://egoist74110.github.io/HD2ModManager/docs/guide/en/index.html) online. For offline use, open the [single-file version](https://egoist74110.github.io/HD2ModManager/docs/guide/en/HD2ModManager-tutorial.html) and save the page.

## Troubleshooting

| Problem | Try this |
|---|---|
| Import fails | A regular mod must contain `.patch_*` files. |
| The mod is in the library but not in game | Add it to the active profile, then check whether a mod below it overrides it. |
| The home page reports "Symbolic link (no permission)" | Put the library on the game's drive, turn on Windows Developer Mode, or run the manager as administrator. |
| Crashes or invisible armor after a game update | Click "Check and repair outdated mods" on the home page. |
| Downloads fail | In Settings, open the update card's download settings and pick another source. |

To report a problem, use "Export diagnostic package" at the bottom of Settings. It saves a diagnostic package on your computer. Look through it before you share it.

## Build from source

You need Windows and the .NET 10 and .NET 8 SDKs.

```powershell
git clone https://github.com/egoist74110/HD2ModManager.git
cd HD2ModManager
dotnet build WpfApp1.sln -c Debug
dotnet test WpfApp1.sln -c Debug
```

Warnings are treated as errors. `publish.ps1` creates the regular packages and `publish-compat.ps1` the compatibility ones.

| Folder | Contents |
|---|---|
| `HD2ModManager` | WPF desktop app |
| `HD2ModCli` | `hd2mod` command line |
| `HD2ModCore` | Library, profiles, deployment, game data and IAS |
| `HD2ModAdaptation` | Patch analysis and rebuilding |
| `HD2SourceModel`, `HD2SourceMigration` | Model readers and conversion |

## Credits

- [AssestinaR/HD2ModManager](https://github.com/AssestinaR/HD2ModManager), the original project
- [HD2 Integrated Armor System](https://github.com/Estecsky/HD2-Integrated-Armor-System) by Estecsky
- [Helldivers 2 SDK: Community Edition](https://github.com/Boxofbiscuits97/HD2SDK-CommunityEdition), the source of the bundled asset metadata
- [7-Zip](https://www.7-zip.org/) by Igor Pavlov, used to extract archives

## License

[GNU GPL v3](LICENSE.txt). Bundled third-party components keep their own licenses.

The bundled lilToon shaders are built with [LHD2 Material Workshop](https://github.com/MCBlackWhite/hd2-material-workshop) (AGPL-3.0) from [lilToon](https://github.com/lilxyzw/lilToon) (MIT). See [sources and licenses](HD2SourceMigration/IasConversion/LilToon/README.md).

This is an unofficial fan project. It is not affiliated with or endorsed by Arrowhead Game Studios or Sony Interactive Entertainment.
