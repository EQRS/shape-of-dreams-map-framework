# -*- coding: utf-8 -*-
"""W10 地图包校验器 (M1-B, t23).

用法:
    python validate_map_package.py <地图包目录 | maps 根目录 | Mod 根目录> [--json <out.json>] [--quiet]

布局（M1-I / t32 起都支持；M1-J / t33 增加 maps_examples）:
    * 单包:      <任意>/<mapId>/{manifest.json, *.bundle}  或  maps/<mapId>/
    * 框架 maps: <mod>/maps/<mapId>/...
    * 独立地图 Mod（数据包 Mod，无 DLL）: <mod>/about/metadata.json + <mod>/maps/<mapId>/...
      直接传 <Mod 根目录> 也会先做 Mod 元数据基本检查（id/name/author 必填、assemblies 可为 []），
      再校验其 maps/<mapId>/ 下的每个包（独立布局 = 与框架 maps/ 同样的 Q2-A 布局，只是根目录不同）。
    * 示例包目录: <mod>/maps_examples/（或 samples/）—— 框架默认不扫描；每个子目录是一个完整包，
      必须声明 "enabledByDefault": false（或 "requireEnable": true）。传 <mod>/maps_examples 也会做 EX0-EX3 + 包检查。
    * 启用门禁（M1-J）: manifest 声明 enabledByDefault=false 的包默认不加载（只打印一行 skipped (not enabled)），
      启用方式：把包目录复制/移动到 maps/<mapId>/，或把 mapId 加进 maps/enabled.json 的 {"enabled":[...]}。

对每个 maps/<mapId>/ 目录:
  1) manifest.json 是否存在 / JSON 可解析 / 必填字段 / 类型 / 取值范围 / mapSetHash 与 bundle sha 是否一致;
  2) bundle 内场景对象是否满足 W10 §1.4 Room 契约 (B2 直挂) 与 M0-4/M0-5 已判定项:
     Room 根 (含 7 个 RequireComponent + NetworkIdentity sceneId!=0 + NavMeshSurface+NavMeshData + 根 inactive)
     Rift_RoomExit (fxCharge/fxOpen/fxLoop/fxLocked/fxUnlocked/fxActivate 全部非空, NetworkIdentity sceneId!=0 且与 Room 不同)
     Rift 子树存在 layer 14(Interactable) Collider
     RoomMonsters.insertedCombatAreas (>=0; 若 0 则需有 Section_Monsters.combatAreaSettings == Yes(1) 的区)
     RoomSection (>=1; vectors 多边形>=6 点, _points/_triAreas/_nodes/_distanceToSections 非空, area>0)
     Section_Monsters (每个 RoomSection 同 GO 带 Section_Monsters)
     RoomRewards 存在
     RoomMap.mapData.cells.size.x/y > 0
     Room.availableCameraAngles 长度 >= 1
     NavMeshSurface.m_NavMeshData != null
     DewCamera (mainCamera/uiCamera 非空 PPtr)
     UI Camera (clearFlags==4 Nothing, depth==10, cullingMask==32) 且 DewCamera.uiCamera 指向它
     Room_HeroSpawnPos >= 1
  3) 输出带 file:line / 字段名的可读错误; 退出码 0=PASS 1=FAIL 2=用法错误。

依赖: UnityPy（pip install UnityPy，或设 $PYLIBS 指向含 UnityPy 的目录，或放到校验器旁的 pylibs/），由 PYTHONUTF8=1 运行。
       校验器自身不需要游戏 / 不需要 Unity 工程；离线只读 manifest + bundle。
"""
import sys, os, json, io, hashlib, glob

try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass

# UnityPy search order:
#   1) $PYLIBS env var (a folder containing a UnityPy package)
#   2) <this script>/pylibs  or  <this script>/../pylibs  (portable: drop pylibs/ next to the validator)
#   3) Windows default local cache folder of the W10 dev environment (optional; absent => validator reports
#      FAIL B0 "no UnityPy" and exits 1)
def _pylib_dirs():
    here = os.path.dirname(os.path.abspath(__file__))
    return ([os.environ.get("PYLIBS")] if os.environ.get("PYLIBS") else []) + [
        os.path.join(here, "pylibs"),
        os.path.join(here, "..", "pylibs"),
        # optional dev cache folder on Windows: <home>\W10Unity\pylibs
        os.path.join(os.path.expanduser("~"), "W10Unity", "pylibs"),
    ]


DEFAULT_PYLIBS = _pylib_dirs()[0] if os.environ.get("PYLIBS") else os.path.join(os.path.dirname(os.path.abspath(__file__)), "pylibs")
for _p in _pylib_dirs():
    if _p and _p not in sys.path:
        sys.path.insert(0, _p)

SCHEMA_VERSION = 1
ATTACH_MODES = ("nodeIndex", "nextNode", "sceneName", "roomType", "scenePrefix", "manual")
ROOM_TYPES = ("boss", "start")
APPLY_TO = ("primary", "visit", "never")
REQUIRED_MANIFEST = ("schemaVersion", "mapId", "displayName", "scenePath", "bundle", "attach", "mapSetHash")
RIFT_FX = ("fxCharge", "fxOpen", "fxLoop", "fxLocked", "fxUnlocked", "fxActivate")
ROOM_REQUIRES = ("RoomMap", "RoomMonsters", "RoomProps", "RoomRifts", "RoomRewards", "RoomModifiers", "RoomEditorMaintenance")
UI_CAMERA_CLEAR_NOTHING = 4
UI_CAMERA_DEPTH = 10
UI_CAMERA_MASK = 32
INTERACTABLE_LAYER = 14


