# Builds basemap.bin.gz: compact offline map outlines from Natural Earth (public domain).
import json, struct, gzip, sys
from shapely.geometry import shape
src = sys.argv[1]; out = sys.argv[2]
def lines(fname, tol, keep=lambda p: True, cls=lambda p: 0):
    res = []
    for f in json.load(open(f"{src}/{fname}.geojson"))['features']:
        p = f['properties']
        if not keep(p) or f['geometry'] is None: continue
        g = shape(f['geometry']).simplify(tol, preserve_topology=False)
        if g.geom_type in ('Polygon', 'MultiPolygon'):
            polys = [g] if g.geom_type == 'Polygon' else list(g.geoms)
            parts = [list(pp.exterior.coords) for pp in polys]
        elif g.geom_type == 'LineString': parts = [list(g.coords)]
        elif g.geom_type == 'MultiLineString': parts = [list(x.coords) for x in g.geoms]
        else: continue
        for c in parts:
            if len(c) >= 2: res.append((cls(p), c))
    return res
layers = [
    (5, lines('ne_10m_land', 0.004)),
    (0, lines('ne_10m_coastline', 0.004)),
    (1, lines('ne_10m_lakes', 0.004)),
    (2, lines('ne_10m_admin_0_boundary_lines_land', 0.004)),
    (3, lines('ne_10m_admin_1_states_provinces_lines', 0.006)),
    (4, lines('ne_10m_roads', 0.006,
              keep=lambda p: p.get('type') not in ('Ferry Route', 'Ferry, seasonal', 'Track'),
              cls=lambda p: 1 if (p.get('type') in ('Major Highway', 'Beltway', 'Bypass') or p.get('expressway') == 1) else 0)),
]
b = bytearray(b'SKYMAP1\0')
b += struct.pack('<i', len(layers))
for lid, ls in layers:
    b += struct.pack('<Bi', lid, len(ls))
    for cls, c in ls:
        b += struct.pack('<Bi', cls, len(c))
        for x, y in c:
            b += struct.pack('<ii', round(x * 1e5), round(y * 1e5))
pl = json.load(open(f"{src}/ne_10m_populated_places_simple.geojson"))['features']
b += struct.pack('<i', len(pl))
for f in pl:
    p = f['properties']; name = (p.get('nameascii') or p['name']).encode('utf-8')[:200]
    b += struct.pack('<iiBiB', round(p['longitude'] * 1e5), round(p['latitude'] * 1e5),
                     min(p.get('scalerank') or 10, 255), int(p.get('pop_max') or 0), len(name)) + name
open(out, 'wb').write(gzip.compress(bytes(b), 9))
print('layers', [(l, len(x)) for l, x in layers], 'places', len(pl), 'bytes', len(b))
