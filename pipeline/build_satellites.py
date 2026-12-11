"""Builds satellites.json.gz: today's orbits (TLEs) for active satellites plus
owner, purpose and launch info. Runs daily in GitHub Actions. No user location
or personal data is involved."""
import csv, gzip, io, json, re, sys, urllib.request
from datetime import datetime, timezone

UA = {"User-Agent": "sky-wallpaper-data (github.com/Jerson2523/sky-wallpaper-data)"}

def get(url):
    with urllib.request.urlopen(urllib.request.Request(url, headers=UA), timeout=120) as r:
        return r.read().decode("utf-8", "replace")

COUNTRY = {
    "US": "United States", "PRC": "China", "CIS": "Russia", "ESA": "European Space Agency",
    "IND": "India", "JPN": "Japan", "FR": "France", "UK": "United Kingdom", "GER": "Germany",
    "CA": "Canada", "IT": "Italy", "ISRA": "Israel", "KOR": "South Korea", "SKOR": "South Korea",
    "BRAZ": "Brazil", "AUS": "Australia", "SPN": "Spain", "ARGN": "Argentina", "NETH": "Netherlands",
    "LUXE": "Luxembourg", "SES": "SES (Luxembourg)", "ITSO": "Intelsat", "EUTE": "Eutelsat",
    "O3B": "O3b / SES", "GLOB": "Globalstar", "ORB": "Orbcomm", "IRID": "Iridium",
    "UAE": "United Arab Emirates", "SAUD": "Saudi Arabia", "TURK": "Turkey", "INDO": "Indonesia",
    "THAI": "Thailand", "MEX": "Mexico", "NOR": "Norway", "SWED": "Sweden", "FIN": "Finland",
    "DEN": "Denmark", "SING": "Singapore", "TWN": "Taiwan", "IRAN": "Iran", "NKOR": "North Korea",
    "EGYP": "Egypt", "PAKI": "Pakistan", "SAFR": "South Africa", "NZ": "New Zealand",
    "SWTZ": "Switzerland", "POL": "Poland", "CHLE": "Chile", "PER": "Peru", "VTNM": "Vietnam",
    "QAT": "Qatar", "AB": "Arab Satellite Communications Org.", "EUME": "EUMETSAT",
    "NATO": "NATO", "ISS": "International (ISS partners)", "FRIT": "France/Italy",
    "TBD": "Unknown", "UNK": "Unknown",
}

# (name regex, operator, purpose, group)
RULES = [
    (r"^STARLINK", "SpaceX", "Communications - Starlink broadband internet", "starlink"),
    (r"^ONEWEB", "Eutelsat OneWeb", "Communications - broadband internet", "oneweb"),
    (r"^KUIPER", "Amazon (Project Kuiper)", "Communications - broadband internet", "comms"),
    (r"^QIANFAN|^G60", "Shanghai Spacecom (Qianfan)", "Communications - broadband internet", "comms"),
    (r"^IRIDIUM", "Iridium", "Communications - satellite phones & data", "comms"),
    (r"^GLOBALSTAR", "Globalstar", "Communications - satellite phones & data", "comms"),
    (r"^ORBCOMM", "Orbcomm", "Communications - IoT / ship & asset tracking", "comms"),
    (r"^O3B", "SES (O3b mPOWER)", "Communications - broadband", "comms"),
    (r"^INTELSAT|^IS-", "Intelsat", "Communications - TV & data (geostationary)", "comms"),
    (r"^SES|^ASTRA", "SES", "Communications - TV & data", "comms"),
    (r"^EUTELSAT", "Eutelsat", "Communications - TV & data", "comms"),
    (r"^VIASAT", "Viasat", "Communications - broadband", "comms"),
    (r"^ECHOSTAR|^DIRECTV|^SIRIUS|^XM-", "EchoStar / DirecTV / SiriusXM", "Communications - TV & radio broadcasting", "comms"),
    (r"^TDRS", "NASA", "Communications - relay for spacecraft (TDRS)", "comms"),
    (r"^GSAT|^INSAT", "ISRO", "Communications / weather (India)", "comms"),
    (r"^GPS|^NAVSTAR", "U.S. Space Force", "Navigation - GPS", "gnss"),
    (r"^COSMOS 2\d{3} \(GLONASS|GLONASS", "Roscosmos", "Navigation - GLONASS", "gnss"),
    (r"^GALILEO|^GSAT0", "European Union (EUSPA)", "Navigation - Galileo", "gnss"),
    (r"^BEIDOU", "China (CNSA)", "Navigation - BeiDou", "gnss"),
    (r"^IRNSS|^NVS", "ISRO", "Navigation - NavIC (India)", "gnss"),
    (r"^QZS", "Japan (Cabinet Office)", "Navigation - QZSS", "gnss"),
    (r"^ISS|^ZARYA", "NASA / Roscosmos / ESA / JAXA / CSA", "Crewed space station - International Space Station", "station"),
    (r"^CSS|^TIANHE|^WENTIAN|^MENGTIAN", "China Manned Space Agency", "Crewed space station - Tiangong", "station"),
    (r"^SHENZHOU|^TIANZHOU", "China Manned Space Agency", "Crew / cargo spacecraft to Tiangong", "station"),
    (r"^SOYUZ|^PROGRESS", "Roscosmos", "Crew / cargo spacecraft to the ISS", "station"),
    (r"^DRAGON|^CREW DRAGON|^CYGNUS|^STARLINER", "SpaceX / Northrop / Boeing", "Crew / cargo spacecraft to the ISS", "station"),
    (r"^HST", "NASA / ESA", "Science - Hubble Space Telescope", "science"),
    (r"^NOAA", "NOAA", "Weather - polar-orbiting weather satellite", "weather"),
    (r"^GOES", "NOAA", "Weather - geostationary weather satellite", "weather"),
    (r"^METOP", "EUMETSAT", "Weather - polar-orbiting weather satellite", "weather"),
    (r"^METEOSAT|^MSG", "EUMETSAT", "Weather - geostationary", "weather"),
    (r"^METEOR", "Roscosmos / Roshydromet", "Weather", "weather"),
    (r"^FENGYUN|^FY-", "China Meteorological Administration", "Weather", "weather"),
    (r"^HIMAWARI", "Japan Meteorological Agency", "Weather - geostationary", "weather"),
    (r"^SUOMI NPP|^JPSS", "NOAA / NASA", "Weather & climate", "weather"),
    (r"^DMSP", "U.S. Space Force", "Military weather", "weather"),
    (r"^LANDSAT", "NASA / USGS", "Earth observation - land imaging", "earthobs"),
    (r"^SENTINEL", "ESA / Copernicus", "Earth observation", "earthobs"),
    (r"^TERRA$|^AQUA$|^AURA$", "NASA", "Earth observation - climate science", "earthobs"),
    (r"^WORLDVIEW|^GEOEYE|^LEGION", "Maxar", "Earth observation - high-res commercial imaging", "earthobs"),
    (r"^FLOCK|^DOVE|^SKYSAT|^PELICAN", "Planet Labs", "Earth observation - daily imaging", "earthobs"),
    (r"^LEMUR", "Spire Global", "Weather data & ship / aircraft tracking", "earthobs"),
    (r"^ICEYE", "ICEYE", "Earth observation - radar imaging", "earthobs"),
    (r"^CAPELLA", "Capella Space", "Earth observation - radar imaging", "earthobs"),
    (r"^CARTOSAT|^RESOURCESAT|^RISAT|^EOS-|^OCEANSAT", "ISRO", "Earth observation (India)", "earthobs"),
    (r"^JILIN", "Chang Guang Satellite", "Earth observation - commercial imaging", "earthobs"),
    (r"^YAOGAN", "People's Liberation Army (China)", "Military reconnaissance", "military"),
    (r"^USA \d+", "U.S. government (classified)", "Military / intelligence (classified)", "military"),
    (r"^NROL|^NRO", "National Reconnaissance Office", "Intelligence (classified)", "military"),
    (r"^COSMOS", "Russian Ministry of Defence", "Military", "military"),
    (r"^SWARM", "Swarm Technologies (SpaceX)", "Communications - IoT", "comms"),
    (r"^TIANQI", "Guodian Gaoke", "Communications - IoT", "comms"),
    (r"^AO-|^SO-|^FO-|^CAS-|^XW-|AMSAT", "Amateur radio community", "Amateur (ham) radio", "science"),
]
RULES_C = [(re.compile(p), o, u, g) for p, o, u, g in RULES]

