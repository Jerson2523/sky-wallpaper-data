# Sky Wallpaper

A live Windows wallpaper: a top-down map centred on you showing the planes and satellites overhead.
Hover or click any of them for details. The map turns to night with the real sunset, and clouds drift with the real wind.

## Run it
1. Download `SkyWallpaper-win-x64.zip` from the **app** release, unzip, run `SkyWallpaper.exe`.
2. SmartScreen will warn (the exe isn't code-signed): **More info → Run anyway**.
3. Turn on **Settings → Privacy & security → Location → Location services** and **Let desktop apps access your location**.
4. Settings and Exit are in the tray icon (bottom-right, near the clock).

## Using it
- **Hover** a plane or satellite on bare desktop for details; **click** to pin the card; click empty desktop to close it.
- **Scroll** on the desktop to zoom (15–4000 km).
- Drawing pauses automatically when a maximized or fullscreen window covers the main monitor.

## Data
| What | Source | When |
|---|---|---|
| Satellite orbits, owner, purpose, launch | CelesTrak → this repo's daily Action → `data` release | once a day, cached; works offline |
| Aircraft positions | adsb.lol (community ADS-B) | every 10 s while visible; hidden when offline |
| Flight routes, aircraft owner | adsbdb.com | only for the plane under your mouse, cached |
| Clouds and wind | Open-Meteo | every 30 min, last value kept offline |
| Map outlines | Natural Earth (public domain), built into the exe | offline |

Offline: satellites keep moving on the cached orbits (a badge shows the data's age), planes fade out, the sky and day/night keep working.

Files: settings in `%APPDATA%\SkyWallpaper`, cache and `log.txt` in `%LOCALAPPDATA%\SkyWallpaper`.

## Repo layout
- `app/` C# (.NET 8, SkiaSharp, SGP.NET) source. Built on every push by `.github/workflows/build-app.yml`.
- `pipeline/build_satellites.py` builds `satellites.json.gz` daily via `.github/workflows/satellite-data.yml`.
