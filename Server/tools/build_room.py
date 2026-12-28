"""Measured classroom -> twin object list.

    .venv\\Scripts\\python -m tools.build_room <spec.json> [-o <objects.json>] [--strict]

Not measured yet? Write the guess as a string starting with "?" ("?180", "?CLASS"):
it is used like the number, and every such value is listed as a warning, so no
guess survives unnoticed. --strict refuses to build while any are left.

The spec holds tape-measure values in cm (see Assets/Classroom/Data/Rooms/example.spec.json).
The output is the object list both sides read: the Unity builder makes the room scene
from it, the server seeds its slot registry from it (--objects <file> --reset).

Room coordinates (same as the DEMO model): metres, origin on the floor at the centre of
the front (board) wall, +x to the right and +z toward the board when you face it, so the
room lies at z <= 0. Each object's position is its bottom centre.

The touchable slot of a seat (group Computers, type PC) is a box over its monitor screen:
that is what you touch, and what per-slot correction re-takes from two screen corners.
"""
from __future__ import annotations

import argparse
import json
from pathlib import Path

WALL = 0.05            # wall slab thickness (only drawn when the twin is shown)
SLOT_DEPTH = 0.05      # monitor box depth
SEAT_BEHIND = 0.35     # where the student stands, behind the desk's back edge


def m(cm: float) -> float:
    return round(cm / 100.0, 3)


def resolve_estimates(node, path: str = "", found: list | None = None):
    """Replace "?180" / "?CLASS" guesses with their value; returns (spec, [(path, value)])."""
    found = [] if found is None else found
    if isinstance(node, dict):
        return {k: (v if k.startswith("_") else resolve_estimates(v, f"{path}.{k}" if path else k, found)[0])
                for k, v in node.items()}, found
    if isinstance(node, list):
        return [resolve_estimates(v, f"{path}[{i}]", found)[0] for i, v in enumerate(node)], found
    if isinstance(node, str) and node.startswith("?"):
        raw = node[1:].strip()
        try:
            val = float(raw) if "." in raw else int(raw)
        except ValueError:
            val = raw
        found.append((path, val))
        return val, found
    return node, found


