# W10 地图包契约（manifest 规范）v0.1

> 任务：sod-w10-map / t23「M1-B 地图包契约 + 加载入口」 · 作者：engineer2 · 状态：v0.1（2026-12-15） · 不可分发（仅仓库/本机使用）
> 裁定依据：使用者裁定 Q2-A —— 地图包 = `maps/<mapId>/{*.bundle, manifest.json}`，manifest 字段含 scenePath / 显示名 / 挂接方式 / mapSetHash。
> 关联：docs/开发_接口_W10_地图管线_v0.1.md（§3 组件矩阵、§5 B1 注入、§6.5 sceneId、§7.1 加载契约、§7.2 存档契约）、docs/开发_W10_M0-3_判定单.md（B2/B1 判定）、docs/开发_W10_M0-5_判定单.md（M0-4/M0-5 资产与 UI 相机判定）。

## 1. 目录布局

```
<Mod 根>/                           (ModItem.path；例如 Mods/MapFramework/)
  about/metadata.json               必需：DewMod 加载器读 (DewMod.cs:744)，决定 mod 是否被载入
  about/rooms.json                  可选：sceneNames / scenePrefixes 补充（room 识别）
  bin/Release/netstandard2.1/X.dll  必需：mod 程序集
  maps/                             可选：地图包根（Q2-A）
    <mapId>/                        一个地图包 = 一个目录，目录名 == manifest.mapId
      manifest.json                 必需：本规范 §2
      *.bundle                      必需：AssetBundle 文件（manifest.bundle 指向的文件名）
```

- 一个目录只放一个地图包；`*.bundle` 文件名由 manifest 的 `bundle` 指定（不含路径）。
- 现有样例包：`maps/room_min_room/{room_room.bundle, manifest.json}`（M0 试作房，bundle 109,380 B，sha256 `dc2b83ca…3b70588d`）、`maps/room_min_01/{room_min.bundle, manifest.json}`（M0 空场景占位，校验应 FAIL —— 反例样本）。
- 旧扁平布局 `maps/room_room` / `maps/room_min` 仅作 fallback：当 `maps/` 下没有任何 manifest 时插件退回读取 `about/rooms.json` 的 bundles 列表（向后兼容，不推荐）。

## 2. manifest.json 字段

