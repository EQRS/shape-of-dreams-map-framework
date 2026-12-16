# MapTemplateMod — 数据包地图 Mod 样例（M1-I / t32）

本目录演示「作者独立发布地图 Mod」的最小形态：**没有 DLL、没有任何代码**，只有
`about/metadata.json` + `maps/<mapId>/{manifest.json, *.bundle}`。

## 目录

```
MapTemplateMod/
  about/metadata.json          # 必需：id / name / author（assemblies 为空数组 = 纯数据 Mod）
  maps/room_template/
    manifest.json              # schemaVersion 1（见 docs/开发_W10_地图包_manifest规范_v0.1.md）
    room_template.bundle       # 108,912 B / sha256 9072d66a…（M1-C 模板房导出，与 Build/maps/room_template 一致）
  README.md                    # 本文件（可选，DewMod 不读）
```

> M1-J (t33)：框架的示例包（room_min_01 / room_min_room）在 `Mods/MapFramework/maps_examples/`，**默认不扫描**；`Mods/MapFramework/maps/` 是默认加载面（空目录 + 可选 `enabled.json`）。

## 放到哪里

把整个 `MapTemplateMod/` 目录复制到 `<游戏目录>/Mods/`（DewMod 还会读相对游戏工作目录的 `../Mods`）：

```
Mods/
  MapFramework/        # 框架（DLL）
  MapTemplateMod/      # 本样例（纯数据）
```

## 怎么生效（M1-J / t33 起：示例默认不加载）

本样例的 manifest 声明 `"enabledByDefault": false`：**默认启动只加载框架本身，不会加载本房**（起始房仍是官方房）。
启动日志里本包只出现一行：

```
[MapFw] package mapId=room_template (模板房 · Room_Template（最小战斗房）) dir=<Mods>\MapTemplateMod\maps\room_template mod=MapTemplateMod skipped (not enabled: manifest enabledByDefault=false; enable by copying the package dir into maps/<mapId>/ or adding its mapId to maps/enabled.json)
[MapFw] start ... packages=0 sources= skipped=1 skippedIds=room_template
```

### 启用方式（任选其一）

1. **移入默认加载面（推荐）**：把 `Mods/MapTemplateMod/maps/room_template/` 复制/移动到 `Mods/MapFramework/maps/room_template/`。
2. **白名单**：在 `Mods/MapFramework/maps/enabled.json` 写 `{"enabled": ["room_template"]}`（MapFramework 启动时**只读框架自己的** `maps/enabled.json`：`MapFrameworkPlugin.ScanMapPackages` 只对该文件调用 `LoadEnabledWhitelist`；其他 Mod 的 `maps/enabled.json` 不会被读取）。

启用后启动日志恢复为：

```
[MapFw] package mapId=room_template ... mod=MapTemplateMod modId=com.w10.maptemplatemod dir=<Mods>\MapTemplateMod\maps\room_template
[MapFw] bundle loaded mapId=room_template file=room_template.bundle ... mod=MapTemplateMod path=<Mods>\MapTemplateMod\maps\room_template\room_template.bundle
[MapFw] start ... packages=1 sources=MapTemplateMod:room_template
```

> 注意：`enabled.json` 对 `enabledByDefault:false` 的包生效；放进 `maps/<mapId>/` 的包即使没写 enabledByDefault 也视为「作者已自行启用」（默认加载）。

## 校验

```powershell
$env:PYTHONUTF8='1'; $env:PYLIBS='<含 UnityPy 的目录>'
python <repo>/mod/MapFramework/tools/validate_map_package.py <repo>/mod/MapTemplateMod/maps/room_template
# 或直接把 Mod 根目录 / maps 目录交给校验器（M1-I 起支持独立布局）
python <repo>/mod/MapFramework/tools/validate_map_package.py <repo>/mod/MapTemplateMod
```

预期：`PASS=39 FAIL=0`，`OVERALL: PASS packages=1`。

## 注意

- `mapId` 全局唯一：若 `Mods/MapFramework/maps/` 里已有 `room_template`，本样例会被拒绝（`duplicate mapId=room_template ... -> SKIPPED`），
  因为扫描顺序是「框架自己的 maps/ 先、其他 Mod 后」。演示时请把 `Mods/MapFramework/maps/room_template` 移走（验证步骤见 t32 报告）。
- 不要与别的 Mod 共享同一个 `id`：DewMod 会把第二个同 id 的 Mod 标为 `IdConflict`。
- 产物不可分发（内部资料）；bundle 由 Windows64 构建（StandaloneWindows64）。
