"""Floor zone map -> one object list per zone + <FLOOR>.floor.json for Unity's ZoneStreamer.

    .venv\\Scripts\\python -m tools.build_floor <floor.spec.json> [--strict]

A ship (or a building) is too big to load whole on the glasses, so it is cut into zones
(rooms, corridors) and the glasses keep only the zone you stand in plus the zones its
doors lead to. This tool

  1. builds every zone's objects.json with tools.build_room, each in its own room frame,
  2. places the zones in the floor frame = the first zone's room frame (so that room's
     refs, the server and its objects.json stay valid as they are),
  3. makes zones neighbours when they have doors facing each other (plus "links"), and
  4. writes <FLOOR>.floor.json: per zone its scene, placement, floor-frame bounds and
     neighbours. Unity builds one additive scene per zone from it.

Placement follows Unity: rotY in degrees about +y, clockwise seen from above, so a
point (x, z) of the zone lands at at + (x cos + z sin, -x sin + z cos).
"""
from __future__ import annotations

import argparse
import json
import math
from pathlib import Path

from tools.build_room import build, load_spec, resolve_estimates, write_objects

DOOR_MATCH = 0.6       # m: doors of two zones closer than this (in plan) are one doorway
SCENES = "Assets/Scenes/Zones"


def placer(at: dict, rot_y: float):
    """Zone-frame (x, z) in m -> floor-frame (x, z) in m."""
    c, s = math.cos(math.radians(rot_y)), math.sin(math.radians(rot_y))
    ox, oz = at["x"] / 100.0, at["z"] / 100.0
    return lambda x, z: (round(ox + x * c + z * s, 3), round(oz - x * s + z * c, 3))


def build_floor(floor: dict, spec_dir: Path) -> tuple[dict, dict[str, dict], list]:
    """-> (floor.json content, {zone id: objects.json content}, [(where, guess)])."""
    guesses: list = []
    zones, objects = [], {}
    for i, z in enumerate(floor["zones"]):
        spec, g = load_spec(spec_dir / z["spec"])
        guesses += [(f"{z['spec']}: {p}", v) for p, v in g]
        data = build(spec)
        data["layout"]["estimates"] = len(g)
        zid = data["room"]
        if zid in objects:
            raise ValueError(f"zone {zid!r} listed twice")
        at, rot = z["at"], float(z.get("rotY", 0))
        if i == 0 and (at["x"], at["z"], rot) != (0, 0, 0):
            raise ValueError(f"the first zone ({zid}) is the floor frame: at must be 0,0 and rotY 0")
        to_floor = placer(at, rot)
        size = data["layout"]["size"]
        corners = [to_floor(x, zz) for x in (-size["x"] / 2, size["x"] / 2) for zz in (0.0, -size["z"])]
        doors = []
        spec_doors = spec.get("doors", [])
        for n, o in enumerate(o for o in data["objects"] if o["type"] == "DOOR"):
            p = to_floor(o["position"]["x"], o["position"]["z"])
            doors.append({"id": o["id"], "name": spec_doors[n].get("_what", o["id"]), "at": p})
        objects[zid] = data
        zones.append({
            "id": zid, "name": z.get("name", zid), "scene": f"Zone_{zid}",
            "scenePath": f"{SCENES}/Zone_{zid}.unity", "objects": f"{zid}.objects.json", "spec": z["spec"],
            "position": {"x": at["x"] / 100.0, "y": 0.0, "z": at["z"] / 100.0}, "rotationY": rot,
            "bounds": {"min": {"x": min(c[0] for c in corners), "y": 0.0, "z": min(c[1] for c in corners)},
                       "max": {"x": max(c[0] for c in corners), "y": size["y"], "z": max(c[1] for c in corners)}},
            "_doors": doors, "neighbors": [], "doorways": [],
        })

    by_id = {z["id"]: z for z in zones}
    # zones may touch (a shared wall) but not overlap
    for a_i, a in enumerate(zones):
        for b in zones[a_i + 1:]:
            ox = min(a["bounds"]["max"]["x"], b["bounds"]["max"]["x"]) - max(a["bounds"]["min"]["x"], b["bounds"]["min"]["x"])
            oz = min(a["bounds"]["max"]["z"], b["bounds"]["max"]["z"]) - max(a["bounds"]["min"]["z"], b["bounds"]["min"]["z"])
            if ox > 0.01 and oz > 0.01:
                raise ValueError(f"zones {a['id']} and {b['id']} overlap ({ox:.2f} x {oz:.2f} m): check at/size")

    def link(a: dict, b: dict) -> None:
        for x, y in ((a, b), (b, a)):
            if y["id"] not in x["neighbors"]:
                x["neighbors"].append(y["id"])

    for a_i, a in enumerate(zones):
        for b in zones[a_i + 1:]:
            for da in a["_doors"]:
                for db in b["_doors"]:
                    if math.dist(da["at"], db["at"]) <= DOOR_MATCH:
                        link(a, b)
                        a["doorways"].append({"door": da["id"], "to": b["id"], "toDoor": db["id"]})
                        b["doorways"].append({"door": db["id"], "to": a["id"], "toDoor": da["id"]})
    for pair in floor.get("links", []):
        missing = [p for p in pair if p not in by_id]
        if missing:
            raise ValueError(f"links: no zone {missing}")
        link(by_id[pair[0]], by_id[pair[1]])

    unmatched = [(z["id"], d["name"]) for z in zones for d in z["_doors"]
                 if not any(w["door"] == d["id"] for w in z["doorways"])]
    for z in zones:
        del z["_doors"]
    start = floor.get("start", zones[0]["id"])
    if start not in by_id:
        raise ValueError(f"start: no zone {start!r}")
    out = {"floor": floor["floor"], "frame": zones[0]["id"], "start": start, "zones": zones,
           "doorMatch": DOOR_MATCH, "unmatchedDoors": [f"{z}: {n}" for z, n in unmatched]}
    return out, objects, guesses


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("spec")
    p.add_argument("--strict", action="store_true", help='refuse to build while "?" guesses remain')
    a = p.parse_args()
    spec_path = Path(a.spec)
    floor, own = resolve_estimates(json.loads(spec_path.read_text(encoding="utf-8")))
    data, objects, guesses = build_floor(floor, spec_path.parent)
    guesses = [(f"{spec_path.name}: {k}", v) for k, v in own] + guesses
    if guesses:
        print(f'!! 아직 추정값 {len(guesses)}개 (실측해서 "?" 지우기, 파일별 목록은 build_room)')
        if a.strict:
            raise SystemExit("--strict: 추정값이 남아 있어서 만들지 않았어요")
    for zid, objs in objects.items():
        write_objects(objs, [None] * objs["layout"]["estimates"], spec_path.with_name(f"{zid}.objects.json"))
    data["estimates"] = len(guesses)
    out = spec_path.with_name(f"{data['floor']}.floor.json")
    out.write_text(json.dumps(data, ensure_ascii=False, indent=4), encoding="utf-8")
    for z in data["zones"]:
        b = z["bounds"]
        print(f"  {z['id']:6} {len(objects[z['id']]['objects']):3} objects  "
              f"x {b['min']['x']:6.2f}..{b['max']['x']:6.2f}  z {b['min']['z']:6.2f}..{b['max']['z']:6.2f}"
              f"  -> {', '.join(z['neighbors']) or '(이웃 없음)'}")
    for d in data["unmatchedDoors"]:
        print(f"  문 너머에 구역 없음: {d}")
    print(f"{out}: {len(data['zones'])} zones, start {data['start']}")


if __name__ == "__main__":
    main()
