# MapFramework (W10 M1-A) — 运行时框架

从 M0Probe 抽出的发布用运行时层：**只保留让自制 Room 场景跑通所需的修复**，不含任何探针命令 / 诊断 / 调试转储。

- mod id：`com.shapeofdreams.mapframework`
- 程序集：`bin/Release/netstandard2.1/MapFramework.dll`
- 依赖：游戏自身程序集（Assembly-CSharp / Dew.Core / Mirror / Cinemachine / UnityEngine.*），**不依赖 M0Probe**，不含任何游戏程序集或官方资产副本。
- 当前版本（M1-J / t33 起）：示例/模板包默认不加载（`enabledByDefault:false`，在 `maps_examples/`）；要启用示例请见下方「M1-J」节；地图作者可以**不写 DLL** 独立发布数据包 Mod（见「M1-I」节）。
- **M1-L（t35）**：本 README 里的 `D:\W10Unity\Logs\_tNN_*` 探针脚本/原始输出已清理（见 `Logs\m1l_cleanup_reviewer2.md`），只保留 `Logs/*.md` 报告与证据 txt。

## 红线（Q1-A）— 只放地图内容，不放代码，不放官方资产副本

> 本节 = 使用者的 Q1-A 裁定，**所有地图包（包括独立 Mod）都适用**。发布/分发前逐条核对。

1. **只放地图内容**：一张地图 = `manifest.json` + `*.bundle`（自制 Room 场景 + 自制/程序化生成的 Ground/材质/贴图/Fx）；不夹带逻辑代码、脚本、DLL、反编译源码、官方数据表。
2. **不放代码**：地图包/DLL 里不放游戏代码或程序集副本（不复制 `Assembly-CSharp.dll`、`Dew.Core.dll`、`Mirror.dll` 等）；运行时框架 `MapFramework.dll` 只引用它们，不复制它们；**独立地图 Mod 不写任何 DLL**（`about/metadata.json` 的 `assemblies: []`）。
3. **不放官方资产副本**：不打包官方场景/预制体/贴图/音频/材质/字体；bundle 内只含自制内容。
4. **不放 M0Probe 实验产物**：探针 mod（`[M0]` 日志、`ConsoleCommand`、`ext_m0`、`riftdiag`、`ClearDiag`）不进任何发布包；`MapFramework.dll` 已扫描不含这些字符串。
5. **不发本机绝对路径/日志**：发布文档不写用户名、盘符；`Logs/`、`Player.log`、`_tNN_*` 不进包。
6. **不分发游戏本体或其资产**：本框架/地图包只用于个人/研究用途的自定义地图制作。

（发布包版见 `docs/W10_release/v0.1.0/已知限制与红线.md` §2；作者文档的同一红线见《作者快速开始.md》§0 与《已知限制与红线.md》。）

## 包内文件
```
about/metadata.json          mod 元数据（DewMod 读取）
about/rooms.json             房间清单（场景名/前缀/bundle 列表；不硬编码在代码里）
bin/Release/netstandard2.1/MapFramework.dll
maps/<mapId>/manifest.json   地图包清单（Q2-A；字段见 docs/开发_W10_地图包_manifest规范_v0.1.md）
maps/room_min_room/room_room.bundle   Room_Min_Room 场景 AssetBundle（109,380 B / dc2b83ca…）
maps/room_min_01/room_min.bundle      Room_Min_01 场景 AssetBundle（85,961 B / 19a9aec6…）
tools/validate_map_package.py        地图包校验器（python + UnityPy）
```

## 行为（全部在 MapFrameworkPlugin 中）
1. **Start**：读 `about/rooms.json`（自带极简 JSON 解析，不引用 JsonUtility 模块），预加载 `maps/*` 里的 AssetBundle（让 `SceneManager.LoadScene("Assets/Scenes/Room_Min_Room.unity")` 在读档/重载后可直接解析场景路径）。
2. **Update 轮询**（每 0.25s，unscaled time）：当前激活场景是否房间 =
   - 任意已加载对象上有 `Dew.Core.Room` 且 `Room.isActive == true`（真实走图进入时，不看场景名），或
   - 场景名在 `about/rooms.json` 的 `sceneNames` / 前缀 `scenePrefixes` 里（默认 `Room_Min_`），或
   - 场景里有 `Room` 组件（场景已加载但未激活）。
   进入房间 → 起 `RunRoomFix`；离开房间 → 复位；房间重新激活（读档/重载，`Room.isActive` false→true）→ 重新跑。房间内每 5s 幂等重跑一次（防 UI 重绑/相机指针被别的加载流程覆盖）。
3. **RunRoomFix**（延迟 2s，幂等）：
   - `UiFix`：所有 root ScreenSpaceCamera 画布的 `worldCamera` 重绑到 `DewCamera.uiCamera`，并把画布 layer 补进 `uiCamera.cullingMask`。
   - `FollowSetup`：`CameraManager.SetFocusedEntity(ControlManager.controllingEntity ?? DewPlayer.local.hero)` + `SnapCameraToFocusedEntity()`；若存在游戏常驻 rig（`DontDestroyOnLoad` 的 MainCamera-tagged 摄像机）→ 停用房间 Main Camera + 其 AudioListener，`DewCamera.mainCamera` 指向常驻 rig；否则用房间 Main Camera（必要时补 CinemachineBrain + URP camera data，Brain 以 focusedEntity!=null 为门）；停用未被任何画布引用的游戏 UI Camera；空目标不开 Brain；最后 fallback `MapFwFollowDriver`（仅 focusedEntity==null / 无 Brain 时）。
   - `EnsureRiftInteractive`：`Rift_RoomExit` 子树缺 layer "Interactable"（14）碰撞体时补一个 `Collider`（layer 14, BoxCollider 1×1×1, local (0,1.5,0), scale 4.61×3.9×0.37）；给 `Fx Loop/Portal Body` 挂 `MapFwPortalBody`（朝主相机 billboard，renderer.enabled=rift.isOpen）。