| 字段 | 必填 | 类型 | 约束 | 说明 / 依据 |
|---|---|---|---|---|
| schemaVersion | 必填 | int | == 1 | 本规范版本；校验器 M2 |
| mapId | 必填 | string | 非空，与目录名相同 | 包 ID；也是 mapSetHash 的输入；校验器 M3 |
| displayName | 必填 | string | 非空 | 显示名；校验器 M4 |
| scenePath | 必填 | string | `Assets/.../*.unity` 全路径 | 与 `AssetBundle.GetAllScenePaths()` 输出一致；`ZoneManager.TravelToNode` 直接把它交给 `SceneManager.LoadSceneAsync(sceneName, Single)`（ZoneManager.cs:1426、DewPlayer.cs:4143）；校验器 M5/B0 |
| sceneName | 可选 | string | 缺省由 scenePath 去扩展名推导 | 运行时 ActiveScene.name，用于 room 检测 |
| bundle | 必填 | string | 包目录内文件名，不含 `/` `\` | AssetBundle 文件名；校验器 M7 |
| bundleSha256 | 必填 | string | 小写 hex，等于 bundle 的 sha256 | 防手改 bundle 与 manifest 错配；校验器 M8 |
| bundleSize | 可选 | int | 等于 bundle 字节数 | 冗余自检；校验器 M8b |
| attach | 必填 | object | `{ "mode": "nodeIndex"\|"nextNode"\|"sceneName"\|"roomType"\|"scenePrefix"\|"manual", "nodeIndex": int, "sceneName": string, "roomType": "boss"\|"start", "scenePrefix": string, "applyTo": "primary"\|"visit"\|"never" }` | 挂接方式（Q2-A「挂接方式」）；校验器 M6/M6c/M11 |
| attach.mode | 必填 | enum | nodeIndex / nextNode / sceneName / roomType / scenePrefix / manual | 见 §3 |
| attach.nodeIndex | 条件必填 | int | mode==nodeIndex 时必需，>=0 | 目标节点索引（`ZoneManager.nodes[i]`）；运行时越界只警告不写 |
| attach.sceneName | 条件必填 | string | mode==sceneName 时必需，非空、不含路径，如 `Room_Forest_Boss_0` | 目标节点的「原房间名」＝ `WorldNodeData.room`（世界生成时写入，ZoneManager.cs:2379 startRooms / :2413 bossRooms）；运行时取首个 `nodes[i].room == sceneName` 且 `i != currentNodeIndex` 的节点；找不到时若写了 roomType/scenePrefix 则回退到结构匹配，否则 warning 并列出节点列表（每个世界只列一次） |
| attach.roomType | 可选 | enum | "boss" / "start" | 仅语义挂接（sceneName/roomType）可用：boss→节点 `type==ExitBoss`（ZoneManager.cs:2406）或房名含 Boss；start→`type==Start`（:2372）或房名含 Start；与 sceneName 同写时会校验节点房名一致（如 sceneName=Room_Forest_Boss_0 要求房名含 Boss） |
| attach.scenePrefix | 可选 | string | 如 `Room_Forest_` | 候选节点房名必须以此前缀开头（与 sceneName 的池前缀一致的语义：`Room_Forest_Boss_0` 的 roomType=boss 只命中 `Room_Forest_*` 的 Boss 房，Logger 会记 `pool mismatch … rejected`） |
| attach.applyTo | 可选 | enum | primary / visit / never，默认：固定挂接=primary，语义挂接=visit | 语义挂接多包共指同一节点时，scan 顺序第一个成为该节点主写者（roomOverride=它的 scenePath），其余包为 visit：只在玩家真的走进该节点（currentNodeIndex==target）时写一次；never 表示不自动写 |
| autoTravel | 可选 | bool | 默认 false | 挂接后自动 `TravelToNode(target)` 一次（仅用于自动化验证；正常游玩应为 false，玩家自己点节点） |
| mapSetHash | 必填 | string | `sha256:<hex>`，由内容重算 | 地图集一致性哈希（Q2-A「mapSetHash」）；见 §4；校验器 M9 |
| createdBy / createdAt / notes | 可选 | string | — | 元信息 |

额外规则：校验器对未知字段不做限制（向前兼容）；只报告必填项与一致性。

### mapSetHash 计算（v1）

```
mapSetHash = "sha256:" + sha256_hex( mapId + "|" + scenePath + "|" + bundleSha256 + "|" + schemaVersion )
```

- 当 bundle / scenePath / mapId 任一变化时 mapSetHash 变化；不要把时间戳等易变字段放进哈希（否则每次重打必变）。
- 生成方式见 `mod/MapFramework/tools/validate_map_package.py` 的 `map_set_hash()`（校验器与本文同一公式）。

## 3. 挂接方式（attach.mode）

| mode | 运行时行为 | 备注 |
|---|---|---|
| nodeIndex | `ZoneManager.SetRoomOverride(nodeIndex, scenePath)`（ZoneManager.cs:3280），目标节点 `nodes[i].roomOverride = scenePath` | 节点索引越界 / 等于 `currentNodeIndex` 时跳过（SetRoomOverride 对当前节点有 warning，ZoneManager.cs:3282-3285）。注意：nodes 由世界生成重建（ZoneManager.cs:2468-2469/2544-2555），`nodeIndex` 的数字语义随种子/层数变化，不保证 1 一定是 Boss 节点 |
| nextNode | 从当前节点出发 `GetNodeDistance(cur,i)==1`（ZoneManager.cs:2835）的首个相邻节点 | 首个相邻且无 roomOverride 的节点 |
| sceneName | 取首个 `nodes[i].room == attach.sceneName` 且 i != currentNodeIndex 的节点再 SetRoomOverride；找不到时若有 roomType/scenePrefix 则回退结构匹配 | **M1-D(t26) 推荐**；M1-E(t27) 加 roomType 回退（跨局：Forest 局的 Boss 节点叫 Room_Forest_Boss_0，LavaLand 局叫 Room_LavaLand_Boss_0）|
| roomType | 按 `WorldNodeType` 匹配：boss→ExitBoss 节点、start→Start 节点（房名校验同 roomType 规则） | M1-E(t27)；不写 sceneName 时可单独用 |
| scenePrefix | 按房名前缀匹配（`Room_Forest_` 等） | M1-E(t27) |
| manual | 不自动挂接，玩家用游戏自身机制（或外部入口）写 roomOverride | 预留 |

- 运行时挂接由 `MapFrameworkPlugin.RegisterMaps()` 每 0.5 s 轮询（`MapFrameworkPlugin.cs:847`）＋ 挂 `ZoneManager.onWorldGenerated`（ZoneManager.cs:126/2555，`MapFrameworkPlugin.cs:93-123`）在世界生成的同一帧立刻再注册一次；仅在 `NetworkServer.active` 时写入。**M1-E(t27) 幂等与冲突**：`ApplyPrimary`（:696-735）只在 `nodes[target].roomOverride != scenePath` 时写 `SetRoomOverride`（相同不写 SyncList、不重复打日志）；每节点一个主写者 `_nodeWinners`（:54），语义挂接多包共指同节点时只有 scan 顺序第一个成为主写者，其余 `applyTo=visit` 只在 `currentNodeIndex==target` 时写一次（`register visit apply`）；固定挂接（nodeIndex/nextNode）第二包记 `attach conflict … will NOT be registered`；外部（任务/奖励 modifier）已写过的节点记 external 不覆盖；世界重新生成时清空 owner 簿（`OnWorldGenerated` :114-123）。
- M1-D(t26) 之前的「register 从未执行」根因：① DewMod 标题屏会 ReloadFromActiveMods 重建插件实例（DewMod.cs:475-530/552-627），第二实例的 `AssetBundle.LoadFromFile` 因同文件已加载返回 null（日志 "can't be loaded because another AssetBundle with the same files is already loaded"）→ `p.loaded=false` → 所有包被 `RegisterMaps` 的 `!p.loaded` 跳过；② 标题屏/未开局的空档 RegisterMaps 在 `zm==null / nodes.Count==0 / NetworkServer.active==false` 时静默 return。现：bundle 按路径缓存 + `AssetBundle.GetAllLoadedAssetBundles()` 复用（日志 `[MapFw] bundle reused(cache|GetAllLoadedAssetBundles) mapId=…`），阻塞原因变化时打一次 `[MapFw] register wait blocked=…`，恢复时打 `[MapFw] register resume blocked=… -> nodes=N cur=… scene=…`。
- 写入后的 `roomOverride` 位于 `ZoneManager.nodes`（`[SaveVar(SaveVarFlags.Default)] public readonly SyncList<WorldNodeData> nodes;`，ZoneManager.cs:136-137）→ 随存档保存/读档保留（t22 验证：Continue 后 `node.roomOverride=Assets/Scenes/Room_Min_Room.unity` 仍在 Player.log）。
- travel 入口：玩家在世界地图选节点 → `ZoneManager.TravelToNode(to)`（ZoneManager.cs:1030）→ `nodes[s.to].roomOverride` 优先于默认 room（ZoneManager.cs:1426）→ `SceneManager.LoadSceneAsync(scenePath, Single)`（DewPlayer.cs:4143）。bundle 必须已被 `AssetBundle.LoadFromFile` 预载（`LoadBundles`，MapFrameworkPlugin.cs:224-263），否则 scenePath 无法解析。

## 4. mapSetHash 变化提示

- 插件启动时读 `%persistentDataPath%/MapFramework/mapseen.json`（之前见过的 mapId→mapSetHash），与当前 manifest 的 mapSetHash 比较：变化时
  - `Debug.LogWarning("[MapFw] mapSetHash CHANGED mapId=… old=… new=… -> existing saves may reference old sceneIds/guids …")`（MapFrameworkPlugin.cs:200）；
  - 在游戏 UI 弹居中消息 `[MapFramework] 地图包已变化 (mapSetHash): … — 旧存档可能不兼容`（`TryShowHashChangedNotice`，MapFrameworkPlugin.cs:265-280，InGameUIManager.ShowCenterMessageRaw，InGameUIManager.cs:168）。
- 含义：bundle 变了 → 场景内对象 sceneId / RoomSavedObject guid 可能变化 → 旧存档里按 sceneId 恢复的 Room 对象可能缺失（§7.2 存档契约）。
- 写回：每次启动把当前集合写回 mapseen.json（JSON object：`{"mapId": "sha256:…"}`）。

## 5. 校验器（tools/validate_map_package.py）

```
python mod/MapFramework/tools/validate_map_package.py <地图包目录 | maps 根目录> [--json out.json]
```

- 依赖：UnityPy（本机 `D:\W10Unity\Logs\_pylibs`，脚本内 sys.path.insert）；运行时 PYTHONUTF8=1。
- 退出码：0 = 全部 PASS；1 = 有 FAIL；2 = 用法错误。
- 输出：判定单式文本报告（每项 `[PASS/FAIL] <id> <字段> :: 说明`）+ 结尾 `OVERALL: PASS/FAIL`；`--json` 输出结构化结果 `[{package, pass, items:[{id,status,field,message}]}]`。

| id | 字段 | 检查内容 |
|---|---|---|
| M0 | manifest.json | 存在且可解析为 object |
| M1 | manifest.* | 必填字段齐全（schemaVersion,mapId,displayName,scenePath,bundle,attach,mapSetHash） |
| M2 | manifest.schemaVersion | == 1 |
| M3 | manifest.mapId | 非空且 == 目录名 |
| M4 | manifest.displayName | 非空字符串 |
| M5 | manifest.scenePath | `Assets/…unity` 全路径 |
| M6 | manifest.attach | 对象；mode ∈ {nodeIndex,nextNode,sceneName,roomType,scenePrefix,manual}；nodeIndex 时 nodeIndex 非负整数；sceneName 时 sceneName 非空字符串（不含路径）；roomType ∈ {boss,start}；scenePrefix 非空；可选 roomType 与 sceneName 一致性提示（M6） |
| M6c | manifest.attach.applyTo | 可选；∈ {primary,visit,never}；nodeIndex/nextNode 时只能 primary |
| M11 | maps/*/attach | 跨包分析（WARN 不判 FAIL）：固定挂接（nodeIndex/nextNode）同目标 → 后包运行时不会注册；语义挂接同目标 → 只有 scan 顺序第一个是主写者，其余 visit-only |
| M7 | manifest.bundle | 文件名不含路径且文件存在 |
| M8 | manifest.bundleSha256 | 等于 bundle 实际 sha256 |
| M8b | manifest.bundleSize | 等于 bundle 实际字节数（给出时） |
| M9 | manifest.mapSetHash | 按 §2 公式重算一致 |
| M10 | manifest.autoTravel | bool（给出时） |
| B0 | bundle | UnityPy 可加载、有对象、scenePath 在 container 场景列表 |
| R1 | bundle.Room | 存在 Dew.Core.Room 组件（M0-3 G4 判定项） |
| R2 | bundle.Room.RequireComponent | Room 根 GO 上 7 个 RoomComponent 齐全（Room.cs:12-18） |
| R3 | bundle.Room.m_IsActive | Room 根 GO inactive（客户端只登记 inactive scene object，NetworkClient.cs:912） |
| R4 | bundle.Room.NetworkIdentity.sceneId | Room 根 GO 带 NetworkIdentity 且 sceneId != 0 |
| R5 | bundle.Room.availableCameraAngles | 长度 >= 1（Room.cs:35/342-346） |
| R6 | bundle.NavMeshSurface.m_NavMeshData | NavMeshSurface 在 Room 根 GO 上且 m_NavMeshData 指向 bundle 内 NavMeshData（M0-4 G2b） |
| R7 | bundle.RoomMap.mapData.cells.size | size.x/y > 0（RoomMap.cs:42） |
| R8 / R8b | bundle.RoomMonsters.insertedCombatAreas | insertedCombatAreas >= 0；若 ==0 则需至少 1 个 Section_Monsters.combatAreaSettings == Yes(1)（RoomMonsters.cs:614） |
| R9 | bundle.RoomRewards | Room 根 GO 带 RoomRewards |
| S1 | bundle.RoomSection | 存在 >= 1 个 RoomSection |
| S2 | bundle.RoomSection.{vectors,_points,_triAreas,_nodes,_distanceToSections,area} | 每区向量多边形 >=6 点、烘焙字段非空、area>0 |
| S3 | bundle.Section_Monsters | 每个 RoomSection 的 GO 上带 Section_Monsters |
| H1 | bundle.Room_HeroSpawnPos | >= 1 个（Room.cs:481-486 空数组越界） |
| C1 | bundle.DewCamera.{mainCamera,uiCamera} | DewCamera 存在且两 PPtr 指向 bundle 内 Camera |
| C2 / C2b | bundle.UI Camera.{m_ClearFlags,m_Depth,m_CullingMask,orthographic} | clearFlags=4(Nothing)、depth=10、cullingMask=32、orthographic=true（M0-4 项） |
| F1 | bundle.Rift_RoomExit | 存在 Rift_RoomExit |
| F2 / F2b | bundle.Rift_RoomExit.fxCharge/fxOpen/fxLoop/fxLocked/fxUnlocked/fxActivate | 6 个 PPtr 非空且目标为 GameObject（Rift.cs:20-30） |
| F3 / F3b | bundle.*.NetworkIdentity.sceneId | Rift GO 带 NetworkIdentity 且 sceneId != 0、与 Room 的 sceneId 不同（NetworkClient.cs:914-920） |
| F4 | bundle.Rift_RoomExit.layer14Collider | Rift 子树内、直接子对象上存在 layer 14(Interactable) 的 Collider（ControlManager.cs:2273 LayerMasks.Interactable 交互检测） |

- 判定等级：PASS/FAIL 二值（无 warning 级）；异常捕获转为 B0 FAIL。
- 判定单依据：docs/开发_W10_M0-3_判定单.md 的 G4（RoomRoot 组件链）、M0-4 判定（G2b NavMeshData、UI 相机 clearFlags/depth/mask、layer14 Collider）。

## 6. 运行期加载入口（MapFramework，MapFrameworkPlugin.cs）

| 步骤 | 位置 | 行为 |
|---|---|---|
| 扫描包 | `MapFrameworkPlugin.cs:184-277 ScanMapPackages()` | 遍历 `<mod>/maps/*/manifest.json`，解析 mapId、displayName、scenePath、sceneName、bundle、bundleSha256、mapSetHash、attach.mode、attach.nodeIndex、attach.sceneName、attach.roomType、attach.scenePrefix、attach.applyTo、autoTravel；固定 nodeIndex 冲突 scan 时预检 `attach conflict (fixed)`（:251）；缺 mapId/scenePath/bundle 跳过并 warning；启动日志 `[MapFw] package mapId=… displayName=… scenePath=… attach=… nodeIndex=… autoTravel=… mapSetHash=…` |
| 哈希检查 | `MapFrameworkPlugin.cs:185-222 CheckMapSetHashChanges()` | 对比 mapseen.json；变了 → LogWarning（:200）+ `_hashNoticeShown` |
| 预载 bundle | `MapFrameworkPlugin.cs:266-358 LoadBundles()/AcquireBundle()` | 先查路径缓存 `_bundleByPath`，再扫 `AssetBundle.GetAllLoadedAssetBundles()` 找 `GetAllScenePaths()` 含 scenePath 的已加载 bundle 复用（t26 修重复加载 null），都没有才 `AssetBundle.LoadFromFile`；校验 `GetAllScenePaths()` 含 scenePath（否则 warning + skipped）；成功后 `p.loaded=true`；日志 `bundle loaded/reused(...) mapId=…`；无任何包时回退旧扁平 bundles |
| 居中提示 | `MapFrameworkPlugin.cs:265-280 TryShowHashChangedNotice()` | 首次 Update 轮询时 `InGameUIManager.ShowCenterMessageRaw` |
| 节点挂接 | `MapFrameworkPlugin.cs:577-689 RegisterMaps()`（`FindCandidates:497-572`，`ApplyPrimary:696-735`） | Update 每 0.5 s（:847）＋ `onWorldGenerated`（:114-123）→ 需要 `ZoneManager.instance != null && nodes.Count>0 && Mirror.NetworkServer.active`，否则按原因变化打一次 `[MapFw] register wait blocked=…`；候选解析（nodeIndex / sceneName+roomType+scenePrefix / nextNode）→ 幂等写入 `zm.SetRoomOverride(target, scenePath)`（仅当 roomOverride != scenePath）；日志 `[MapFw] register mapId=… node=N roomOverride '<old>' -> '<scenePath>' (room=… how=… applyTo=…) mapSetHash=…`；`autoTravel` 时 `TravelToNode(target)` |
| room 识别 | `MapFrameworkPlugin.cs:403-416 ActiveSceneIsRoom` | 先 Room.isActive，再 manifest.sceneNames / scenePrefixes，再 `_packages.Any(p => p.sceneName == name)`（:414），最后 hasRoomComp |
| 运行时修补 | `RunRoomFix:463` / `UiFix:480` / `FollowSetup:548` / `EnsureRiftInteractive` | M1-A 已有的相机/UI/裂隙修补，不变 |

日志前缀统一 `[MapFw]`。新增方法均为 `MapFrameworkPlugin` 的私有方法，`MapPackage` 为嵌套类。

### 6.1 把某张自定义地图挂到指定节点

1. 把 `<mapId>.bundle` 与 `manifest.json` 放进 `Mods/<Mod>/maps/<mapId>/`；**推荐**写 `"attach": {"mode": "sceneName", "sceneName": "Room_Forest_Boss_0", "roomType": "boss"}`（按原房间名；Boss 节点开一局就能走到；roomType 让没有 Forest Boss 房的局按节点类型回退——但池前缀不同（LavaLand）时仍拒绝）。`nodeIndex` 写法仍支持但不保证索引对应什么房间（`nodes[0]` 恒为起始房，ZoneManager.cs:2372-2379；Boss 节点索引由生成决定，ZoneManager.cs:2413）。**同一节点不要给两个包写同一个 attach 目标**：语义挂接会按 scan 顺序只取第一个为主写者，其余只在玩家走进该节点时生效（或在 manifest 里显式写 `"applyTo": "never"`）。
2. 启动游戏并进入一局（世界生成后 nodes 才有内容，日志 "Generated a map with N nodes"）；插件在世界生成回调内立刻（≤0.5 s）写入 `nodes[target].roomOverride = scenePath`，日志 `[MapFw] register mapId=… node=… roomOverride '' -> 'Assets/Scenes/…' (room=Room_Forest_Boss_0 how=sceneName:Room_Forest_Boss_0) mapSetHash=…`。
3. 玩家在世界地图走进该节点（如 Boss 节点）→ TravelToNode → roomOverride 优先于 room 字段（ZoneManager.cs:1426）→ 加载 bundle 内场景 → 日志 `[MapFw] room detected scene=Room_Min_Room …` + `apply start` / `apply done`。
4. 全自动验证（玩家不点节点）：manifest 置 `"autoTravel": true`，注册成功且当前节点 != N、无 transition 时调一次 `TravelToNode(N)`（日志 `[MapFw] register autoTravel mapId=… node=N (cur=…)`）。

## 7. 与 v0.1.2 接口文档/判定单的对应

- §3 组件矩阵：R1-R9、S1-S3、F1-F4 即 M0-3 判定单 G4 的 RoomRoot 组件链 + Rift 六件套 + 区烘焙。
- §6.5 sceneId：R4/F3/F3b 检查 0x5A5A0001（1515847681）/ 0x5A5A0002（1515847682）；自定义新房间建议 0x5A5Bxxxx+（构建器分配，校验器只要求非零且不重复）。
- §7.1 加载契约：B0/M5 + §6 LoadBundles 预载；§7.2 存档契约：nodes 是 SaveVar（ZoneManager.cs:136）+ mapSetHash 变化提示 §4。
- 未覆盖（留给后续）：NavMesh 连通性（M0-4 平面射线）、路径可达性、RoomProps 内容、RoomModifiers/RoomRifts 数据、音频；校验器只查契约必填与 M0 判定项，不做内容质量判定。


## 9. 独立地图 Mod（数据包 Mod，M1-I / t32）

从 M1-I 起，地图包可以**不放在 MapFramework 的 maps/ 里**：作者可以独立发布一个「纯数据 Mod」。

### 9.1 目录布局

```
Mods/<AuthorMod>/                     Mod 根（DewMod 载入它；不需要 DLL）
  about/metadata.json                 必需：{"id":"com.author.mymap","name":"MyMap","author":"Author","modVer":"0.1.0","supportedGameVer":["*"],"assemblies":[]}
  maps/<mapId>/                       Q2-A 布局不变
    manifest.json                     本规范 §2
    <bundle>                          manifest.bundle 指向的文件
  README.md                           可选
```

- `assemblies: []` = 纯数据 Mod（DewMod 读 metadata 但不会加载任何程序集；地图由 MapFramework 扫描）。
- `about/metadata.json` 必填 `id`/`name`/`author`（DewMod.AddMod 空则 InvalidMetadata）；`id` 全局唯一。
- `about/rooms.json` 在本 Mod 里可选（M1-I 运行时只读框架自己的 rooms.json；房间识别回退到 `Room.isActive` + 包 sceneName）。

### 9.2 扫描与冲突

- MapFramework `Start` → `ScanMapPackages`：先扫框架自己的 `maps/`，再 `ScanOtherModMaps` 扫 `Mods` 根下每个带 `about/metadata.json` + `maps/` 的 Mod 目录（以及 `DewMod.allMods` 的 path，支持装在 Mods 外的创意工坊 Mod）。同一路径只扫一次；`maps/` 子目录按名字排序。
- **mapId 全局唯一**：重复时先到者胜；后到者打一行 `[MapFw] duplicate mapId=<id> in <manifest> (mod=<Mod 名> modDir=<Mod 目录>) -> SKIPPED, already provided by <先到目录> (mod=<Mod 名>)`（LogOnce）。
- 日志：`package mapId=… mod=<Mod 名> modId=<id> dir=…`、`bundle loaded mapId=… mod=<Mod 名> path=…`、`start … sources=MapFramework:<id1>,…,<Mod 名>:<mapId>`。

### 9.3 校验

```
python validate_map_package.py <Mod 根目录>      # MT0-MT4 + 每个 maps/<mapId>/ 的全部包检查
python validate_map_package.py <Mod>/maps
python validate_map_package.py <Mod>/maps/<mapId>
```

MT0 metadata 存在且可解析 / MT1 id+name+author / MT2 assemblies 为数组（[] = 数据包）/ MT3 maps/ 子目录均有 manifest.json / MT4 about/rooms.json 可选。退出码 0/1/2 同 §1。

### 9.4 样例

`mod/MapTemplateMod/`（about/metadata.json + maps/room_template/{manifest.json, room_template.bundle}；bundle 108,912 B / sha256 `9072d66a7a9940b40614e456a8918489d67129a26ac64ba1cada5cd2611ecc9b`，manifest 1,650 B / sha256 `cc07fa54e55d0ead7890027282df6490a58b4823dfd43f924f847631a8197cd1`）。部署：复制到 `<游戏目录>/Mods/MapTemplateMod/`。若框架 `Mods/MapFramework/maps/room_template` 仍在，框架的先扫到 → 样例的包被 `duplicate mapId` 跳过（演示时先移走框架的那份）。

## 8. 变更记录

- v0.1.3（2026-12-16，engineer2，t32 / M1-I）：新增 §9 独立地图 Mod（数据包 Mod）布局、扫描顺序、mapId 冲突 LogOnce、校验器 Mod 根布局（MT0-MT4）、样例 mod/MapTemplateMod。
- v0.1（2026-12-15，engineer2，t23）：首版。Q2-A 布局、manifest 字段表、attach 3 模式、mapSetHash 公式、校验器 30+ 检查项、运行期加载入口。
- v0.1.2（2026-12-15，engineer2，t27 / M1-E）：修地图 UI 跳动——同一节点被两包互写 roomOverride（sceneName 共享 + 无幂等/冲突检查，Player.log 17:54 92 行 register）；新增 attach.roomType / scenePrefix / applyTo，RegisterMaps 幂等 + 主写者冲突检测 + 外部覆盖保护，校验器 M6c/M11；试作房 attach 加 roomType=boss，room_min_01 改 manual（空占位不挂真实节点）。
- v0.1.1（2026-12-15，engineer2，t26 / M1-D）：attach 新增 `sceneName` 模式（按 WorldNodeData.room 原房间名挂接；校验器 M6 同步）；修复 DewMod 重载导致 bundle 二次 `LoadFromFile` 返回 null（改为缓存/GetAllLoadedAssetBundles 复用）与 register 静默不执行（阻塞日志 + 0.5 s 轮询 + onWorldGenerated 回调）；试作房默认 attach 改为 sceneName=Room_Forest_Boss_0。
