"""Wayfinding on one floor: routes between rooms, the corridor and saved places, as the
walking line the headset draws (the `arrow` action, floor coordinates of the frame room).

The graph comes from the measured floor itself (Rooms/<floor>.floor.json and each zone's
objects.json): every door is a node, a room is reached through its doors, a corridor is a
centre line that its doors join. Places the model does not have (stairs, exits, toilets)
are saved on site where you stand ("여기를 계단실 1로 저장") and joined to the nearest
corridor line; a place whose name says 계단/비상구/출구 counts as an exit.

Pure and stateless apart from the places you add, so an agent can call it as a tool:
    nav = FloorNav.load(floor_json)
    nav.route((x, z), "301호")  -> Route | None
    nav.nearest_exit((x, z))     -> Route | None
"""
from __future__ import annotations

import heapq
import json
import math
import re
from dataclasses import dataclass, field
from pathlib import Path
from typing import Optional

XZ = tuple[float, float]

EXIT_WORDS = ("계단", "비상구", "출구", "피난", "대피")
INSIDE = 1.2            # a room's door node is this far inside the door (m)
END_GAP = 0.6           # corridor line stops this far short of its end walls (m)


@dataclass
class Place:
    id: str
    name: str
    pos: XZ
    kind: str           # room | corridor | spot
    zone: Optional[str] = None

    @property
    def is_exit(self) -> bool:
        return any(w in self.name for w in EXIT_WORDS)


@dataclass
class Route:
    to: Place
    path: list[XZ]
    meters: float

    def say(self) -> str:
        return f"{self.to.name}까지 {self.meters:.0f}m, 선을 따라가세요"


@dataclass
class _Zone:
    id: str
    name: str
    lo: XZ
    hi: XZ
    corridor: bool
    doors: list[str] = field(default_factory=list)

    @property
    def centre(self) -> XZ:
        return ((self.lo[0] + self.hi[0]) / 2, (self.lo[1] + self.hi[1]) / 2)

    def contains(self, p: XZ, pad: float = 0.0) -> bool:
        return (self.lo[0] - pad <= p[0] <= self.hi[0] + pad and
                self.lo[1] - pad <= p[1] <= self.hi[1] + pad)

    def axis(self) -> tuple[XZ, XZ]:
        """Corridor centre line, end to end (short of the walls)."""
        (x0, z0), (x1, z1) = self.lo, self.hi
        if x1 - x0 >= z1 - z0:
            zc = (z0 + z1) / 2
            return (x0 + END_GAP, zc), (x1 - END_GAP, zc)
        xc = (x0 + x1) / 2
        return (xc, z0 + END_GAP), (xc, z1 - END_GAP)


def _d(a: XZ, b: XZ) -> float:
    return math.hypot(a[0] - b[0], a[1] - b[1])


def _project(p: XZ, a: XZ, b: XZ) -> tuple[XZ, float]:
    """Nearest point to p on segment ab, and how far along it (0..1)."""
    ax, az = a
    dx, dz = b[0] - ax, b[1] - az
    L = dx * dx + dz * dz
    t = 0.0 if L < 1e-9 else max(0.0, min(1.0, ((p[0] - ax) * dx + (p[1] - az) * dz) / L))
    return (ax + dx * t, az + dz * t), t


def _norm(text: str) -> str:
    return re.sub(r"[\s\-_·.]", "", text).lower()


