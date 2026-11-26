# DREDGE profile extractor

The repository ships `src/AchievementVault.Core/Profiles/Data/dredge.json` with **IDs and rule values only**
(quest ids, fish ids, thresholds). No text from the game is included, so the app shows names derived from IDs
("aberrated Anchovy", "Grieving Father").

If you own DREDGE, you can generate the full file from your own install. It adds the game's English names for
fish, quests and research items:

```
python -m venv venv
venv\Scripts\pip install UnityPy

venv\Scripts\python -I extract_rules.py "<DREDGE folder>" work   # achievement conditions (Odin-serialized AchievementData)
venv\Scripts\python -I extract_items.py "<DREDGE folder>" work   # fish + equipment stats
venv\Scripts\python -I build_profile.py "<DREDGE folder>" work   # combine + English names -> work\dredge.json
```

Copy `work\dredge.json` to `Documents\AchievementVault\profiles\dredge.json`. The app prefers that file over the
embedded one. `strip_names.py` turns a full file back into the IDs-only version that is committed.

Re-run only if a game update changes achievements, fish or quests.
