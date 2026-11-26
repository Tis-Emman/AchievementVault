"""Produce the IDs-only profile data that ships in the repository (no text copied from the game).

usage: python -I strip_names.py <full dredge.json> <out dredge.json>
"""
import json
import sys

src, out = sys.argv[1], sys.argv[2]
d = json.load(open(src, encoding="utf-8"))

stripped = {
    "game": d["game"],
    "generatedFrom": "IDs and rule values only. Run the extractor on your own DREDGE install for English names.",
    "achievements": d["achievements"],
    "fish": [{k: v for k, v in f.items() if k != "name"} | {"name": ""} for f in d["fish"]],
    "equipment": {k: {kk: vv for kk, vv in v.items() if kk != "name"} for k, v in d["equipment"].items()},
    "questNames": {},
    "researchNames": {},
}
json.dump(stripped, open(out, "w", encoding="utf-8"), indent=1)
print("fish", len(stripped["fish"]), "equipment", len(stripped["equipment"]), "achievements", len(stripped["achievements"]))
