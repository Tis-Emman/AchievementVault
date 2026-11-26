import sys, json, os, UnityPy
# usage: extract_items.py <DREDGE install folder> <work folder>   -> <work>/items.json
GAME, WORK = sys.argv[1], sys.argv[2]
AA = os.path.join(GAME, "DREDGE_Data", "StreamingAssets", "aa", "StandaloneWindows")
pick = ("itemdata", "game_assets", "gamescene_assets", "default_assets", "player_assets", "titlescene_assets")
files = [os.path.join(AA, f) for f in os.listdir(AA) if f.startswith(pick)]
files.append(os.path.join(GAME, "DREDGE_Data", "resources.assets"))
files.append(os.path.join(GAME, "DREDGE_Data", "globalgamemanagers.assets"))
env = UnityPy.load(*files)
by_pid = {}
items, config = {}, None
for obj in env.objects:
    if obj.type.name != "MonoBehaviour":
        continue
    try:
        t = obj.read_typetree()
    except Exception:
        continue
    by_pid[obj.path_id] = t
    if "basePlayerSpeed" in t or "BasePlayerSpeed" in t:
        config = {k: v for k, v in t.items() if isinstance(v, (int, float, str)) or k.lower().startswith("research")}
    if isinstance(t.get("id"), str) and "itemType" in t:
        items[t["id"]] = t

def nm(r):
    if not isinstance(r, dict) or not r.get("m_PathID"): return None
    x = by_pid.get(r["m_PathID"])
    return x.get("id") if x and isinstance(x.get("id"), str) else (x or {}).get("m_Name")

keep = ("itemType", "itemSubtype", "speedBonus", "lumens", "fishingSpeedModifier", "researchBenefitType",
        "researchBenefitValue", "isAberration", "entitlementsRequired", "locationHiddenUntilCaught", "dimensions",
        "harvestableType", "value", "canBeCaughtByRod", "canBeCaughtByNet", "canBeCaughtByPot")
out = {}
for iid, t in items.items():
    d = {k: t[k] for k in keep if k in t}
    if "dimensions" in d:
        d["cells"] = sum(1 for c in d.pop("dimensions") if c)  # list of Vector2Int cells
    if t.get("nonAberrationParent"):
        d["nonAberrationParent"] = nm(t["nonAberrationParent"])
    d["name"] = t.get("m_Name")
    out[iid] = d
json.dump({"config": config, "items": out}, open(os.path.join(WORK, "items.json"), "w", encoding="utf-8"), indent=1, default=str)
print("items", len(out), "config found", config is not None)
if config: print({k: v for k, v in config.items() if "Speed" in k or "speed" in k or "Lumen" in k})