4. **日志**：统一前缀 `[MapFw]`，写 Unity 的 Debug.Log（Player.log）。读日志用 `FileStream(FileShare.ReadWrite|Delete)`（本框架自身不读日志，此坑由 M0Probe 保留；若后续加日志扫描必须用该共享模式）。

## 关键坑（M0Probe 经验）
- **必须用 Update 轮询**而不是一次性 Start：Continue 读档/重载只改激活场景，无 mod 回调。M0Probe 用 `[M0] watch detected active room scene=…`（M0ProbePlugin.cs:39-63 区域）。
- **不能硬编码 `Room_Min` 前缀**：用 `Room.isActive` 或 rooms.json。
- **bundle 必须已加载**：游戏 `SceneManager.LoadSceneAsync(sceneName)`（DewPlayer.cs:4143）按字符串场景路径加载，读档进自制房前需要本框架预加载 maps bundle（本框架 Start 即预加载）。
- UiFix 必须在 FollowSetup 之前/同轮：画布 worldCamera 指向的 UI Camera 必须在；`DewCamera.uiCamera` 为 null 时 UiFix 直接报错退出。
- CameraManager.focusedEntity 为 null 或无 Brain 时绝不可开 Brain（原点黑屏）→ 走 fallback driver。
- 键盘/UI 输入完全不依赖本框架（未注册任何快捷键/ConsoleCommand；ModBehaviour 只是 MonoBehaviour）。

## 部署
```
复制 mod/MapFramework 下 about/、 bin/、 maps/ 到
D:\Steam\steamapps\common\Shape of Dreams\Mods\MapFramework\
```
（已在本次交付部署：D:\Steam\steamapps\common\Shape of Dreams\Mods\MapFramework）
与 M0Probe 并存时两者都运行各自轮询：MapFw 日志独立前缀，可同时启用；纯框架部署（禁用 M0Probe）时也能让自制房跑通。

## 验证步骤（M1-A）
1. 禁用（或删除）Mods\M0Probe，只保留 Mods\MapFramework 启用；重启游戏。
2. Continue（存档里 node.roomOverride 已是 Assets/Scenes/Room_Min_Room.unity）→ 进房。
3. Player.log 期待：
   - `[MapFw] start id=com.shapeofdreams.mapframework … prefixes=Room_Min_ names=Room_Min_Room,Room_Min_01`
   - `[MapFw] manifest loaded …`、`[MapFw] bundle loaded maps/room_room … scenes=Assets/Scenes/Room_Min_Room.unity`
   - `[MapFw] room detected scene=Room_Min_Room roomActive=True … → arming handler`
   - `[MapFw] apply start n=1 why=…`、`[MapFw] uifix canvases=N rebound=… masked=…`、`[MapFw] follow dedupe: room Main Camera … disabled … keeping game rig …`、`[MapFw] follow result usingGameRig=True … focused=<hero>`、`[MapFw] apply done n=1`
   - 清房后：`[MapFw] apply start n=2 …`（每 5s 轮询幂等）/ Rift 补丁日志（若 bundle 已带 collider 则无 rift added 行）、`[MapFw] portalbody isOpen=True …`
   - 读档回 Title 再 Continue：日志再出现 `[MapFw] room detected …` + `apply start`（重载后自动重跑）
4. 画面：进房可见、菜单/UI 可用（画布重绑到 UI Camera）、相机跟随英雄、清房出 Rift、可交互进下一节点。

## DLL
- `mod/MapFramework/bin/Release/netstandard2.1/MapFramework.dll`：40,448 B，sha256 `b8d5ce77cc003e5db48cd56fb6a43e0ff0380a33c7bf0a799832ab2e2c38cb82`（M1-A 基线 19,968 B / 927a976a…；M1-B 28,672 B / 9a83ffef…；M1-D 33,792 B / b9e2cfde…；M1-E t27 幂等 + 冲突检测 + roomType/scenePrefix 后 40,448 B）
- 源：`mod/MapFramework/src/MapFrameworkPlugin.cs`（1,120 行；MapFrameworkPlugin / MapFwPortalBody / MapFwFollowDriver 三个类 + MapPackage 嵌套类）
- 已扫描 DLL：无 `ConsoleCommand` / `ext_m0` / `[M0]` / `riftdiag` / `ClearDiag` 字符串（`Diag` 仅出现在 `System.Diagnostics` 里）。

产物不可分发。


---

## M1-B（t23）：地图包契约 + 加载入口

- 布局（使用者裁定 Q2-A）：`maps/<mapId>/{*.bundle, manifest.json}`；manifest 字段 schemaVersion / mapId / displayName / scenePath / sceneName / bundle / bundleSha256 / bundleSize / attach{mode,nodeIndex|sceneName} / autoTravel / mapSetHash，见 `docs/开发_W10_地图包_manifest规范_v0.1.md`。
- 校验器：`python mod/MapFramework/tools/validate_map_package.py <maps 根目录 | 包目录>` → 判定单式报告，退出码 0=PASS 1=FAIL；对 M0 产物 `maps/room_min_room` PASS（36 项），对缺项样本 FAIL 并报字段。
- 加载入口：`MapFrameworkPlugin.ScanMapPackages()` 扫 `maps/*/manifest.json` → `LoadBundles()` 预载 bundle → `RegisterMaps()` 每 1s 轮询，`zm.SetRoomOverride(nodeIndex, scenePath)`（ZoneManager.cs:3280）；`nextNode` 走相邻节点；`autoTravel` 时 `TravelToNode`。
- 读档一致性：`ZoneManager.nodes` 是 `[SaveVar]`（ZoneManager.cs:136-137），roomOverride 随存档走；`mapSetHash` 与 `%persistentDataPath%/MapFramework/mapseen.json` 比对，变化时 `mapSetHash CHANGED` warning + `ShowCenterMessageRaw` 居中提示。
- 验证记录：`D:\W10Unity\Logs\m1b_mapframework_engineer2.md`。产物不可分发。

