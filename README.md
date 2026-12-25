# SultanModGalleryLoader

![SultanModGalleryLoader Cover](preview.png)

面向《苏丹的游戏》（*Sultan's Game*）的 **BepInEx 6 IL2CPP** 画廊补全与立绘展示增强插件。

## 主要功能

- **Mod 立绘与多立绘自动补全**：原版 Mod 加载器不会自动将 Mod 新增卡牌注册到画廊。本插件会在运行时将已加载 Mod 的卡牌、多立绘配置（`resource` 列表）以及本地/创意工坊 Mod 目录中的 `<卡牌ID>_<编号>.png` 额外立绘同步进 `gallery_cards`，并自动补充自定义结局 CG。
- **同角色立绘双模式实时切换**：在画廊搜索栏旁挂载原版风格鎏金切换按钮，点击即时生效，配置持久化至 `BepInEx\config\com.sultansgame.modgalleryloader.cfg`：
  - **立绘：展开**：同一角色的不同立绘卡牌在画廊网格中各自展开平铺，点进单卡可切换该卡自带的多套立绘。
  - **立绘：点进切换**：同分类（`char` / `other_char` / `nonhuman`）下的同名角色在画廊网格中合并为一张代表卡，点进详情页后自动汇总该角色全部立绘与剧情条目供切换。
- **画廊原版立绘对比保留**：当已启用 Mod 替换了原版角色立绘（如性转或重绘 Mod）时，游戏局内保持完整替换为 Mod 立绘，同时画廊详情页会自动追加原版内置立绘选项，方便直接切换对比。

## 运行环境

- 游戏版本：《苏丹的游戏》（Unity `2022.3.x` IL2CPP x64，Steam AppID `3117820`）
- Mod 加载器：**BepInEx 6 IL2CPP**（测试环境：`6.0.0-be.794` / Doorstop `4.6.0` / `.NET 6.0.7`）

## 安装方式

1. 安装 BepInEx 6 IL2CPP 并至少启动一次游戏以生成 `BepInEx\interop`。
2. 从本仓库 Releases 页面下载 `ModGalleryLoader.dll`。
3. 放入游戏目录：
   ```text
   <游戏目录>\BepInEx\plugins\ModGalleryLoader\ModGalleryLoader.dll
   ```
4. 启动游戏进入画廊，即可看到补全后的 Mod 立绘、原版对比立绘与顶部模式切换按钮。

## 从源码编译与部署

需要本地安装 .NET SDK（如 `.NET 8/9 SDK`，项目通过 `DisableImplicitFrameworkReferences` 直接引用游戏目录下的 `.NET 6` 运行时与 `BepInEx\interop`，支持离线编译）：

```powershell
# 默认游戏路径：D:\SteamLibrary\steamapps\common\Sultan's Game
.\scripts\deploy.ps1

# 或指定自定义游戏目录
.\scripts\deploy.ps1 -GameDir "E:\SteamLibrary\steamapps\common\Sultan's Game"
```

## 项目结构

```text
SultanModGalleryLoader/
├── src/
│   └── ModGalleryLoader/
│       ├── ModGalleryLoader.csproj
│       └── Plugin.cs
├── scripts/
│   ├── deploy.ps1
│   └── publish_init.ps1
├── preview.png
├── LICENSE
└── README.md
```

## 更新日志

### v1.0.0
- 初始正式版本发布。
- 支持运行时自动补全 Mod 卡牌、多立绘资源与额外结局 CG。
- 新增画廊同角色立绘「展开 / 点进切换」双模式与原版风格鎏金实时切换按钮。
- 支持为 Mod 替换的原版立绘在画廊详情页自动保留原版立绘用于对比，不影响游戏局内完整替换。

## 许可证

[MIT](LICENSE)
