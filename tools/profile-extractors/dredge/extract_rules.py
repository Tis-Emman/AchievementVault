"""Extract DREDGE achievement rules + fish data from the game's addressable bundles.
Dev-time only. Output: JSON consumed by the Achievement Vault DREDGE profile."""
import sys, json, struct, os, decimal
import UnityPy

# usage: extract_rules.py <DREDGE install folder> <work folder>   -> <work>/rules.json
GAME, WORK = sys.argv[1], sys.argv[2]
AA = os.path.join(GAME, "DREDGE_Data", "StreamingAssets", "aa", "StandaloneWindows")
OUT = os.path.join(WORK, "rules.json")

# ---------- Odin binary reader ----------
class Odin:
    def __init__(self, b, refs):
        self.b, self.p, self.refs, self.types = b, 0, refs, {}

    def u8(self):
        v = self.b[self.p]; self.p += 1; return v
    def i32(self):
        v = struct.unpack_from("<i", self.b, self.p)[0]; self.p += 4; return v
    def fmt(self, f, n):
        v = struct.unpack_from(f, self.b, self.p)[0]; self.p += n; return v
    def string(self):
        flag = self.u8(); n = self.i32()
        if flag == 0:
            s = self.b[self.p:self.p + n].decode("latin-1"); self.p += n
        else:
            s = self.b[self.p:self.p + 2 * n].decode("utf-16-le"); self.p += 2 * n
        return s
    def typeentry(self):
        t = self.u8()
        if t == 47:
            i = self.i32(); s = self.string(); self.types[i] = s; return s
        if t == 48:
            return self.types.get(self.i32())
        if t == 46:  # unnamed null
            return None
        raise ValueError(f"bad type entry {t} at {self.p}")

    def read_value(self, t, named):
        name = self.string() if named else None
        if t in (1, 2):
            typ = self.typeentry(); self.i32()
            return name, self.read_node(typ)
        if t in (3, 4):
            typ = self.typeentry()
            return name, self.read_node(typ)
        if t == 6:
            self.fmt("<q", 8)
            items = []
            while True:
                e = self.u8()
                if e == 7: break
                _, v = self.read_value(e, e % 2 == 1 and e not in (6,))
                items.append(v)
            return name, items
        if t == 8:
            n = self.i32(); sz = self.i32(); self.p += n * sz; return name, f"<prim {n}x{sz}>"
        if t in (9, 10): return name, ("internal", self.i32())
        if t in (11, 12):
            idx = self.i32(); return name, ("ext", self.refs[idx] if 0 <= idx < len(self.refs) else idx)
        if t in (13, 14): self.p += 16; return name, "guidref"
        if t in (15, 16): return name, self.fmt("<b", 1)
        if t in (17, 18): return name, self.u8()
        if t in (19, 20): return name, self.fmt("<h", 2)
        if t in (21, 22): return name, self.fmt("<H", 2)
        if t in (23, 24): return name, self.i32()
        if t in (25, 26): return name, self.fmt("<I", 4)
        if t in (27, 28): return name, self.fmt("<q", 8)
        if t in (29, 30): return name, self.fmt("<Q", 8)
        if t in (31, 32): return name, self.fmt("<f", 4)
        if t in (33, 34): return name, self.fmt("<d", 8)
        if t in (35, 36):
            lo, mid, hi, flags = struct.unpack_from("<iiii", self.b, self.p); self.p += 16
            mant = (hi << 64) | ((mid & 0xffffffff) << 32) | (lo & 0xffffffff)
            scale = (flags >> 16) & 0xff; sign = -1 if flags < 0 else 1
            return name, float(sign * mant / (10 ** scale))
        if t in (37, 38): return name, chr(self.fmt("<H", 2))
        if t in (39, 40): return name, self.string()
        if t in (41, 42): self.p += 16; return name, "guid"
        if t in (43, 44): return name, bool(self.u8())
        if t in (45, 46): return name, None
        if t in (50, 51): return name, ("extstr", self.string())
        raise ValueError(f"unknown entry {t} at {self.p - 1}")

    def read_node(self, typ):
        obj = {"$type": (typ or "").split(",")[0]}
        while True:
            e = self.u8()
            if e == 5: return obj
            if e == 49: return obj
            named = e in (1, 3, 9, 11, 13, 15, 17, 19, 21, 23, 25, 27, 29, 31, 33, 35, 37, 39, 41, 43, 45, 50)
            k, v = self.read_value(e, named)
            if k is None: k = f"_{len(obj)}"
            obj[k] = v

    def read_root(self):
        root = {}
        while self.p < len(self.b):
            e = self.u8()
            if e == 49: break
            named = e in (1, 3, 9, 11, 13, 15, 17, 19, 21, 23, 25, 27, 29, 31, 33, 35, 37, 39, 41, 43, 45, 50)
            k, v = self.read_value(e, named)
            root[k] = v
        return root