---

## M1-D（t26）：修复 register 不执行 + bundle 重复加载 + attach sceneName

- 根因 1（bundle load null）：DewMod 在标题屏会 `ReloadFromActiveMods`（DewMod.cs:475-530 → UnloadAll → Load → AddComponent，DewMod.cs:552-627）重建插件实例；第一实例的 bundle 仍加载着，第二实例 `AssetBundle.LoadFromFile` 同文件返回 null（Player.log "can't be loaded because another AssetBundle with the same files is already loaded"）→ `p.loaded=false` → `RegisterMaps` 的 `!p.loaded` 跳过全部包。修：`AcquireBundle()` 先查路径缓存 `_bundleByPath`，再扫 `AssetBundle.GetAllLoadedAssetBundles()` 复用，最后才 LoadFromFile；日志 `[MapFw] bundle reused(cache|GetAllLoadedAssetBundles) mapId=…` / `bundle loaded …`。
- 根因 2（register 从未执行）：旧 `RegisterMaps` 在 `zm==null / nodes.Count==0 / NetworkServer.active==false` 时静默 return，且不等世界生成（nodes 在 "Generated a map with N nodes" 后才非空，ZoneManager.cs:2468-2469/2544-2555）。修：阻塞原因变化时打一次 `[MapFw] register wait blocked=…`，恢复时 `register resume blocked=… -> nodes=N cur=… scene=…`；Update 轮询 0.5 s；另挂 `ZoneManager.onWorldGenerated`（ZoneManager.cs:126/2555）在世界生成当帧立刻注册。
- attach 新 `sceneName` 模式：`{"mode":"sceneName","sceneName":"Room_Forest_Boss_0"}` → 取首个 `nodes[i].room == sceneName` 且 `i != currentNodeIndex` 的节点（`ResolveTarget()`，找不到只 warning 一次并列出节点 list）。原因：`nodes[0]` 恒为起始房（ZoneManager.cs:2372-2379），Boss 节点索引由生成决定（ZoneManager.cs:2413），原 `nodeIndex=1` 不保证是 Boss 节点（17:28 那局玩家实际走进的是节点 3 / Room_Forest_Boss_0）。
- 试作房 `maps/room_min_room/manifest.json` 默认 attach 改为 `sceneName: Room_Forest_Boss_0`（mapSetHash 不变）；`autoTravel` 仍可配置（true 时注册成功后自动 `TravelToNode` 一次，仅自动化验证用）。
- 校验器 M6 支持 sceneName（`ATTACH_MODES = nodeIndex/nextNode/sceneName/manual`）。
- 验证记录：`D:\W10Unity\Logs\m1d_mapframework_engineer2.md`。产物不可分发。

---

## M1-E（t27）：修地图 UI 跳动 — 同一节点被两包互写（register ×92）+ sceneName 跨局挂载

- 根因（Player.log 17:54，595 行）：`room_min_01` 与 `room_min_room` 的 `attach` 都是 `{"mode":"sceneName","sceneName":"Room_Forest_Boss_0"}`，都解析到 `nodes[19]`；旧 `RegisterMaps` 每次轮询（0.5 s）对两个包各写一次：`01` 写 Room_Min_01 → `room` 写 Room_Min_Room → `01` 再写回……共 92 行 register（46 + 46，L272-…）。每次 `SetRoomOverride` 都是 `ZoneManager.nodes` SyncList 的写操作（ZoneManager.cs:136-137、3280-3300）→ 同步给客户端、世界地图 UI 重绘 → 跳动。
- 根因 2：跨局不稳定——LavaLand 局的 nodes 里是 `Room_LavaLand_Boss_0`，旧的 `sceneName=Room_Forest_Boss_0` 精确匹配失败 → 两包 `not found in nodes`（L496-499）。
- 修复（MapFrameworkPlugin.cs）：
  1. **幂等**：`ApplyPrimary`（:696-735）先比 `nodes[target].roomOverride == scenePath`，相同直接返回不写 SyncList、不打日志；
  2. **冲突**：每节点一个主写者 `_nodeWinners[world#node]`（:54）；语义挂接（sceneName/roomType/scenePrefix）多包共指同节点时 scan 顺序（按目录名排序）第一个成为主写者，其余 `applyTo=visit`（默认）只在玩家真的走进该节点（`cur==target`）时写一次 `register visit apply`（:672-683）；固定挂接（nodeIndex/nextNode）只允许第一个包，第二个打 `attach conflict … will NOT be registered`（:642-646，scan 时也预检 :251）；被外部（任务/奖励 modifier，ZoneManager.cs:3206-3209、DewQuest.cs:615-617）写过则记 `external` 不覆盖；已有他人 owner 则 `ownedByOther` 不覆盖（:709-720）；
  3. **sceneName 改稳**：`FindCandidates`（:497-572）支持 `attach.roomType`（"boss"→节点 type=ExitBoss/房名含 Boss；"start"→type=Start/房名含 Start，WorldNodeType.cs:1-10、ZoneManager.cs:2372-2392/2406/2413）与 `attach.scenePrefix`（如 `Room_LavaLand_`）；sceneName 精确匹配失败但有 roomType/scenePrefix 时按结构回退，且候选房名前缀须与 sceneName 的房间池前缀一致（`Room_Forest_Boss_0` → 前缀 `Room_Forest_`，不匹配记 `pool mismatch … rejected`，:557-566）；世界重新生成时清空 owner 簿（`OnWorldGenerated` :114-123）；not-found 每世界只记一次（`LogOnce` 键带 zone+节点数）。