def build(spec: dict) -> dict:
    room = spec["room"]
    W, D, H = spec["size"]["width"], spec["size"]["depth"], spec["size"]["height"]
    X = lambda from_left: m(from_left - W / 2)            # noqa: E731  cm from left wall -> x
    Z = lambda from_front: m(-from_front)                  # noqa: E731  cm from board wall -> z
    objs: list[dict] = []
    counters: dict[str, int] = {}

    def add(type_: str, group: str, x: float, y: float, z: float, sx: float, sy: float, sz: float,
            number: int | None = None, **extra) -> dict:
        n = number if number is not None else counters.get(type_, 0) + 1
        counters[type_] = max(counters.get(type_, 0), n)
        o = {"id": f"{room}-{type_}-{n:03d}", "type": type_, "group": group,
             "position": {"x": x, "y": y, "z": z}, "rotationY": 0.0,
             "size": {"x": sx, "y": sy, "z": sz}, **extra}
        objs.append(o)
        return o

    # ---- room shell
    add("WALL", "Room", 0.0, 0.0, Z(-WALL * 50), m(W), m(H), WALL)                 # front
    add("WALL", "Room", 0.0, 0.0, Z(D + WALL * 50), m(W), m(H), WALL)              # back
    add("WALL", "Room", X(-WALL * 50), 0.0, Z(D / 2), WALL, m(H), m(D))            # left
    add("WALL", "Room", X(W + WALL * 50), 0.0, Z(D / 2), WALL, m(H), m(D))         # right

    def on_wall(item: dict, thick: float, out_default: float) -> tuple[float, float, float, float]:
        """(x, z, size x, size z) of a flat thing on a wall. `out` = cm away from that wall:
        stands and ceiling TVs. Front/back walls are measured fromLeft, side walls fromFront."""
        wall, w, out = item.get("wall", "front"), item["width"], item.get("out", out_default)
        if wall in ("front", "back"):
            along = item.get("fromLeft", item.get("from"))
            return X(along + w / 2), Z(out) if wall == "front" else Z(D - out), m(w), thick
        if wall in ("left", "right"):
            along = item.get("fromFront", item.get("from"))
            return X(out) if wall == "left" else X(W - out), Z(along + w / 2), thick, m(w)
        raise ValueError(f"wall must be front/back/left/right, not {wall!r}")

    for b in spec.get("boards", [spec["board"]] if "board" in spec else []):
        # boards, screens, TVs (not touchable, drawn for orientation)
        x, z, sx, sz = on_wall(b, 0.02, 1)
        add(str(b.get("type", "BOARD")).upper(), "Boards", x, m(b["bottom"]), z, sx, m(b["height"]), sz)
    for win in spec.get("windows", []):
        x, z, sx, sz = on_wall(win, 0.03, 0)
        add("WINDOW", "Room", x, m(win["bottom"]), z, sx, m(win["height"]), sz)
    for d in spec.get("doors", []):
        w, h, f = d["width"], d["height"], d["from"]
        if d["wall"] in ("left", "right"):
            x = X(0) if d["wall"] == "left" else X(W)
            add("DOOR", "Doors", x, 0.0, Z(f + w / 2), 0.06, m(h), m(w))
        else:
            z = Z(0) if d["wall"] == "front" else Z(D)
            add("DOOR", "Doors", X(f + w / 2), 0.0, z, m(w), m(h), 0.06)

    # ---- seats: desks + monitor slots, numbered row by row from the front, left to right
    # rooms without seats (a corridor, a room not surveyed yet) have no blocks/desk/monitor
    blocks = spec.get("blocks", [])
    desk = spec.get("desk", {"depth": 60, "height": 75})
    mon = spec.get("monitor", {"width": 50, "height": 30, "bottom": 10, "fromDeskFront": 15})
    skip = {(s[0], int(s[1]), int(s[2])) for s in spec.get("skip", [])}
    seats = []
    for blk in blocks:
        for r in range(blk["rows"]):
            front = blk["firstRowFromFront"] + r * blk["rowPitch"]
            for s in range(blk["seats"]):
                if (blk["name"], r + 1, s + 1) in skip:
                    continue
                cx = blk["fromLeft"] + (s + 0.5) * blk["seatPitch"]
                # "row": which row of the room this block's first row is, for numbering when
                # the desks left and right of the aisle do not start at the same distance
                key = blk["row"] + r if "row" in blk else round(front, 3)
                seats.append((key, round(front, 3), cx, blk, r + 1, s + 1))
    # numbering: rows from the front; inside a row left->right (default) or right->left,
    # as seen standing at the back facing the board. Check the labels on site.
    rtl = spec.get("numbering", {}).get("seatOrder", "leftToRight") == "rightToLeft"
    seats.sort(key=lambda t: (t[0], -t[2] if rtl else t[2]))
    seat_rows = [(front, cx, blk["seatPitch"],
                  {"block": blk["name"], "row": row, "seat": seat,
                   **({"roomRow": key} if "row" in blk else {})})
                 for key, front, cx, blk, row, seat in seats]
    # single seats outside the blocks (teacher's desk ...), numbered after them
    for e in spec.get("extraSeats", []):
        seat_rows.append((e["fromFront"], e["fromLeft"], e.get("deskWidth", 90),
                          {"block": e["name"], "row": 0, "seat": 1}))
    for i, (front, cx, width, info) in enumerate(seat_rows, start=1):
        add("DESK", "Desks", X(cx), 0.0, Z(front + desk["depth"] / 2),
            m(width - 2), m(desk["height"]), m(desk["depth"]), number=i)
        add("PC", "Computers", X(cx), m(desk["height"] + mon["bottom"]),
            Z(front + mon["fromDeskFront"] - SLOT_DEPTH * 50),
            m(mon["width"]), m(mon["height"]), SLOT_DEPTH, number=i, seat=info)

    # ---- aisles: the gaps between blocks (and along walls) wide enough to walk
    # blocks of different rows overlap across the room: merge them into the strips they cover
    spans = []
    for lo, hi in sorted((b["fromLeft"], b["fromLeft"] + b["seats"] * b["seatPitch"]) for b in blocks):
        if spans and lo <= spans[-1][1]:
            spans[-1] = (spans[-1][0], max(spans[-1][1], hi))
        else:
            spans.append((lo, hi))
    edges = [(-1e9, 0.0)] + spans + [(W, 1e9)]
    aisles = []
    for (_, right_of_a), (left_of_b, _) in zip(edges, edges[1:]):
        if left_of_b - right_of_a >= 60:
            aisles.append(X((right_of_a + left_of_b) / 2))

    refs = [{"id": r["id"], "name": r["name"],
             "position": {"x": X(r["fromLeft"]), "y": m(r["height"]), "z": Z(r["fromFront"])}}
            for r in spec.get("refs", [])]
    if len(refs) not in (0, 2, 3):
        raise ValueError("refs: two or three reference points (or none for a zone aligned through another)")
    seat_offset = -(desk["depth"] - mon["fromDeskFront"] + SEAT_BEHIND * 100) / 100

    return {
        "room": room,
        "layout": {"path": "aisle", "aisles": aisles, "seatOffsetZ": round(seat_offset, 3),
                   "size": {"x": m(W), "y": m(H), "z": m(D)}},
        "refs": refs,
        "objects": objs,
    }


def load_spec(path: Path) -> tuple[dict, list]:
    """Spec file -> (spec with guesses resolved, [(path, guess)])."""
    return resolve_estimates(json.loads(Path(path).read_text(encoding="utf-8")))


def write_objects(data: dict, guesses: list, out: Path) -> None:
    data["layout"]["estimates"] = len(guesses)
    out.write_text(json.dumps(data, ensure_ascii=False, indent=4), encoding="utf-8")


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("spec")
    p.add_argument("-o", "--out", help="default: <ROOM>.objects.json next to the spec")
    p.add_argument("--strict", action="store_true", help='refuse to build while "?" guesses remain')
    a = p.parse_args()
    spec_path = Path(a.spec)
    spec, guesses = load_spec(spec_path)
    if guesses:
        print(f'!! 아직 추정값 {len(guesses)}개 (실측해서 "?" 지우기):')
        for path, val in guesses:
            print(f"   {path} = {val}")
        if a.strict:
            raise SystemExit("--strict: 추정값이 남아 있어서 만들지 않았어요")
    data = build(spec)
    out = Path(a.out) if a.out else spec_path.with_name(f"{data['room']}.objects.json")
    write_objects(data, guesses, out)
    pcs = sum(o["type"] == "PC" for o in data["objects"])
    print(f"{out}: {len(data['objects'])} objects, {pcs} PC slots, aisles at x={data['layout']['aisles']}")


if __name__ == "__main__":
    main()