# ---------- load bundles ----------
files = [os.path.join(AA, f) for f in os.listdir(AA)
         if f.startswith(("achievementdata", "questdata", "upgradedata", "itemdata"))]
env = UnityPy.load(*files)
by_pid = {}
monos = []
for obj in env.objects:
    if obj.type.name != "MonoBehaviour":
        continue
    try:
        tree = obj.read_typetree()
    except Exception:
        continue
    by_pid[obj.path_id] = tree
    monos.append((obj, tree))

def ref_name(r):
    pid = r["m_PathID"] if isinstance(r, dict) else r
    t = by_pid.get(pid)
    if not t: return f"?{pid}"
    return t.get("id") if isinstance(t.get("id"), str) and t.get("id") else t.get("m_Name")

def resolve(v):
    if isinstance(v, tuple) and v and v[0] == "ext":
        return ref_name(v[1])
    if isinstance(v, list): return [resolve(x) for x in v]
    if isinstance(v, dict): return {k: resolve(x) for k, x in v.items()}
    return v

achievements = []
fish = []
upgrades = {}
items = {}
for obj, t in monos:
    if "steamId" in t and "playStationId" in t:
        sd = t["serializationData"]
        b = bytes(sd["SerializedBytes"])
        refs = sd.get("ReferencedUnityObjects", [])
        try:
            root = Odin(b, refs).read_root()
            conds = resolve(root.get("evaluationConditions", []))
        except Exception as e:
            conds = [{"$error": str(e)}]
        achievements.append({"enum": t["id"], "id": t["steamId"], "conditions": conds})
    elif "harvestableType" in t or "aberrations" in t or "isAberration" in t or "IsAberration" in t:
        pass
    if isinstance(t.get("id"), str) and "itemType" in t:
        items[t["id"]] = t
for obj, t in monos:
    if "tier" in t and "cost" in t and isinstance(t.get("id"), str):
        upgrades[t["id"]] = {"id": t["id"], "tier": t.get("tier"), "cost": t.get("cost")}

# fish: FishItemData has 'aberrations' / 'isAberration' style fields; dump keys of one item to learn
sample = next((t for t in items.values() if t.get("itemSubtype") == 1), None)
fish_list = []
for iid, t in items.items():
    keys = set(t.keys())
    if "isAberration" in keys or "IsAberration" in keys or "nonAberrationParent" in keys:
        fish_list.append({
            "id": iid,
            "isAberration": bool(t.get("isAberration", t.get("IsAberration", 0))),
            "entitlements": t.get("entitlementsRequired"),
            "locationHiddenUntilCaught": bool(t.get("locationHiddenUntilCaught", 0)),
            "nonAberrationParent": ref_name(t["nonAberrationParent"]) if t.get("nonAberrationParent", {}).get("m_PathID") else None,
            "canBeCaughtByRod": t.get("canBeCaughtByRod"), "canBeCaughtByNet": t.get("canBeCaughtByNet"), "canBeCaughtByPot": t.get("canBeCaughtByPot"),
            "harvestableType": t.get("harvestableType"),
            "value": t.get("value"),
        })

json.dump({
    "achievements": sorted(achievements, key=lambda a: a["enum"]),
    "fish": fish_list,
    "upgrades": upgrades,
    "itemSampleKeys": sorted(next((t for t in items.values() if "isAberration" in t), {}).keys()),
    "itemTypes": {iid: [t.get("itemType"), t.get("itemSubtype")] for iid, t in items.items()},
}, open(OUT, "w", encoding="utf-8"), indent=1, default=str)
print("achievements", len(achievements), "fish", len(fish_list), "items", len(items), "upgrades", len(upgrades))