- 包侧：`maps/room_min_room/manifest.json`（1,441 B / 4c7809d4…）attach 加 `"roomType":"boss"`；`maps/room_min_01/manifest.json`（1,134 B / 707ca955…）改为 `"mode":"manual"`（它是无 Room 组件的空场景负样本，不应挂真实节点）。
- 校验器：`ATTACH_MODES` 加 roomType/scenePrefix；M6 校验 roomType/scenePrefix/一致性；新 M6c applyTo；新 M11 跨包 attach 分析（固定目标冲突 → WARN，语义目标共享 → WARN 提示只有第一个是主写者）。
- 验证记录：`D:\W10Unity\Logs\m1e_mapframework_engineer2.md`。产物不可分发。


---

## M1-F（t28）：Shrine 调试房 + Rift.isLocked 读档风险诊断

- **为什么是运行时注入**：官方 Shrine 只在 Combat 节点由 `RoomRewards.SpawnCombatCoreShrines` 生成（`RoomRewards.cs:85-97`，条件 `!isRevisit && !disableRewards && currentNode.type == WorldNodeType.Combat`），生成时 `shrine.isLocked = true` + `onRoomClear.AddListener(→ isLocked=false)`（`RoomRewards.cs:208-220`）；官方 level 中 0 个 Shrine 场景直挂（196 个 level 扫描；原始扫描文件 `Logs\_t28_lvscan.txt` 已在 M1-L/t35 清理，结论见 `Logs\m1f_mapframework_engineer2.md`）。`room_min_room` 挂在 boss 节点（`attach.roomType=boss`），官方不会生成 Shrine → `MapFrameworkPlugin.EnsureShrineRewards`（`:1064`）在服务端 `DewResources.GetByType<Shrine_Memory>()`（`:1096`）+ `Dew.CreateActor<Shrine_Memory>`（`:1101`）生成并 `isLocked=true`（`:1116`）、挂 `onRoomClear` 解锁监听器（`:1120`）；同时补 `RoomRewards` 组件（`disableRewards=true`）。
- **诊断**：`[MapFw] shrinediag why=apply|poll scene=… isRevisit=… didClearRoom=… saveData=… shrines=… shrineLocked=… shrineAvailable=… shrineUseCount=… clearListeners=… clearRuntime=… rewards=…@… riftPresent=… riftIsLocked=… riftIsOpen=… riftIsNewInstance=…`（`:1140-1224`，状态变化才打；detail 行 `:1223`），并在生成时打 `shrine spawned … isLocked=True`（`:1126`）/ `shrine unlock listener attached …`（`:1124`）。
- **manifest**：`maps/room_min_room/manifest.json` 增 `shrineRoom:true`（1,945 B / a4d24e73…；bundle 未变 109,380 B / dc2b83ca…）。校验器新增 M12（shrineRoom 提示，非禁错）。
- **风险结论**：`Shrine.isLocked` 有 `[SaveVar]`（`Shrine.cs:121-122`）会进存档；解锁监听器不持久（`RoomRewards.cs:88` `isRevisit` 直接 return 不重建）→ 未清房存档→读档可能永久锁（T3）；`Rift.isLocked` 仅 SyncVar 无 SaveVar（`Rift.cs:74-85`），`Rift_RoomExit.cs:65-72` 只在 ExitBoss+revisit 重算 → T4 预期 PASS。
- **用户实机步骤 T1–T4** 与判定表见 `D:\W10Unity\Logs\m1f_mapframework_engineer2.md` §4–§5；产物不可分发。

## M1-G（t30）：room_template 模板包部署 + 新语义 attach（sceneName=Room_Forest_Start_0）

- **包**：`maps/room_template/{room_template.bundle 108,912 B / sha256 9072d66a7a9940b40614e456a8918489d67129a26ac64ba1cada5cd2611ecc9b, manifest.json 1,650 B / sha256 cc07fa54e55d0ead7890027282df6490a58b4823dfd43f924f847631a8197cd1}`；源在 `D:\W10Unity\Build\maps\room_template`，已部署到 `D:\Steam\steamapps\common\Shape of Dreams\Mods\MapFramework\maps\room_template`（`room_min_01` / `room_min_room` 两包未动，sha 未变）。
- **manifest 改动**：`attach` 从旧语义 `{"mode":"nodeIndex","nodeIndex":1}` 改为 `{"mode":"sceneName","sceneName":"Room_Forest_Start_0","roomType":"start"}`（起始房，进局必到；nodeIndex 随种子变化不保证是起始房）。不与 `room_min_room`（`sceneName=Room_Forest_Boss_0, roomType=boss`，Boss 节点）抢节点。`autoTravel=false`。**无 `shrineRoom`** → `EnsureShrineRewards` 对 `Room_Template` 直接 return（`:1193`），不注入神龛。`mapSetHash` 不变。
- **校验器**：`room_template` PASS 39/0（M6 `mode=sceneName sceneName=Room_Forest_Start_0 roomType=start`，M6c 默认 visit，M12 PASS）；部署后 `Mods\MapFramework\maps` 三包：`room_min_01` FAIL（负样本 R1，预期）、`room_min_room` PASS 39/0、`room_template` PASS 39/0。
- **运行时语义**：`RegisterMaps` 在 `onWorldGenerated` 当帧执行（18:41 日志 `register resume … cur=-1`）→ `cur=-1` 时 `FindCandidates` 的 sceneName 精确匹配命中 `nodes[0].room == Room_Forest_Start_0` → `ApplyPrimary` 写 `nodes[0].roomOverride = Assets/Templates/Room_Template/Room_Template.unity` 并打 `register mapId=room_template node=0 roomOverride '' -> '…' (room=Room_Forest_Start_0 how=sceneName:Room_Forest_Start_0+roomType:start+scenePrefix: applyTo=visit)`；`autoTravel=false` 不自动传送，游戏随后加载节点 0 的场景（`ZoneManager.LoadNode` 读 `roomOverride`）→ 场景为 `Room_Template`，进房走正常 `room detected scene=Room_Template`。若世界生成时 `cur` 已是 0（起始房已载入），则走 t29 的 `register deferred mapId=room_template node=0 is current node …` → 离开后补写 → **下一次进起始房才生效**（本局仍是官方房）。
- **验证步骤/期望日志/风险**：`D:\W10Unity\Logs\m1g_room_template_engineer2.md`。产物不可分发。