class FloorNav:
    def __init__(self, floor: str = ""):
        self.floor = floor
        self.zones: dict[str, _Zone] = {}
        self.places: dict[str, Place] = {}
        self._doors: dict[str, XZ] = {}          # door node id -> position
        self._door_zone: dict[str, str] = {}

    # ------------------------------------------------------------------ building
    @classmethod
    def load(cls, floor_json: str | Path) -> "FloorNav":
        path = Path(floor_json)
        data = json.loads(path.read_text(encoding="utf-8"))
        nav = cls(data.get("floor", path.stem))
        merged: dict[str, str] = {}               # door id -> shared node id (both sides of a doorway)
        for z in data["zones"]:
            ox, oz = z["position"]["x"], z["position"]["z"]
            b = z["bounds"]
            zone = _Zone(z["id"], z.get("name", z["id"]),
                         (b["min"]["x"], b["min"]["z"]), (b["max"]["x"], b["max"]["z"]),
                         corridor=z["id"].upper().startswith("HALL") or "복도" in z.get("name", ""))
            nav.zones[zone.id] = zone
            objects = path.parent / z.get("objects", f"{z['id']}.objects.json")
            if not objects.exists():
                continue
            rot = math.radians(z.get("rotationY", 0.0))
            c, s = math.cos(rot), math.sin(rot)
            for o in json.loads(objects.read_text(encoding="utf-8")).get("objects", []):
                if str(o.get("type", "")).upper() != "DOOR":
                    continue
                lx, lz = o["position"]["x"], o["position"]["z"]
                p = (round(ox + c * lx + s * lz, 3), round(oz - s * lx + c * lz, 3))
                nav._doors[o["id"]] = p
                nav._door_zone[o["id"]] = zone.id
                zone.doors.append(o["id"])
            for d in z.get("doorways", []):
                a, other = d["door"], d.get("toDoor")
                if other:
                    merged[other] = merged.get(a, a)
        nav._merged = merged
        for zone in nav.zones.values():
            kind = "corridor" if zone.corridor else "room"
            pos = zone.centre if not zone.corridor else _project(zone.centre, *zone.axis())[0]
            nav.places[zone.id] = Place(zone.id, zone.name, pos, kind, zone.id)
        return nav

    def add_place(self, name: str, pos: XZ, pid: Optional[str] = None) -> Place:
        """A spot saved on site (stairs, exit, toilet...): reachable from now on, and kept in
        the places file if there is one."""
        pid = pid or f"P:{_norm(name)}"
        zone = self._zone_at(pos)
        p = Place(pid, name.strip(), (round(pos[0], 3), round(pos[1], 3)), "spot", zone.id if zone else None)
        self.places[pid] = p
        self._save()
        return p

    def remove_place(self, name: str) -> Optional[Place]:
        p = self.find(name)
        if p is None or p.kind != "spot":
            return None
        del self.places[p.id]
        self._save()
        return p

    def use_file(self, places_json: str | Path) -> "FloorNav":
        """Saved places live here (one file per floor, shared by every mode and DB)."""
        self._file = Path(places_json)
        if self._file.exists():
            for row in json.loads(self._file.read_text(encoding="utf-8")):
                zone = self._zone_at((row["x"], row["z"]))
                self.places[row["id"]] = Place(row["id"], row["name"], (row["x"], row["z"]), "spot",
                                               zone.id if zone else None)
        return self

    def _save(self) -> None:
        f = getattr(self, "_file", None)
        if f is None:
            return
        rows = [{"id": p.id, "name": p.name, "x": p.pos[0], "z": p.pos[1]}
                for p in self.places.values() if p.kind == "spot"]
        f.parent.mkdir(parents=True, exist_ok=True)
        f.write_text(json.dumps(rows, ensure_ascii=False, indent=1), encoding="utf-8")

    # ------------------------------------------------------------------ queries
    def find(self, text: str) -> Optional[Place]:
        """The place a phrase names: "301호", "301", "삼공칠호", "복도", "계단실 1"..."""
        t = _norm(text)
        if not t:
            return None
        best, score = None, 0
        for p in self.places.values():
            for key in {_norm(p.name), _norm(p.id), _norm(p.name).replace("호", "")}:
                if not key:
                    continue
                if key == t:
                    s = 100 + len(key)
                elif key in t or (len(t) >= 2 and t in key):
                    s = len(key) if key in t else len(t)
                else:
                    continue
                if s > score:
                    best, score = p, s
        return best

    def route(self, start: XZ, dest: Place | str) -> Optional[Route]:
        if isinstance(dest, str):
            found = self.find(dest)
            if found is None:
                return None
            dest = found
        nodes, edges = self._graph(extra={"S": start, "T": dest.pos})
        path = self._dijkstra(nodes, edges, "S", "T")
        if path is None:
            return None
        pts = _simplify([nodes[n] for n in path])
        return Route(dest, pts, sum(_d(a, b) for a, b in zip(pts, pts[1:])))

    def nearest_exit(self, start: XZ) -> Optional[Route]:
        best = None
        for p in self.places.values():
            if p.is_exit:
                r = self.route(start, p)
                if r and (best is None or r.meters < best.meters):
                    best = r
        return best

    def names(self) -> list[str]:
        return [p.name for p in self.places.values()]

    # ------------------------------------------------------------------ graph
    def _zone_at(self, p: XZ) -> Optional[_Zone]:
        inside = [z for z in self.zones.values() if z.contains(p)]
        if not inside:
            inside = [z for z in self.zones.values() if z.contains(p, pad=0.5)]
        # a corridor overlapping a room's edge: the room wins (doors sit on the shared wall)
        inside.sort(key=lambda z: z.corridor)
        return inside[0] if inside else None

    def _node(self, door_id: str) -> str:
        return self._merged.get(door_id, door_id) if hasattr(self, "_merged") else door_id

    def _graph(self, extra: dict[str, XZ]):
        nodes: dict[str, XZ] = {}
        edges: dict[str, list[tuple[str, float]]] = {}

        def link(a: str, b: str):
            w = _d(nodes[a], nodes[b])
            edges.setdefault(a, []).append((b, w))
            edges.setdefault(b, []).append((a, w))

        for d, p in self._doors.items():
            nodes.setdefault(self._node(d), p)
        # inside each room, a point a little in from every door; they all see each other
        room_pts: dict[str, list[str]] = {}
        for z in self.zones.values():
            if z.corridor:
                continue
            pts = []
            for d in z.doors:
                p = self._doors[d]
                c = z.centre
                v = (c[0] - p[0], c[1] - p[1])
                n = math.hypot(*v) or 1.0
                k = min(INSIDE, n)
                nid = f"in:{d}"
                nodes[nid] = (p[0] + v[0] / n * k, p[1] + v[1] / n * k)
                link(nid, self._node(d))
                pts.append(nid)
            for i, a in enumerate(pts):
                for b in pts[i + 1:]:
                    link(a, b)
            room_pts[z.id] = pts
        # corridors: the centre line, cut where doors join it
        axis_pts: dict[str, list[tuple[float, str]]] = {}
        for z in self.zones.values():
            if not z.corridor:
                continue
            a, b = z.axis()
            stops = [(0.0, f"ax:{z.id}:a"), (1.0, f"ax:{z.id}:b")]
            nodes[f"ax:{z.id}:a"], nodes[f"ax:{z.id}:b"] = a, b
            for d in z.doors:
                q, t = _project(self._doors[d], a, b)
                nid = f"ax:{z.id}:{d}"
                nodes[nid] = q
                link(nid, self._node(d))
                stops.append((t, nid))
            axis_pts[z.id] = stops

        def join(name: str, p: XZ):
            """A free point (you, a saved place, a room centre): to what it can walk to."""
            nodes[name] = p
            z = self._zone_at(p)
            if z is not None and not z.corridor:
                for nid in room_pts.get(z.id, []):
                    link(name, nid)
                if room_pts.get(z.id):
                    return
            # nearest corridor line (the zone it is in first)
            best = None
            for cz in self.zones.values():
                if not cz.corridor:
                    continue
                q, t = _project(p, *cz.axis())
                dd = _d(p, q) - (1000.0 if z is cz else 0.0)
                if best is None or dd < best[0]:
                    best = (dd, cz.id, q, t)
            if best is not None:
                _, cid, q, t = best
                nid = f"ax:{cid}:@{name}"
                nodes[nid] = q
                axis_pts[cid].append((t, nid))
                link(name, nid)
                return
            near = min((n for n in nodes if n != name), key=lambda n: _d(nodes[n], p), default=None)
            if near:
                link(name, near)

        for pl in self.places.values():
            if pl.kind == "spot":
                join(f"pl:{pl.id}", pl.pos)
        for name, p in extra.items():
            join(name, p)
        for stops in axis_pts.values():
            stops.sort()
            for (_, a), (_, b) in zip(stops, stops[1:]):
                link(a, b)
        return nodes, edges

    @staticmethod
    def _dijkstra(nodes, edges, src: str, dst: str) -> Optional[list[str]]:
        dist = {src: 0.0}
        prev: dict[str, str] = {}
        heap = [(0.0, src)]
        while heap:
            d, u = heapq.heappop(heap)
            if u == dst:
                break
            if d > dist.get(u, math.inf):
                continue
            for v, w in edges.get(u, []):
                nd = d + w
                if nd < dist.get(v, math.inf):
                    dist[v], prev[v] = nd, u
                    heapq.heappush(heap, (nd, v))
        if dst not in dist:
            return None
        out = [dst]
        while out[-1] != src:
            out.append(prev[out[-1]])
        return out[::-1]


def _simplify(pts: list[XZ], tol: float = 0.05) -> list[XZ]:
    """Drop repeated and in-line points (keeps the corners you turn at)."""
    out: list[XZ] = []
    for i, p in enumerate(pts):
        if out and _d(out[-1], p) < tol:
            if i == len(pts) - 1 and len(out) > 1:
                out[-1] = p                  # the destination itself, exactly
            continue
        if len(out) >= 2:
            (ax, az), (bx, bz) = out[-2], out[-1]
            cross = (bx - ax) * (p[1] - az) - (bz - az) * (p[0] - ax)
            if abs(cross) < tol * max(_d(out[-2], p), 1e-6):
                out[-1] = p
                continue
        out.append(p)
    return [(round(x, 2), round(z, 2)) for x, z in out]


def floor_for(objects_json: str | Path) -> Optional[Path]:
    """The floor file (Rooms/*.floor.json) that has this room's objects file as a zone."""
    objects_json = Path(objects_json)
    for f in sorted(objects_json.parent.glob("*.floor.json")):
        try:
            zones = json.loads(f.read_text(encoding="utf-8")).get("zones", [])
        except (OSError, ValueError):
            continue
        if any(z.get("objects") == objects_json.name for z in zones):
            return f
    return None
