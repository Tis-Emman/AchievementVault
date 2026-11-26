"""Combine extracted DREDGE data into the profile data file shipped with Achievement Vault."""
import sys, json, os, UnityPy

# usage: build_profile.py <DREDGE install folder> <work folder>   -> <work>/dredge.json
GAME, WORK = sys.argv[1], sys.argv[2]
AA = os.path.join(GAME, "DREDGE_Data", "StreamingAssets", "aa", "StandaloneWindows")
rules = json.load(open(os.path.join(WORK, "rules.json"), encoding="utf-8"))
items = json.load(open(os.path.join(WORK, "items.json"), encoding="utf-8"))["items"]

# --- localized names by key id (Items + Quests tables) ---
files = [os.path.join(AA, f) for f in os.listdir(AA)
         if f.startswith(("localization-string-tables-english", "itemdata", "questdata"))]
env = UnityPy.load(*files)
loc = {}
item_key, quest_key = {}, {}
for obj in env.objects:
    if obj.type.name != "MonoBehaviour":
        continue
    try:
        t = obj.read_typetree()
    except Exception:
        continue
    if "m_TableData" in t:
        for e in t["m_TableData"]:
            loc[e["m_Id"]] = e["m_Localized"]
    if isinstance(t.get("id"), str) and "itemNameKey" in t:
        item_key[t["id"]] = t["itemNameKey"]["m_TableEntryReference"]["m_KeyId"]
    if "titleKey" in t and "steps" in t:
        quest_key[t.get("m_Name")] = t["titleKey"]["m_TableEntryReference"]["m_KeyId"]

def item_name(i):
    return loc.get(item_key.get(i)) or items.get(i, {}).get("name") or i

def flat(conds):
    out = []
    lst = conds.get("_1", []) if isinstance(conds, dict) else conds
    for c in lst:
        c = dict(c)
        typ = c.pop("$type")
        d = {"type": typ}
        for k, v in c.items():
            if isinstance(v, dict) and "_1" in v:
                v = v["_1"]
            d[k] = v
        if typ == "DecimalCondition":
            d["target"] = round(d["target"] / 2 ** 64, 2)  # odin decimal layout quirk
        out.append(d)
    return out

ach = {a["id"]: flat(a["conditions"]) for a in rules["achievements"]}

fish = []
for iid, t in items.items():
    if t.get("itemSubtype") != 1 or "isAberration" not in t:
        continue
    fish.append({
        "id": iid, "name": item_name(iid), "aberration": bool(t["isAberration"]),
        "ent": t.get("entitlementsRequired", []),
        "hiddenUntilCaught": bool(t.get("locationHiddenUntilCaught")),
        "parent": t.get("nonAberrationParent"),
    })
fish.sort(key=lambda f: f["id"])

equipment = {}
for iid, t in items.items():
    if t.get("itemType") == 2:
        equipment[iid] = {"sub": t.get("itemSubtype"), "speed": t.get("speedBonus", 0),
                          "lumens": t.get("lumens", 0), "fishing": t.get("fishingSpeedModifier", 0),
                          "name": item_name(iid)}

quests = sorted({q for conds in ach.values() for c in conds for q in c.get("quests", [])})
quest_names = {q: loc.get(quest_key.get(q)) or q for q in quests}
research = sorted({i for conds in ach.values() for c in conds for i in c.get("items", [])})

out = {
    "game": "DREDGE",
    "generatedFrom": "DREDGE GOG build, Assembly-CSharp + addressables",
    "achievements": ach,
    "fish": fish,
    "equipment": equipment,
    "questNames": quest_names,
    "researchNames": {r: item_name(r) for r in research},
    "itemNames": {i: item_name(i) for i in ("ice-block", "dark-splash", "colossal-squid")},
}
json.dump(out, open(os.path.join(WORK, "dredge.json"), "w", encoding="utf-8"), indent=1, ensure_ascii=False)
print("ach", len(ach), "fish", len(fish), "equip", len(equipment), "quests", quest_names)