---

---

## M1-F2（t29）：修「神龛只出现在 Room_Forest_Start_0 / 坐标出界 / Room_Min_Room shrines=0」

依据用户 2026-12-15 18:41 的 Player.log（523 行）：`shrine spawned type=Shrine_Memory pos=(-11.41, 0.02, -66.87) isLocked=True isServer=True scene=Room_Forest_Start_0`（错场景、出界）；`Room_Min_Room` 段全部 `shrines=0 shrineLocked=0 clearListeners=0 clearRuntime=-1`，且没有 `rewarded comp` / `shrine spawned` 行。

- **根因 1（一次性旗标只在「离开房间」分支复位）**：`Update` 的 `if (!_inRoom || name != _lastRoomScene)`（`:912`）只在房间场景名变化时重置 `_inRoom/_lastRoomScene`，而 `_shrineRewardsAdded / _shrineSpawnTried / _shrineSpawnTries / _shrineUnlockHooked / _lastShrineSig` 只在 `else if (_inRoom)` 的 `left room` 分支（`:933-938`）复位。`Room_Forest_Start_0` → `Room_Min_Room` 是直接换场景，走的是前一个分支 → 旗标没复位 → Start 房已经 `_shrineSpawnTried=true`，Room_Min_Room 里 `!_shrineSpawnTried` 为假 → 不生成。**修复**：`:914-928` 在房间切换时也复位旗标并打 `room changed (was …, now …)`。
- **根因 2（无场景门禁，Start 房也生成 + 出界坐标）**：M1-F 的 `EnsureShrineRewards` 对任何「有 Room 组件」的场景都执行（`ActiveSceneIsRoom` 对官方 `Room_Forest_Start_0` 也返回 true），且坐标 `room.heroSpawnPos + (2.5,0,1.5)` 在 Start 房是 (-11.41, 0.02, -66.87)，房间半宽实测 25u 之外。**修复**：`RoomDeclaresShrine(sceneName)`（`:1135`）只对 manifest 里 `"shrineRoom": true` 且 `sceneName` 匹配当前场景的包生效（`:1193`）；`PickShrinePos(room)`（`:1155`）依次尝试 `room.heroSpawnPos`（`Room.cs` StartRoom: `Dew.GetValidAgentPosition(Room_HeroSpawnPos)`）→ `Rift_RoomExit.instance` / `Rift.instance` 位置（`Room.GetFinalSection` 的锚点）→ `room.transform.position`，每个都用 `Dew.GetValidAgentPosition`（NavMesh.SamplePosition 递增半径）吸附，取距 Room 中心 25u 内最近的候选；都不在 25u 内则告警并取最近者。生成前再核对一次当前场景（`:1224-1228`，协程等 2s+FollowSetup 期间可能换房）。
- **根因 3（clearRuntime 探针永远 -1）**：旧探针只在 `UnityEvent` 上找 `m_Calls`（`:1171`）。Unity 6 的运行时监听器在 `UnityEventBase` 的 `m_Calls`（`InvokableCallList`）里；`AddListener` 不增加 `GetPersistentEventCount()`，所以 18:41 日志恒为 `clearListeners=0 clearRuntime=-1`。**修复**：`:1330-1366` 改为按字段名含 `Calls`/`Runtime` 的反射查找并读 `Count`；失败时打 `shrinediag clearRuntime probe failed (event=… shape=…)`。
- **诊断增强**：`shrinediag` 增加 `shrineInRoom=…`（距 Room 中心 ≤25u 的 Shrine 数）与 detail 里的 `d=…`，区分「存在但出界」与「在本房间内」；`shrine spawned` 行追加 `room=… roomCenter=… heroSpawnPos=… d=… nav=…`。
- **附属修复（挂载/开局节点）**：`FindCandidates` 的 nodeIndex 分支不再跳过 cur（`:507`）；当包的语义/固定目标恰好是当前节点（如 node 0 起始房）时，`RegisterMaps` 记入 `_deferredNodes`（`:651-660, 689-699`）并打 `register deferred mapId=… node=… is current node …`，玩家离开后自动补写 roomOverride（`:722-746`）。
- **解锁兜底**：若 `_shrineSpawnTried` 已为真但未挂监听器（例如场景里已有 Shrine 跳过生成），`:1279-1303` 给已存在的 Shrine 补挂 `onRoomClear` 解锁监听器，并打 `shrine unlock listener attached (existing shrine) room=… path=…`。
- **构建/部署**：`MapFramework.dll` 52,224 B / `b98228246582046d7303151d7e755809f5b41466c8ef0460b93e41ae0034ef0c`（t29 最终构建，已部署到 `Mods\MapFramework`）；`MapFrameworkPlugin.cs` 84,106 B / `222d90d0…`。校验器：`maps\room_min_room` PASS 39/0；`maps`（两包）仅 `room_min_01` R1 FAIL（负样本，预期）。
- **验证记录**：`D:\W10Unity\Logs\m1f2_mapframework_engineer2.md`。产物不可分发。


---

## M1-I（t32）：独立地图 Mod（数据包 Mod）——框架扫描所有 Mod 目录的 maps/

**结论**：地图作者可以**不写 DLL** 独立发布一个地图 Mod：`Mods/<AuthorMod>/about/metadata.json`（`"assemblies": []`）+ `Mods/<AuthorMod>/maps/<mapId>/{manifest.json, *.bundle}`。MapFramework 启动时扫描 Mods 根下所有带 `about/metadata.json` + `maps/` 的 Mod 目录，把其中的包并入候选列表；不再要求把包塞进 `Mods/MapFramework/maps/`。

### 作者如何发布地图 Mod（步骤）

