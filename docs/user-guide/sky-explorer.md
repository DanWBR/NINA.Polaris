# SKY tab (Sky Explorer)

Offline sky map + target search + altitude planning + slew-and-center
orchestration.

## Sky map

[stellarium-web-engine](https://github.com/Stellarium/stellarium-web-engine)
running as a sandboxed WebGL2 sub-app (`/sky/`) inside an iframe.

The bundled `skydata/` (~4.6 MB, shipped in the repo + publish output)
covers, fully offline: Hipparcos/Tycho stars (the brighter naked-eye to
binocular range), the NGC/IC/Messier DSO catalog as labelled markers, IAU
**constellation lines + names** (on by default - the stick-figure overlay
you'd expect), the 88 western constellation **figure illustrations**
(toggleable artwork), a low-res Milky Way panorama, plus sun / moon /
planets and their major moons / asteroids / comets / the ISS and the
brightest artificial satellites.

**Real deep-sky imagery** (the "I can actually see the nebula/galaxy"
background, like ASIAIR) comes from a **HiPS survey**. **DSS Color** is
the default; a **survey picker** next to the 🛰️ DSS Img toggle switches
the imagery layer to another full-sky survey - **DSS2 red+blue**,
**Mellinger** (wide-field colour), **2MASS** (near-IR), or **unWISE**
(infrared) - all streamed from CDS/alasky. Switching keeps your current
pan/zoom. Two modes for DSS Colour specifically:

- **Online** (default if no local bundle): streamed on demand from CDS
  Strasbourg. Needs a connection.
- **Offline**: provision the DSS bundle once (see *Offline deep-sky
  imagery* below); the bridge auto-detects it and prefers it, so the rich
  sky works at the telescope with no network.

Only DSS Colour ships an offline pyramid; the other surveys are
online-only (they stream from CDS, like DSS with imagery on).

Drag to pan, mouse wheel / pinch to zoom. The view aims at whatever
the host UI tells it via postMessage (mount RA/Dec, search hit,
"Centre on selected target" buttons).

## Offline deep-sky imagery (DSS)

To make the sky show real imagery with **no internet at use time**,
download the DSS Color HiPS into the bundle once with the provisioning
script. Size scales ~4x per HEALPix order - pick the ceiling that fits
your SBC card:

| max order | tiles  | approx size | look                                  |
|---        |---:    |---:         |---                                    |
| 3         | ~1 020 | ~30 MB      | big objects recognisable, soft on zoom|
| 4         | ~4 100 | ~110 MB     | most DSOs recognisable (good value)   |
| 5         | ~16 400| ~400 MB     | detailed, ASIAIR-like                  |
| 6         | ~65 500| ~1.5 GB     | overkill for framing                  |

```bash
# Linux / macOS / Git-Bash  (args: MAX_ORDER [PARALLEL])
scripts/fetch-stellarium-dss.sh 4
```
```powershell
# Windows
pwsh scripts/fetch-stellarium-dss.ps1 -MaxOrder 4
```

The script is **resumable** (skips tiles already present, so re-run to
top up to a higher order) and writes to
`src/NINA.Polaris/wwwroot/sky/data/skydata/surveys/dss/`. That path is
tracked with **Git LFS** (see `.gitattributes`) so the binary tiles don't
bloat the working clone but still ship in `dotnet publish` / the
installer. Commit after fetching:

```bash
git add src/NINA.Polaris/wwwroot/sky/data/skydata/surveys/dss
git commit -m "skydata: bundle DSS Color HiPS (order 4)"
```

Attribution: DSS Color, STScI/NASA, HEALPixed by CDS Strasbourg.

> The repo ships order ≤3 as a baseline so the offline background works
> out of the box. Run the script to a higher order for ASIAIR-grade
> detail, or use **Settings → Sky imagery (offline DSS)** to download
> order 4 / 5 from the app without touching a script.

## DSO preview thumbnails

Search + Atlas result cards **and the Tonight's Best list** show a small
**DSS2 cutout per object** (an ASIAIR-style "photo per target") so you
can tell a galaxy from a nebula at a glance, fully offline. The repo
bundles **full coverage** - every catalogued object with valid
coordinates (~17.7k images across M / C / NGC / IC / Arp / HH / LBN /
LDN / Sh2 / AGC / HCG, ~215 MB) under `skydata/dso-thumbs/<SLUG>.jpg`
(e.g. `M42.jpg`, `NGC7000.jpg`, `SH2279.jpg`), tracked with Git LFS. The
frontend derives the slug from each result's catalog + id (or by parsing
the object name) and hides the image when none is bundled.

Tonight's Best uses these bundled cutouts first (instant + offline);
the online `/api/sky/image` NASA/Wikipedia lookup is only a fallback for
objects with no bundled thumb (planets, comets).

Regenerate or widen coverage with (`--workers` parallelises the fetch,
≤4 to stay polite to the shared CDS service):

```bash
python scripts/build-dso-thumbs.py --all-catalogs NGC,IC,AGC,HCG --workers 4
```

Resumable (skips existing). Source: DSS2 Color via the CDS hips2fits
service (STScI/NASA imagery).

> **Browser requirement.** WebGL2 is mandatory. On a host with no
> WebGL2 (e.g. running Polaris's local browser on a Raspberry Pi 2
> framebuffer), the SKY tab shows a graceful fallback banner,
> open Polaris from a desktop/laptop/tablet browser instead.

## Catalogs bundled

Search + Atlas filter + Tonight's Best all draw from a SQLite +
R*tree-indexed bundle at `wwwroot/catalogs/dso/dso.db` (~2.6 MB,
~14.5k objects). Sources, with attribution:

| Catalog        | Entries | Source                                                   | License        |
|---             |---:     |---                                                       |---             |
| **NGC**        | ~7570   | [OpenNGC](https://github.com/mattiaverga/OpenNGC)        | CC BY-SA 4.0   |
| **IC**         | ~5000   | OpenNGC (same file)                                      | CC BY-SA 4.0   |
| **M** (Messier)| 107     | OpenNGC cross-reference (M-tagged duplicates)            | CC BY-SA 4.0   |
| **C** (Caldwell)| 104    | Embedded Caldwell↔NGC/IC mapping in the build script     | Public domain  |
| **Arp**        | 592     | CDS Vizier `VII/192A/arplist` (Arp 1966)                 | Public domain  |
| **Sh2**        | 313     | CDS Vizier `VII/20/catalog` (Sharpless 1959)             | Public domain  |
| **HCG**        | 100     | CDS Vizier `VII/213/groups` (Hickson 1982/89)            | Public domain  |
| **AGC**        | 767     | CDS Vizier `VII/110A/table3` (Abell-Corwin-Olowin 1989)  | Public domain  |
| **B** (Barnard)| 339     | CDS VizieR `VII/220A` (Barnard 1927)                     | Public domain  |
| **vdB**        | 116     | CDS VizieR `VII/21` (van den Bergh 1966), positions from SIMBAD | Public domain |
| **Ced**        | 160     | CDS VizieR `VII/231` (Cederblad 1946)                    | Public domain  |
| **RCW**        | 159     | CDS VizieR `VII/216` (Rodgers, Campbell & Whiteoak 1960) | Public domain  |
| **Gum**        | 12      | SIMBAD through Sesame (Gum 1955)                         | Public domain  |
| **CG**         | 38      | SIMBAD through Sesame (cometary globules, Zealey et al. 1983) | Public domain |
| **PN**         | 981     | CDS VizieR `V/84` (Strasbourg-ESO planetary nebulae, Acker et al. 1992) | Public domain |
| **OCl**        | 1655    | CDS VizieR `B/ocl` (open clusters, Dias et al. 2002-2015) | Public domain |
| **HR / Star / WR** | ~9400 | Bright Star Catalogue, IAU star names, Galactic Wolf-Rayet list (`scripts/build-star-catalog.py`) | Public domain |
| **Notable**    | ~600    | Hand-curated famous objects: quasars and blazars, pulsars and magnetars, black holes and X-ray novae, gravitational lenses, galaxy groups and clusters, Local Group dwarfs, supernova remnants, named nebulae, Palomar and other odd clusters, record stars, exoplanet hosts, historical novae and supernovae, gamma-ray and fast radio bursts, deep fields, sky landmarks (`scripts/build-named-objects.py`) | Public domain |

The Notable rows are the things people ask for by name that no NGC / IC /
Messier number covers: Phoenix A, TON 618, 3C 273, the Vela pulsar,
Cygnus X-1, Sagittarius A*, Markarian's Chain, the Leo Triplet, the Coma
and Perseus clusters, Wolf 359, TRAPPIST-1, the Hubble Deep Fields. They
are always on the map whatever the magnitude cap (most are far fainter
than it), searchable by every common designation, and listed under the
Atlas filter as catalog "Notable" with their own types ("Quasar",
"Pulsar", "Black Hole", "Gravitational Lens", "Dwarf Galaxy", ...).
Tonight's Best lists them under their own **Notable** chip: every one
that peaks above 30° tonight, with no brightness gate, ordered by score.

The same script also stamps popular imaging nicknames onto NGC / IC / Sh2
rows that the source catalogues list only by number, so "Elephant Trunk"
finds IC 1396, "Pacman Nebula" finds NGC 281, "Tulip Nebula" finds Sh2 101
and "Spaghetti Nebula" finds Sh2 240, and the map labels them that way.

The B, vdB, Ced, RCW, Gum, CG, PN and OCl rows come from
`scripts/build-extra-catalogs.py`. When one of these catalogues names an
object that is already in the bundle (Ced 55d is M42, RCW 62 is IC 2944,
Abell 50 is NGC 6742), the designation becomes an alias of that row instead
of a second object. The search accepts the usual spellings ("Sh2-188",
"Barnard 72", "Collinder 399", "Melotte 20", "van den Bergh 142"), and a
name the bundle does not know is looked up online through the CDS Sesame
service when the host has internet. Because most of these rows carry a size
but no magnitude, Tonight's Best only considers the ones with a common name,
such as God's Hand (CG 4).

The AGC entry is magnitude-trimmed at m10 < 17 to keep the brightest
~30% of the 2712-cluster catalog - fainter clusters require deep
imaging beyond typical amateur reach.

To rebuild the bundle from the original sources, run:

```
python scripts/build-dso-catalog.py
```

Output overwrites `src/NINA.Polaris/wwwroot/catalogs/dso/dso.db`.
The script needs only Python 3.8+ stdlib (`urllib` + `sqlite3`);
no external dependencies. Cached downloads live in
`scripts/.dso-cache/` for fast re-runs.

When `dso.db` is missing (dev clone without the bundle), the SKY
tab silently falls back to a small ~150-object hardcoded list
(Messier complete + handful of popular NGC), so the app still works
but search hits like "NGC 7331" / "Arp 273" / "Sh2-279" come up
empty.

Full attribution + per-source license notes ship at
`wwwroot/catalogs/dso/LICENSE.txt`.

## Search

Top of tab: text input + Search button. Resolves names against the
bundled catalog (NGC / IC / M / C / Arp / Sh2 / HCG / AGC, plus
common names like "Andromeda"). Matches show as result cards with:

- **Name** + alternate designations
- **RA / Dec** (J2000)
- **Magnitude** + apparent size in arcmin
- **Object type** badge (Galaxy / Nebula / Cluster / ...)
- **Constellation**

Click a result → it overlays on the map, centred + highlighted.

## Satellites: the ISS and the brightest hundred

The map draws the ISS, Tiangong and the roughly 150 satellites in
CelesTrak's "visual" group (the ones bright enough to see by eye: Hubble,
Envisat, Terra, the big rocket bodies). The engine propagates their orbits
itself (SGP4) from the TLE set the host serves; search "ISS", "Tiangong" or
"Hubble" to find one, and clicking a satellite locks the view on it so you can
watch a pass. A satellite reads magnitude 99 while it is below the horizon
or in the Earth's shadow.

The 🚀 **Satellites** pill in the toolbar hides them. The choice is
remembered on this browser.

Orbits go stale in days, not months: a week after its epoch the ISS is about
a degree off. A snapshot ships in the release, the host downloads a fresh set
from CelesTrak once a day when it has internet, and the **Tonight's Best**
tab shows the age of what the map is using ("Satellites: 156 from CelesTrak,
orbits from today") with an **Update** button. In the mobile app the update
also works when only the phone has internet: the app fetches the elements
and hands them to the host. After an update the map reloads, since the
engine reads the orbits once at start.

`scripts/fetch-satellite-tles.py` refreshes the snapshot that goes into a
release.

## Moons of Jupiter and Saturn

Zoom in on Jupiter and the four Galilean moons are drawn in their true
positions (with shadow transits), labelled once the zoom is high enough not
to crowd the planet; Saturn's major moons the same. They are searchable by
name: "Io", "Europa", "Ganymede", "Callisto", "Titan". This is the map only;
**Center on body** and the planner know the planets, not their moons.

## Filters

**Filters** button toggles a panel:

- **Catalog** dropdown - narrow to a single source (NGC / IC / M / C
  / Arp / Sh2 / HCG / AGC). Hidden when the expanded DB isn't loaded.
- **Object type** dropdown (Galaxy / Globular Cluster / HII Region /
  Peculiar Galaxy / Planetary Nebula / Supernova Remnant / ...). The
  list of types comes live from whatever's in the catalog.
- **Constellation** 3-letter IAU abbrev free-text ("Cyg", "Ori",
  "And", ...). Hidden when the expanded DB isn't loaded.
- **Magnitude range** Min/Max inputs
- **Dec range** Min/Max inputs in degrees (useful for filtering by
  hemisphere - set MinDec=0 to keep only northern targets, MaxDec=0
  for southern)

### ISS passes and transits

The **ISS** view (next to Milky Way) lists the next ten days for your site:

- **Visible passes:** when and where the station appears, where it is highest
  and where it disappears, including when it goes into the Earth's shadow.
- **In front of the Moon or the Sun:** the transits at your site or up to 10,
  25, 50 or 100 km from it, with the coordinates of the center line, a map link
  and how long the transit lasts. Point at the Sun only with a solar filter in
  front of the telescope.

With a focal length on the active rig, each entry also says how many pixels
long the station is, how long it takes to move by one pixel and how long it
takes to cross the frame. Update the orbit and check the time again on the day.

**Record...** schedules a video of an entry. For a pass, the mount goes to the
highest point some minutes before, Polaris checks the field with a plate solve,
the tracking stops, and the station crosses the frame while the camera records.
For a transit in front of the Moon at night, the mount goes to the Moon and
follows it. By day, and always for the Sun, Polaris doesn't move the mount: you
point, with a solar filter for the Sun, and it only records. The camera and the
mount have to be free at that time, and a restart of Polaris clears the
schedule.

## Tonight's altitude chart

Once a target is selected, the bottom of the SKY tab shows altitude
vs UTC time with:

- **Twilight bands** (astronomical / nautical / civil)
- **Moon altitude** overlay
- **Best window** highlight where target is highest

## Field of view overlays

Polaris draws the camera footprints on the map so you can frame before
slewing:

- **Blue rectangle** - the **mount** FOV (main camera), anchored where
  the scope is pointing. Sized from the active rig's focal length +
  the connected camera's sensor; rotated to the solved camera angle
  once a plate solve is available.
- **Red rectangle** - the **target** framing box. Screen-anchored
  (drag the map to compose) when idle; while imaging with a recent
  solve it snaps to the solved sky position so red converges on blue
  when you're framed correctly.
- **Pink rectangle** - the **aux camera** FOV, shown when an
  [Auxiliary Camera System](rigs.md#auxiliary-camera-system) is
  configured (aux focal length set + a sensor footprint). The sensor
  geometry is learned from the aux camera the first time it connects
  and remembered on the rig, so the rectangle keeps showing even
  before the aux is connected; for DSLRs it can also be filled in
  manually via the aux pixel/size fields. It starts out **concentric
  with the red target box** - main and aux ride the same mount, so
  they're assumed co-pointed - and moves to the aux camera's real sky
  position once an aux plate solve reports how far off the two
  actually are (see below).
- **Yellow rectangles** - the [mosaic](#mosaic-planner) panels.

### Confirming the aux camera framing

When you run a plate solve from SKY (**Solve & Sync**), Polaris fires a
**parallel solve on the aux camera** if it's connected - it captures
one aux frame (aux exposure / gain / binning) and solves it on its own
hardware, concurrently with the main solve. The pink rectangle then
snaps onto the aux's **real solved rotation + scale**, so you know for
certain the field and angle the aux photo will come out with instead of
assuming it matches the mount. A toast reports the solved aux rotation.

## Favourites

The target card has a **☆ Favourite** button. A starred object goes into a
list kept on the host (with the plans, not in the browser), so it is there
on any tablet and for any rig. Favourites show up in three places: the
**Favourites** chip in Tonight's Best, which lists every starred target
that peaks above 30° tonight with its peak time; the **★ Favourites**
button in the PLAN target picker; and the same panel's **Map** button,
which frames the object on the sky map.

The PLAN favourites panel also has **Import CSV** for a target list
exported from Telescopius (list page, Export) or from any spreadsheet:
the file needs a name column and right ascension and declination columns
(header names such as "Catalogue Entry", "Right Ascension", "Declination"
or plain "name", "ra", "dec"), in sexagesimal or decimal form. Targets
already starred, by name or by position, are skipped.

## Slew & Center

The big workflow button:

1. Click 🎯 **Slew & Center** on a selected target
2. Polaris commands the mount to the target's RA/Dec
3. Captures a plate-solve frame (5s exposure default)
4. Solves it (ASTAP primary, falls back to PlateSolve3 / Astrometry.net
   online / local)
5. Computes the offset from intended
6. Re-slews to correct, repeat up to 5 iterations until within tolerance
   (30 arcsec default)

Status banner shows phase live: "Slewing → Capturing → Solving →
Centering → ✓ Centered (12 arcsec error)".

### Framing rotation and rotators

The angle on the red target box is the camera's **sky position angle**
(0 = north up), the same number a plate solve reports. To choose the
angle instead of reading it, click **↻ Rotation** in the toolbar: a
slider appears beside the box and turns it live, with -1 / +1 nudges
and a field for typing the angle. **Follow solve** drops the choice
and shows the solved angle again.

With a rotator on the rig (RIGS → Rotator), the chosen angle rides
along with every Slew & Center from this tab: after each solve, the
loop turns the rotator by the difference, then solves again to confirm,
until the angle is within 0.5°. **Rotate now** does the same without
moving the mount. The rotator's own angle is a mechanical number that
differs from the sky angle by a fixed offset, so the first move may go
the wrong way once; the loop notices, reverses, and remembers the
direction for the rest of the session. A rectangular sensor frames the
same field either way up, so a difference of 180° counts as done.

### Manual rotators

A rotator you turn by hand (a camera rotator ring, a CAA with the motor
off) cannot be driven by that loop, so you are the loop: Polaris
measures, you turn, Polaris measures again.

With no rotator connected and a framing angle chosen, the rotation
panel grows a **Measure framing** button:

1. Take a PREVIEW exposure, or leave the stream running, so there is a
   frame to solve.
2. **Measure framing** solves it and answers with something like *Turn
   the camera 20.0° clockwise*. The direction is as seen looking at the
   back of the camera.
3. Turn the camera, then press it again. Repeat until it says the
   framing is within tolerance (1°).

The direction comes from the parity of the solved field: a star
diagonal, or any odd number of reflections, reverses which way the sky
angle runs, and the solve's CD matrix is what reveals that. It cannot
know which side of the camera you are standing on, though, so if the
instruction sends you the wrong way, press **Other way**. The choice is
stored on the rig, so it applies to that optical train from then on. If
a turn makes the error grow, Polaris flips the direction itself and
says so.

A Slew & Center from this tab also reports the framing error when no
rotator is connected. It centres the mount as usual and never fails
over an angle nothing on the host can change.

The chosen angle is kept either way: it is the rotation stored on a PLAN
target and on targets added to a sequence.

## Center on Sun / Moon / planet

Plate solving can't lock onto solar-system objects - the Sun/Moon wash the
frame out, and a planet shot (long focal length, millisecond exposures) has no
background stars to match. So Slew & Center fails on them. The **Center on
body** picker on the map handles them with a *solve-near-and-offset* strategy:

1. Pick **Moon / Sun / a planet** from the dropdown and click 🪐 **Center on
   body** (mount must be connected).
2. Polaris computes the object's apparent topocentric position from its built-in
   ephemeris (your profile location + clock).
3. It slews a few degrees off to a **nearby star field** and runs the normal
   plate-solve + sync there - correcting the mount's pointing model right next
   to the target, without ever solving the object itself.
4. It re-reads the ephemeris (the Moon moves ~0.5°/h) and does a precise GoTo
   onto the object. For the Moon/Sun it then switches the mount to **lunar /
   solar tracking** so the object stays centred.

The phase chip shows progress (Computing position → Solving nearby field →
Slewing to target → Centered), and the offset-field solve streams to the SKY
solver console like any other solve.

> **⚠ Sun:** selecting the Sun pops a confirmation - only proceed with a
> certified full-aperture solar filter fitted. An unfiltered scope on the Sun
> destroys the camera instantly and can cause permanent eye damage. No software
> can protect against this.

Needs a connected mount, camera, and a working plate solver (for the offset
field). If the nearby field won't solve, raise the offset or pick a clearer
patch of sky.

## Mosaic planner

Click 🧩 **Plan mosaic** with a target selected:

- Grid N×M of panels overlaid on the map
- Settings: panels per axis, overlap %, total grid size
- cos(δ) correction so panels at high Dec don't stretch
- Estimated session time = panels × exposure × frames
- **Add to Sequence** generates the AUTORUN rows for all panels in
  serpentine slew order

## Stellarium sync

If you have Stellarium open with the Remote Control plugin:

1. Click **📥 Get from Stellarium**
2. Polaris fetches Stellarium's current selection via HTTP
3. Auto-populates the search box with the (RA, Dec, name)

## Slew preview (background feature)

While the mount is slewing AND nothing is capturing, an inset card
appears in the lower-right showing a live camera feed. Lets you watch
the field sweep past during goto.

Driven by `SlewPreviewService`, auto-on by default, polite to other
camera consumers (silently yields when sequence / AF / preview / video
recording grabs the camera).

## Common pitfalls

**Search returns nothing**, catalog isn't loaded. Refresh the page.

**Slew & Center fails repeatedly**, see
[Troubleshooting → Plate solve fails](troubleshooting.md#plate-solve-fails).

**Mosaic panels overlap wrong**, your rig's focal length / sensor
size is wrong. Re-pick the OTA from the catalog in the RIGS tab.

## See also

- [Tonight's Best](tonight.md), ranked best DSOs / Moon / planets
  for the current observing window
- [Glossary → Plate solve / FOV](GLOSSARY.md#a)
