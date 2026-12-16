# Shape of Dreams 地图框架（MapFramework）

[![License: Non-Commercial](https://img.shields.io/badge/license-NonCommercial-orange)](#license)

**梦之形（Shape of Dreams）** 的地图框架 mod：让玩家和第三方作者通过自建 Unity 资产（AssetBundle）添加自定义房间，游戏可读取。

- 本仓库只包含 **MapFramework 框架** 与示例/模板包（**不含官方游戏美术资产**）
- 框架本身**默认只加载自己**；示例/模板包默认不启用，需要时由作者/玩家自行启用
- 作者可以**不写 DLL**，以数据包 Mod 形式独立发布地图

## 目录

| 路径 | 内容 |
|---|---|
| `mod/MapFramework/` | 框架 mod：`src/MapFrameworkPlugin.cs`、`MapFramework.csproj`、`about/`、`maps/`、`maps_examples/`、`tools/validate_map_package.py`、`README.md` |
| `mod/MapTemplateMod/` | 独立地图 Mod 样例（数据包 Mod，无 DLL） |
| `docs/` | 作者文档：manifest 规范、M1-C 作者模板与导出、接口文档 |
| `LICENSE` | 非商业许可 |

## 快速开始（作者）

1. 看 `docs/开发_W10_M1-C_作者模板与导出.md` 与 `docs/开发_W10_地图包_manifest规范_v0.1.md`
2. 用 Unity 制作房间 → 导出 `maps/<mapId>/{manifest.json, *.bundle}`
3. 用 `tools/validate_map_package.py` 校验（41 项）
4. 放进 `Mods/MapFramework/maps/<mapId>/` 或做成独立数据包 Mod（`about/metadata.json` + `maps/`）

## 快速开始（玩家）

1. 下载发布包 → 把 `Mods/MapFramework/` 复制到游戏目录 `Mods/`
2. 示例/模板包默认不启用；要启用见 `docs/启用地图说明` 或 README

## 安装 / 启用 / 已知限制

见 `mod/MapFramework/README.md` 与 `docs/`。

## License

**非商业许可（Non-Commercial）** —— 禁止任何商业用途（销售、付费产品、广告/订阅获利等）；允许非商业使用、修改与分享。不是 MIT 许可。详见 `LICENSE`。