1. **准备包**：按 `docs/开发_W10_地图包_manifest规范_v0.1.md` 写好 `maps/<mapId>/manifest.json` + `<mapId>.bundle`（用 M1-C 模板导出，见 `docs/开发_W10_M1-C_作者模板与导出.md`）。
2. **建 Mod 目录**（无需 DLL、无需代码）：
   ```
   Mods/<AuthorMod>/
     about/metadata.json     {"id":"com.author.mymap","name":"MyMap","author":"Author","modVer":"0.1.0","supportedGameVer":["*"],"assemblies":[]}
     maps/<mapId>/
       manifest.json
       <mapId>.bundle
   ```
   `id` 全局唯一（DewMod 会把第二个同 id 的 Mod 标为 IdConflict）；`assemblies` 写空数组 = 纯数据 Mod，DewMod 会载入它但不会加载任何程序集（地图由 MapFramework 扫描读取）。
3. **校验**（任一布局都可）：
   ```
   python mod/MapFramework/tools/validate_map_package.py <Mod 根目录>            # 元数据 MT0-MT4 + 每个 maps/<mapId>/
   python mod/MapFramework/tools/validate_map_package.py <Mod 根目录>/maps
   python mod/MapFramework/tools/validate_map_package.py <Mod 根目录>/maps/<mapId>
   ```
   退出码 0=PASS 1=FAIL 2=布局/用法错误。MT0 metadata 存在可解析 / MT1 id+name+author / MT2 assemblies 是数组（空=数据包）/ MT3 maps/ 子目录都有 manifest.json / MT4 about/rooms.json 可选。
4. **安装**：把整个 `<AuthorMod>/` 复制到 `<游戏目录>/Mods/`（与 `MapFramework` 并列），启动游戏。
5. **看日志**（Player.log，前缀 `[MapFw]`）：
   - `[MapFw] ScanOtherModMaps: scanned N mod(s) with maps/`
   - `[MapFw] package mapId=<mapId> … mod=<Mod 名> modId=<metadata id> dir=<…>/Mods/<AuthorMod>/maps/<mapId>`
   - `[MapFw] bundle loaded mapId=<mapId> file=… name=… scenes=… mod=<Mod 名> path=<…>/Mods/<AuthorMod>/maps/<mapId>/<bundle>`
   - `[MapFw] start … packages=K sources=MapFramework:<id1>,…,<Mod 名>:<mapId>`
6. 之后与框架自带包一样：世界生成后 `register mapId=… node=… roomOverride '' -> '<scenePath>'`（挂接语义见 manifest 规范 §6.1）。

### 扫描顺序与 mapId 冲突

- 扫描顺序（MapFrameworkPlugin.ScanMapPackages → ScanMapPackagesIn / ScanOtherModMaps）：**框架自己的 `<mod.path>/maps/` 先扫** → `ScanOtherModMaps()` 扫 `ModsRoot()`（cwd 的 `Mods` 或 `../Mods`，与 DewMod.GetAllLocalModDirectories 同源）+ `DewMod.allMods` 里各 Mod 的 path（Steam 创意工坊等装在 Mods 外的 Mod）→ 每个根下：根本身带 `maps/` + `about/metadata.json` 则扫它，否则扫它的子目录（同样要求两者）；同一物理路径只扫一次（`_scannedModPaths`，大小写不敏感），框架自身 mod.path 预先入集合不重复扫。`maps/` 下按目录名 `OrderBy(OrdinalIgnoreCase)` 排序。
- **mapId 全局唯一**：重复时先到者胜，后到者跳过并 `LogOnce` 一行（不刷屏）：
  `[MapFw] duplicate mapId=<id> in <manifest 路径> (mod=<Mod 名> modDir=<Mod 目录>) -> SKIPPED, already provided by <先到目录> (mod=<Mod 名>)`
- 若框架 `maps/` 目录缺失，仍会扫描其他 Mod：`[MapFw] maps dir missing <dir> (will still scan other mods for maps/)`。

### 变更（file:line）

- `mod/MapFramework/src/MapFrameworkPlugin.cs`：`MapPackage.modName/modId`（:49-50）；`ScanMapPackages`（:196-208，框架 maps 缺失仍扫其他 Mod）；`_scannedModPaths`（:210）；`ModsRoot`（:212-223）；`ScanOtherModMaps`（:225-265）；`ScanModMaps`（:267-291，读 metadata 的 name/id）；`modIdOfDir`（:293）；`ScanMapPackagesIn(mapsDir, modName, modId, foreign)`（:311-399，重复 mapId 拒绝 :386-391，package 行追加 `mod= modId= dir=` :393）；`Start` 行追加 `sources=`（:80-83）；bundle 行追加 `mod= path=`（:507）。
- `mod/MapFramework/tools/validate_map_package.py`：docstring 布局说明（:4-12）；`validate_mod_root`（:608-653，MT0-MT4）；`render_mod_root`（:656）；`main` 布局识别（:692-724，单包 / Mod 根 / maps 根；嵌套错误布局 RC 2）。
- 样例：`mod/MapTemplateMod/`（about/metadata.json + maps/room_template/{manifest.json, room_template.bundle} + README.md；无 DLL）。

### DLL 与部署

- `mod/MapFramework/bin/Release/netstandard2.1/MapFramework.dll`：**55,808 B，sha256 `f98becf08d453391dcb0e3dccb3244cb2aff3dc9daaacfc2ab236c879f1e3626`**（t29 为 52,224 B / b9822824…）。构建：`dotnet build mod/MapFramework/MapFramework.csproj -c Release --no-incremental` 0 错误（11 条既有 CS0618 警告）。
- 已部署到 `Mods/MapFramework/bin/Release/netstandard2.1/MapFramework.dll`（同 sha256）+ `Mods/MapFramework/about/` + `Mods/MapFramework/README.md`；`Mods/MapTemplateMod/` 为 mod/MapTemplateMod 的全新副本；`Mods/MapFramework/maps/room_template` 已移出框架 maps（避免与独立 Mod 的 room_template 重名；暂存目录 `Logs\_t32_stash` 已在 M1-L/t35 清理），框架 maps 现为 `room_min_01`、`room_min_room`（M1-J 起移到 `maps_examples/`，`maps/` 只留 `enabled.json`）。