def sha256_file(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def map_set_hash(map_id, scene_path, bundle_sha, schema_version):
    raw = "|".join([map_id, scene_path, bundle_sha, str(schema_version)])
    return "sha256:" + hashlib.sha256(raw.encode("utf-8")).hexdigest()


class Check:
    def __init__(self):
        self.items = []

    def add(self, cid, status, field, message):
        self.items.append({"id": cid, "status": status, "field": field, "message": message})

    def ok(self, cid, field, message=""):
        self.add(cid, "PASS", field, message)

    def fail(self, cid, field, message):
        self.add(cid, "FAIL", field, message)

    def result(self, cond, cid, field, message):
        if cond:
            self.ok(cid, field, message)
        else:
            self.fail(cid, field, message)
        return cond

    @property
    def failed(self):
        return [i for i in self.items if i["status"] == "FAIL"]


def validate_manifest(pkg_dir, chk):
    mp = os.path.join(pkg_dir, "manifest.json")
    if not os.path.exists(mp):
        chk.fail("M0", "manifest.json", "缺少 manifest.json: " + mp)
        return None
    try:
        with open(mp, "r", encoding="utf-8-sig") as f:
            m = json.load(f)
    except Exception as e:
        chk.fail("M0", "manifest.json", "JSON 解析失败: %s (%s)" % (mp, e))
        return None
    if not isinstance(m, dict):
        chk.fail("M0", "manifest.json", "顶层必须是 JSON object")
        return None
    chk.ok("M0", "manifest.json", "存在且 JSON 可解析")
    # required fields
    missing = [k for k in REQUIRED_MANIFEST if k not in m]
    if missing:
        chk.fail("M1", "manifest.*", "缺少必填字段: " + ", ".join(missing))
    else:
        chk.ok("M1", "manifest.*", "必填字段齐全: " + ", ".join(REQUIRED_MANIFEST))
    # schemaVersion
    sv = m.get("schemaVersion")
    if sv != SCHEMA_VERSION:
        chk.fail("M2", "manifest.schemaVersion", "schemaVersion 必须为 %d，实际=%r" % (SCHEMA_VERSION, sv))
    else:
        chk.ok("M2", "manifest.schemaVersion", "= %d" % sv)
    # mapId
    map_id = m.get("mapId")
    folder = os.path.basename(os.path.normpath(pkg_dir))
    if not isinstance(map_id, str) or not map_id:
        chk.fail("M3", "manifest.mapId", "mapId 必须是非空字符串，实际=%r" % (map_id,))
    elif map_id != folder:
        chk.fail("M3", "manifest.mapId", "mapId(%r) 必须等于目录名(%r)" % (map_id, folder))
    else:
        chk.ok("M3", "manifest.mapId", "= %r (与目录名一致)" % map_id)
    # displayName
    dn = m.get("displayName")
    if not isinstance(dn, str) or not dn.strip():
        chk.fail("M4", "manifest.displayName", "displayName 必须是非空字符串，实际=%r" % (dn,))
    else:
        chk.ok("M4", "manifest.displayName", repr(dn))
    # scenePath
    sp = m.get("scenePath")
    if not isinstance(sp, str) or not sp.startswith("Assets/") or not sp.endswith(".unity"):
        chk.fail("M5", "manifest.scenePath", "scenePath 必须是 Assets/.../*.unity 全路径（bundle GetAllScenePaths 形式），实际=%r" % (sp,))
    else:
        chk.ok("M5", "manifest.scenePath", sp)
    # attach
    at = m.get("attach")
    if not isinstance(at, dict):
        chk.fail("M6", "manifest.attach", "attach 必须是对象 {mode, nodeIndex? | sceneName?}，实际=%r" % (at,))
    else:
        mode = at.get("mode")
        if mode not in ATTACH_MODES:
            chk.fail("M6", "manifest.attach.mode", "mode 必须是 %s 之一，实际=%r" % ("/".join(ATTACH_MODES), mode))
        elif mode == "nodeIndex":
            ni = at.get("nodeIndex")
            if not isinstance(ni, int) or isinstance(ni, bool) or ni < 0:
                chk.fail("M6", "manifest.attach.nodeIndex", "mode=nodeIndex 时 nodeIndex 必须是非负整数，实际=%r" % (ni,))
            else:
                chk.ok("M6", "manifest.attach", "mode=nodeIndex nodeIndex=%d" % ni)
        elif mode in ("sceneName", "roomType", "scenePrefix"):
            sn = at.get("sceneName")
            rt = at.get("roomType")
            sp2 = at.get("scenePrefix")
            ok = True
            if mode == "sceneName":
                if not isinstance(sn, str) or not sn or "/" in sn or "\\" in sn:
                    chk.fail("M6", "manifest.attach.sceneName", "mode=sceneName 时 sceneName 必须是非空房间场景名（如 Room_Forest_Boss_0，不含路径），实际=%r" % (sn,))
                    ok = False
            if mode == "roomType":
                if rt not in ROOM_TYPES:
                    chk.fail("M6", "manifest.attach.roomType", "mode=roomType 时 roomType 必须是 %s 之一，实际=%r" % ("/".join(ROOM_TYPES), rt))
                    ok = False
                else:
                    chk.ok("M6", "manifest.attach.roomType", "mode=roomType roomType=%s（按节点类型匹配：boss→type=ExitBoss / start→type=Start）" % rt)
            if mode == "scenePrefix":
                if not isinstance(sp2, str) or not sp2 or "/" in sp2 or "\\" in sp2:
                    chk.fail("M6", "manifest.attach.scenePrefix", "mode=scenePrefix 时 scenePrefix 必须是非空房间名前缀（如 Room_Forest_），实际=%r" % (sp2,))
                    ok = False
            if rt is not None and rt not in ROOM_TYPES:
                chk.fail("M6", "manifest.attach.roomType", "可选 roomType 必须是 %s 之一，实际=%r" % ("/".join(ROOM_TYPES), rt))
                ok = False
            if sp2 is not None and (not isinstance(sp2, str) or not sp2 or "/" in sp2 or "\\" in sp2):
                chk.fail("M6", "manifest.attach.scenePrefix", "可选 scenePrefix 必须是非空房间名前缀，实际=%r" % (sp2,))
                ok = False
            if rt and mode != "roomType" and isinstance(sn, str):
                word = "Boss" if rt == "boss" else "Start"
                chk.ok("M6", "manifest.attach.roomType", "roomType=%s 与 sceneName=%s 一致=%s（运行时不一致的节点会被拒绝）" % (rt, sn, word.lower() in sn.lower()))
            if ok and mode == "sceneName":
                chk.ok("M6", "manifest.attach", "mode=sceneName sceneName=%s%s%s" % (sn, (" roomType=" + rt) if rt else "", (" scenePrefix=" + sp2) if sp2 else ""))
            elif ok:
                chk.ok("M6", "manifest.attach", "mode=%s" % mode)
        else:
            chk.ok("M6", "manifest.attach", "mode=%s" % mode)
        ap = at.get("applyTo")
        if ap is not None:
            if ap not in APPLY_TO:
                chk.fail("M6c", "manifest.attach.applyTo", "applyTo 必须是 %s 之一，实际=%r" % ("/".join(APPLY_TO), ap))
            elif mode in ("nodeIndex", "nextNode") and ap != "primary":
                chk.fail("M6c", "manifest.attach.applyTo", "mode=%s 为固定节点挂接，applyTo 只能是 primary，实际=%r" % (mode, ap))
            else:
                chk.ok("M6c", "manifest.attach.applyTo", "applyTo=%s（语义挂接默认 visit：仅玩家走进该节点时生效，不会与主写者互写）" % ap)
        else:
            chk.ok("M6c", "manifest.attach.applyTo", "未写，按默认：%s" % ("primary" if mode in ("nodeIndex", "nextNode") else "visit"))
    # bundle / bundleSha256 / bundleSize
    bn = m.get("bundle")
    bp = None
    if not isinstance(bn, str) or not bn or "/" in bn or "\\" in bn:
        chk.fail("M7", "manifest.bundle", "bundle 必须是包目录内的文件名（不含路径），实际=%r" % (bn,))
    else:
        bp = os.path.join(pkg_dir, bn)
        if not os.path.exists(bp):
            chk.fail("M7", "manifest.bundle", "bundle 文件不存在: " + bp)
            bp = None
        else:
            chk.ok("M7", "manifest.bundle", "%s (%d B)" % (bn, os.path.getsize(bp)))
    bsha = None
    if bp:
        bsha = sha256_file(bp)
        exp_sha = m.get("bundleSha256")
        if exp_sha is None:
            chk.fail("M8", "manifest.bundleSha256", "缺少 bundleSha256（必须等于 bundle 的 sha256，用于防篡改/一致性）")
        elif exp_sha.lower() != bsha:
            chk.fail("M8", "manifest.bundleSha256", "bundleSha256 不匹配: manifest=%s 实际=%s" % (exp_sha, bsha))
        else:
            chk.ok("M8", "manifest.bundleSha256", bsha)
        exp_size = m.get("bundleSize")
        if exp_size is not None and exp_size != os.path.getsize(bp):
            chk.fail("M8b", "manifest.bundleSize", "bundleSize 不匹配: manifest=%r 实际=%d" % (exp_size, os.path.getsize(bp)))
        elif exp_size is not None:
            chk.ok("M8b", "manifest.bundleSize", "%d B" % exp_size)
    # mapSetHash
    msh = m.get("mapSetHash")
    if not isinstance(msh, str) or not msh.startswith("sha256:"):
        chk.fail("M9", "manifest.mapSetHash", "mapSetHash 必须是 'sha256:<hex>'，实际=%r" % (msh,))
    elif bsha is not None and isinstance(map_id, str) and isinstance(sp, str):
        calc = map_set_hash(map_id, sp, bsha, SCHEMA_VERSION)
        if msh.lower() != calc.lower():
            chk.fail("M9", "manifest.mapSetHash", "mapSetHash 与内容不符: manifest=%s 期望=%s (sha256('%s|%s|%s|%d'))" % (msh, calc, map_id, sp, bsha, SCHEMA_VERSION))
        else:
            chk.ok("M9", "manifest.mapSetHash", msh + " (与 bundle sha 一致)")
    else:
        chk.ok("M9", "manifest.mapSetHash", "格式正确（无法重算：bundle/mapId/scenePath 缺失）")
    # optional autoTravel
    if "autoTravel" in m and not isinstance(m["autoTravel"], bool):
        chk.fail("M10", "manifest.autoTravel", "autoTravel 必须是 bool，实际=%r" % (m.get("autoTravel"),))
    else:
        chk.ok("M10", "manifest.autoTravel", "= %r (可选)" % (m.get("autoTravel"),))
    # M1-J (t33): optional enable gate fields. enabledByDefault=false (or requireEnable=true) = example/template package:
    # not loaded unless <maps>/enabled.json lists its mapId (or the dir is moved into maps/<mapId>/).
    for k in ("enabledByDefault", "requireEnable"):
        if k in m and not isinstance(m[k], bool):
            chk.fail("M13", "manifest." + k, "%s 必须是 bool，实际=%r" % (k, m.get(k)))
    ebd = m.get("enabledByDefault", True)
    req = m.get("requireEnable", False)
    if isinstance(ebd, bool) and isinstance(req, bool):
        gate = (ebd is False) or (req is True)
        chk.ok("M13", "manifest.enabledByDefault/requireEnable", "enabledByDefault=%r requireEnable=%r -> %s" % (ebd, req, "默认不加载：需在 maps/enabled.json 列出该 mapId，或把包目录复制到 maps/<mapId>/ 才加载" if gate else "默认加载（放在 maps/<mapId>/ 即启用）"))
    return m


def _ensure_pylibs_on_path():
    """Re-insert py libs dirs: a script run from another cwd / via import may have a stale sys.path."""
    for d in _pylib_dirs():
        if d and d not in sys.path:
            sys.path.insert(0, d)


def validate_bundle(pkg_dir, m, chk):
    _ensure_pylibs_on_path()
    import UnityPy
    bn = m.get("bundle") if isinstance(m, dict) else None
    sp = m.get("scenePath") if isinstance(m, dict) else None
    if not isinstance(bn, str):
        return
    bp = os.path.join(pkg_dir, bn)
    if not os.path.exists(bp):
        return
    try:
        env = UnityPy.load(bp)
    except Exception as e:
        chk.fail("B0", "bundle", "UnityPy 加载失败: %s (%s)" % (bp, e))
        return
    objs = list(env.objects)
    if not objs:
        chk.fail("B0", "bundle", "bundle 内没有任何对象: " + bp)
        return
    byid = {o.path_id: o for o in objs}
    # scene paths
    scene_paths = []
    try:
        for sp2 in env.container:
            scene_paths.append(sp2)
    except Exception:
        pass
    scene_paths = [p[1] if isinstance(p, tuple) else p for p in scene_paths]
    if sp and scene_paths and sp not in scene_paths:
        chk.fail("B0", "bundle", "manifest.scenePath=%r 不在 bundle 场景列表 %r" % (sp, scene_paths))
    elif sp:
        chk.ok("B0", "bundle", "objects=%d scenePaths=%r" % (len(objs), scene_paths))

    # build script table
    scr = {}
    for o in objs:
        if o.type.name == "MonoScript":
            try:
                t = o.read_typetree()
                scr[o.path_id] = t.get("m_ClassName")
            except Exception:
                pass
    mbs = {}
    mb_file = {}  # [t24 fix] pid -> source serialized-file name (path_id 跨文件可重复，需按引用方文件消歧)
    for o in objs:
        if o.type.name == "MonoBehaviour":
            try:
                t = o.read_typetree()
                mb_file[o.path_id] = str(getattr(o.assets_file, "name", ""))
                sref = t.get("m_Script") or {}
                sid = sref.get("m_PathID", sref.get("pathID", 0))
                cn = scr.get(sid, "?")
                mbs.setdefault(cn, []).append((o.path_id, t))
            except Exception as e:
                chk.fail("B0", "bundle", "MonoBehaviour pid=%d typetree 读取失败: %s" % (o.path_id, e))
    gos = {}
    xf = {}
    for o in objs:
        if o.type.name == "GameObject":
            try:
                t = o.read_typetree()
                gos[o.path_id] = t
            except Exception:
                pass
        elif o.type.name == "Transform":
            try:
                xf[o.path_id] = o.read_typetree()
            except Exception:
                pass
    cam_on_go = {}
    for pid, t in mbs.get("DewCamera", []):
        go = (t.get("m_GameObject") or {}).get("m_PathID", 0)
        cam_on_go[pid] = go

    def go_of(t):
        return (t.get("m_GameObject") or {}).get("m_PathID", 0)

    def go_name(go_pid):
        return (gos.get(go_pid) or {}).get("m_Name", "<?>")

    # --- Room root ---
    rooms = mbs.get("Room", [])
    if not rooms:
        chk.fail("R1", "bundle.Room", "bundle 内没有 Room 组件（m_Script 指向 Dew.Core.Room）")
        return
    r_pid, r_t = rooms[0]
    r_go = go_of(r_t)
    r_go_obj = gos.get(r_go) or {}
    chk.ok("R1", "bundle.Room", "Room 组件 pid=%d 挂在 GO %r (pid=%d)" % (r_pid, go_name(r_go), r_go))
    # RequireComponent closure: the 7 RoomComponent types on the same GO
    present = set()
    for cn in ROOM_REQUIRES:
        for pid, t in mbs.get(cn, []):
            if go_of(t) == r_go:
                present.add(cn)
    missing = [c for c in ROOM_REQUIRES if c not in present]
    if missing:
        chk.fail("R2", "bundle.Room.RequireComponent", "Room 根 GO 缺少 RequireComponent 组件: " + ", ".join(missing) + " (Room.cs:12-18)")
    else:
        chk.ok("R2", "bundle.Room.RequireComponent", "7 项齐全: " + ",".join(ROOM_REQUIRES))
    # room root inactive
    if r_go_obj.get("m_IsActive") in (0, False):
        chk.ok("R3", "bundle.Room.m_IsActive", "Room 根 GO 为 inactive（客户端只登记 inactive scene object，NetworkClient.cs:912）")
    else:
        chk.fail("R3", "bundle.Room.m_IsActive", "Room 根 GO 必须是 inactive（m_IsActive=0），实际=%r" % (r_go_obj.get("m_IsActive"),))
    # NetworkIdentity on Room GO with sceneId != 0
    room_ids = [(pid, t) for pid, t in mbs.get("NetworkIdentity", []) if go_of(t) == r_go]
    if not room_ids:
        chk.fail("R4", "bundle.Room.NetworkIdentity", "Room 根 GO 缺少 NetworkIdentity（Mirror NetworkBehaviour 要求）")
    else:
        sid = room_ids[0][1].get("sceneId", 0)
        chk.result(sid not in (0, None), "R4", "bundle.Room.NetworkIdentity.sceneId", "sceneId=0 → SpawnObjects 跳过该对象（Utils.cs:28）" if sid in (0, None) else "sceneId=%d (非零)" % sid)
    # availableCameraAngles
    angles = r_t.get("availableCameraAngles")
    chk.result(isinstance(angles, list) and len(angles) >= 1, "R5", "bundle.Room.availableCameraAngles", "availableCameraAngles=%r 长度必须>=1（Room.cs:35/342-346）" % (angles,))
    # NavMeshSurface on Room GO + NavMeshData
    nms = [(pid, t) for pid, t in mbs.get("NavMeshSurface", [])]
    nms_go = [(pid, t) for pid, t in nms if go_of(t) == r_go]
    if not nms:
        chk.fail("R6", "bundle.NavMeshSurface", "bundle 内没有 NavMeshSurface（G2b）")
    else:
        if not nms_go:
            chk.warn = getattr(chk, "warn", None)
            chk.fail("R6", "bundle.NavMeshSurface", "NavMeshSurface 不在 Room 根 GO 上（在 GO %r）" % (go_name(go_of(nms[0][1])),))
        else:
            # [t24 fix] bundle 内有两个 serialized file（主场景文件 + .sharedAssets）：path_id 只在各自文件内唯一，
            # 跨文件可以重复（例：main 的 Transform pid=34 与 sharedAssets 的 NavMeshData pid=34）。
            # 旧的 byid{pid: obj} 会被后出现者覆盖，导致 R6 假阴性；这里按引用所在文件解析。
            nd_ref = (nms_go[0][1].get("m_NavMeshData") or {})
            nd = nd_ref.get("m_PathID", 0)
            fid = nd_ref.get("m_FileID", 0)
            nms_file = mb_file.get(nms_go[0][0], "")
            # m_FileID==0 表示同一 serialized file；>0 指向 externals[fid-1]（bundle 内另一个 serialized file，含 .sharedAssets）
            want_suffix = ""
            if fid > 0:
                for af_ in {str(getattr(o0.assets_file, "name", "")) for o0 in objs}:
                    if not nms_file:
                        break
                # 在 nms 所在文件里找 externals：UnityPy 的 SerializedFile 不挂在 typetree 上，改从 objects 反查文件对象
                for o0 in objs:
                    if str(getattr(o0.assets_file, "name", "")) == nms_file and hasattr(o0.assets_file, "externals"):
                        exts = getattr(o0.assets_file, "externals", [])
                        if 0 < fid <= len(exts):
                            want_suffix = os.path.basename(str(getattr(exts[fid - 1], "path", "")))
                        break
            ref_ok = False
            ref_where = ""
            for o2 in objs:
                if o2.path_id == nd and o2.type.name == "NavMeshData":
                    afn = str(getattr(o2.assets_file, "name", ""))
                    if fid == 0 and afn == nms_file:
                        ref_ok = True; ref_where = afn; break
                    if fid > 0 and want_suffix and afn.endswith(want_suffix):
                        ref_ok = True; ref_where = afn; break
                    if fid > 0 and not want_suffix and afn != nms_file:
                        ref_ok = True; ref_where = afn; break
            if not ref_ok:
                ref_ok = bool(nd) and nd in byid and byid[nd].type.name == "NavMeshData"
            has_nd = ref_ok
            chk.result(has_nd, "R6", "bundle.NavMeshSurface.m_NavMeshData", "NavMeshData 未绑定 (pid=%r)" % (nd,) if not has_nd else "NavMeshData pid=%d 存在%s" % (nd, (" (" + ref_where + ")") if ref_where else ""))
    # mapData
    rms = [(pid, t) for pid, t in mbs.get("RoomMap", []) if go_of(t) == r_go]
    if not rms:
        chk.fail("R7", "bundle.RoomMap", "Room 根 GO 缺少 RoomMap")
    else:
        md = rms[0][1].get("mapData") or {}
        cells = md.get("cells") or {}
        size = cells.get("size") or {}
        ok = (size.get("x", 0) or 0) > 0 and (size.get("y", 0) or 0) > 0
        chk.result(ok, "R7", "bundle.RoomMap.mapData.cells.size", "mapData.cells.size=%r（必须 >0，否则 RoomMap.OnRoomStart NRE，RoomMap.cs:42）" % (size,))
    # RoomMonsters.insertedCombatAreas / clearRoom
    rm = [(pid, t) for pid, t in mbs.get("RoomMonsters", []) if go_of(t) == r_go]
    if not rm:
        chk.fail("R8", "bundle.RoomMonsters", "Room 根 GO 缺少 RoomMonsters")
    else:
        t = rm[0][1]
        ica = t.get("insertedCombatAreas", 0)
        chk.result(isinstance(ica, int) and ica >= 0, "R8", "bundle.RoomMonsters.insertedCombatAreas", "insertedCombatAreas=%r" % (ica,))
        if ica == 0:
            # needs at least one Section_Monsters.combatAreaSettings == Yes(1)
            yes_cnt = 0
            for pid, st in mbs.get("Section_Monsters", []):
                if st.get("combatAreaSettings") == 1:
                    yes_cnt += 1
            chk.result(yes_cnt >= 1, "R8b", "bundle.RoomMonsters.insertedCombatAreas", "insertedCombatAreas=0 时需要至少 1 个 Section_Monsters.combatAreaSettings=Yes(1) 的房区，实际=%d" % yes_cnt)
        else:
            chk.ok("R8b", "bundle.RoomMonsters.insertedCombatAreas", "= %d (>0，可随机补战斗区)" % ica)
    # RoomRewards
    rw = [(pid, t) for pid, t in mbs.get("RoomRewards", []) if go_of(t) == r_go]
    if not rw:
        chk.fail("R9", "bundle.RoomRewards", "Room 根 GO 缺少 RoomRewards")
    else:
        chk.ok("R9", "bundle.RoomRewards", "disableRewards=%r" % (rw[0][1].get("disableRewards"),))
    # RoomSection
    sections = mbs.get("RoomSection", [])
    if not sections:
        chk.fail("S1", "bundle.RoomSection", "bundle 内没有 RoomSection")
    else:
        chk.ok("S1", "bundle.RoomSection", "count=%d" % len(sections))
        bad = []
        sec_go = set()
        for pid, t in sections:
            go = go_of(t)
            sec_go.add(go)
            name = go_name(go)
            vec = t.get("vectors") or []
            pts = t.get("_points") or []
            tri = t.get("_triAreas") or []
            nodes = t.get("_nodes") or []
            dts = t.get("_distanceToSections") or {}
            kd = dts.get("keyData") or []
            vd = dts.get("valueData") or []
            area = t.get("<area>k__BackingField", 0) or 0
            probs = []
            if len(vec) < 6: probs.append("vectors=%d(<6)" % len(vec))
            if not pts: probs.append("_points 空")
            if not tri: probs.append("_triAreas 空")
            if not nodes: probs.append("_nodes 空")
            if not (kd and vd and len(kd) == len(vd)):
                probs.append("_distanceToSections 空/不等长（bundle 里 keyData/valueData 必须非空等长；S4 再查覆盖）")
            if not (area > 0): probs.append("area=%r(<=0)" % (area,))
            if probs:
                bad.append("%s(pid=%d): %s" % (name, pid, "; ".join(probs)))
        if bad:
            chk.fail("S2", "bundle.RoomSection.{vectors,_points,_triAreas,_nodes,_distanceToSections,area}", "烘焙数据缺失: " + " | ".join(bad))
        else:
            chk.ok("S2", "bundle.RoomSection.{vectors,_points,_triAreas,_nodes,_distanceToSections,area}", "全部 RoomSection 烘焙字段齐全")
        # Section_Monsters on each RoomSection GO
        miss = []
        for go in sec_go:
            has = any(go_of(t) == go for pid, t in mbs.get("Section_Monsters", []))
            if not has: miss.append(go_name(go))
        chk.result(not miss, "S3", "bundle.Section_Monsters", "以下 RoomSection GO 缺 Section_Monsters: %r" % miss if miss else "每区都有 Section_Monsters")
        # S4 (t34): _distanceToSections keyData/valueData 必须覆盖所有 RoomSection 且值有限 >0。
        # 读点: RoomSection.GetNavDistanceTo -> _distanceToSections[sec] (RoomSection.cs:378-381)，
        # 调用点: RoomMonsters.SetupCombatAreas -> section3.GetNavDistanceTo(item) (RoomMonsters.cs:646-654)，
        # 仅当存在 combatAreaSettings==Random(0) 的区（`:623` / `:642`）才会走到。缺键 -> KeyNotFoundException。
        # 官方 level68 同字段: keyData=[1329,1355], valueData=[24.0,24.0]（相对 RoomSection pid）。
        if sections:
            sec_pids = set(pid for pid, t in sections)
            random_go = set()
            for pid, st in mbs.get("Section_Monsters", []):
                if st.get("combatAreaSettings") == 0:
                    random_go.add(go_of(st))
            random_pids = set()
            for pid, t in sections:
                if go_of(t) in random_go:
                    random_pids.add(pid)
            cov_bad = []
            for pid, t in sections:
                name = go_name(go_of(t))
                dts = t.get("_distanceToSections") or {}
                kd = dts.get("keyData") or []
                vd = dts.get("valueData") or []
                if not kd or len(kd) != len(vd):
                    cov_bad.append("%s(pid=%d): keyData/valueData 空或不等长" % (name, pid))
                    continue
                keys = [k.get("m_PathID", 0) if isinstance(k, dict) else k for k in kd]
                vals = [float(v) for v in vd]
                if any(v != v or v in (float("inf"), float("-inf")) or v <= 0 for v in vals):
                    cov_bad.append("%s(pid=%d): valueData 非有限/<=0 %r" % (name, pid, vd))
                miss_keys = sorted(sec_pids - set(keys))
                if miss_keys:
                    cov_bad.append("%s(pid=%d): keyData 缺 RoomSection pathID %r (有 %r)" % (name, pid, miss_keys, keys))
                if not keys:
                    continue
                if not all(k in sec_pids for k in keys):
                    cov_bad.append("%s(pid=%d): keyData 有非本包 RoomSection 的 pid %r" % (name, pid, keys))
            chk.result(not cov_bad, "S4", "bundle.RoomSection._distanceToSections.{keyData,valueData}",
                       "_distanceToSections 未覆盖全部 RoomSection（Random 路径 RoomMonsters.cs:649 KeyNotFoundException）: " + " | ".join(cov_bad) if cov_bad
                       else "keyData 覆盖全部 %d 个 RoomSection（Random 区=%d）" % (len(sections), len(random_pids)))
    # Room_HeroSpawnPos
    hs = mbs.get("Room_HeroSpawnPos", [])
    chk.result(len(hs) >= 1, "H1", "bundle.Room_HeroSpawnPos", "需要 >=1 个 Room_HeroSpawnPos（Room.cs:481-486 空数组越界），实际=%d" % len(hs))
    # DewCamera
    dc = mbs.get("DewCamera", [])
    if not dc:
        chk.fail("C1", "bundle.DewCamera", "bundle 内没有 DewCamera（Room 场景需要自带的 DewCamera；或由游戏常驻 DewCamera 接管）")
    else:
        t = dc[0][1]
        mc = (t.get("mainCamera") or {}).get("m_PathID", 0)
        uc = (t.get("uiCamera") or {}).get("m_PathID", 0)
        ok = bool(mc) and bool(uc) and mc in byid and uc in byid
        chk.result(ok, "C1", "bundle.DewCamera.{mainCamera,uiCamera}", "mainCamera=%r uiCamera=%r (需指向 bundle 内 Camera 对象)" % (mc, uc))
        if ok:
            # UI camera props
            try:
                ct = byid[uc].read_typetree()
                clr = ct.get("m_ClearFlags")
                dep = ct.get("m_Depth")
                mask = (ct.get("m_CullingMask") or {}).get("m_Bits")
                ok2 = clr == UI_CAMERA_CLEAR_NOTHING and abs(float(dep)) == float(UI_CAMERA_DEPTH) and mask == UI_CAMERA_MASK
                chk.result(ok2, "C2", "bundle.UI Camera.{m_ClearFlags,m_Depth,m_CullingMask}",
                           "clearFlags=%r(需4/None) depth=%r(需10) mask=%r(需32)" % (clr, dep, mask) if not ok2 else "clearFlags=4 depth=10 mask=32")
                # orthographic
                chk.result(bool(ct.get("orthographic")), "C2b", "bundle.UI Camera.orthographic", "orthographic=%r（UI 相机应为正交）" % (ct.get("orthographic"),))
            except Exception as e:
                chk.fail("C2", "bundle.UI Camera", "读取 UI Camera 失败: %s" % e)
    # Rift_RoomExit
    rifts = mbs.get("Rift_RoomExit", [])
    if not rifts:
        chk.fail("F1", "bundle.Rift_RoomExit", "bundle 内没有 Rift_RoomExit（出口裂隙）")
        return
    rpid, rt = rifts[0]
    rgo = go_of(rt)
    chk.ok("F1", "bundle.Rift_RoomExit", "pid=%d GO=%r" % (rpid, go_name(rgo)))
    # fx refs
    fx_missing = [f for f in RIFT_FX if not ((rt.get(f) or {}).get("m_PathID", 0))]
    if fx_missing:
        chk.fail("F2", "bundle.Rift_RoomExit." + "|".join(RIFT_FX), "fx 引用为空: " + ", ".join(fx_missing))
    else:
        chk.ok("F2", "bundle.Rift_RoomExit." + "|".join(RIFT_FX), "6 个 fx 引用均非空")
        # fx targets must be GameObjects (Rift.cs:20-30 类型 GameObject)
        bad_fx = []
        for f in RIFT_FX:
            p = (rt.get(f) or {}).get("m_PathID", 0)
            o = byid.get(p)
            if o is not None and o.type.name != "GameObject":
                bad_fx.append("%s -> %s(pid=%d)" % (f, o.type.name, p))
        chk.result(not bad_fx, "F2b", "bundle.Rift_RoomExit." + "|".join(RIFT_FX), "fx 目标类型错误: " + ", ".join(bad_fx) if bad_fx else "fx 均指向 GameObject")
    # rift NetworkIdentity sceneId != 0 and != room sceneId
    rids = [(pid, t) for pid, t in mbs.get("NetworkIdentity", []) if go_of(t) == rgo]
    if not rids:
        chk.fail("F3", "bundle.Rift_RoomExit.NetworkIdentity", "Rift_RoomExit GO 缺少 NetworkIdentity")
    else:
        rsid = rids[0][1].get("sceneId", 0)
        chk.result(rsid not in (0, None), "F3", "bundle.Rift_RoomExit.NetworkIdentity.sceneId", "sceneId=0" if rsid in (0, None) else "sceneId=%d (非零)" % rsid)
        if room_ids:
            rsid0 = room_ids[0][1].get("sceneId", 0)
            chk.result(rsid != rsid0, "F3b", "bundle.*.NetworkIdentity.sceneId", "Room 与 Rift 的 sceneId 相同(%r) → 客户端冲突（NetworkClient.cs:914-920）" % (rsid,) if rsid == rsid0 else "Room/Rift sceneId 不同 (%r/%r)" % (rsid0, rsid))
    # layer-14 Interactable collider in Rift subtree
    # build parent map from transforms: find Rift GO's transform then descendants
    go_xf = {}
    for xpid, xt in xf.items():
        g = (xt.get("m_GameObject") or {}).get("m_PathID", 0)
        go_xf[g] = xpid
    children = {}
    xf_go = {}
    for xpid, xt in xf.items():
        f = (xt.get("m_Father") or {}).get("m_PathID", 0)
        children.setdefault(f, []).append(xpid)
        xf_go[xpid] = (xt.get("m_GameObject") or {}).get("m_PathID", 0)
    def descendants_go(go):
        res = []
        rootx = go_xf.get(go)
        if rootx is None: return res
        stack = [rootx]
        while stack:
            x = stack.pop()
            g = xf_go.get(x)
            if g is not None: res.append(g)
            stack.extend(children.get(x, []))
        return res
    # colliders
    col_go_layers = {}
    for o in objs:
        if o.type.name in ("BoxCollider", "SphereCollider", "CapsuleCollider", "MeshCollider"):
            try:
                t = o.read_typetree()
                g = (t.get("m_GameObject") or {}).get("m_PathID", 0)
                col_go_layers.setdefault(g, []).append(o.type.name)
            except Exception:
                pass
    sub = descendants_go(rgo)
    layer14 = []
    for g in sub:
        if (gos.get(g) or {}).get("m_Layer") == INTERACTABLE_LAYER and g in col_go_layers:
            layer14.append((g, go_name(g), col_go_layers[g]))
    # exact: GO named 'Collider' on layer 14 with BoxCollider (bundle produced by BuildRoomB2RiftFx2.cs:184-197) or
    # any layer-14 collider that is a direct child of the Rift GO (t21 落点).
    direct_children_go = set()
    rxf = go_xf.get(rgo)
    for cx in children.get(rxf, []):
        direct_children_go.add(xf_go.get(cx))
    exact = [x for x in layer14 if x[0] in direct_children_go]
    if exact:
        chk.ok("F4", "bundle.Rift_RoomExit.layer14Collider", "Rift 子树内 layer 14(Interactable) Collider: %r (直接子对象=%r)" % (layer14, [x[1] for x in exact]))
    elif layer14:
        chk.fail("F4", "bundle.Rift_RoomExit.layer14Collider",
                 "layer 14 Collider 在 Rift 子树但不在 Rift 直接子对象（ControlManager OverlapSphere 以 controllingEntity 为中心，远程碰撞体可能检测不到）: %r" % (layer14,))
    else:
        chk.fail("F4", "bundle.Rift_RoomExit.layer14Collider",
                 "Rift_RoomExit 子树内没有 layer 14(Interactable) 上的 Collider（ControlManager 交互检测 LayerMasks.Interactable，ControlManager.cs:2273；运行时 MapFramework.EnsureRiftInteractive 会补但 bundle 契约要求自带）")
    # --- mapSetHash recheck happens in manifest ---


def validate_package(pkg_dir):
    chk = Check()
    m = validate_manifest(pkg_dir, chk)
    if m is not None:
        try:
            validate_bundle(pkg_dir, m, chk)
        except ImportError as e:
            chk.fail("B0", "UnityPy", "缺少 UnityPy: %s" % e)
        except Exception as e:
            chk.fail("B0", "bundle", "校验异常: %r" % (e,))
    return chk, m


def validate_mod_root(mod_dir):
    """M1-I (t32): 独立地图 Mod（数据包 Mod）根目录的基本检查 —— about/metadata.json + maps/<mapId>/。
    数据包 Mod 不含 DLL：DewMod.AddMod 只要求 about/metadata.json 的 id/name/author（assemblies 可为 []）。
    返回 [(cid, status, field, message)]。"""
    items = []
    def add(cid, status, field, msg):
        items.append((cid, status, field, msg))
    meta = os.path.join(mod_dir, "about", "metadata.json")
    if not os.path.isfile(meta):
        add("MT0", "FAIL", "about/metadata.json", "缺少 about/metadata.json：DewMod 不会把它当作 Mod（AddMod 只扫描带 about/metadata.json 的目录）")
        return items
    try:
        with open(meta, "r", encoding="utf-8-sig") as f:
            mm = json.load(f)
    except Exception as e:
        add("MT0", "FAIL", "about/metadata.json", "about/metadata.json 解析失败: %r" % (e,))
        return items
    if not isinstance(mm, dict):
        add("MT0", "FAIL", "about/metadata.json", "about/metadata.json 顶层必须是对象")
        return items
    for k in ("id", "name", "author"):
        v = mm.get(k)
        if not isinstance(v, str) or not v.strip():
            add("MT1", "FAIL", "about/metadata.json:" + k, "缺少必填字段 %r（DewMod.AddMod 要求 id/name/author，空则 Mod 标为 InvalidMetadata）" % k)
        else:
            add("MT1", "PASS", "about/metadata.json:" + k, "%s=%r" % (k, v))
    asm = mm.get("assemblies")
    if asm is None:
        add("MT2", "WARN", "about/metadata.json:assemblies", "未写 assemblies；数据包 Mod 建议写 \"assemblies\": []（纯数据，无 DLL）")
    elif not isinstance(asm, list):
        add("MT2", "FAIL", "about/metadata.json:assemblies", "assemblies 必须是数组（数据包 Mod 写 []）")
    else:
        add("MT2", "PASS", "about/metadata.json:assemblies", "assemblies=%r%s" % (asm, "（数据包 Mod，无 DLL）" if not asm else ""))
    maps = os.path.join(mod_dir, "maps")
    if not os.path.isdir(maps):
        add("MT3", "FAIL", "maps/", "缺少 maps/ 目录：本 Mod 不提供任何地图包")
        return items
    subs = [d for d in sorted(glob.glob(os.path.join(maps, "*"))) if os.path.isdir(d)]
    wm = [d for d in subs if not os.path.isfile(os.path.join(d, "manifest.json"))]
    if wm:
        add("MT3", "WARN", "maps/", "以下子目录没有 manifest.json（会被运行时跳过）: %s" % ", ".join(os.path.basename(d) for d in wm))
    else:
        add("MT3", "PASS", "maps/", "maps 子目录 %d 个，均有 manifest.json" % len(subs))
    has_room = os.path.isfile(os.path.join(mod_dir, "about", "rooms.json"))
    add("MT4", "PASS", "about/rooms.json", ("存在（框架 about/rooms.json 的 Mod 级对应物；M1-I 运行时只读框架自己的版本）" if has_room else "不存在（可选；房间检测回退到 Room.isActive + 包 sceneName）"))
    # M1-J (t33): example/template packages live in maps_examples/ (never scanned by the framework unless copied into maps/).
    for exdir in ("maps_examples", "samples"):
        ex = os.path.join(mod_dir, exdir)
        if os.path.isdir(ex):
            n_ex = len([d for d in glob.glob(os.path.join(ex, "*")) if os.path.isdir(d)])
            add("MT5", "PASS", exdir + "/", "%d 个示例包目录（默认不扫描；其 manifest 应声明 enabledByDefault=false）" % n_ex)
    return items


def validate_examples(ex_dir):
    """M1-J (t33): <mod>/maps_examples/ 布局检查（EX0-EX3）。examples 目录默认不扫描；每个子目录是一个完整的
    地图包（与 maps/<mapId>/ 同布局），且应声明 enabledByDefault=false 或 requireEnable=true。
    返回 [(cid, status, field, message)]。"""
    items = []
    def add(cid, status, field, msg):
        items.append((cid, status, field, msg))
    subs = [d for d in sorted(glob.glob(os.path.join(ex_dir, "*"))) if os.path.isdir(d)]
    if not subs:
        add("EX0", "FAIL", "maps_examples", "maps_examples/ 下没有包目录（每个示例是一个子目录，含 manifest.json + *.bundle）")
        return items
    add("EX0", "PASS", "maps_examples", "找到 %d 个示例包目录" % len(subs))
    for d in subs:
        mp = os.path.join(d, "manifest.json")
        name = os.path.basename(d)
        if not os.path.isfile(mp):
            add("EX1", "FAIL", name, "示例目录 %s 缺 manifest.json（示例直接放地图包目录，不要套 maps/）" % name)
            continue
        add("EX1", "PASS", name, "manifest.json 存在")
        try:
            with open(mp, "r", encoding="utf-8-sig") as f:
                mm = json.load(f)
        except Exception as e:
            add("EX2", "FAIL", name, "manifest.json 解析失败: %r" % (e,))
            continue
        gate = (mm.get("enabledByDefault") is False) or (mm.get("requireEnable") is True) if isinstance(mm, dict) else False
        if gate:
            add("EX2", "PASS", name, "enabledByDefault=false/requireEnable=true（示例包默认不加载，说明正确）")
        else:
            add("EX2", "FAIL", name, "示例包未声明 enabledByDefault=false（或 requireEnable=true）→ 一旦被放进 maps/<mapId>/ 就会默认加载；示例/模板包必须声明")
        bn = mm.get("bundle") if isinstance(mm, dict) else None
        if isinstance(bn, str) and os.path.isfile(os.path.join(d, bn)):
            add("EX3", "PASS", name, "bundle 存在: %s" % bn)
        else:
            add("EX3", "FAIL", name, "bundle 不存在: %r（manifest.bundle 指向的文件）" % (bn,))
    return items


def render_examples(ex_dir, items):
    fails = [it for it in items if it[1] == "FAIL"]
    lines = ["=" * 72, "W10 maps_examples 检查  dir=%s" % ex_dir,
             "结果: %s  (PASS=%d FAIL=%d)" % ("PASS" if not fails else "FAIL", sum(1 for it in items if it[1] == "PASS"), len(fails))]
    for cid, status, field, msg in items:
        lines.append("  [%s] %s :: %s :: %s" % (status, cid, field, msg))
    return "\n".join(lines)


def render_mod_root(mod_dir, items):
    fails = [it for it in items if it[1] == "FAIL"]
    lines = ["=" * 72, "W10 独立地图 Mod 检查  mod=%s" % mod_dir,
             "结果: %s  (PASS=%d FAIL=%d)" % ("PASS" if not fails else "FAIL", sum(1 for it in items if it[1] == "PASS"), len(fails))]
    for cid, status, field, msg in items:
        lines.append("  [%s] %s :: %s :: %s" % (status, cid, field, msg))
    return "\n".join(lines)


def render_report(pkg_dir, chk, m):
    lines = []
    title = os.path.basename(os.path.normpath(pkg_dir))
    fails = chk.failed
    lines.append("=" * 72)
    lines.append("W10 地图包校验报告  pkg=%s" % pkg_dir)
    lines.append("结果: %s  (PASS=%d FAIL=%d)" % ("PASS" if not fails else "FAIL", len(chk.items) - len(fails), len(fails)))
    lines.append("-" * 72)
    for it in chk.items:
        lines.append("[%s] %-4s %s :: %s" % (it["status"], it["id"], it["field"], it["message"]))
    lines.append("=" * 72)
    return "\n".join(lines)


def main(argv):
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    args = [a for a in argv[1:] if not a.startswith("--")]
    json_out = None
    if "--json" in argv:
        i = argv.index("--json")
        if i + 1 < len(argv): json_out = argv[i + 1]
    if not args:
        print("用法: python validate_map_package.py <地图包目录 | maps 根目录> [--json out.json]")
        return 2
    target = os.path.abspath(args[0])
    pkgs = []
    # M1-I (t32): layout detection, most specific first.
    #   (a) a single package        -> has manifest.json (the dir itself is maps/<mapId>/ or <mapId>/)
    #   (b) a Mod root (framework)  -> has about/metadata.json (or the target is named "maps"); packages = maps/*/
    #   (c) a standalone map mod    -> has about/metadata.json + maps/ or just maps/ (no manifest.json in target)
    # M1-J (t33): <mod>/maps_examples (or samples) — example/template packages, never scanned by the framework.
    ex_base = os.path.basename(target).lower()
    if (ex_base in ("maps_examples", "samples") or ex_base.startswith(("maps_examples", "samples", "neg_"))) \
            and not os.path.isfile(os.path.join(target, "manifest.json")):
        ex_items = validate_examples(target)
        print(render_examples(target, ex_items))
        bad = any(it[1] == "FAIL" for it in ex_items)
        subs = [d for d in sorted(glob.glob(os.path.join(target, "*"))) if os.path.isdir(d)]
        nsub = 0
        for d in subs:
            if not os.path.isfile(os.path.join(d, "manifest.json")):
                continue
            nsub += 1
            chk, m = validate_package(d)
            print(render_report(d, chk, m))
        print("OVERALL:", "PASS" if not bad else "FAIL", " examples=%d packages=%d" % (len(subs), nsub))
        return 0 if not bad else 1
    # A directory is a single package only when it has manifest.json AND does not look like a Mod root
    # (M1-J t33: <mod>/ with an empty maps/ and about/metadata.json is a Mod root, not a package).
    if os.path.isfile(os.path.join(target, "manifest.json")) and not (
            os.path.isfile(os.path.join(target, "about", "metadata.json"))
            or os.path.isdir(os.path.join(target, "maps_examples"))):
        pkgs.append(target)
    elif os.path.basename(target) == "maps" or os.path.isdir(os.path.join(target, "maps")) or os.path.isfile(os.path.join(target, "about", "metadata.json")):
        # Mod root: the target itself is NOT a package here, so it is only accepted when it really has
        # about/metadata.json and/or maps/*/manifest.json. (A stray "maps" folder whose subdirs are packages
        # themselves — e.g. a layout holding <mod_root>/maps/room_template/maps/... — is rejected as layout error.)
        has_meta = os.path.isfile(os.path.join(target, "about", "metadata.json"))
        subs = [d for d in sorted(glob.glob(os.path.join(target, "maps", "*"))) if os.path.isdir(d)]
        if os.path.basename(target) == "maps" and not has_meta:
            target_maps = target
        else:
            target_maps = os.path.join(target, "maps")
        if not subs and os.path.isdir(target_maps):
            subs = [d for d in sorted(glob.glob(os.path.join(target_maps, "*"))) if os.path.isdir(d)]
            for d in subs:
                if not os.path.isfile(os.path.join(d, "manifest.json")):
                    print("布局错误: %s 下的 %s 不是地图包（缺 mapId/manifest.json；包目录应直接含 manifest.json + *.bundle，不要再套一层 maps/）。" % (target, os.path.basename(d)))
                    return 2
        if not has_meta and not subs:
            # M1-J (t33): an empty <mod>/maps directory (all packages moved to maps_examples/) is a valid state:
            # the framework loads nothing by default. Report it as PASS-like info when the parent is a Mod root.
            if os.path.basename(target) == "maps" and os.path.isfile(os.path.join(os.path.dirname(target), "about", "metadata.json")):
                print("=" * 72)
                print("W10 地图包校验  dir=%s" % target)
                print("结果: PASS  (maps/ 下 0 个地图包 —— 默认加载面为空，符合 M1-J：示例包在 maps_examples/ 不被扫描)")
                print("说明: 要启用示例包，把 <mod>/maps_examples/<mapId>/ 复制到 maps/<mapId>/，或在 maps/enabled.json 列出 mapId（若该包声明 enabledByDefault=false）。")
                print("OVERALL: PASS  packages=0")
                return 0
            print("布局错误: %s 既不是地图包（没有 manifest.json），也不是 Mod 根（没有 about/metadata.json + maps/<mapId>/manifest.json）。" % target)
            print("  可接受的参数: <包目录> | <mod>/maps | <mod>（Mod 根）| <mod>/maps/<mapId>")
            return 2
        if has_meta:
            mod_items = validate_mod_root(target)
            print(render_mod_root(target, mod_items))
            if any(it[1] == "FAIL" for it in mod_items):
                print("OVERALL: FAIL  packages=0")
                return 1
        if not subs and has_meta:
            # M1-J (t33): a Mod root with maps/ but no packages (all moved to maps_examples/) is the default
            # state of the framework; MT checks passed already.
            exn = 0
            for exdir in ("maps_examples", "samples"):
                ex = os.path.join(target, exdir)
                if os.path.isdir(ex):
                    exn += len([d for d in glob.glob(os.path.join(ex, "*")) if os.path.isdir(d)])
            print("OVERALL: PASS  packages=0  (maps/ 为空；maps_examples/ 中 %d 个示例默认不加载)" % exn)
            return 0
        pkgs.extend(subs)
    else:
        pkgs.append(target)
    if not pkgs:
        print("没有找到任何地图包（需要 maps/<mapId>/manifest.json）: %s" % target)
        return 2
    # M11: cross-package attach analysis (M1-E t27). Two packages that resolve to the same node fight over
    # nodes[i].roomOverride (SyncList write -> world map UI flicker; Player.log 17:54: 92 register lines).
    #   * nodeIndex / nextNode are fixed targets -> only the first package in scan order may use them.
    #   * semantic targets (sceneName / roomType / scenePrefix) may share a node: one primary, the rest visit-only.
    fixed_seen = {}
    sem_seen = {}
    xp_issues = []
    for d in pkgs:
        mp = os.path.join(d, "manifest.json")
        try:
            with open(mp, "r", encoding="utf-8-sig") as f:
                mm = json.load(f)
        except Exception:
            continue
        at = mm.get("attach") if isinstance(mm, dict) else None
        if not isinstance(at, dict):
            continue
        # M1-J (t33): a disabled package (enabledByDefault=false / requireEnable=true) never registers, so it
        # cannot conflict over a node.
        if isinstance(mm, dict) and ((mm.get("enabledByDefault") is False) or (mm.get("requireEnable") is True)):
            continue
        mid = mm.get("mapId", os.path.basename(d))
        amode = at.get("mode")
        if amode == "nodeIndex":
            key = "node:%r" % (at.get("nodeIndex"),)
        elif amode == "nextNode":
            key = "nextNode"
        elif amode in ("sceneName", "roomType", "scenePrefix"):
            key = (amode, at.get("sceneName"), at.get("roomType"), at.get("scenePrefix"))
            key = "semantic:" + repr(key)
        else:
            continue
        if amode in ("nodeIndex", "nextNode"):
            if key in fixed_seen:
                xp_issues.append("M11 fixed attach conflict: mapId=%r 与 mapId=%r 都写 attach.%s=%s -> 后者运行时不会注册（attach conflict）；请改用语义挂接或不同 nodeIndex" % (mid, fixed_seen[key], amode, key))
            else:
                fixed_seen[key] = mid
        else:
            sem_seen.setdefault(key, []).append(mid)
    for key, mids in sem_seen.items():
        if len(mids) > 1:
            xp_issues.append("M11 semantic attach shared: mapIds=%s 同指 %s -> 运行时只有 scan 顺序第一个成为该节点主写者（nodes[i].roomOverride），其余仅 visit-only（attach.applyTo=visit，默认）；如需两个包都独立生效，请用不同 attach 目标" % (mids, key))
    # M12: Shrine test-room check (M1-F t28, 非禁错提示). 官方 RoomRewards 只在 Combat 节点、非 revisit 时生成 Shrine (RoomRewards.cs:85-97, 208-220)；M1-F 的调试房挂在 boss 节点，官方不会自动生成 shrine，由 MapFrameworkPlugin.EnsureShrineRewards 在服务端运行时生成。
    def _shrine_note(chk, m):
        if not isinstance(m, dict):
            return
        at = m.get("attach") if isinstance(m.get("attach"), dict) else {}
        mode = at.get("mode")
        rtype = at.get("roomType")
        combat_hint = (mode == "roomType" and rtype == "combat") or mode == "sceneName" or mode == "scenePrefix"
        if m.get("shrineRoom") is True or combat_hint:
            chk.ok("M12", "manifest.shrineRoom", "官方 RoomRewards 仅在 Combat 节点生成 Shrine（RoomRewards.cs:88）；本包靠 MapFrameworkPlugin.EnsureShrineRewards 在服务端注入 Shrine_Memory（isLocked=True + onRoomClear 监听器）")
        else:
            chk.add("M12", "WARN", "manifest.shrineRoom", "未声明 shrineRoom 且 attach 不是官方会生成 Shrine 的节点类型；T1-T4 需要 mapManifest 或运行时插件注入")
    all_reports = []
    all_pass = True
    for p in pkgs:
        chk, m = validate_package(p)
        try:
            _shrine_note(chk, m)
        except Exception as e:
            chk.add("M12", "WARN", "manifest.shrineRoom", "校验提示失败: %r" % (e,))
        for msg in xp_issues:
            chk.add("M11", "WARN", "maps/*/attach", msg)
        rep = render_report(p, chk, m)
        print(rep)
        fails = chk.failed
        if fails: all_pass = False
        all_reports.append({"package": p, "pass": not fails, "items": chk.items})
    if json_out:
        with open(json_out, "w", encoding="utf-8") as f:
            json.dump(all_reports, f, ensure_ascii=False, indent=1)
        print("json ->", json_out)
    print("OVERALL:", "PASS" if all_pass else "FAIL", " packages=%d" % len(pkgs))
    return 0 if all_pass else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv))