def classify(name, owner_code, obj_type):
    for rx, op, purpose, group in RULES_C:
        if rx.search(name):
            return op, purpose, group
    country = COUNTRY.get(owner_code, owner_code or "Unknown")
    if obj_type == "R/B": return country, "Spent rocket stage", "debris"
    if obj_type == "DEB": return country, "Space debris", "debris"
    if "CUBESAT" in name or re.search(r"SAT-?\d|SAT$", name):
        return country, "Small satellite (research / tech demo / commercial)", "other"
    return country, "Not publicly listed", "other"

def orbit_class(period_min):
    try: p = float(period_min)
    except (TypeError, ValueError): return ""
    if p < 128: return "LEO"
    if 1380 < p < 1500: return "GEO"
    if p < 1380: return "MEO"
    return "HEO"

def main(out):
    tle_text = get("https://celestrak.org/NORAD/elements/gp.php?GROUP=active&FORMAT=tle")
    satcat = {}
    try:
        for row in csv.DictReader(io.StringIO(get("https://celestrak.org/pub/satcat.csv"))):
            satcat[row["NORAD_CAT_ID"].strip()] = row
    except Exception as e:
        print("SATCAT unavailable, continuing without it:", e, file=sys.stderr)
    lines = [l.rstrip() for l in tle_text.splitlines() if l.strip()]
    sats = []
    for i in range(0, len(lines) - 2, 3):
        name, l1, l2 = lines[i].strip(), lines[i + 1], lines[i + 2]
        if not (l1.startswith("1 ") and l2.startswith("2 ")): continue
        norad = l1[2:7].strip()
        sc = satcat.get(norad, {})
        owner = sc.get("OWNER", "").strip()
        op, purpose, group = classify(name.upper(), owner, sc.get("OBJECT_TYPE", "PAY"))
        sats.append({
            "n": name, "id": int(norad), "l1": l1, "l2": l2,
            "c": COUNTRY.get(owner, owner), "op": op, "p": purpose, "g": group,
            "ld": sc.get("LAUNCH_DATE", ""), "ls": sc.get("LAUNCH_SITE", ""),
            "cos": sc.get("OBJECT_ID", ""), "o": orbit_class(sc.get("PERIOD")),
        })
    if len(sats) < 1000:
        raise SystemExit(f"Only {len(sats)} satellites parsed - refusing to publish a bad file")
    doc = {"generated": datetime.now(timezone.utc).isoformat(timespec="seconds"),
           "source": "CelesTrak GP + SATCAT", "count": len(sats), "sats": sats}
    with gzip.open(out, "wt", encoding="utf-8", compresslevel=9) as f:
        json.dump(doc, f, separators=(",", ":"))
    print(f"wrote {len(sats)} satellites to {out}")

if __name__ == "__main__":
    main(sys.argv[1] if len(sys.argv) > 1 else "satellites.json.gz")