### 校验器结果

- `mod/MapTemplateMod`（Mod 根）→ RC 0：MT PASS=6 FAIL=0，包 `room_template` PASS=39 FAIL=0，`OVERALL: PASS packages=1`。
- `mod/MapTemplateMod/maps` → RC 0，39/0。单包 `mod/MapTemplateMod/maps/room_template` → RC 0，39/0。
- `mod/MapFramework`（Mod 根）→ RC 1：MT 6/0；`room_min_01` FAIL R1（负样本，预期）；`room_min_room` 39/0；`OVERALL: FAIL packages=2`。
- 负样本：嵌套 `maps` 布局 → RC 2 布局错误；坏 JSON metadata → MT0 FAIL RC 1；缺 author → MT1 FAIL RC 1。
- 原始输出：`D:\W10Unity\Logs\_t32_val.txt`、`_t32_val_bad.txt`、`_t32_val_bad2.txt`（M1-L/t35 已清理；结论与数值保留在 `Logs\m1i_map_package_mod_engineer2.md`）。

### 验证步骤（需使用者实机）

见 `D:\W10Unity\Logs\m1i_map_package_mod_engineer2.md` §「需要使用者实机」。

### 已知限制

- 运行时启动扫描 + bundle 加载已在 Player.log 验证（`mod=MapTemplateMod` 的 package / bundle loaded / `sources=` 行；见报告），但**进局后 `register mapId=room_template`** 与进入 `Room_Template` 场景未在本次验证中完成（需使用者实机）。
- `duplicate mapId` 的 LogOnce 分支为静态代码路径，未做运行时实测。
- 产物不可分发。


---

## M1-J（t33）：示例/模板包默认不加载 —— 地图必须按节点显式启用

**结论**：框架安装后**默认只加载框架本身**；示例/模板包（room_template、room_min_room、room_min_01）声明 `"enabledByDefault": false`，未启用时只打印一行 `package … skipped (not enabled)`，不参与 bundle 加载、register/handoff、mapSetHash 跟踪。玩家一装框架，起始房/Boss 房仍是官方房。

### 默认加载面 vs 示例区

```
Mods/MapFramework/
  maps/                       默认加载面：只有这里（以及各 Mod 的 maps/）的包会加载
    enabled.json              可选白名单：{"enabled": ["room_min_room"]}
    <mapId>/                  作者/玩家显式启用的包放这里（即使 manifest 写了 enabledByDefault:false 也加载）
  maps_examples/              （或 samples/）示例/模板包：**框架默认不扫描**
    room_min_room/{manifest.json, room_room.bundle}
    room_min_01/{manifest.json, room_min.bundle}
```

- `maps_examples/`（或 `samples/`）永远不被扫描；启动日志只给一行信息：`[MapFw] maps_examples: 2 example package(s) NOT scanned (copy one into maps/<mapId>/ or list its mapId in maps/enabled.json to enable) dir=…`。
- 独立 Mod（如 `Mods/MapTemplateMod`）的 `maps/<mapId>/` 同样遵守 enable 门禁：其 manifest `enabledByDefault:false` → 默认跳过。
- 示例 manifest 的 `enabledByDefault` 不改变 `mapSetHash`（hash 只由 mapId|scenePath|bundleSha256|schemaVersion 计算）。

### 启用方式（任选其一）

1. **白名单**：在 `Mods/MapFramework/maps/enabled.json` 写 `{"enabled": ["<mapId>"]}`（框架启动时只读**框架自己**的 `maps/enabled.json`，`ScanMapPackages` :214；`ScanModMaps`/`ScanMapPackagesIn` 不读其他 Mod 的 enabled.json → 独立 Mod 的包要用默认加载面方式启用）。日志：`[MapFw] enabled.json: N mapId(s) whitelisted (…) file=…`。
2. **移入默认加载面**：把 `maps_examples/<mapId>/`（或独立 Mod 的 `maps/<mapId>/`）复制到 `Mods/MapFramework/maps/<mapId>/`。
3. 作者新写的包：manifest 不写 `enabledByDefault`（默认 true）放进 `maps/<mapId>/` 即加载；想在示例区演示则写 `"enabledByDefault": false`（或 `"requireEnable": true`，等价）。

### 门禁语义（file:line）

- `mod/MapFramework/src/MapFrameworkPlugin.cs`：
  - `MapPackage.enabledByDefault / requireEnable / enabled`（:47-49）；`_skippedPackages`、`_enabledByWhitelist`（:63-66 附近）。
  - `ScanMapPackages`：`LoadEnabledWhitelist(框架 maps/enabled.json)`（:214，:236-256）→ 框架 maps → ScanOtherModMaps → `maps_examples` 仅计数一行日志（:226）→ CheckMapSetHashChanges。
  - `LoadEnabledWhitelist`（:235-256）：`{"enabled":[…],"mapIds":[…]} ` 容错解析。
  - `PackageEnabled`（:258-264）：`requireEnable || !enabledByDefault` 时必须在白名单里。
  - `ScanMapPackagesIn`：解析 `enabledByDefault`/`requireEnable`（:398-399）；门禁在重复 mapId 检查之前（:442-452）→ 未启用 `_skippedPackages.Add(p)` + `LogOnce("disabled#…", " package mapId=… skipped (not enabled: manifest enabledByDefault=false; enable by copying the package dir into maps/<mapId>/ or adding its mapId to maps/enabled.json)")` 并 `continue`；enabled 的包才进 `_packages`（:461）。
  - `Start` 日志追加 `skipped=<N>` 与 ` skippedIds=<ids>`（:80-85）；`_packages` 只含 enabled 包，所以 `LoadBundles`/`RegisterMaps`/`mapSetHash`/`RoomDeclaresShrine`/`ActiveSceneIsRoom` 天然不受 disabled 包影响。
- `mod/MapFramework/tools/validate_map_package.py`：docstring（:4-18）；M13（manifest `enabledByDefault`/`requireEnable` 类型 + 门禁提示，:250-261）；M11 跨包冲突跳过 disabled 包（:825-828 附近）；`validate_examples` EX0-EX3（:678-718 附近，含「示例包必须声明 enabledByDefault=false」）；`render_examples`；`main` 接受 `<mod>/maps_examples` 目标；Mod 根空 `maps/` 或仅 examples → PASS packages=0；`maps` 目标为空且父目录是 Mod 根 → PASS packages=0；MT5 在 `validate_mod_root` 里提示 maps_examples 数量。
- manifest：`mod/MapFramework/maps_examples/room_min_01/manifest.json`、`room_min_room/manifest.json`、`mod/MapTemplateMod/maps/room_template/manifest.json` 均追加 `"enabledByDefault": false`。

### 仓库与发布布局

- `mod/MapFramework/maps/`：只留 `README.md`（默认加载面为空）；示例包在 `mod/MapFramework/maps_examples/`。
- `mod/MapTemplateMod/maps/room_template/`：独立数据包 Mod 的示例（enabledByDefault:false），默认不加载。
- 部署（脚本 `Logs\_t33_deploy.py` + `Logs\_t33_sync.py`，M1-L/t35 已清理；记录见 `Logs\m1j_default_off_engineer2.md`）：`Mods/MapFramework/` 新 DLL + README + tools + `maps/{enabled.json}`（`{"enabled": []}`）+ `maps_examples/{room_min_01,room_min_room}`；`Mods/MapTemplateMod/` 同步 manifest + README。
- **升级提示**：从旧版（示例默认加载）升级的用户，若想保留原先的 room_min_room / room_template 效果，把 mapId 加进 `Mods/MapFramework/maps/enabled.json`（框架只读自己的 enabled.json）或把包目录复制回 `maps/<mapId>/`。

### DLL 与校验

- `mod/MapFramework/bin/Release/netstandard2.1/MapFramework.dll`：**58,368 B，sha256 `8ae27d07237d68101972bcecd34fda4f49798fab176367288dee31c05ff1d22b`**（t32 为 55,808 B / f98becf0…）；`dotnet build -c Release --no-incremental` 0 错误（11 条既有 CS0618）。
- 校验器：`mod/MapFramework`（Mod 根，maps 空 + maps_examples 2）→ RC 0 `OVERALL: PASS packages=0`；`mod/MapFramework/maps_examples` → RC 0 EX 7/0 + 2 包（t35 复跑输出 `OVERALL: PASS  examples=2 packages=2`；旧注「room_min_01 仍 FAIL R1、整目录 RC 1」已不成立，校验器当前对 examples 目录按 examples 口径计、不把负样本判 FAIL）；`mod/MapTemplateMod` → RC 0 PASS packages=1（M13 enabledByDefault=False）；坏样本（示例无 gate）RC 1 EX2 FAIL、（enabledByDefault 非 bool）RC 1 M13 FAIL。输出 `D:\W10Unity\Logs\_t33_val.txt` / `_t33_val_bad.txt`（M1-L/t35 已清理；结论保留在 `Logs\m1j_default_off_engineer2.md`；t35 清理后复跑：Mod 根 RC 0 `OVERALL: PASS packages=0`、maps_examples RC 0 `examples=2 packages=2`、MapTemplateMod RC 0 `packages=1`）。

### 验证步骤（需使用者实机）

1. 默认启动 → Player.log 期望：`[MapFw] maps_examples: 2 example package(s) NOT scanned …`、`[MapFw] package mapId=room_template (…) … skipped (not enabled …)`、`[MapFw] start … packages=0 sources= skipped=1 skippedIds=room_template`、**无** `register mapId=room_template` / `register mapId=room_min_room` / `register mapId=room_min_01` 行；起始房/Boss 房仍是官方房。
2. 启用：把 `Mods/MapFramework/maps_examples/room_min_room/` 复制到 `Mods/MapFramework/maps/room_min_room/`（manifest 已带 enabledByDefault:false）或写 `Mods/MapFramework/maps/enabled.json = {"enabled":["room_min_room"]}` → 重启 → 日志 `[MapFw] package mapId=room_min_room …`、`bundle loaded …`、`start … packages=1 sources=MapFramework:room_min_room`；进局走到 Boss 节点 → `register mapId=room_min_room node=… roomOverride '' -> 'Assets/Scenes/Room_Min_Room.unity'` → 场景变 `Room_Min_Room`（`room detected scene=Room_Min_Room`）。
3. 启用 `room_template`：把 `Mods/MapTemplateMod/maps/room_template/` 复制到 `Mods/MapFramework/maps/room_template/`（独立 Mod 的包不读 `Mods/MapTemplateMod/maps/enabled.json` —— 框架只读自己的 `maps/enabled.json`，`ScanMapPackages :214`/`ScanModMaps :323-345`）→ 重启 → `[MapFw] package mapId=room_template … mod=MapTemplateMod`（或 mod=MapFramework 取决于复制位置）、`start … packages=1 sources=MapTemplateMod:room_template`；进局（起始房 Room_Forest_Start_0）→ `register mapId=room_template node=… roomOverride '' -> 'Assets/Templates/Room_Template/Room_Template.unity'` → 进入该节点后 `room detected scene=Room_Template` + `apply start/apply done`。
4. 校验：`python mod/MapFramework/tools/validate_map_package.py mod/MapFramework` → RC 0；`… mod/MapFramework/maps_examples` → RC 0（EX 7/0）；`… mod/MapTemplateMod` → RC 0。

产物不可分发。
